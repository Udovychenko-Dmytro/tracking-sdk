using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class DeadLetterTests
    {
        [Test]
        public void GivenUpEvents_AreMovedToTheDeadLetterSink()
        {
            InMemoryDeadLetterQueue deadLetter = new InMemoryDeadLetterQueue(TestConstants.DEAD_LETTER_CAPACITY);
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingConfig config = new TrackingConfig { BatchSize = 10, MaxRetryAttempts = 1 };
            EventQueue queue = new EventQueue(TestConstants.DEFAULT_QUEUE_CAPACITY, config.OverflowPolicy);
            EventDispatcher dispatcher = new EventDispatcher(
                queue, new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS), clock, config,
                retryPolicy: new RetryPolicy(1, TimeSpan.Zero, TimeSpan.Zero),
                delayer: new RecordingDelayer(),
                deadLetter: deadLetter);

            queue.TryEnqueue(new QueuedEvent { Event = TestEvents.Message("a") }, out _);
            queue.TryEnqueue(new QueuedEvent { Event = TestEvents.Message("b") }, out _);

            dispatcher.DrainAsync().GetAwaiter().GetResult();

            Assert.AreEqual(2, deadLetter.Count);
            IReadOnlyList<TrackingEvent> dl = deadLetter.Snapshot();
            Assert.AreEqual("a", dl[0].Payload["message"]);
            Assert.AreEqual("b", dl[1].Payload["message"]);
        }

        [Test]
        public void DeadLetterQueue_IsBounded_DroppingOldest()
        {
            InMemoryDeadLetterQueue dlq = new InMemoryDeadLetterQueue(capacity: 2);

            dlq.DeadLetter(new[] { TestEvents.Message("a") });
            dlq.DeadLetter(new[] { TestEvents.Message("b") });
            dlq.DeadLetter(new[] { TestEvents.Message("c") });

            Assert.AreEqual(2, dlq.Count);
            IReadOnlyList<TrackingEvent> s = dlq.Snapshot();
            Assert.AreEqual("b", s[0].Payload["message"]);
            Assert.AreEqual("c", s[1].Payload["message"]);
        }

        [Test]
        public void DeadLetterQueue_WarnsWhenEvictingOldest_NeverSilently()
        {
            RecordingLogger logger = new RecordingLogger();
            InMemoryDeadLetterQueue dlq = new InMemoryDeadLetterQueue(capacity: 2, logger: logger);

            dlq.DeadLetter(new[] { TestEvents.Message("a"), TestEvents.Message("b"), TestEvents.Message("c") });

            Assert.AreEqual(2, dlq.Count);
            Assert.IsTrue(
                logger.Entries.Exists(e => e.level == TrackingLogLevel.Warning && e.message.Contains("evicted")),
                "silent eviction would hide permanent data loss");
        }

        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<(TrackingLogLevel level, string message)> Entries =
                new List<(TrackingLogLevel, string)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => Entries.Add((level, message));
        }

        [Test]
        public void Clear_EmptiesTheDeadLetterQueue()
        {
            InMemoryDeadLetterQueue dlq = new InMemoryDeadLetterQueue();
            dlq.DeadLetter(new[] { TestEvents.Message("a") });
            Assert.AreEqual(1, dlq.Count);

            dlq.Clear();
            Assert.AreEqual(0, dlq.Count);
        }

        [Test]
        public void Batch_AwaitersComplete_EvenWhenADeadLetterSinkThrows()
        {
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingConfig config = new TrackingConfig { BatchSize = 10, MaxRetryAttempts = 1 };
            EventQueue queue = new EventQueue(TestConstants.DEFAULT_QUEUE_CAPACITY, config.OverflowPolicy);
            EventDispatcher dispatcher = new EventDispatcher(
                queue, new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS), clock, config,
                retryPolicy: new RetryPolicy(1, TimeSpan.Zero, TimeSpan.Zero),
                delayer: new RecordingDelayer(),
                deadLetter: new ThrowingDeadLetterSink(),
                logger: NullTrackingLogger.Instance);

            TaskCompletionSource<bool> awaiter = new TaskCompletionSource<bool>();
            queue.TryEnqueue(new QueuedEvent { Event = TestEvents.Message("x"), Completion = awaiter }, out _);

            Assert.DoesNotThrow(() => dispatcher.DrainAsync().GetAwaiter().GetResult());
            Assert.IsTrue(awaiter.Task.IsCompleted, "the awaiter completes even when the sink throws");
            Assert.IsFalse(awaiter.Task.GetAwaiter().GetResult(), "give-up resolves false");
        }

        private sealed class ThrowingDeadLetterSink : IDeadLetterSink
        {
            public void DeadLetter(IReadOnlyList<TrackingEvent> events) => throw new InvalidOperationException("boom");
            public IReadOnlyList<TrackingEvent> Snapshot() => Array.Empty<TrackingEvent>();
            public int Count => 0;
            public void Clear() { }
        }

        private static TrackingSystem NewTrackerWithDeadLetterStore(
            ITransport transport, IEventStore deadLetterStore)
        {
            return new TrackingSystem(
                new TrackingConfig { MaxRetryAttempts = 1 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                deadLetterStore: deadLetterStore);
        }

        [Test]
        public void DeadLetteredEvents_SurviveRestart_IntoTheDeadLetterQueue_NotTheSendPath()
        {
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();

            // Session 1: the batch exhausts its retries and is dead-lettered, then persisted at "pause".
            TrackingSystem session1 = NewTrackerWithDeadLetterStore(
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS), deadLetterStore);
            session1.SendEvent("doomed");
            session1.Flush();
            Assert.AreEqual(1, session1.DeadLetter.Count);
            session1.Persist();
            Assert.AreEqual(1, deadLetterStore.Load().Count, "the dead-letter backlog is persisted durably");

            // Session 2: reloads into the DLQ (terminal/diagnostic) — never auto-retried onto the wire.
            RecordingTransport transport2 = new RecordingTransport();
            TrackingSystem session2 = NewTrackerWithDeadLetterStore(transport2, deadLetterStore);
            Assert.AreEqual(1, session2.DeadLetter.Count, "a restart must not silently discard dead-lettered events");
            session2.Flush();
            Assert.AreEqual(0, transport2.Events.Count, "dead-lettered events stay terminal — host replays explicitly");
            session2.Dispose();
        }

        [Test]
        public void Purge_AlsoClearsThePersistedDeadLetterBacklog()
        {
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            TrackingSystem tracker = NewTrackerWithDeadLetterStore(
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS), deadLetterStore);
            tracker.SendEvent("doomed");
            tracker.Flush();
            tracker.Persist();
            Assert.AreEqual(1, deadLetterStore.Load().Count);

            tracker.Purge(); // "delete my data" must reach the durable dead-letter file too

            Assert.AreEqual(0, tracker.DeadLetter.Count);
            Assert.AreEqual(0, deadLetterStore.Load().Count, "purge must clear the persisted dead-letter backlog");
        }
    }
}
