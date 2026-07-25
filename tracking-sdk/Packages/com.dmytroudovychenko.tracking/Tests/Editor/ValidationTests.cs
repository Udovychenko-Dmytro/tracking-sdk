using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class ValidationTests
    {
        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<(TrackingLogLevel level, string message)> Entries =
                new List<(TrackingLogLevel, string)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => Entries.Add((level, message));
        }

        private static TrackingSystem NewTracker(out RecordingTransport transport, bool enabled = true,
            ITrackingLogger logger = null)
        {
            transport = new RecordingTransport();
            TrackingConfig config = new TrackingConfig { Enabled = enabled, UserId = TestConstants.TEST_USER_ID };
            return new TrackingSystem(
                config,
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo("TestPlatform", "1.2.3"),
                startWorker: false,
                logger: logger);
        }

        [Test]
        public void SendEvent_NullEmptyOrWhitespaceName_ReturnsFalse_AndRecordsNothing()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport,
                logger: NullTrackingLogger.Instance);

            Assert.IsFalse(tracker.SendEvent(null), "null name");
            Assert.IsFalse(tracker.SendEvent(string.Empty), "empty name");
            Assert.IsFalse(tracker.SendEvent("   "), "whitespace name");

            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count);
        }

        [Test]
        public void SendEvent_ValidName_ReturnsTrue_AndRecordsExactlyOneNamedEvent()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            Assert.IsTrue(tracker.SendEvent("level_up"));

            tracker.Flush();
            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual("level_up", transport.Events[0].Name);
            Assert.AreEqual(TrackingEventType.EVENT, transport.Events[0].Type);
        }

        [Test]
        public void SendEvent_TrimsName_ToCanonicalForm()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            Assert.IsTrue(tracker.SendEvent("  purchase  "));

            tracker.Flush();
            Assert.AreEqual("purchase", transport.Events[0].Name);
        }

        [Test]
        public void SendEvent_OverByteCapName_ReturnsFalse_AndLogsError()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, logger: logger);

            string overCap = new string('a', EventNamePolicy.MAX_UTF8_BYTE_COUNT + 1);
            Assert.IsFalse(tracker.SendEvent(overCap));

            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count);
            Assert.IsTrue(logger.Entries.Any(e => e.level == TrackingLogLevel.Error));
        }

        [Test]
        public void SendEvent_WhenTrackingDisabled_ReturnsFalse_AndRecordsNothing()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, enabled: false);

            Assert.IsFalse(tracker.SendEvent("level_up"));

            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count);
        }

        [Test]
        public void SendEventAsync_NameOnly_NullOrEmptyParams_IsValid_AndDelivers()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            // A name-only event is valid: null/empty parameters yield an empty payload that still sends.
            Task<bool> nullParams = tracker.SendEventAsync("level_complete", null);
            Task<bool> emptyParams = tracker.SendEventAsync("level_complete", new Dictionary<string, object>());
            tracker.Flush();

            Assert.IsTrue(nullParams.GetAwaiter().GetResult(), "name-only (null params)");
            Assert.IsTrue(emptyParams.GetAwaiter().GetResult(), "name-only (empty params)");
            Assert.AreEqual(2, transport.Events.Count);
            Assert.AreEqual(0, transport.Events[0].Payload.Count, "empty payload on the wire");
        }

        [Test]
        public void SendEventAsync_ValidParams_ReturnsTrue_AndRecordsExactlyOneEvent()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            Task<bool> task = tracker.SendEventAsync("purchase", new Dictionary<string, object> { ["sku"] = "coins" });
            tracker.Flush();

            Assert.IsTrue(task.GetAwaiter().GetResult());
            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual("coins", transport.Events[0].Payload["sku"]);
        }

        [Test]
        public void SendEventAsync_WhenTrackingDisabled_ReturnsFalse_AndRecordsNothing()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, enabled: false);

            Assert.IsFalse(tracker.SendEventAsync("purchase", new Dictionary<string, object> { ["k"] = "v" }).GetAwaiter().GetResult());

            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count);
        }

        [Test]
        public void SendEventAsync_InvalidName_ResolvesFalse_AndLogsError()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, logger: logger);

            Assert.IsFalse(tracker.SendEventAsync("   ", new Dictionary<string, object> { ["k"] = "v" }).GetAwaiter().GetResult());
            Assert.AreEqual(0, transport.Events.Count);
            Assert.IsTrue(logger.Entries.Any(e => e.level == TrackingLogLevel.Error));
        }

        [Test]
        public void SendEventAsync_FiltersInvalidParams_LogsWarningPerDrop()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, logger: logger);

            Dictionary<string, object> parameters = new Dictionary<string, object>
            {
                ["good"] = "value",
                [""] = "orphan-value",
                ["nullValue"] = null
            };

            Task<bool> task = tracker.SendEventAsync("event_name", parameters);
            tracker.Flush();

            Assert.IsTrue(task.GetAwaiter().GetResult(), "valid entry remains — should accept");
            Assert.AreEqual(1, transport.Events.Count);

            IReadOnlyDictionary<string, object> payload = transport.Events[0].Payload;
            Assert.IsTrue(payload.ContainsKey("good"), "valid entry kept");
            Assert.IsFalse(payload.ContainsKey(""), "empty-key entry dropped");
            Assert.IsFalse(payload.ContainsKey("nullValue"), "null-value entry dropped");

            Assert.AreEqual(2, logger.Entries.Count(e => e.level == TrackingLogLevel.Warning),
                "one Warning per invalid entry");
        }

        [Test]
        public void SendEventAsync_AllParamsInvalid_StillSendsNameOnly()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport,
                logger: NullTrackingLogger.Instance);

            Dictionary<string, object> parameters = new Dictionary<string, object>
            {
                [""] = "orphan",
                ["  "] = "whitespace-key",
                ["nullVal"] = null
            };

            // New semantics: dropping every parameter leaves a valid name-only event, so it still sends.
            Task<bool> task = tracker.SendEventAsync("event_name", parameters);
            tracker.Flush();

            Assert.IsTrue(task.GetAwaiter().GetResult());
            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual(0, transport.Events[0].Payload.Count);
        }

        [Test]
        public void SendEvent_OverMaxParameters_RejectsWholeEvent()
        {
            RecordingLogger logger = new RecordingLogger();
            NewCappedTracker(out RecordingTransport transport, out TrackingSystem tracker, logger, maxParameters: 2);

            Dictionary<string, object> parameters = new Dictionary<string, object>
            {
                ["a"] = 1, ["b"] = 2, ["c"] = 3,
            };

            Assert.IsFalse(tracker.SendEvent("event_name", parameters));
            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count);
            Assert.IsTrue(logger.Entries.Any(e => e.level == TrackingLogLevel.Error && e.message.Contains("MaxParametersPerEvent")));
        }

        [Test]
        public void SendEvent_OverLogicalPayloadBudget_RejectsWholeEvent()
        {
            RecordingLogger logger = new RecordingLogger();
            NewCappedTracker(out RecordingTransport transport, out TrackingSystem tracker, logger,
                maxParameters: 64, maxLogicalPayloadBytes: 16);

            Dictionary<string, object> parameters = new Dictionary<string, object>
            {
                ["k"] = new string('x', 64),
            };

            Assert.IsFalse(tracker.SendEvent("event_name", parameters));
            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count);
            Assert.IsTrue(logger.Entries.Any(e => e.level == TrackingLogLevel.Error && e.message.Contains("MaxLogicalPayloadUtf8Bytes")));
        }

        [Test]
        public void SendEvent_SnapshotsPayload_SoLaterCallerMutationDoesNotLeak()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            Dictionary<string, object> parameters = new Dictionary<string, object> { ["k"] = "original" };

            tracker.SendEvent("event_name", parameters);

            // Mutate the caller's dictionary after the call (snapshot was taken synchronously).
            parameters["k"] = "mutated";
            parameters["added"] = true;

            tracker.Flush();

            TrackingEvent trackingEvent = transport.Events[0];
            Assert.AreEqual("original", trackingEvent.Payload["k"], "event keeps its own snapshot");
            Assert.IsFalse(trackingEvent.Payload.ContainsKey("added"), "post-call additions must not leak in");
        }

        private static void NewCappedTracker(
            out RecordingTransport transport, out TrackingSystem tracker, ITrackingLogger logger,
            int maxParameters = 64, int maxLogicalPayloadBytes = TrackingConfig.DEFAULT_MAX_LOGICAL_PAYLOAD_UTF8_BYTES)
        {
            transport = new RecordingTransport();
            TrackingConfig config = new TrackingConfig
            {
                MaxParametersPerEvent = maxParameters,
                MaxLogicalPayloadUtf8Bytes = maxLogicalPayloadBytes,
            };
            tracker = new TrackingSystem(
                config,
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo("TestPlatform", "1.2.3"),
                startWorker: false,
                logger: logger);
        }
    }
}
