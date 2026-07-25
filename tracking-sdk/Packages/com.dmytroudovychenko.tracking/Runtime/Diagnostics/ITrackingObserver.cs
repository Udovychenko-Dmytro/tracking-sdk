using System;
using System.Collections.Generic;
using System.Threading;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Batch-lifecycle hook for APM/observability integrations: the dispatcher reports every delivery,
    /// failed attempt, give-up, and dead-letter. Inject via the <see cref="TrackingSystem"/> constructor.
    /// </summary>
    /// <remarks>Callbacks run on the active delivery context: normally a worker, the main thread in
    /// cooperative WebGL, or the explicit pump/flush caller. They must be cheap and thread-safe; a
    /// throwing observer is isolated and logged — it never disturbs delivery. Event lists are
    /// cast-proof read-only views over SDK-private copies.</remarks>
    public interface ITrackingObserver
    {
        /// <summary>A batch was delivered after <paramref name="attempts"/> attempt(s).</summary>
        void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts);

        /// <summary>One send attempt failed with <paramref name="result"/>; retries may follow.</summary>
        void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result);

        /// <summary>The batch exhausted its retry budget (or hit a permanent rejection) and was given up.</summary>
        void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts);

        /// <summary>Given-up events landed in the dead-letter sink (inspect/replay via <c>DeadLetter</c>).</summary>
        void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events);

        /// <summary>The batch was delivered but the server rejected these specific events (per-event
        /// acknowledgement). Optional: a default (empty) implementation keeps existing observers compiling.</summary>
        void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected) { }

        /// <summary>The receiver rejected these events but reported that at least one corresponding
        /// quarantine diagnostic could not be persisted. The list contains every rejected candidate
        /// because the report does not identify which individual write failed. The events are not retried
        /// because their payload is already known-invalid. Optional for backward-compatible observers.</summary>
        void OnRejectedEventsQuarantineIncomplete(IReadOnlyList<TrackingEvent> rejected) { }
    }

    /// <summary>Observer that ignores everything — the default when none is injected.</summary>
    public sealed class NullTrackingObserver : ITrackingObserver
    {
        public static readonly NullTrackingObserver Instance = new NullTrackingObserver();

        public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) { }
        public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result) { }
        public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
        public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
        public void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected) { }
        public void OnRejectedEventsQuarantineIncomplete(IReadOnlyList<TrackingEvent> rejected) { }
    }

    /// <summary>Decorator that isolates a host observer: a throwing callback is logged and swallowed,
    /// the same way <see cref="LevelFilteringTrackingLogger"/> guards a throwing host logger.</summary>
    internal sealed class SafeTrackingObserver : ITrackingObserver
    {
        private sealed class CallbackScope
        {
            public readonly SafeTrackingObserver Owner;
            public readonly CallbackScope Previous;
            public int Active = 1;

            public CallbackScope(SafeTrackingObserver owner, CallbackScope previous)
            {
                Owner = owner;
                Previous = previous;
            }
        }

        private static readonly AsyncLocal<CallbackScope> s_currentScope =
            new AsyncLocal<CallbackScope>();

        private readonly ITrackingObserver m_inner;
        private readonly ITrackingLogger m_logger;

        /// <summary>Flows through a callback's ExecutionContext (including synchronously-awaited
        /// Task.Run work), but is owner-scoped and becomes inactive when the callback returns. Thus an
        /// unrelated tracker or detached late task never skips its own lifecycle synchronization.</summary>
        internal bool IsInsideCallback
        {
            get
            {
                for (CallbackScope scope = s_currentScope.Value; scope != null; scope = scope.Previous)
                {
                    if (ReferenceEquals(scope.Owner, this) && Volatile.Read(ref scope.Active) != 0)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        public SafeTrackingObserver(ITrackingObserver inner, ITrackingLogger logger)
        {
            m_inner = inner ?? NullTrackingObserver.Instance;
            m_logger = logger ?? NullTrackingLogger.Instance;
        }

        public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts)
        {
            CallbackScope scope = EnterCallback();
            try { m_inner.OnBatchDelivered(events, attempts); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "observer OnBatchDelivered threw", e); }
            finally { ExitCallback(scope); }
        }

        public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result)
        {
            CallbackScope scope = EnterCallback();
            try { m_inner.OnBatchAttemptFailed(events, attempt, result); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "observer OnBatchAttemptFailed threw", e); }
            finally { ExitCallback(scope); }
        }

        public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts)
        {
            CallbackScope scope = EnterCallback();
            try { m_inner.OnBatchGivenUp(events, attempts); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "observer OnBatchGivenUp threw", e); }
            finally { ExitCallback(scope); }
        }

        public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events)
        {
            CallbackScope scope = EnterCallback();
            try { m_inner.OnBatchDeadLettered(events); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "observer OnBatchDeadLettered threw", e); }
            finally { ExitCallback(scope); }
        }

        // Must be explicit: without this override the call would bind to the empty default interface method
        // and never reach the wrapped host observer.
        public void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected)
        {
            CallbackScope scope = EnterCallback();
            try { m_inner.OnEventsRejectedByServer(rejected); }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "observer OnEventsRejectedByServer threw", e); }
            finally { ExitCallback(scope); }
        }

        public void OnRejectedEventsQuarantineIncomplete(IReadOnlyList<TrackingEvent> rejected)
        {
            CallbackScope scope = EnterCallback();
            try { m_inner.OnRejectedEventsQuarantineIncomplete(rejected); }
            catch (Exception e)
            {
                m_logger.Log(
                    TrackingLogLevel.Error,
                    "observer OnRejectedEventsQuarantineIncomplete threw",
                    e);
            }
            finally { ExitCallback(scope); }
        }

        private CallbackScope EnterCallback()
        {
            CallbackScope scope = new CallbackScope(this, s_currentScope.Value);
            s_currentScope.Value = scope;
            return scope;
        }

        private static void ExitCallback(CallbackScope scope)
        {
            Volatile.Write(ref scope.Active, 0);
            s_currentScope.Value = scope.Previous;
        }
    }
}
