using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers <see cref="TrackingConfig.EventTtl"/>: expired backlog events are discarded on reload
    /// ("at-least-once within TTL"), fresh ones survive, and the default keeps everything.
    /// </summary>
    public class EventTtlTests
    {
        private static readonly TimeSpan ONE_DAY = TimeSpan.FromDays(1);

        private static InMemoryRawEventStore StoreWith(params TrackingEvent[] events)
        {
            InMemoryRawEventStore store = new InMemoryRawEventStore();
            store.Save(new List<TrackingEvent>(events));
            return store;
        }

        private static TrackingSystem Reload(
            InMemoryRawEventStore store, DateTimeOffset now, TimeSpan timeToLive, out RecordingTransport transport)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig { EventTtl = timeToLive },
                transport,
                new FakeClock(now),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                store: store,
                logger: NullTrackingLogger.Instance);
        }

        [Test]
        public void ExpiredEvents_AreDiscardedOnReload_AndCountedAsDropped()
        {
            InMemoryRawEventStore store = StoreWith(
                TestEvents.Message("stale", TestEvents.T0),
                TestEvents.Message("fresh", TestEvents.T0 + TimeSpan.FromDays(2)));

            TrackingSystem tracker = Reload(store, TestEvents.T0 + TimeSpan.FromDays(2), ONE_DAY, out RecordingTransport transport);
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count, "only the fresh event is redelivered");
            Assert.AreEqual("fresh", transport.Events[0].Payload["message"]);
            Assert.AreEqual(1, tracker.Metrics.Dropped, "the expired event is accounted for, never silent");
        }

        [Test]
        public void DefaultTtl_KeepsArbitrarilyOldEvents()
        {
            InMemoryRawEventStore store = StoreWith(TestEvents.Message("ancient", TestEvents.T0));

            TrackingSystem tracker = Reload(
                store, TestEvents.T0 + TimeSpan.FromDays(365), TimeSpan.Zero, out RecordingTransport transport);
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count, "TTL off (default) keeps the full backlog");
            Assert.AreEqual(0, tracker.Metrics.Dropped);
        }

        [Test]
        public void EventsExactlyAtTheBoundary_AreKept()
        {
            DateTimeOffset now = TestEvents.T0 + ONE_DAY;
            InMemoryRawEventStore store = StoreWith(TestEvents.Message("boundary", TestEvents.T0));

            TrackingSystem tracker = Reload(store, now, ONE_DAY, out RecordingTransport transport);
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count, "age == TTL is not yet expired (strictly-older cutoff)");
        }
    }
}
