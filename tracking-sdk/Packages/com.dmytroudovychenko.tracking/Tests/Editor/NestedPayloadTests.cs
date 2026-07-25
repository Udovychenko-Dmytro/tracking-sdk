using System.Collections.Generic;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers nested payload handling under the coercion policy: materialized maps/lists are coerced to a
    /// JSON <em>string</em> at enqueue (the old <c>"j"</c> wire type is retired), lazy sequences are
    /// rejected, and the coercion snapshot makes later caller mutation invisible.
    /// </summary>
    public class NestedPayloadTests
    {
        private static TrackingSystem NewTracker(out RecordingTransport transport)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance);
        }

        [Test]
        public void NestedMap_IsCoercedToJsonString()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            Dictionary<string, object> nested = new Dictionary<string, object> { ["name"] = "alice", ["tier"] = 3 };

            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["user"] = nested });
            tracker.Flush();

            object recorded = transport.Events[0].Payload["user"];
            Assert.IsInstanceOf<string>(recorded, "a nested map rides the wire as a JSON string");
            Assert.AreEqual("{\"name\":\"alice\",\"tier\":3}", recorded);
        }

        [Test]
        public void NestedList_IsCoercedToJsonString()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["items"] = new List<object> { 1, "two", true } });
            tracker.Flush();

            Assert.AreEqual("[1,\"two\",true]", transport.Events[0].Payload["items"]);
        }

        [Test]
        public void NestedValue_SurvivesTheSerializerRoundTrip_AsAString()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["user"] = new Dictionary<string, object> { ["k"] = 1 } });
            tracker.Flush();

            string json = EventSerializer.ToJson(new[] { transport.Events[0] });
            StringAssert.Contains("\"t\":\"s\"", json, "the nested value now rides as a string, not the retired j type");
            StringAssert.DoesNotContain("\"t\":\"j\"", json, "the j wire type is retired");

            List<TrackingEvent> restored = EventSerializer.FromJson(json);
            Assert.AreEqual("{\"k\":1}", restored[0].Payload["user"]);
        }

        [Test]
        public void NestedValue_SnapshotAtCoercion_MakesLaterMutationInvisible()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            Dictionary<string, object> nested = new Dictionary<string, object> { ["name"] = "before" };
            List<object> list = new List<object> { "first" };

            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["user"] = nested, ["items"] = list });
            nested["name"] = "after";
            list.Add("second");
            tracker.Flush();

            // Coercion snapshots to an immutable JSON string at enqueue, so post-call mutation is invisible.
            Assert.AreEqual("{\"name\":\"before\"}", transport.Events[0].Payload["user"]);
            Assert.AreEqual("[\"first\"]", transport.Events[0].Payload["items"]);
        }

        [Test]
        public void MutableReferenceLeaf_IsSnapshottedToItsStringForm_AtEnqueue()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            StringBuilder mutable = new StringBuilder("before");

            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["note"] = mutable });
            mutable.Append("-after");
            tracker.Flush();

            Assert.AreEqual("before", transport.Events[0].Payload["note"],
                "a mutable reference leaf is frozen to its string form at enqueue, not shared by reference");
        }

        [Test]
        public void LazyEnumerableParameter_IsDropped()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SendEventAsync("evt", new Dictionary<string, object>
            {
                ["kept"] = "value",
                ["lazy"] = Enumerable.Range(0, 3).Select(x => (object)x),
            });
            tracker.Flush();

            IReadOnlyDictionary<string, object> payload = transport.Events[0].Payload;
            Assert.IsTrue(payload.ContainsKey("kept"));
            Assert.IsFalse(payload.ContainsKey("lazy"), "a lazy IEnumerable parameter is dropped");
        }

        [Test]
        public void PayloadJson_RejectsTrailingGarbage()
        {
            Assert.IsFalse(PayloadJson.TryParse("{\"a\":1} extra", out object _));
            Assert.IsFalse(PayloadJson.TryParse("[1,2,", out object _));
            Assert.IsFalse(PayloadJson.TryParse(string.Empty, out object _));
        }
    }
}
