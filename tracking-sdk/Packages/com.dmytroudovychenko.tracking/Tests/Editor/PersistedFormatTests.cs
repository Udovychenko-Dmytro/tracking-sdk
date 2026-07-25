using System.Collections.Generic;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the strict versioned batch envelope (<c>{"version":2,"events":[...]}</c>): the stamp is
    /// written, a wrong-version payload is rejected wholesale, and an event record with a missing/invalid
    /// name is skipped on load while its batch-mates survive.
    /// </summary>
    public class PersistedFormatTests
    {
        [Test]
        public void ToJson_StampsTheFormatVersion()
        {
            string json = EventSerializer.ToJson(new[] { TestEvents.Message("a") });

            StringAssert.Contains($"\"version\":{EventSerializer.FORMAT_VERSION}", json);
        }

        [Test]
        public void WrongVersionPayload_IsRejectedWholesale()
        {
            string json = EventSerializer.ToJson(new[] { TestEvents.Message("v2") });
            // Downgrade the envelope to v1 (a dev-era file); the strict reader rejects it as no-backlog.
            string v1 = json.Replace($"\"version\":{EventSerializer.FORMAT_VERSION}", "\"version\":1");

            EventSerializer.ReadResult result = EventSerializer.Read(v1);
            Assert.IsFalse(result.Parsed, "a v1 envelope is rejected");
            Assert.AreEqual(1, result.RejectedVersion, "the rejected version is reported");
            Assert.AreEqual(0, result.Events.Count);
        }

        [Test]
        public void VersionlessPayload_IsRejected()
        {
            string json = EventSerializer.ToJson(new[] { TestEvents.Message("legacy") });
            string versionless = json.Replace($"\"version\":{EventSerializer.FORMAT_VERSION},", string.Empty);

            Assert.IsFalse(EventSerializer.TryFromJson(versionless, out List<TrackingEvent> events),
                "a versionless (v0) envelope no longer parses under strict versioning");
            Assert.AreEqual(0, events.Count);
        }

        [Test]
        public void SyntheticFutureVersion_IsRejected()
        {
            string json = EventSerializer.ToJson(new[] { TestEvents.Message("future") });
            string v3 = json.Replace($"\"version\":{EventSerializer.FORMAT_VERSION}", "\"version\":3");

            EventSerializer.ReadResult result = EventSerializer.Read(v3);
            Assert.IsFalse(result.Parsed);
            Assert.AreEqual(3, result.RejectedVersion);
        }

        [Test]
        public void EventWithoutName_IsSkipped_WhileBatchMatesLoad()
        {
            string json = EventSerializer.ToJson(new[] { TestEvents.Message("keep"), TestEvents.Message("drop-me") });
            // Blank out the second event's name (an invalid "event" record) — it must be skipped, not resurrected.
            string corrupted = json.Replace("\"name\":\"drop-me\"", "\"name\":\"\"");

            EventSerializer.ReadResult result = EventSerializer.Read(corrupted);
            Assert.IsTrue(result.Parsed);
            Assert.AreEqual(1, result.Events.Count, "the valid batch-mate still loads");
            Assert.AreEqual("keep", result.Events[0].Name);
            Assert.AreEqual(1, result.SkippedInvalidCount, "the invalid record is counted as skipped");
        }

        [Test]
        public void NullPoisonMarker_FailsTheWholeEvent_WhileBatchMatesLoad()
        {
            // A null payload value means "broken event": the encoder marks it t="n", and NO reader accepts
            // that tag, so the event is failed loudly rather than reaching the database. DESIGN.md §17.
            TrackingEvent keep = TestEvents.Event("keep", new Dictionary<string, object> { ["value"] = "ok" });
            TrackingEvent poisoned = TestEvents.Event(
                "poisoned", new Dictionary<string, object> { ["broken"] = "placeholder" });
            string json = EventSerializer.ToJson(new[] { keep, poisoned });
            // Stand in for what Encode writes for a null value (unreachable via SendEvent, which drops
            // nulls at coercion — only the public TrackingEvent constructor can produce one).
            string poisonedJson = json.Replace(
                "\"k\":\"broken\",\"t\":\"s\",\"v\":\"placeholder\"",
                "\"k\":\"broken\",\"t\":\"n\",\"v\":\"\"");
            Assert.AreNotEqual(json, poisonedJson, "the poisoned entry must actually be injected");

            EventSerializer.ReadResult result = EventSerializer.Read(poisonedJson);

            Assert.IsTrue(result.Parsed);
            Assert.AreEqual(1, result.Events.Count, "the poisoned event must not load");
            Assert.AreEqual("keep", result.Events[0].Name, "its valid batch-mate still loads");
            Assert.AreEqual(1, result.SkippedInvalidCount, "the loss is reported, never silent");
        }

        [Test]
        public void NullPayloadValue_EncodesAsThePoisonMarker()
        {
            // Pins the writer half of the contract: if this ever stops emitting "n", the safeguard above
            // becomes unreachable and a broken event could ship as a normal one. Reached via the public
            // TrackingEvent constructor, the only entry point that can carry a null (SendEvent coerces).
            TrackingEvent poisoned = TestEvents.Event(
                "poisoned", new Dictionary<string, object> { ["broken"] = null });

            string json = EventSerializer.ToJson(new[] { poisoned });

            StringAssert.Contains("\"t\":\"n\"", json, "a null value must be marked as poisoned on the wire");
            Assert.AreEqual(0, EventSerializer.Read(json).Events.Count, "and must not survive a round-trip");
        }

        [Test]
        public void CorruptIdentityAndPayload_AreSkipped_NotRetyped_WhileBatchMatesLoad()
        {
            TrackingEvent keep = TestEvents.Event(
                "keep", new Dictionary<string, object> { ["value"] = "valid" });
            TrackingEvent badIdentity = TestEvents.Event("bad-identity");
            TrackingEvent badBoolean = TestEvents.Event(
                "bad-boolean", new Dictionary<string, object> { ["flag"] = true });
            TrackingEvent badType = TestEvents.Event(
                "bad-type", new Dictionary<string, object> { ["unknown"] = "value" });
            string json = EventSerializer.ToJson(new[] { keep, badIdentity, badBoolean, badType });

            string corrupted = json
                .Replace($"\"id\":\"{badIdentity.Id}\"", "\"id\":\"\"")
                .Replace("\"k\":\"flag\",\"t\":\"b\",\"v\":\"1\"",
                    "\"k\":\"flag\",\"t\":\"b\",\"v\":\"garbage\"")
                .Replace("\"k\":\"unknown\",\"t\":\"s\",\"v\":\"value\"",
                    "\"k\":\"unknown\",\"t\":\"x\",\"v\":\"value\"");

            EventSerializer.ReadResult result = EventSerializer.Read(corrupted);

            Assert.IsTrue(result.Parsed, "one corrupt event must not discard its valid batch-mates");
            Assert.AreEqual(1, result.Events.Count);
            Assert.AreEqual("keep", result.Events[0].Name);
            Assert.AreEqual(3, result.SkippedInvalidCount, "every malformed event is diagnosed");
        }

        [Test]
        public void NonPositiveTimestamp_IsSkipped_WhileBatchMatesLoad()
        {
            TrackingEvent keep = TestEvents.Event("keep");
            TrackingEvent badTimestamp = TestEvents.Event("bad-timestamp");
            string json = EventSerializer.ToJson(new[] { keep, badTimestamp });
            string corrupted = json.Replace(
                $"\"id\":\"{badTimestamp.Id}\",\"type\":\"event\",\"name\":\"bad-timestamp\",\"ts\":{badTimestamp.TimestampUtc.ToUnixTimeMilliseconds()}",
                $"\"id\":\"{badTimestamp.Id}\",\"type\":\"event\",\"name\":\"bad-timestamp\",\"ts\":0");

            EventSerializer.ReadResult result = EventSerializer.Read(corrupted);

            Assert.IsTrue(result.Parsed);
            Assert.AreEqual(1, result.Events.Count);
            Assert.AreEqual("keep", result.Events[0].Name);
            Assert.AreEqual(1, result.SkippedInvalidCount);
        }

        [Test]
        public void VersionedPayload_RoundTrips_ThroughARawStore()
        {
            InMemoryRawEventStore store = new InMemoryRawEventStore();
            store.Save(new List<TrackingEvent> { TestEvents.Message("persisted") });

            StringAssert.Contains($"\"version\":{EventSerializer.FORMAT_VERSION}", store.RawPayload);
            Assert.AreEqual(1, store.Load().Count);
        }
    }
}
