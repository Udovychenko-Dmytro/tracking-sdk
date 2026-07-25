using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Delivers one batch through the <see cref="ITransport"/>: the retry loop (exponential backoff +
    /// jitter), circuit-breaker bookkeeping, dead-lettering, per-event acknowledgement handling, and
    /// awaiter completion — extracted from <see cref="EventDispatcher"/> so the state machine is testable.
    /// </summary>
    /// <remarks>The dispatcher stays the single owner of sequencing (queue, wake signal, send gate,
    /// active-batch registry); this class owns what happens to a batch once it holds the send slot.
    /// Acknowledgement semantics: see DESIGN.md §16.</remarks>
    internal sealed class BatchSender
    {
        private readonly ITransport m_transport;
        private readonly TrackingConfig m_config;
        private readonly RetryPolicy m_retryPolicy;
        private readonly IDelayer m_delayer;
        private readonly TrackingMetrics m_metrics;
        private readonly CircuitBreaker m_breaker;
        private readonly IDeadLetterSink m_deadLetter;
        private readonly ITrackingLogger m_logger;
        private readonly ITrackingObserver m_observer;
        private readonly bool m_cooperative;
        private readonly object m_terminalCommitGate;

        public BatchSender(
            ITransport transport,
            TrackingConfig config,
            RetryPolicy retryPolicy,
            IDelayer delayer,
            TrackingMetrics metrics,
            CircuitBreaker breaker,
            IDeadLetterSink deadLetter,
            ITrackingLogger logger,
            ITrackingObserver observer,
            bool cooperative,
            object terminalCommitGate)
        {
            m_transport = transport ?? NullTransport.Instance;
            m_config = config ?? new TrackingConfig();
            m_retryPolicy = retryPolicy ??
                new RetryPolicy(m_config.MaxRetryAttempts, m_config.InitialRetryDelay, m_config.MaxRetryDelay);
            m_delayer = delayer ?? TaskDelayer.Instance;
            m_metrics = metrics ?? new TrackingMetrics();
            m_breaker = breaker;
            m_deadLetter = deadLetter;
            m_logger = logger ?? NullTrackingLogger.Instance;
            m_observer = observer ?? NullTrackingObserver.Instance;
            m_cooperative = cooperative;
            m_terminalCommitGate = terminalCommitGate ?? new object();
        }

        // Guards verbose-only logs so their serialization is skipped when below the configured MinLogLevel.
        private bool ShouldLog(TrackingLogLevel level) => level >= m_config.MinLogLevel;

        /// <summary>Sends the batch with the full retry budget and completes every awaiter on every exit
        /// path (delivered / server-rejected / ack-violation / given-up / cancelled). The caller holds the
        /// send slot and the batch registry.</summary>
        public async Task SendAsync(
            List<QueuedEvent> batch,
            CancellationToken ct,
            CancellationToken privacyPurgeToken)
        {
            // One method-wide try/finally so completion runs on EVERY exit — otherwise awaiters strand.
            bool ok = false;
            bool ackViolation = false;
            HashSet<int> rejectedIndices = null;
            try
            {
                List<TrackingEvent> privateEvents = new List<TrackingEvent>(batch.Count);
                for (int i = 0; i < batch.Count; i++)
                {
                    privateEvents.Add(batch[i].Event);
                }
                // Never expose the mutable working list through an IReadOnlyList seam: a custom transport,
                // observer, or sink could cast List<T> back and alter retries/terminal bookkeeping.
                IReadOnlyList<TrackingEvent> events = privateEvents.AsReadOnly();

                // Show the exact wire payload once per batch (before retries) when tracing at Debug.
                if (ShouldLog(TrackingLogLevel.Debug))
                {
                    try
                    {
                        m_logger.Log(TrackingLogLevel.Debug,
                            $"sending {events.Count} event(s) to {m_config.Endpoint}: {EventSerializer.ToJson(events)}");
                    }
                    catch (Exception e)
                    {
                        m_logger.Log(TrackingLogLevel.Warning, "wire-payload trace failed", e);
                    }
                }

                int attempt = 0;
                ServerAcknowledgement deliveredAcknowledgement = default;

                // Evaluated while holding the send slot: a non-Closed breaker (half-open probe, or one that
                // opened while this batch waited on the gate) gets one trial, never the full retry budget.
                bool singleAttemptTrial = m_breaker != null && m_breaker.State != CircuitState.Closed;

                while (!ct.IsCancellationRequested)
                {
                    attempt++;
                    if (attempt > 1)
                    {
                        m_metrics.IncRetried();
                    }

                    TransportSendOutcome outcome;
                    try
                    {
                        outcome = await SendAttemptAsync(events, ct).ConfigureAwait(m_cooperative);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        ok = false;
                        break;
                    }
                    catch (OperationCanceledException e)
                    {
                        // A custom transport may cancel its own per-attempt timeout while the pipeline
                        // token remains live. That is a transient attempt failure, not lifecycle shutdown.
                        m_logger.Log(
                            TrackingLogLevel.Warning,
                            "transport attempt cancelled independently; treating it as transient",
                            e);
                        outcome = TransportSendOutcome.TransientFailure;
                    }
                    catch (Exception e)
                    {
                        m_logger.Log(TrackingLogLevel.Error, "transport send threw", e);
                        outcome = TransportSendOutcome.TransientFailure;
                    }

                    // A custom transport returning default(TransportSendOutcome) has Result == 0 (unset);
                    // transient is the no-data-loss fallback (never inject an unset classification into retry).
                    if ((int)outcome.Result == 0)
                    {
                        m_logger.Log(TrackingLogLevel.Error,
                            $"transport '{m_transport.GetType().Name}' returned an unset TransportSendOutcome; treating as transient");
                        outcome = TransportSendOutcome.TransientFailure;
                    }

                    TransportSendResult sendResult = outcome.Result;
                    ok = sendResult == TransportSendResult.Delivered;
                    if (ok)
                    {
                        deliveredAcknowledgement = outcome.Acknowledgement;
                        break;
                    }
                    if (!ct.IsCancellationRequested)
                    {
                        m_observer.OnBatchAttemptFailed(events, attempt, sendResult);
                    }
                    if (ct.IsCancellationRequested) break;
                    if (sendResult == TransportSendResult.PermanentFailure)
                    {
                        m_logger.Log(TrackingLogLevel.Warning,
                            $"server rejected the batch permanently; skipping the remaining retries (attempt {attempt})");
                        break;
                    }
                    if (singleAttemptTrial) break; // single probe; a failure re-opens the breaker below.

                    // Exponential backoff + jitter; the same idempotency id is reused so the server can dedupe.
                    try
                    {
                        if (!m_retryPolicy.TryGetDelay(attempt, out TimeSpan delay)) break;
                        await m_delayer.DelayAsync(delay, ct).ConfigureAwait(m_cooperative);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception e)
                    {
                        m_logger.Log(TrackingLogLevel.Error, "retry backoff failed; giving up on this batch", e);
                        break;
                    }
                }

                if (ok)
                {
                    m_breaker?.RecordSuccess();
                    HandleDelivered(
                        batch,
                        events,
                        deliveredAcknowledgement,
                        attempt,
                        ct,
                        out ackViolation,
                        out rejectedIndices);
                }
                else if (!ct.IsCancellationRequested)
                {
                    GiveUp(batch, events, attempt, ct, privacyPurgeToken);
                }
            }
            finally
            {
                for (int i = 0; i < batch.Count; i++)
                {
                    // true only when the batch delivered, the acknowledgement was trustworthy, and this
                    // specific event was not among the server-rejected indices.
                    bool result = ok && !ackViolation && (rejectedIndices == null || !rejectedIndices.Contains(i));
                    batch[i].Completion?.TrySetResult(result);
                }
            }
        }

        // Applies the acknowledgement policy on a delivered batch: legacy (no report) → all accepted;
        // consistent report → the rejected indices complete false; an inconsistent report → the whole batch
        // completes false (ack-protocol violation), no retry/circuit/dead-letter.
        private void HandleDelivered(
            List<QueuedEvent> batch, IReadOnlyList<TrackingEvent> events, in ServerAcknowledgement acknowledgement,
            int attempt, CancellationToken ct, out bool ackViolation, out HashSet<int> rejectedIndices)
        {
            ackViolation = false;
            rejectedIndices = null;

            if (acknowledgement.ReportVersion == 0)
            {
                // Legacy / foreign 2xx (old receiver, proxy, custom backend): plain success.
                m_metrics.AddSent(batch.Count);
                m_observer.OnBatchDelivered(events, attempt);
                if (ct.IsCancellationRequested) return;
                LogDelivered(batch.Count, 0, attempt);
                return;
            }

            if (!ServerAcknowledgementValidator.IsConsistent(batch.Count, acknowledgement))
            {
                // The report cannot be trusted → every completion false ("true only when certainly accepted").
                // The HTTP result stays Delivered: no retry (would duplicate accepted events), no breaker, no DLQ.
                ackViolation = true;
                m_metrics.IncAckProtocolError();
                m_observer.OnBatchDelivered(events, attempt);
                if (ct.IsCancellationRequested) return;
                m_logger.Log(TrackingLogLevel.Error,
                    $"server acknowledgement was inconsistent (reportVersion={acknowledgement.ReportVersion}); completing the whole batch as not-accepted");
                return;
            }

            IReadOnlyList<int> rejected = acknowledgement.RejectedIndices;
            if (rejected.Count == 0)
            {
                m_metrics.AddSent(batch.Count);
                m_observer.OnBatchDelivered(events, attempt);
                if (ct.IsCancellationRequested) return;
                LogDelivered(batch.Count, 0, attempt);
                return;
            }

            rejectedIndices = new HashSet<int>(rejected);
            int accepted = batch.Count - rejectedIndices.Count;
            m_metrics.AddSent(accepted);
            m_metrics.AddRejectedByServer(rejectedIndices.Count);
            List<TrackingEvent> rejectedEvents = new List<TrackingEvent>(rejectedIndices.Count);
            foreach (int index in rejectedIndices)
            {
                rejectedEvents.Add(events[index]);
            }
            IReadOnlyList<TrackingEvent> rejectedView = rejectedEvents.AsReadOnly();
            bool quarantineFailed =
                acknowledgement.HasQuarantineStatus && !acknowledgement.QuarantineStored;
            if (quarantineFailed)
            {
                m_metrics.IncQuarantineIncompleteBatch();
                m_logger.Log(
                    TrackingLogLevel.Warning,
                    $"server rejected {rejectedIndices.Count} event(s), but their quarantine diagnostics were not fully persisted",
                    new Dictionary<string, object>
                    {
                        ["endpoint"] = m_config.Endpoint,
                        ["count"] = rejectedIndices.Count,
                    });
            }
            m_observer.OnBatchDelivered(events, attempt);
            if (ct.IsCancellationRequested) return;
            // Rejected events are NOT dead-lettered: the server authoritatively classified their unchanged
            // payload as invalid, so replay cannot repair either validation or a separate diagnostic-write failure.
            m_observer.OnEventsRejectedByServer(rejectedView);
            if (ct.IsCancellationRequested) return;
            if (quarantineFailed)
            {
                m_observer.OnRejectedEventsQuarantineIncomplete(rejectedView);
                if (ct.IsCancellationRequested) return;
            }
            LogDelivered(accepted, rejectedIndices.Count, attempt);
        }

        private void LogDelivered(int accepted, int rejected, int attempt)
        {
            if (!ShouldLog(TrackingLogLevel.Info)) return;
            string message = rejected > 0
                ? $"batch delivered: {accepted} accepted, {rejected} rejected by server"
                : $"delivered {accepted} event(s) to {m_config.Endpoint}";
            m_logger.Log(TrackingLogLevel.Info, message,
                new Dictionary<string, object>
                {
                    ["endpoint"] = m_config.Endpoint,
                    ["accepted"] = accepted,
                    ["rejected"] = rejected,
                    ["attempts"] = attempt,
                });
        }

        // Host observer callbacks stay outside m_terminalCommitGate: an observer may legitimately
        // re-enter the tracker, and holding the gate would invert with the lifecycle/persistence locks.
        // Only the cancellation check plus the contractually non-reentrant DLQ mutation form the commit.
        private void GiveUp(
            List<QueuedEvent> batch,
            IReadOnlyList<TrackingEvent> events,
            int attempt,
            CancellationToken ct,
            CancellationToken privacyPurgeToken)
        {
            // Genuine give-up (retries exhausted / permanent rejection), not a shutdown.
            m_breaker?.RecordFailure();
            m_metrics.AddGivenUp(batch.Count);
            m_observer.OnBatchGivenUp(events, attempt);
            if (ct.IsCancellationRequested) return;
            if (m_deadLetter == null) return;
            bool committed = false;
            try
            {
                lock (m_terminalCommitGate)
                {
                    if (ct.IsCancellationRequested) return;
                    m_deadLetter.DeadLetter(events);
                    if (privacyPurgeToken.IsCancellationRequested)
                    {
                        // Defensive compensation for a contract-violating same-thread re-entrant sink:
                        // opt-out may have cleared it before DeadLetter performed its own mutation.
                        try { m_deadLetter.Clear(); }
                        catch (Exception e)
                        {
                            m_logger.Log(
                                TrackingLogLevel.Error,
                                "dead-letter compensation clear threw after opt-out",
                                e);
                        }
                        return;
                    }
                    // Shutdown/caller cancellation is not an erase boundary. A completed write remains a
                    // committed dead letter and must still be reflected in metrics/observer bookkeeping.
                    m_metrics.AddDeadLettered(batch.Count);
                    committed = true;
                }
                if (!committed || privacyPurgeToken.IsCancellationRequested) return;
                m_observer.OnBatchDeadLettered(events);
                if (privacyPurgeToken.IsCancellationRequested) return;
                m_logger.Log(TrackingLogLevel.Warning,
                    $"dead-lettered {batch.Count} event(s) after exhausting retries",
                    new Dictionary<string, object>
                    {
                        ["endpoint"] = m_config.Endpoint,
                        ["count"] = batch.Count,
                        ["attempts"] = attempt,
                    });
            }
            catch (Exception e)
            {
                // A throwing custom sink must not strand the batch's awaiters.
                m_logger.Log(TrackingLogLevel.Error, "dead-letter sink threw", e);
            }
        }

        // Races one transport attempt against cancellation, so a custom transport that ignores its token
        // cannot wedge the send slot (and any FlushAsync caller) past shutdown; the abandoned send is observed.
        private async Task<TransportSendOutcome> SendAttemptAsync(
            IReadOnlyList<TrackingEvent> events,
            CancellationToken ct)
        {
            Task<TransportSendOutcome> sendTask = m_transport.SendAsync(events, ct);
            if (sendTask.IsCompleted || !ct.CanBeCanceled)
            {
                return await sendTask.ConfigureAwait(m_cooperative);
            }

            TaskCompletionSource<bool> cancelledSignal = m_cooperative
                ? new TaskCompletionSource<bool>() // inline on WebGL — there is no ThreadPool to resume on
                : new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (ct.Register(() => cancelledSignal.TrySetResult(true)))
            {
                Task winner = await Task.WhenAny(sendTask, cancelledSignal.Task).ConfigureAwait(m_cooperative);
                if (winner == sendTask)
                {
                    return await sendTask.ConfigureAwait(m_cooperative);
                }
            }

            ObserveAbandonedSend(sendTask);
            throw new OperationCanceledException(ct);
        }

        // The abandoned task's eventual fault must be observed, or it surfaces as an UnobservedTaskException.
        private static void ObserveAbandonedSend(Task<TransportSendOutcome> sendTask)
        {
            sendTask.ContinueWith(
                completed => { _ = completed.Exception; },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
