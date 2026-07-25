using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Delivery loop that pulls events off the <see cref="EventQueue"/>, groups them into batches
    /// (by size or elapsed time), and delivers each batch through the <see cref="ITransport"/> with
    /// retries. It runs on a worker on threaded platforms and as a cooperative frame pump on WebGL.
    /// Explicit pump/flush is caller-driven but promises no continuation-thread affinity.
    /// </summary>
    /// <remarks>
    /// Sending is gated by connectivity and a circuit breaker (don't burn retries while offline or
    /// while a server is known-down). Per-batch delivery (retry loop, breaker bookkeeping,
    /// dead-lettering) lives in <see cref="BatchSender"/>; this class owns sequencing only. All timing
    /// decisions use the injected <see cref="IClock"/>, so the pipeline is deterministically testable
    /// by advancing a virtual clock and calling <see cref="PumpOnceAsync"/> directly.
    /// </remarks>
    internal sealed class EventDispatcher : IDisposable
    {
        private const int MAX_IDLE_WAIT_MS = 1000;

        private readonly EventQueue m_queue;
        private readonly IClock m_clock;
        private readonly TrackingConfig m_config;
        private readonly TrackingMetrics m_metrics;
        private readonly IConnectivity m_connectivity;
        private readonly CircuitBreaker m_breaker;
        private readonly ITrackingLogger m_logger;
        private readonly SafeTrackingObserver m_safeObserver;
        private readonly BatchSender m_batchSender;
        // Serializes the terminal DLQ mutation with opt-out cancellation. Host observer callbacks
        // deliberately stay outside this gate because they may re-enter lifecycle or persistence APIs.
        private readonly object m_terminalCommitGate = new object();
        private readonly SemaphoreSlim m_signal = new SemaphoreSlim(0);
        // Serializes eligibility, dequeue, and delivery so a concurrent FlushAsync cannot pre-dequeue a
        // batch that the circuit breaker blocks by the time it reaches the transport.
        private readonly SemaphoreSlim m_sendGate = new SemaphoreSlim(1, 1);

        private readonly object m_ctsGate = new object();
        private CancellationTokenSource m_optOutCts;
        // Independent marker for destructive privacy cancellation. m_optOutCts is linked to shutdown,
        // so it cannot distinguish opt-out (erase) from ordinary Dispose/caller cancellation.
        private CancellationTokenSource m_privacyPurgeCts;
        private CancellationTokenSource m_cts;
        // Set before opt-out cancellation so no new dequeue can cross the synchronous purge boundary.
        private int m_deliveryPaused;
        private Task m_worker;
        private int m_started;
        // Cooperative (threadless) mode for platforms without Task.Run/timers (WebGL): no worker task is
        // started; the owner pumps delivery once per frame via TickFromMainThread instead.
        private readonly bool m_cooperative;
        private bool m_tickInFlight; // cooperative mode is single-threaded — a plain bool is race-free
        // Also guards the queue-to-active handoff: persistence takes this gate while snapshotting both
        // collections, so a batch can never disappear between two independent snapshots.
        private readonly object m_activeBatchesGate = new object();
        private readonly List<List<QueuedEvent>> m_activeBatches = new List<List<QueuedEvent>>();

        public EventDispatcher(
            EventQueue queue,
            ITransport transport,
            IClock clock,
            TrackingConfig config,
            RetryPolicy retryPolicy = null,
            IDelayer delayer = null,
            TrackingMetrics metrics = null,
            IConnectivity connectivity = null,
            CircuitBreaker breaker = null,
            IDeadLetterSink deadLetter = null,
            ITrackingLogger logger = null,
            ITrackingObserver observer = null,
            bool cooperative = false)
        {
            m_cooperative = cooperative;
            m_queue = queue;
            m_clock = clock ?? SystemClock.Instance;
            m_config = config ?? new TrackingConfig();
            m_metrics = metrics ?? new TrackingMetrics();
            m_connectivity = connectivity ?? AlwaysOnlineConnectivity.Instance;
            m_breaker = breaker;
            m_logger = logger ?? NullTrackingLogger.Instance;
            m_safeObserver = observer as SafeTrackingObserver;
            m_batchSender = new BatchSender(
                transport, m_config, retryPolicy, delayer, m_metrics, breaker, deadLetter, m_logger,
                observer, cooperative, m_terminalCommitGate);
            // Created here (not lazily in Start) so the opt-out/cancellation token exists even when the
            // worker is never started (manual-drive / DI-seam mode) — else in-flight sends can't be cancelled.
            m_cts = new CancellationTokenSource();
            m_optOutCts = CancellationTokenSource.CreateLinkedTokenSource(m_cts.Token);
            m_privacyPurgeCts = new CancellationTokenSource();
        }

        /// <summary>Wakes the worker to re-evaluate the queue (called after each enqueue).</summary>
        public void Signal()
        {
            try
            {
                if (m_signal.CurrentCount == 0)
                {
                    m_signal.Release();
                }
            }
            catch (SemaphoreFullException) { /* already signalled */ }
        }

        /// <summary>Starts the background worker (or, in cooperative mode, arms the frame pump). Idempotent.</summary>
        public void Start()
        {
            if (Interlocked.Exchange(ref m_started, 1) == 1) return;
            if (m_cooperative) return; // no worker task — the owner drives delivery via TickFromMainThread
            m_worker = Task.Run(() => RunAsync(m_cts.Token));
        }

        /// <summary>Cancelled at shutdown — lets a caller-facing drain stop instead of hanging past Dispose.</summary>
        internal CancellationToken ShutdownToken
        {
            get
            {
                try { return m_cts?.Token ?? CancellationToken.None; }
                catch (ObjectDisposedException) { return new CancellationToken(canceled: true); }
            }
        }

        /// <summary>Cooperative-mode pump: sends whatever is due, without threads or timers. Call once per
        /// frame from the main thread; no-op while a previous pump is still in flight or before Start.</summary>
        internal void TickFromMainThread()
        {
            // "Not started" is now m_started (m_cts is created eagerly in the ctor, so it's no longer null).
            if (m_started == 0 || m_cts.IsCancellationRequested) return;
            if (m_tickInFlight) return;
            if (!CanSend() || !ShouldFlush()) return;
            m_tickInFlight = true;
            _ = TickCoreAsync();
        }

        private async Task TickCoreAsync()
        {
            try
            {
                // Context-preserving await (no ConfigureAwait(false)): on threadless platforms the ONLY way a
                // continuation ever runs is the main-thread sync context Unity pumps — there is no ThreadPool.
                await PumpOnceAsync(m_cts.Token);
            }
            catch (OperationCanceledException) { /* shutdown mid-pump */ }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "cooperative pump failed", e); }
            finally
            {
                m_tickInFlight = false;
            }
        }

        private async Task RunAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await PumpOnceAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (ex.CancellationToken == ct)
                {
                    break;
                }
                catch (OperationCanceledException)
                {
                    // Opt-out cancellation, keep looping.
                }
                catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "dispatcher pump failed", e); }

                int waitMs;
                try
                {
                    waitMs = NextWaitMs();
                }
                catch (Exception e)
                {
                    // A throwing custom seam (IConnectivity/IClock) must not fault the worker loop —
                    // delivery would halt silently while enqueues keep succeeding.
                    m_logger.Log(TrackingLogLevel.Error, "dispatcher wait computation failed", e);
                    waitMs = MAX_IDLE_WAIT_MS;
                }

                try
                {
                    await m_signal.WaitAsync(waitMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }

            // Bound the final drain so a slow ONLINE backlog can't outlast Dispose's wait and keep the
            // worker running against transport/primitives that are about to be disposed.
            TimeSpan drainBudget = m_config.ShutdownDrainTimeout;
            if (drainBudget < TimeSpan.Zero) drainBudget = TimeSpan.Zero;
            // CancellationTokenSource rejects durations beyond int.MaxValue ms — clamp "forever"-sized values.
            if (drainBudget.TotalMilliseconds > int.MaxValue) drainBudget = TimeSpan.FromMilliseconds(int.MaxValue);
            using (CancellationTokenSource drainCts = new CancellationTokenSource(drainBudget))
            {
                try { await DrainForShutdownAsync(drainCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { /* drain budget elapsed at shutdown */ }
                catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "dispatcher final drain failed", e); }
            }

            // Anything still buffered could not be delivered (offline / breaker-open / drain budget elapsed
            // at shutdown); fail its awaiter so a SendEventAsync caller never hangs on a never-completed Task.
            FailRemainingAwaiters();
        }

        private void FailRemainingAwaiters()
        {
            // Fail every active batch too (a transport that outlasted the drain still holds one of these),
            // not just what is left in the queue — otherwise their awaiters would hang on a never-completed Task.
            FailActiveAwaiters();

            List<QueuedEvent> remaining = m_queue.RemoveAll();
            for (int i = 0; i < remaining.Count; i++)
            {
                remaining[i].Completion?.TrySetResult(false);
            }
        }

        private void FailActiveAwaiters(bool detach = false)
        {
            List<List<QueuedEvent>> active;
            lock (m_activeBatchesGate)
            {
                active = new List<List<QueuedEvent>>(m_activeBatches);
                if (detach)
                {
                    m_activeBatches.Clear();
                }
            }
            for (int b = 0; b < active.Count; b++)
            {
                List<QueuedEvent> batch = active[b];
                for (int i = 0; i < batch.Count; i++)
                {
                    batch[i].Completion?.TrySetResult(false);
                }
            }
        }

        private int NextWaitMs()
        {
            // While we cannot send (offline / breaker open) back off a fixed amount instead of
            // busy-spinning on overdue events.
            if (!CanSend()) return MAX_IDLE_WAIT_MS;

            if (m_queue.TryPeekOldest(out QueuedEvent oldest))
            {
                long elapsedTicks = m_clock.MonotonicTicks - oldest.EnqueuedAtTicks;
                double ms = m_config.FlushInterval.TotalMilliseconds - TimeSpan.FromTicks(elapsedTicks).TotalMilliseconds;
                if (ms < 0)
                {
                    ms = 0;
                }
                if (ms > MAX_IDLE_WAIT_MS)
                {
                    ms = MAX_IDLE_WAIT_MS;
                }
                return (int)ms;
            }
            return MAX_IDLE_WAIT_MS;
        }

        /// <summary>Atomically snapshots dequeued-but-uncompleted batches followed by the queue. The shared
        /// handoff gate prevents an event from moving between the two collections during this snapshot.</summary>
        internal List<TrackingEvent> SnapshotUndelivered(bool includeActiveBatches)
        {
            List<TrackingEvent> events = new List<TrackingEvent>();
            lock (m_activeBatchesGate)
            {
                if (includeActiveBatches)
                {
                    for (int b = 0; b < m_activeBatches.Count; b++)
                    {
                        List<QueuedEvent> batch = m_activeBatches[b];
                        for (int i = 0; i < batch.Count; i++)
                        {
                            events.Add(batch[i].Event);
                        }
                    }
                }
                events.AddRange(m_queue.Snapshot());
            }
            return events;
        }

        private List<QueuedEvent> DequeueAndRegisterActiveBatch(CancellationToken ct)
        {
            lock (m_activeBatchesGate)
            {
                // CancelInFlight sets the pause flag before taking this gate. Either this handoff
                // completes first and is detached by purge, or it observes the pause and dequeues nothing.
                if (ct.IsCancellationRequested || Volatile.Read(ref m_deliveryPaused) != 0)
                {
                    return new List<QueuedEvent>();
                }
                List<QueuedEvent> batch = m_queue.DequeueBatch(m_config.BatchSize);
                if (batch.Count > 0)
                {
                    m_activeBatches.Add(batch);
                }
                return batch;
            }
        }

        private void UnregisterActiveBatch(List<QueuedEvent> batch)
        {
            lock (m_activeBatchesGate) { m_activeBatches.Remove(batch); }
        }

        private CancellationToken GetOptOutToken(out CancellationToken privacyPurgeToken)
        {
            lock (m_ctsGate)
            {
                privacyPurgeToken = m_privacyPurgeCts?.Token ?? CancellationToken.None;
                return m_optOutCts?.Token ?? CancellationToken.None;
            }
        }

        public void CancelInFlight()
        {
            Interlocked.Exchange(ref m_deliveryPaused, 1);
            try
            {
                lock (m_terminalCommitGate)
                {
                    lock (m_ctsGate)
                    {
                        CancelAndDispose(ref m_privacyPurgeCts, "privacy-purge");
                        CancelAndDispose(ref m_optOutCts, "opt-out");
                        if (m_cts != null && !m_cts.IsCancellationRequested)
                        {
                            m_optOutCts = CancellationTokenSource.CreateLinkedTokenSource(m_cts.Token);
                            m_privacyPurgeCts = new CancellationTokenSource();
                        }
                        else
                        {
                            // Worker shut down (m_cts cancelled): cancelled replacements keep
                            // post-shutdown sends and late terminal commits off.
                            m_optOutCts = new CancellationTokenSource();
                            m_optOutCts.Cancel();
                            m_privacyPurgeCts = new CancellationTokenSource();
                            m_privacyPurgeCts.Cancel();
                        }
                    }
                }
            }
            finally
            {
                // Purge is synchronous from the caller's perspective: even a throwing cancellation
                // callback cannot prevent detachment/resolution of the active batch.
                FailActiveAwaiters(detach: true);
            }
        }

        private void CancelAndDispose(ref CancellationTokenSource source, string description)
        {
            CancellationTokenSource previous = source;
            source = null;
            if (previous == null) return;
            try { previous.Cancel(); }
            catch (ObjectDisposedException)
            {
                // Expected for a supported late privacy purge after a clean dispatcher Dispose.
            }
            catch (Exception e)
            {
                m_logger.Log(
                    TrackingLogLevel.Error,
                    $"CancelInFlight: {description} cancellation callback threw",
                    e);
            }
            try { previous.Dispose(); }
            catch (ObjectDisposedException)
            {
                // Already released by a completed Dispose.
            }
            catch (Exception e)
            {
                m_logger.Log(
                    TrackingLogLevel.Debug,
                    $"CancelInFlight: disposing the {description} token source failed",
                    e);
            }
        }

        /// <summary>Re-opens delivery after the owner completes its synchronous purge transition.</summary>
        public void ResumeAfterOptOut()
        {
            Volatile.Write(ref m_deliveryPaused, 0);
            try { Signal(); }
            catch (ObjectDisposedException) { /* a disposed owner never resumes delivery */ }
        }

        private bool CanSend()
        {
            if (Volatile.Read(ref m_deliveryPaused) != 0) return false;
            if (!m_connectivity.IsOnline) return false;
            if (m_breaker != null && !m_breaker.AllowRequest()) return false;
            return true;
        }

        /// <summary>Attempts due batches until none remain or delivery is blocked/cancelled.</summary>
        public async Task PumpOnceAsync(CancellationToken ct = default)
        {
            CancellationToken optOutToken = GetOptOutToken(out CancellationToken privacyPurgeToken);
            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, optOutToken))
            {
                CancellationToken token = linked.Token;
                while (!token.IsCancellationRequested)
                {
                    bool sent = await TrySendNextBatchAsync(
                        requireFlushThreshold: true,
                        ct: token,
                        privacyPurgeToken: privacyPurgeToken).ConfigureAwait(m_cooperative);
                    if (!sent) break;
                }
            }
        }

        /// <summary>Attempts queued work without size/time thresholds until empty, blocked, or cancelled.</summary>
        public Task DrainAsync(CancellationToken ct = default)
            => DrainCoreAsync(ct, ignoreShutdownCancellation: false);

        // m_optOutCts is linked to m_cts, so it is already cancelled when the worker reaches its final
        // drain. Ignore that ordinary shutdown cancellation here, while retaining the independent
        // privacy marker so a concurrent opt-out can still stop and erase terminal work synchronously.
        private Task DrainForShutdownAsync(CancellationToken ct)
            => DrainCoreAsync(ct, ignoreShutdownCancellation: true);

        private async Task DrainCoreAsync(CancellationToken ct, bool ignoreShutdownCancellation)
        {
            CancellationToken optOutToken = GetOptOutToken(out CancellationToken privacyPurgeToken);
            CancellationToken lifecycleToken = ignoreShutdownCancellation ? privacyPurgeToken : optOutToken;
            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifecycleToken))
            {
                CancellationToken token = linked.Token;
                while (!token.IsCancellationRequested)
                {
                    bool sent = await TrySendNextBatchAsync(
                        requireFlushThreshold: false,
                        ct: token,
                        privacyPurgeToken: privacyPurgeToken).ConfigureAwait(m_cooperative);
                    if (!sent) break;
                }
            }
        }

        private bool ShouldFlush()
        {
            int count = m_queue.Count;
            if (count == 0) return false;
            if (count >= m_config.BatchSize) return true;
            if (m_queue.TryPeekOldest(out QueuedEvent oldest))
            {
                if (TimeSpan.FromTicks(m_clock.MonotonicTicks - oldest.EnqueuedAtTicks) >= m_config.FlushInterval) return true;
            }
            return false;
        }

        private async Task<bool> TrySendNextBatchAsync(
            bool requireFlushThreshold,
            CancellationToken ct,
            CancellationToken privacyPurgeToken)
        {
            bool ownsSendGate = false;
            try
            {
                try
                {
                    await m_sendGate.WaitAsync(ct).ConfigureAwait(m_cooperative);
                    ownsSendGate = true;
                }
                catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException)
                {
                    // Nothing has been dequeued yet; purge/dispose owns resolving what remains in the queue.
                    return false;
                }

                // Recheck under the send gate: another drain may have opened the breaker while this one waited.
                if (ct.IsCancellationRequested || !CanSend()) return false;
                if (requireFlushThreshold && !ShouldFlush()) return false;

                List<QueuedEvent> batch = DequeueAndRegisterActiveBatch(ct);
                if (batch.Count == 0) return false;
                try
                {
                    await m_batchSender.SendAsync(batch, ct, privacyPurgeToken).ConfigureAwait(m_cooperative);
                }
                finally
                {
                    UnregisterActiveBatch(batch);
                }
                return true;
            }
            finally
            {
                if (ownsSendGate)
                {
                    try { m_sendGate.Release(); } catch (ObjectDisposedException) { /* disposed during shutdown */ }
                }
            }
        }

        public void Dispose()
        {
            double shutdownWaitRawMs = m_config.ShutdownDrainTimeout.TotalMilliseconds;
            int shutdownWaitMs = shutdownWaitRawMs > int.MaxValue ? int.MaxValue : (int)shutdownWaitRawMs;
            if (shutdownWaitMs < 0) shutdownWaitMs = 0;
            try { m_cts?.Cancel(); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Debug, "Dispose: cancelling the worker token failed", e); }
            try { if (m_signal.CurrentCount == 0) m_signal.Release(); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Debug, "Dispose: releasing the wake signal failed", e); }

            bool workerStopped = true;
            if (m_worker != null)
            {
                if (m_safeObserver != null && m_safeObserver.IsInsideCallback)
                {
                    // The callback is executing on (or synchronously marshalled from) delivery. Waiting
                    // for that task here would wait on ourselves; leave managed primitives for GC.
                    workerStopped = false;
                }
                else
                {
                    try
                    {
                        workerStopped = m_worker.Wait(shutdownWaitMs);
                        if (!workerStopped)
                        {
                            m_logger.Log(TrackingLogLevel.Warning,
                                "Dispose: worker did not stop within ShutdownDrainTimeout; sync primitives left for GC");
                        }
                    }
                    catch (Exception e)
                    {
                        workerStopped = false;
                        m_logger.Log(TrackingLogLevel.Warning, "Dispose: worker faulted during shutdown", e);
                    }
                }
            }

            // Backstop: unblock any awaiter the worker didn't resolve — never started (test mode), or its
            // final drain timed out. Idempotent: if the worker already drained, the queue is empty here.
            FailRemainingAwaiters();

            // Only release once the worker has stopped (else it surfaces ObjectDisposedException on its next
            // await); they hold no unmanaged resource, so leaving them for GC on a stuck transport is safe.
            if (workerStopped)
            {
                try { m_cts?.Dispose(); }
                catch (Exception e) { m_logger.Log(TrackingLogLevel.Debug, "Dispose: disposing the worker token source failed", e); }
                lock (m_ctsGate)
                {
                    try { m_optOutCts?.Dispose(); }
                    catch (Exception e) { m_logger.Log(TrackingLogLevel.Debug, "Dispose: disposing the opt-out token source failed", e); }
                    // Do not dispose m_privacyPurgeCts here. An explicit FlushAsync can still be inside a
                    // synchronous custom sink after a worker-free dispatcher reports stopped; a later
                    // SetEnabled(false) must cancel the captured marker and compensate its late write.
                    // The source is purely managed and is reclaimed with this dispatcher, or replaced by purge.
                }
                try { m_signal.Dispose(); }
                catch (Exception e) { m_logger.Log(TrackingLogLevel.Debug, "Dispose: disposing the wake signal failed", e); }
                try { m_sendGate.Dispose(); }
                catch (Exception e) { m_logger.Log(TrackingLogLevel.Debug, "Dispose: disposing the send gate failed", e); }
            }
        }
    }
}
