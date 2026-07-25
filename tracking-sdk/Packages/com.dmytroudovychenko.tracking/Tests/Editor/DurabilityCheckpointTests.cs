using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Pins the contracts of the durability collaborator extracted from <see cref="TrackingSystem"/>:
    /// one shared persist gate, and per-target authority for the privacy-clear retries.
    /// </summary>
    public class DurabilityCheckpointTests
    {
        private const int NEGATIVE_WAIT_MS = 300;
        private static readonly TimeSpan BOUNDED_WAIT = TimeSpan.FromSeconds(5);

        private sealed class CountingEventStore : IEventStore
        {
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();

            public int SaveCount;
            public int LastSavedCount;

            public void Save(IReadOnlyList<TrackingEvent> events)
            {
                SaveCount++;
                LastSavedCount = events?.Count ?? 0;
                m_inner.Save(events);
            }

            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();
            public void Clear() => m_inner.Clear();
        }

        private sealed class CountingDeadLetterSink : IDeadLetterSink
        {
            public int ClearCount;

            public void DeadLetter(IReadOnlyList<TrackingEvent> events) { }
            public IReadOnlyList<TrackingEvent> Snapshot() => Array.Empty<TrackingEvent>();
            public int Count => 0;
            public void Clear() => ClearCount++;
        }

        private static TrackingSystem NewTracker(
            IEventStore store, FakeClock clock, TrackingConfig config = null, IDeadLetterSink deadLetter = null)
        {
            return new TrackingSystem(
                config ?? new TrackingConfig(),
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance,
                deadLetter: deadLetter);
        }

        // The collaborator is internal state of the tracker; reaching it directly is what lets these
        // tests pin the gate itself instead of a behaviour that merely happens to depend on it.
        private static DurabilityCheckpoint GetDurability(TrackingSystem tracker)
        {
            FieldInfo field = typeof(TrackingSystem).GetField(
                "m_durability", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "the tests need the durability collaborator");
            return (DurabilityCheckpoint)field.GetValue(tracker);
        }

        [Test]
        public void RunUnderGate_ExcludesAConcurrentCheckpoint()
        {
            CountingEventStore store = new CountingEventStore();
            TrackingSystem tracker = NewTracker(store, new FakeClock(TestEvents.T0));
            DurabilityCheckpoint durability = GetDurability(tracker);
            tracker.SendEvent("gated");
            ManualResetEventSlim insideGate = new ManualResetEventSlim(false);
            ManualResetEventSlim releaseGate = new ManualResetEventSlim(false);
            ManualResetEventSlim checkpointReturned = new ManualResetEventSlim(false);

            try
            {
                Task holder = Task.Run(() => durability.RunUnderGate(() =>
                {
                    insideGate.Set();
                    releaseGate.Wait(BOUNDED_WAIT);
                }));
                Assert.IsTrue(insideGate.Wait(BOUNDED_WAIT), "the purge action must enter the gate");
                Task checkpoint = Task.Run(() =>
                {
                    durability.Checkpoint(skipWhenStillEmpty: false);
                    checkpointReturned.Set();
                });

                // A purge and a checkpoint must never interleave: a snapshot taken before a "delete my
                // data" would otherwise be written back after it.
                Assert.IsFalse(checkpointReturned.Wait(NEGATIVE_WAIT_MS),
                    "a checkpoint must wait for the held persist gate");
                Assert.AreEqual(0, store.SaveCount, "nothing may be written while the gate is held");

                releaseGate.Set();
                Assert.IsTrue(checkpointReturned.Wait(BOUNDED_WAIT), "the checkpoint must proceed once released");
                Assert.IsTrue(holder.Wait(BOUNDED_WAIT));
                Assert.IsTrue(checkpoint.Wait(BOUNDED_WAIT));
                Assert.AreEqual(1, store.SaveCount, "the checkpoint runs exactly once, after the gate frees");
                Assert.AreEqual(1, store.LastSavedCount);
            }
            finally
            {
                releaseGate.Set();
                tracker.Dispose();
            }
        }

        [Test]
        public void PeriodicCheckpoint_WhenDue_AlsoWaitsForTheHeldGate()
        {
            // Structural pin for the whole periodic path — interval check, timestamp write and save all
            // sit inside one acquisition, so no part of it can run beside a purge.
            CountingEventStore store = new CountingEventStore();
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = NewTracker(
                store, clock, new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(30) });
            DurabilityCheckpoint durability = GetDurability(tracker);
            tracker.SendEvent("periodic");
            clock.Advance(TimeSpan.FromSeconds(31));
            ManualResetEventSlim insideGate = new ManualResetEventSlim(false);
            ManualResetEventSlim releaseGate = new ManualResetEventSlim(false);
            ManualResetEventSlim dueReturned = new ManualResetEventSlim(false);

            try
            {
                Task holder = Task.Run(() => durability.RunUnderGate(() =>
                {
                    insideGate.Set();
                    releaseGate.Wait(BOUNDED_WAIT);
                }));
                Assert.IsTrue(insideGate.Wait(BOUNDED_WAIT));
                Task periodic = Task.Run(() =>
                {
                    tracker.PersistIfDue();
                    dueReturned.Set();
                });

                Assert.IsFalse(dueReturned.Wait(NEGATIVE_WAIT_MS),
                    "a due periodic checkpoint must block on the persist gate, not slip past it");
                Assert.AreEqual(0, store.SaveCount);

                releaseGate.Set();
                Assert.IsTrue(dueReturned.Wait(BOUNDED_WAIT));
                Assert.IsTrue(holder.Wait(BOUNDED_WAIT));
                Assert.IsTrue(periodic.Wait(BOUNDED_WAIT));
                Assert.AreEqual(1, store.SaveCount, "the checkpoint lands once the gate frees");
            }
            finally
            {
                releaseGate.Set();
                tracker.Dispose();
            }
        }

        [Test]
        public void PeriodicCheckpoint_FiresOncePerInterval_NotOnEveryPump()
        {
            CountingEventStore store = new CountingEventStore();
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingSystem tracker = NewTracker(
                store, clock, new TrackingConfig { PersistInterval = TimeSpan.FromSeconds(30) });
            tracker.SendEvent("once");
            clock.Advance(TimeSpan.FromSeconds(31));

            tracker.PersistIfDue();
            tracker.PersistIfDue();
            tracker.PersistIfDue();

            Assert.AreEqual(1, store.SaveCount, "the timestamp write must consume the due window");
            clock.Advance(TimeSpan.FromSeconds(31));
            tracker.PersistIfDue();
            Assert.AreEqual(2, store.SaveCount, "the next window checkpoints again");
            tracker.Dispose();
        }

        [Test]
        public void MarkPurgeOutcome_EverythingCleared_LetsTheNextDueCheckpointSkip()
        {
            CountingEventStore store = new CountingEventStore();
            TrackingSystem tracker = NewTracker(store, new FakeClock(TestEvents.T0));
            DurabilityCheckpoint durability = GetDurability(tracker);

            durability.RunUnderGate(() => durability.MarkPurgeOutcome(
                mainCleared: true, deadLetterStoreCleared: true, deadLetterMemoryCleared: true));
            durability.Checkpoint(skipWhenStillEmpty: true);

            Assert.AreEqual(0, store.SaveCount,
                "a fully-cleared purge leaves nothing dirty, so the periodic checkpoint skips the write");
            tracker.Dispose();
        }

        [Test]
        public void MarkPurgeOutcome_FailedMainClear_ArmsAnAuthoritativeRetry()
        {
            CountingEventStore store = new CountingEventStore();
            TrackingSystem tracker = NewTracker(store, new FakeClock(TestEvents.T0));
            DurabilityCheckpoint durability = GetDurability(tracker);

            durability.RunUnderGate(() => durability.MarkPurgeOutcome(
                mainCleared: false, deadLetterStoreCleared: true, deadLetterMemoryCleared: true));
            durability.Checkpoint(skipWhenStillEmpty: true);

            // Privacy beats the empty-snapshot optimisation: the failed erase must be retried as an
            // authoritative overwrite instead of being skipped as "nothing changed".
            Assert.AreEqual(1, store.SaveCount, "a failed main clear must arm the next checkpoint");
            Assert.AreEqual(0, store.LastSavedCount, "the retry erases rather than resurrects");
            tracker.Dispose();
        }

        [Test]
        public void MarkPurgeOutcome_FailedInMemoryClear_RetriesTheSinkOnTheNextCheckpoint()
        {
            CountingEventStore store = new CountingEventStore();
            CountingDeadLetterSink deadLetter = new CountingDeadLetterSink();
            TrackingSystem tracker = NewTracker(
                store, new FakeClock(TestEvents.T0), deadLetter: deadLetter);
            DurabilityCheckpoint durability = GetDurability(tracker);
            int clearsBefore = deadLetter.ClearCount;

            durability.RunUnderGate(() => durability.MarkPurgeOutcome(
                mainCleared: true, deadLetterStoreCleared: true, deadLetterMemoryCleared: false));
            durability.Checkpoint(skipWhenStillEmpty: true);

            Assert.AreEqual(clearsBefore + 1, deadLetter.ClearCount,
                "the in-memory dead-letter retry is authoritative and separate from the durable ones");
            tracker.Dispose();
        }
    }
}
