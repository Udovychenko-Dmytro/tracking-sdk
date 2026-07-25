using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class PersistenceTests
    {
        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<(TrackingLogLevel level, string message)> Entries =
                new List<(TrackingLogLevel, string)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => Entries.Add((level, message));
        }

        // First send pends until the test resolves it (a batch genuinely in-flight); later sends succeed.
        private sealed class PendingTransport : ITransport
        {
            private readonly TaskCompletionSource<TransportSendOutcome> m_result =
                new TaskCompletionSource<TransportSendOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int m_sendCount;

            public int SendCount => Volatile.Read(ref m_sendCount);

            public void Complete(bool delivered) => m_result.TrySetResult(
                delivered ? TransportSendOutcome.DeliveredWithoutAcknowledgement : TransportSendOutcome.TransientFailure);

            public Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
                => Interlocked.Increment(ref m_sendCount) == 1
                    ? m_result.Task
                    : Task.FromResult(TransportSendOutcome.DeliveredWithoutAcknowledgement);
        }

        private sealed class OrderedEventStore : IEventStore
        {
            private readonly string m_name;
            private readonly List<string> m_saveOrder;
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();

            public OrderedEventStore(string name, List<string> saveOrder)
            {
                m_name = name;
                m_saveOrder = saveOrder;
            }

            public void Save(IReadOnlyList<TrackingEvent> events)
            {
                m_saveOrder.Add(m_name);
                m_inner.Save(events);
            }

            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();
            public void Clear() => m_inner.Clear();
        }

        private sealed class ClearFailsOnceEventStore : IEventStore
        {
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();
            private bool m_shouldFailClear = true;

            public void Save(IReadOnlyList<TrackingEvent> events) => m_inner.Save(events);
            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();

            public void Clear()
            {
                if (m_shouldFailClear)
                {
                    m_shouldFailClear = false;
                    throw new InvalidOperationException("simulated first clear failure");
                }
                m_inner.Clear();
            }
        }

        private sealed class FailingSaveEventStore : IEventStore
        {
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();
            private int m_failuresRemaining;

            public FailingSaveEventStore(int failures)
            {
                m_failuresRemaining = failures;
            }

            public int SaveCalls { get; private set; }

            public void Save(IReadOnlyList<TrackingEvent> events)
            {
                SaveCalls++;
                if (m_failuresRemaining > 0)
                {
                    m_failuresRemaining--;
                    throw new InvalidOperationException("simulated checkpoint failure");
                }
                m_inner.Save(events);
            }

            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();
            public void Clear() => m_inner.Clear();
        }

        private sealed class SnapshotFailsOnceDeadLetterSink : IDeadLetterSink
        {
            private readonly InMemoryDeadLetterQueue m_inner = new InMemoryDeadLetterQueue();
            private bool m_shouldFail = true;

            public int SnapshotCalls { get; private set; }
            public int Count => m_inner.Count;
            public void DeadLetter(IReadOnlyList<TrackingEvent> events) => m_inner.DeadLetter(events);

            public IReadOnlyList<TrackingEvent> Snapshot()
            {
                SnapshotCalls++;
                if (m_shouldFail)
                {
                    m_shouldFail = false;
                    throw new InvalidOperationException("simulated dead-letter snapshot failure");
                }
                return m_inner.Snapshot();
            }

            public void Clear() => m_inner.Clear();
        }

        private sealed class NullSnapshotDeadLetterSink : IDeadLetterSink
        {
            private readonly InMemoryDeadLetterQueue m_inner = new InMemoryDeadLetterQueue();

            public int Count => m_inner.Count;
            public void DeadLetter(IReadOnlyList<TrackingEvent> events) => m_inner.DeadLetter(events);
            public IReadOnlyList<TrackingEvent> Snapshot() => null;
            public void Clear() => m_inner.Clear();
        }

        private sealed class ClearFailsOnceDeadLetterSink : IDeadLetterSink
        {
            private readonly InMemoryDeadLetterQueue m_inner = new InMemoryDeadLetterQueue();
            private bool m_shouldFail = true;

            public int Count => m_inner.Count;
            public void DeadLetter(IReadOnlyList<TrackingEvent> events) => m_inner.DeadLetter(events);
            public IReadOnlyList<TrackingEvent> Snapshot() => m_inner.Snapshot();

            public void Clear()
            {
                if (m_shouldFail)
                {
                    m_shouldFail = false;
                    throw new InvalidOperationException("simulated in-memory DLQ clear failure");
                }
                m_inner.Clear();
            }
        }

        private static TrackingSystem NewTracker(IEventStore store, out RecordingTransport transport)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store);
        }

        [Test]
        public void UnsentEvents_SurviveRestart_AndAreResent_InOrder()
        {
            InMemoryEventStore store = new InMemoryEventStore();

            // Session 1: buffer 3 events, persist (as on pause/quit) — but never deliver them.
            TrackingSystem session1 = NewTracker(store, out RecordingTransport transport1);
            session1.SendEvent("a");
            session1.SendEvent("b");
            session1.SendEvent("c");
            session1.Persist();
            Assert.AreEqual(0, transport1.Events.Count, "session 1 delivered nothing");

            // Session 2: a fresh tracker over the same store reloads the backlog and delivers it.
            TrackingSystem session2 = NewTracker(store, out RecordingTransport transport2);
            session2.Flush();

            Assert.AreEqual(3, transport2.Events.Count);
            Assert.AreEqual("a", transport2.Events[0].Name);
            Assert.AreEqual("b", transport2.Events[1].Name);
            Assert.AreEqual("c", transport2.Events[2].Name);
        }

        [Test]
        public void Persist_SnapshotsQueue_WithoutRemovingEvents()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem tracker = NewTracker(store, out RecordingTransport transport);

            tracker.SendEvent("x");
            tracker.SendEvent("y");
            tracker.Persist();

            Assert.AreEqual(2, store.Load().Count, "snapshot written to the store");

            // The events remain buffered and still get delivered.
            tracker.Flush();
            Assert.AreEqual(2, transport.Events.Count);
        }

        [Test]
        public void DeliveredEvents_AreNotResent_WhenPersistReflectsEmptyQueue()
        {
            InMemoryEventStore store = new InMemoryEventStore();

            TrackingSystem session1 = NewTracker(store, out RecordingTransport transport1);
            session1.SendEvent("a");
            session1.Flush();                       // delivered => queue empty
            Assert.AreEqual(1, transport1.Events.Count);
            session1.Persist();                     // snapshot of an empty queue clears the backlog
            Assert.AreEqual(0, store.Load().Count);

            TrackingSystem session2 = NewTracker(store, out RecordingTransport transport2);
            session2.Flush();
            Assert.AreEqual(0, transport2.Events.Count, "nothing left to resend");
        }

        [Test]
        public void Persist_IncludesTheInFlightBatch_NotJustTheQueue()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            PendingTransport transport = new PendingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 2 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);

            tracker.SendEvent("a");
            tracker.SendEvent("b");
            tracker.SendEvent("c");

            Task flush = tracker.FlushAsync(); // dequeues (a,b); the pending transport holds it in-flight
            Assert.IsFalse(flush.IsCompleted, "the first batch is held in-flight by the pending transport");
            Assert.AreEqual(1, transport.SendCount);

            tracker.Persist(); // e.g. app backgrounded while a batch is mid-send/mid-retry

            IReadOnlyList<TrackingEvent> persisted = store.Load();
            Assert.AreEqual(3, persisted.Count, "the snapshot must cover the in-flight batch AND the queue");
            Assert.AreEqual("a", persisted[0].Name);
            Assert.AreEqual("b", persisted[1].Name);
            Assert.AreEqual("c", persisted[2].Name);

            transport.Complete(delivered: true);
            Assert.IsTrue(flush.Wait(TimeSpan.FromSeconds(5)), "flush completes once the transport resolves");
            tracker.Dispose();
        }

        [Test]
        public void SnapshotUndelivered_AtomicallyCoversActiveBatchAndQueue()
        {
            PendingTransport transport = new PendingTransport();
            TrackingConfig config = new TrackingConfig { BatchSize = 1 };
            EventQueue queue = new EventQueue(TestConstants.DEFAULT_QUEUE_CAPACITY, config.OverflowPolicy);
            EventDispatcher dispatcher = new EventDispatcher(
                queue,
                transport,
                new FakeClock(TestEvents.T0),
                config,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);
            queue.TryEnqueue(new QueuedEvent { Event = TestEvents.Message("active") }, out _);
            queue.TryEnqueue(new QueuedEvent { Event = TestEvents.Message("queued") }, out _);

            Task firstDrain = dispatcher.DrainAsync();
            Assert.AreEqual(1, transport.SendCount, "the first batch is held active by the pending transport");
            Task secondDrain = dispatcher.DrainAsync();
            List<TrackingEvent> snapshot = dispatcher.SnapshotUndelivered(includeActiveBatches: true);

            Assert.AreEqual(2, snapshot.Count, "one atomic snapshot covers both sides of the handoff");
            Assert.AreEqual("active", snapshot[0].Name);
            Assert.AreEqual("queued", snapshot[1].Name);

            transport.Complete(delivered: true);
            Assert.IsTrue(Task.WaitAll(new[] { firstDrain, secondDrain }, TimeSpan.FromSeconds(5)));
            dispatcher.Dispose();
        }

        [Test]
        public void Dispose_PersistsTheUndeliveredBacklog_ForTheNextSession()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem session1 = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                connectivity: new FakeConnectivity { IsOnline = false },
                logger: NullTrackingLogger.Instance);
            session1.SendEvent("a");
            session1.SendEvent("b");

            session1.Dispose(); // no explicit Persist: Dispose itself must not discard the offline backlog

            Assert.AreEqual(2, store.Load().Count, "Dispose snapshots the undelivered backlog durably");

            TrackingSystem session2 = NewTracker(store, out RecordingTransport transport2);
            session2.Flush();
            Assert.AreEqual(2, transport2.Events.Count, "a later session reloads and delivers it");
            session2.Dispose();
        }

        [Test]
        public void Persist_AfterDispose_DoesNotOverwriteTheFinalSnapshot()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                connectivity: new FakeConnectivity { IsOnline = false },
                logger: NullTrackingLogger.Instance);
            tracker.SendEvent("a");
            tracker.Dispose();
            Assert.AreEqual(1, store.Load().Count);

            tracker.Persist(); // a late lifecycle callback (quit-order dependent) must be a no-op

            Assert.AreEqual(1, store.Load().Count, "a post-Dispose Persist must never clobber the backlog");
        }

        [Test]
        public void Checkpoint_FromAStalePreDisposeCaller_DoesNotOverwriteFinalSnapshot()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem tracker = NewTracker(store, out _);
            tracker.SendEvent("survives");
            tracker.Dispose();
            Assert.AreEqual(1, store.Load().Count);
            FieldInfo durabilityField = typeof(TrackingSystem).GetField(
                "m_durability", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(durabilityField, "the test needs the durability collaborator to bypass the fast path");
            DurabilityCheckpoint durability = (DurabilityCheckpoint)durabilityField.GetValue(tracker);

            durability.Checkpoint(skipWhenStillEmpty: false, allowDisposedFinalSnapshot: false);

            Assert.AreEqual(1, store.Load().Count,
                "the in-gate disposed check must reject a caller that passed its earlier fast-path check");
        }

        [Test]
        public void PersistIfDue_CheckpointsOnTheConfiguredInterval()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(30) },
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);
            tracker.SendEvent("a");

            tracker.PersistIfDue();
            Assert.AreEqual(0, store.Load().Count, "not due yet — no checkpoint");

            clock.Advance(TimeSpan.FromSeconds(31));
            tracker.PersistIfDue();
            Assert.AreEqual(1, store.Load().Count, "due — the backlog is checkpointed");
            tracker.Dispose();
        }

        [Test]
        public void PersistIfDue_IsDisabled_WhenIntervalIsZero()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.Zero },
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);
            tracker.SendEvent("a");

            clock.Advance(TimeSpan.FromHours(1));
            tracker.PersistIfDue();

            Assert.AreEqual(0, store.Load().Count, "zero interval disables the periodic checkpoint");
            tracker.Dispose();
        }

        [Test]
        public void Persist_WritesDeadLetterDestinationBeforeMainSource()
        {
            List<string> saveOrder = new List<string>();
            OrderedEventStore mainStore = new OrderedEventStore("main", saveOrder);
            OrderedEventStore deadLetterStore = new OrderedEventStore("dead-letter", saveOrder);
            InMemoryDeadLetterQueue deadLetter = new InMemoryDeadLetterQueue();
            deadLetter.DeadLetter(new[] { TestEvents.Message("failed") });
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: mainStore,
                logger: NullTrackingLogger.Instance,
                deadLetter: deadLetter,
                deadLetterStore: deadLetterStore);

            tracker.Persist();

            CollectionAssert.AreEqual(
                new[] { "dead-letter", "main" },
                saveOrder,
                "main-to-DLQ transitions must persist the destination before erasing the prior main snapshot");
            Assert.AreEqual(1, deadLetterStore.Load().Count);
            tracker.Dispose();
        }

        [Test]
        public void Persist_AttemptsMainStoreAndKeepsRetryDirty_WhenDeadLetterStoreSaveFails()
        {
            InMemoryEventStore mainStore = new InMemoryEventStore();
            FailingSaveEventStore deadLetterStore = new FailingSaveEventStore(failures: 1);
            FakeClock clock = new FakeClock(TestEvents.T0);
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(1) },
                transport,
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: mainStore,
                logger: NullTrackingLogger.Instance,
                deadLetterStore: deadLetterStore);
            Assert.IsTrue(tracker.SendEvent("survives_dlq_checkpoint_failure"));

            tracker.Persist();

            Assert.AreEqual(1, deadLetterStore.SaveCalls);
            Assert.AreEqual(1, mainStore.Load().Count,
                "a failing DLQ store must not prevent the independent main backlog checkpoint");

            tracker.Flush();
            Assert.AreEqual(1, transport.Events.Count);
            clock.Advance(TimeSpan.FromSeconds(2));
            tracker.PersistIfDue();

            Assert.AreEqual(2, deadLetterStore.SaveCalls,
                "a partial checkpoint keeps the retry armed even after the queue becomes empty");
            Assert.AreEqual(0, mainStore.Load().Count,
                "the successful retry clears the already-delivered main snapshot");
            tracker.Dispose();
            Assert.AreEqual(0, mainStore.Load().Count);
        }

        [Test]
        public void Persist_RetainsTransitionedDeadLetterInMainFallback_WhenDeadLetterStoreFails()
        {
            TrackingEvent transitioned = TestEvents.Message("transitioned");
            InMemoryEventStore mainStore = new InMemoryEventStore();
            mainStore.Save(new[] { transitioned });
            FailingSaveEventStore deadLetterStore = new FailingSaveEventStore(failures: 1);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1, MaxRetryAttempts = 1 },
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: mainStore,
                logger: NullTrackingLogger.Instance,
                deadLetterStore: deadLetterStore);
            tracker.Flush();
            Assert.IsTrue(tracker.SendEvent("new_tail"));

            tracker.Persist();

            IReadOnlyList<TrackingEvent> fallback = mainStore.Load();
            Assert.AreEqual(2, fallback.Count);
            Assert.IsTrue(Array.Exists(
                new List<TrackingEvent>(fallback).ToArray(),
                trackingEvent => trackingEvent.Id == transitioned.Id),
                "the failed destination write must not erase the event from its durable source");
            Assert.IsTrue(Array.Exists(
                new List<TrackingEvent>(fallback).ToArray(),
                trackingEvent => trackingEvent.Name == "new_tail"),
                "newly accepted main-queue work must still become durable");
            tracker.Dispose();
        }

        [Test]
        public void Persist_CheckpointsMainAndKeepsRetryDirty_WhenDeadLetterSnapshotFails()
        {
            InMemoryEventStore mainStore = new InMemoryEventStore();
            SnapshotFailsOnceDeadLetterSink deadLetter = new SnapshotFailsOnceDeadLetterSink();
            FakeClock clock = new FakeClock(TestEvents.T0);
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(1) },
                transport,
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: mainStore,
                logger: NullTrackingLogger.Instance,
                deadLetter: deadLetter);
            Assert.IsTrue(tracker.SendEvent("main_survives_broken_dlq_snapshot"));

            tracker.Persist();

            Assert.AreEqual(1, mainStore.Load().Count,
                "a throwing custom DLQ snapshot must not block the independent main checkpoint");
            tracker.Flush();
            clock.Advance(TimeSpan.FromSeconds(2));
            tracker.PersistIfDue();
            Assert.AreEqual(2, deadLetter.SnapshotCalls,
                "the partial checkpoint keeps an otherwise-empty periodic retry armed");
            Assert.AreEqual(0, mainStore.Load().Count);
            tracker.Dispose();
        }

        [Test]
        public void Persist_DoesNotEraseDurableDeadLetters_WhenCustomSnapshotReturnsNull()
        {
            InMemoryEventStore mainStore = new InMemoryEventStore();
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            TrackingEvent durableDeadLetter = TestEvents.Message("durable_dead_letter");
            deadLetterStore.Save(new[] { durableDeadLetter });
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: mainStore,
                logger: NullTrackingLogger.Instance,
                deadLetter: new NullSnapshotDeadLetterSink(),
                deadLetterStore: deadLetterStore);
            Assert.IsTrue(tracker.SendEvent("new_main_tail"));

            tracker.Persist();

            Assert.AreEqual(1, deadLetterStore.Load().Count);
            Assert.AreEqual(durableDeadLetter.Id, deadLetterStore.Load()[0].Id,
                "an unavailable custom snapshot must never be interpreted as an empty durable DLQ");
            Assert.AreEqual(1, mainStore.Load().Count,
                "the independent main checkpoint still preserves newly accepted work");
            tracker.Dispose();
        }

        [Test]
        public void FailedPrivacyClearsRetryAuthoritatively_WhenDeadLetterSnapshotIsUnavailable()
        {
            ClearFailsOnceEventStore mainStore = new ClearFailsOnceEventStore();
            ClearFailsOnceEventStore deadLetterStore = new ClearFailsOnceEventStore();
            mainStore.Save(new[] { TestEvents.Message("old_main_pii") });
            deadLetterStore.Save(new[] { TestEvents.Message("old_dead_letter_pii") });
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(1) },
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: mainStore,
                logger: NullTrackingLogger.Instance,
                deadLetter: new NullSnapshotDeadLetterSink(),
                deadLetterStore: deadLetterStore);

            tracker.Purge();
            Assert.AreEqual(1, mainStore.Load().Count);
            Assert.AreEqual(1, deadLetterStore.Load().Count);
            clock.Advance(TimeSpan.FromSeconds(2));
            tracker.PersistIfDue();

            Assert.AreEqual(0, mainStore.Load().Count,
                "privacy retry overwrites the stale main source instead of preserving it");
            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "privacy retry erases the stale durable DLQ even when its custom snapshot is unavailable");
            tracker.Dispose();
        }

        [Test]
        public void FailedInMemoryDeadLetterClear_IsRetriedBeforeItCanRepersistOldPii()
        {
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            deadLetterStore.Save(new[] { TestEvents.Message("old_dead_letter_pii") });
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(1) },
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                deadLetter: new ClearFailsOnceDeadLetterSink(),
                deadLetterStore: deadLetterStore);

            tracker.Purge();
            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "the durable clear succeeds even though the custom in-memory clear failed");
            clock.Advance(TimeSpan.FromSeconds(2));
            tracker.PersistIfDue();

            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "the retry clears the stale in-memory copy before taking a checkpoint");
            tracker.Dispose();
        }

        [Test]
        public void FailedPurgeClear_ArmsEmptyCheckpointRetry()
        {
            ClearFailsOnceEventStore store = new ClearFailsOnceEventStore();
            store.Save(new[] { TestEvents.Message("sensitive") });
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(1) },
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);

            tracker.Purge();
            Assert.AreEqual(1, store.Load().Count, "the simulated failed clear leaves the old PII snapshot");

            clock.Advance(TimeSpan.FromSeconds(2));
            tracker.PersistIfDue();

            Assert.AreEqual(0, store.Load().Count, "the next checkpoint retries the failed clear with an empty snapshot");
            tracker.Dispose();
        }

        [Test]
        public void Persist_AfterOptOutPurge_DoesNotWriteTheInFlightBatchBackToDisk()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            PendingTransport transport = new PendingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);
            tracker.SendEvent("a");
            Task flush = tracker.FlushAsync(); // "a" is now in-flight inside the pending transport
            Assert.AreEqual(1, transport.SendCount);

            tracker.SetEnabled(false); // privacy opt-out: purges queue + store
            tracker.Persist();         // e.g. app pause right after the opt-out

            Assert.AreEqual(0, store.Load().Count,
                "an in-flight batch surviving the purge must not be re-persisted after a delete-my-data");

            transport.Complete(delivered: true);
            Assert.IsTrue(flush.Wait(TimeSpan.FromSeconds(5)));
            tracker.Dispose();
        }

        [Test]
        public void Persist_AfterOptOutAndImmediateReEnable_DoesNotResurrectCancelledActiveBatch()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            PendingTransport transport = new PendingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);
            tracker.SendEvent("sensitive");
            Task flush = tracker.FlushAsync();
            Assert.AreEqual(1, transport.SendCount);

            tracker.SetEnabled(false);
            tracker.SetEnabled(true);
            tracker.Persist();

            Assert.AreEqual(0, store.Load().Count,
                "re-enable must not make a cancelled pre-opt-out active batch checkpoint-eligible again");
            transport.Complete(delivered: true);
            Assert.IsTrue(flush.Wait(TimeSpan.FromSeconds(5)));
            tracker.Dispose();
        }

        [Test]
        public void WrapWithEncryptionIfConfigured_NoKey_ReturnsSameStoreInstance()
        {
            InMemoryRawEventStore store = new InMemoryRawEventStore();
            TrackingConfig config = new TrackingConfig { EncryptionKey = null };

            IEventStore result = TrackingSystem.WrapWithEncryptionIfConfigured(store, config, NullTrackingLogger.Instance);

            Assert.AreSame(store, result);
        }

        [Test]
        public void WrapWithEncryptionIfConfigured_KeySet_RawStore_ReturnsEncryptingEventStore()
        {
            InMemoryRawEventStore store = new InMemoryRawEventStore();
            TrackingConfig config = new TrackingConfig { EncryptionKey = "some-key" };

            IEventStore result = TrackingSystem.WrapWithEncryptionIfConfigured(store, config, NullTrackingLogger.Instance);

            Assert.IsInstanceOf<EncryptingEventStore>(result);
        }

        [Test]
        public void WrapWithEncryptionIfConfigured_KeySet_NonRawStore_ReturnsOriginal_AndLogsWarning()
        {
            TrackingConfig config = new TrackingConfig { EncryptionKey = "some-key" };
            RecordingLogger logger = new RecordingLogger();

            IEventStore result = TrackingSystem.WrapWithEncryptionIfConfigured(NullEventStore.Instance, config, logger);

            Assert.AreSame(NullEventStore.Instance, result);
            Assert.IsTrue(
                logger.Entries.Exists(e => e.level == TrackingLogLevel.Warning && e.message.Contains("EncryptionKey")),
                "should warn that encryption could not be applied");
        }
    }
}
