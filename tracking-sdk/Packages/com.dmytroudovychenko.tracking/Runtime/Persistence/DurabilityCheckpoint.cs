using System;
using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Owns the durability checkpoint: both event stores, the dead-letter sink reference, and the persist
    /// gate that serializes every snapshot/save against a privacy purge.
    /// </summary>
    /// <remarks>Lifecycle state (disposed/enabled) stays on the owning tracker and is read live through
    /// the injected accessors, so this type never holds a second copy of it. A caller already holding the
    /// tracker's lifecycle gate must enter the persist gate through <see cref="RunUnderGate"/>: the
    /// lifecycle → persist acquisition order is fixed and must stay visible at that call site.</remarks>
    internal sealed class DurabilityCheckpoint
    {
        private readonly TrackingConfig m_config;
        private readonly IClock m_clock;
        private readonly ITrackingLogger m_logger;
        private readonly EventDispatcher m_dispatcher;
        private readonly IEventStore m_store;
        private readonly IEventStore m_deadLetterStore;
        private readonly IDeadLetterSink m_deadLetter;
        private readonly Func<bool> m_isDisposed;
        private readonly Func<bool> m_isEnabled;
        // Serializes Persist with Purge so a snapshot taken before a purge can never be saved after it
        // (which would resurrect just-deleted user data on the next launch).
        private readonly object m_persistGate = new object();

        // Dirty-tracking for the periodic checkpoint: skip the write only when this and the previous
        // snapshot are both empty. Starts true so the first due checkpoint syncs unknown on-disk state.
        private bool m_lastPersistHadEvents = true;
        // A failed privacy clear must be retried as an authoritative overwrite, never through the normal
        // no-data-loss fallback that intentionally preserves an older source snapshot.
        private bool m_mainClearRetryPending;
        private bool m_deadLetterClearRetryPending;
        private bool m_deadLetterMemoryClearRetryPending;
        private DateTimeOffset m_lastPeriodicPersistUtc;

        internal DurabilityCheckpoint(
            TrackingConfig config,
            IClock clock,
            ITrackingLogger logger,
            EventDispatcher dispatcher,
            IEventStore store,
            IEventStore deadLetterStore,
            IDeadLetterSink deadLetter,
            Func<bool> isDisposed,
            Func<bool> isEnabled)
        {
            m_config = config;
            m_clock = clock;
            m_logger = logger;
            m_dispatcher = dispatcher;
            m_store = store;
            m_deadLetterStore = deadLetterStore;
            m_deadLetter = deadLetter;
            m_isDisposed = isDisposed;
            m_isEnabled = isEnabled;
            m_lastPeriodicPersistUtc = m_clock.UtcNow;
        }

        /// <summary>The terminal sink for events that exhausted their retries.</summary>
        internal IDeadLetterSink DeadLetter => m_deadLetter;

        /// <summary>Reads the durable main backlog (reload path; the checkpoint owns the store).</summary>
        internal IReadOnlyList<TrackingEvent> LoadPersistedBacklog() => m_store.Load();

        /// <summary>Reads the durable dead-letter backlog (reload path).</summary>
        internal IReadOnlyList<TrackingEvent> LoadPersistedDeadLetter() => m_deadLetterStore.Load();

        /// <summary>Erases the in-memory dead-letter queue. Purge step — call inside <see cref="RunUnderGate"/>.</summary>
        internal void ClearDeadLetterMemory() => m_deadLetter.Clear();

        /// <summary>Erases the durable main backlog. Purge step — call inside <see cref="RunUnderGate"/>.</summary>
        internal void ClearPersistedBacklog() => m_store.Clear();

        /// <summary>Erases the durable dead-letter backlog. Purge step — call inside <see cref="RunUnderGate"/>.</summary>
        internal void ClearPersistedDeadLetter() => m_deadLetterStore.Clear();

        /// <summary>Runs a purge under the persist gate, so snapshot/save stays wholly before or after the
        /// wipe. Kept explicit so the caller's lifecycle → persist lock order is visible at its call site.</summary>
        internal void RunUnderGate(Action action)
        {
            lock (m_persistGate)
            {
                action();
            }
        }

        /// <summary>Records which purge targets were erased. Call inside <see cref="RunUnderGate"/> — the
        /// retry flags are persist-gate state, and each target's retry is authoritative on its own.</summary>
        internal void MarkPurgeOutcome(bool mainCleared, bool deadLetterStoreCleared, bool deadLetterMemoryCleared)
        {
            // A failed durable clear keeps the next checkpoint armed so Save(empty) can retry it.
            m_mainClearRetryPending = !mainCleared;
            m_deadLetterClearRetryPending = !deadLetterStoreCleared;
            m_deadLetterMemoryClearRetryPending = !deadLetterMemoryCleared;
            m_lastPersistHadEvents =
                !mainCleared || !deadLetterStoreCleared || !deadLetterMemoryCleared;
        }

        /// <summary>Snapshots the undelivered tail and saves both durable stores, serialized with Purge.</summary>
        internal void Checkpoint(bool skipWhenStillEmpty, bool allowDisposedFinalSnapshot = false)
        {
            lock (m_persistGate)
            {
                CheckpointLocked(skipWhenStillEmpty, allowDisposedFinalSnapshot);
            }
        }

        // Shared snapshot-and-save core: the dispatcher atomically covers active batches followed by the
        // queue. The caller holds m_persistGate, which is what serializes this with Purge.
        private void CheckpointLocked(bool skipWhenStillEmpty, bool allowDisposedFinalSnapshot)
        {
            // A caller that passed its outer check before Dispose must not overwrite the final
            // checkpoint after teardown empties the queue. Dispose alone opts into the final save.
            if (m_isDisposed() && !allowDisposedFinalSnapshot) return;
            // While disabled (privacy opt-out purged the data), an in-flight batch that survived the
            // purge must not be written back to disk after a "delete my data" — queue-only then.
            List<TrackingEvent> snapshot = m_dispatcher.SnapshotUndelivered(includeActiveBatches: m_isEnabled());
            IReadOnlyList<TrackingEvent> deadLettered = Array.Empty<TrackingEvent>();
            Exception deadLetterFailure = null;
            bool deadLetterSnapshotAvailable = false;
            if (m_deadLetterMemoryClearRetryPending)
            {
                try
                {
                    m_deadLetter.Clear();
                    m_deadLetterMemoryClearRetryPending = false;
                }
                catch (Exception e)
                {
                    deadLetterFailure = e;
                }
            }
            if (deadLetterFailure == null)
            {
                try
                {
                    IReadOnlyList<TrackingEvent> candidate = m_deadLetter.Snapshot();
                    if (candidate == null)
                    {
                        throw new InvalidOperationException(
                            "The dead-letter sink returned a null snapshot.");
                    }
                    deadLettered = candidate;
                    deadLetterSnapshotAvailable = true;
                }
                catch (Exception e)
                {
                    // A broken diagnostic seam must not prevent an unrelated main-queue checkpoint.
                    deadLetterFailure = e;
                }
            }
            bool hasContent = snapshot.Count > 0 || deadLettered.Count > 0;
            if (skipWhenStillEmpty
                && deadLetterFailure == null
                && !hasContent
                && !m_lastPersistHadEvents
                && !m_mainClearRetryPending
                && !m_deadLetterClearRetryPending
                && !m_deadLetterMemoryClearRetryPending)
            {
                return;
            }
            // A batch moves main -> DLQ. Save the destination first so a crash can duplicate, never lose it.
            // Attempt both independent checkpoints even when one custom store fails: otherwise a broken
            // DLQ destination could prevent an unrelated accepted main-queue tail from becoming durable.
            Exception mainFailure = null;
            if (deadLetterSnapshotAvailable)
            {
                try
                {
                    m_deadLetterStore.Save(deadLettered);
                    m_deadLetterClearRetryPending = false;
                }
                catch (Exception e) { deadLetterFailure = e; }
            }
            else if (m_deadLetterClearRetryPending)
            {
                // Privacy beats diagnostic retention: an unavailable custom sink must not block
                // erasing an older durable DLQ after its Clear failed.
                try
                {
                    m_deadLetterStore.Save(Array.Empty<TrackingEvent>());
                    m_deadLetterClearRetryPending = false;
                }
                catch (Exception e)
                {
                    deadLetterFailure = new AggregateException(deadLetterFailure, e);
                }
            }
            IReadOnlyList<TrackingEvent> mainCheckpoint = snapshot;
            if (deadLetterFailure != null)
            {
                if (deadLetterSnapshotAvailable)
                {
                    // Destination failure with a known DLQ: keep those terminal items in the main
                    // source fallback alongside new work. Duplicate replay is preferable to loss.
                    mainCheckpoint = MergeById(snapshot, deadLettered);
                }
                else if (!m_mainClearRetryPending)
                {
                    // The DLQ state is unknown, so retain the prior durable main source too. It may
                    // contain events that just transitioned into the unobservable custom sink.
                    try
                    {
                        IReadOnlyList<TrackingEvent> previousMain =
                            m_store.Load() ?? Array.Empty<TrackingEvent>();
                        mainCheckpoint = MergeById(previousMain, snapshot);
                    }
                    catch (Exception e)
                    {
                        mainFailure = e;
                    }
                }
            }
            if (mainFailure == null)
            {
                try
                {
                    m_store.Save(mainCheckpoint);
                    m_mainClearRetryPending = false;
                }
                catch (Exception e) { mainFailure = e; }
            }
            if (deadLetterFailure != null && mainFailure != null)
            {
                m_lastPersistHadEvents = true;
                throw new AggregateException(
                    "Both the dead-letter and main event checkpoints failed.",
                    deadLetterFailure,
                    mainFailure);
            }
            if (deadLetterFailure != null)
            {
                m_lastPersistHadEvents = true;
                throw new InvalidOperationException(
                    "The dead-letter checkpoint failed; the main checkpoint retained the safest available fallback.",
                    deadLetterFailure);
            }
            if (mainFailure != null)
            {
                m_lastPersistHadEvents = true;
                throw new InvalidOperationException("The main event checkpoint failed.", mainFailure);
            }
            m_lastPersistHadEvents = hasContent;
        }

        /// <summary>Checkpoints the backlog once every <see cref="TrackingConfig.PersistInterval"/>; see
        /// <see cref="TrackingSystem.PersistIfDue"/> for why the periodic window exists.</summary>
        internal void CheckpointIfDue()
        {
            try
            {
                if (m_isDisposed()) return;
                TimeSpan interval = m_config.PersistInterval;
                if (interval <= TimeSpan.Zero) return;
                // The due-check, the timestamp write, and the checkpoint share one gate acquisition: two
                // pumps can then neither both read "due" nor tear the multi-field timestamp struct.
                lock (m_persistGate)
                {
                    DateTimeOffset now = m_clock.UtcNow;
                    if (now - m_lastPeriodicPersistUtc < interval) return;
                    m_lastPeriodicPersistUtc = now;
                    CheckpointLocked(skipWhenStillEmpty: true, allowDisposedFinalSnapshot: false);
                }
            }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "periodic persist failed", e); }
        }

        // Writes the deletion control event before dispatch is signalled. Queue-only avoids resurrecting a
        // pre-purge active batch; the explicit insert covers a worker that dequeued the signal on its timer.
        internal void SaveDeletionSignal(TrackingEvent deletionEvent)
        {
            try
            {
                lock (m_persistGate)
                {
                    List<TrackingEvent> snapshot = m_dispatcher.SnapshotUndelivered(includeActiveBatches: false);
                    bool containsDeletionSignal = false;
                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        if (string.Equals(snapshot[i].Id, deletionEvent.Id, StringComparison.Ordinal))
                        {
                            containsDeletionSignal = true;
                            break;
                        }
                    }
                    if (!containsDeletionSignal)
                    {
                        snapshot.Insert(0, deletionEvent);
                    }
                    m_store.Save(snapshot);
                    m_mainClearRetryPending = false;
                    m_lastPersistHadEvents = true;
                }
            }
            catch (Exception e)
            {
                // Delivery still proceeds; lifecycle/periodic persistence gets another chance to save it.
                m_logger.Log(TrackingLogLevel.Error, "persisting the data deletion signal failed", e);
            }
        }

        private static IReadOnlyList<TrackingEvent> MergeById(
            IReadOnlyList<TrackingEvent> first,
            IReadOnlyList<TrackingEvent> second)
        {
            int capacity = (first?.Count ?? 0) + (second?.Count ?? 0);
            List<TrackingEvent> merged = new List<TrackingEvent>(capacity);
            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            void AppendUnique(IReadOnlyList<TrackingEvent> source)
            {
                if (source == null) return;
                for (int i = 0; i < source.Count; i++)
                {
                    TrackingEvent trackingEvent = source[i];
                    if (trackingEvent != null && ids.Add(trackingEvent.Id))
                    {
                        merged.Add(trackingEvent);
                    }
                }
            }
            AppendUnique(first);
            AppendUnique(second);
            return merged;
        }
    }
}
