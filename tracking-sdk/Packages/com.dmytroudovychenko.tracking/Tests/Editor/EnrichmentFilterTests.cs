using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the <see cref="IEventEnricher"/>/<see cref="IEventFilter"/> pipeline seams and the
    /// built-in <see cref="SamplingEventFilter"/>.
    /// </summary>
    public class EnrichmentFilterTests
    {
        private sealed class StampingEnricher : IEventEnricher
        {
            private readonly string m_key;
            private readonly object m_value;

            public StampingEnricher(string key, object value)
            {
                m_key = key;
                m_value = value;
            }

            public void Enrich(string name, IDictionary<string, object> payload) => payload[m_key] = m_value;
        }

        private sealed class ThrowingEnricher : IEventEnricher
        {
            public void Enrich(string name, IDictionary<string, object> payload)
                => throw new InvalidOperationException("host enricher bug");
        }

        private sealed class RetainingNestedEnricher : IEventEnricher
        {
            public readonly List<object> Nested = new List<object> { 1 };
            public IDictionary<string, object> RetainedPayload { get; private set; }

            public void Enrich(string name, IDictionary<string, object> payload)
            {
                RetainedPayload = payload;
                payload[" "] = "drop-me";
                payload["nested"] = Nested;
            }
        }

        private sealed class DropAllFilter : IEventFilter
        {
            public int CallCount { get; private set; }

            public bool ShouldTrack(TrackingEvent trackingEvent)
            {
                CallCount++;
                return false;
            }
        }

        private sealed class ThrowingFilter : IEventFilter
        {
            public bool ShouldTrack(TrackingEvent trackingEvent)
                => throw new InvalidOperationException("host filter bug");
        }

        private static TrackingSystem NewTracker(
            out RecordingTransport transport,
            IReadOnlyList<IEventEnricher> enrichers = null,
            IReadOnlyList<IEventFilter> filters = null)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance,
                enrichers: enrichers,
                filters: filters);
        }

        [Test]
        public void Enricher_AddsFields_ToEveryEvent()
        {
            TrackingSystem tracker = NewTracker(
                out RecordingTransport transport,
                enrichers: new IEventEnricher[] { new StampingEnricher("abGroup", "B") });

            tracker.SendEvent("a");
            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            tracker.Flush();

            Assert.AreEqual("B", transport.Events[0].Payload["abGroup"]);
            Assert.AreEqual("B", transport.Events[1].Payload["abGroup"]);
        }

        [Test]
        public void Enricher_RunsAfterContextMerge_SoItCanOverride()
        {
            TrackingSystem tracker = NewTracker(
                out RecordingTransport transport,
                enrichers: new IEventEnricher[] { new StampingEnricher("source", "enricher") });

            tracker.SetContextProperty("source", "context");
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual("enricher", transport.Events[0].Payload["source"]);
        }

        [Test]
        public void ThrowingEnricher_IsSkipped_AndTheEventStillDelivers()
        {
            TrackingSystem tracker = NewTracker(
                out RecordingTransport transport,
                enrichers: new IEventEnricher[] { new ThrowingEnricher(), new StampingEnricher("ok", true) });

            Assert.IsTrue(tracker.SendEvent("a"), "a broken enricher must not fail the send");
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual(true, transport.Events[0].Payload["ok"], "later enrichers still run");
        }

        [Test]
        public void EnricherOutput_IsRevalidatedCoercedAndSnapshotted()
        {
            RetainingNestedEnricher enricher = new RetainingNestedEnricher();
            TrackingSystem tracker = NewTracker(
                out RecordingTransport transport,
                enrichers: new IEventEnricher[] { enricher });

            tracker.SendEvent("a");
            enricher.Nested.Add(2);
            enricher.RetainedPayload["late"] = true;
            enricher.RetainedPayload["nested"] = "mutated";
            tracker.Flush();

            TrackingEvent trackingEvent = transport.Events[0];
            Assert.IsFalse(trackingEvent.Payload.ContainsKey(" "), "post-enricher whitespace keys are dropped");
            Assert.IsFalse(trackingEvent.Payload.ContainsKey("late"), "a retained working map cannot mutate the event");
            Assert.AreEqual("[1]", trackingEvent.Payload["nested"],
                "nested output is coerced synchronously to an immutable JSON string");
        }

        [Test]
        public void Filter_DropsTheEvent_BeforeTheQueue()
        {
            DropAllFilter filter = new DropAllFilter();
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, filters: new IEventFilter[] { filter });

            bool accepted = tracker.SendEvent("a");
            Task<bool> mapResult = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            tracker.Flush();

            Assert.IsFalse(accepted, "a filtered SendEvent reports not-accepted");
            Assert.IsTrue(mapResult.IsCompleted, "a filtered SendEventAsync must never hang");
            Assert.IsFalse(mapResult.GetAwaiter().GetResult(), "a filtered SendEventAsync resolves false");
            Assert.AreEqual(0, transport.Events.Count, "nothing reaches the transport");
            Assert.AreEqual(2, filter.CallCount, "the filter saw both events");
            Assert.AreEqual(2, tracker.Metrics.Filtered, "filtered events are counted");
            Assert.AreEqual(0, tracker.Metrics.Enqueued, "filtered events never count as enqueued");
        }

        [Test]
        public void ThrowingFilter_FailsOpen_TheEventIsKept()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, filters: new IEventFilter[] { new ThrowingFilter() });

            Assert.IsTrue(tracker.SendEvent("a"), "fail-open: a broken filter keeps the event");
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual(0, tracker.Metrics.Filtered);
        }

        [Test]
        public void SamplingFilter_RateZero_DropsEverything_RateOne_KeepsEverything()
        {
            SamplingEventFilter dropAll = new SamplingEventFilter(defaultRate: 0d);
            SamplingEventFilter keepAll = new SamplingEventFilter(defaultRate: 1d);
            TrackingEvent trackingEvent = TestEvents.Message("a");

            Assert.IsFalse(dropAll.ShouldTrack(trackingEvent));
            Assert.IsTrue(keepAll.ShouldTrack(trackingEvent));
        }

        [Test]
        public void SamplingFilter_UsesThePerNameRate_OverTheDefault()
        {
            SamplingEventFilter filter = new SamplingEventFilter(
                ratesByName: new Dictionary<string, double> { ["sampled-out"] = 0d },
                defaultRate: 1d);

            Assert.IsFalse(filter.ShouldTrack(TestEvents.Message("sampled-out")), "this event name is fully sampled out");
        }

        [Test]
        public void SamplingFilter_ComparesTheRandomDraw_AgainstTheRate()
        {
            Queue<double> draws = new Queue<double>(new[] { 0.4d, 0.6d });
            SamplingEventFilter filter = new SamplingEventFilter(defaultRate: 0.5d, randomSource: () => draws.Dequeue());

            Assert.IsTrue(filter.ShouldTrack(TestEvents.Message("kept")), "draw 0.4 < rate 0.5 keeps the event");
            Assert.IsFalse(filter.ShouldTrack(TestEvents.Message("dropped")), "draw 0.6 >= rate 0.5 drops the event");
        }

        [Test]
        public void SamplingFilter_CopiesTheRatesMap_SoLaterMutationHasNoEffect()
        {
            Dictionary<string, double> rates = new Dictionary<string, double> { ["kept"] = 1d };
            SamplingEventFilter filter = new SamplingEventFilter(rates);

            rates["kept"] = 0d;

            Assert.IsTrue(filter.ShouldTrack(TestEvents.Message("kept")), "the constructor snapshot wins over later mutation");
        }

        [Test]
        public void SamplingFilter_NormalizesANaNRate_ToKeepAll()
        {
            SamplingEventFilter filter = new SamplingEventFilter(defaultRate: double.NaN);

            Assert.IsTrue(filter.ShouldTrack(TestEvents.Message("kept")), "NaN fails every comparison — fail open, keep the event");
        }

        [Test]
        public void SamplingFilter_EndToEnd_CountsFilteredMetric()
        {
            SamplingEventFilter filter = new SamplingEventFilter(
                ratesByName: new Dictionary<string, double> { ["heartbeat"] = 0d });
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, filters: new IEventFilter[] { filter });

            tracker.SendEvent("heartbeat");
            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count, "only the non-sampled event survives");
            Assert.AreEqual(TrackingEventType.EVENT, transport.Events[0].Type);
            Assert.AreEqual(1, tracker.Metrics.Filtered);
        }
    }
}
