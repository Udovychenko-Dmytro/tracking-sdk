using System.Collections.Generic;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers context ("super") properties (<see cref="TrackingSystem.SetContextProperty"/>) and the
    /// runtime user switch (<see cref="TrackingSystem.SetUserId"/>).
    /// </summary>
    public class ContextPropertyTests
    {
        private static TrackingSystem NewTracker(out RecordingTransport transport, string userId = "user-1")
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig { UserId = userId },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance);
        }

        [Test]
        public void SetContextProperty_StampsEverySubsequentEvent()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            Assert.IsTrue(tracker.SetContextProperty("tier", "gold"));
            tracker.SendEvent("a");
            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            tracker.Flush();

            Assert.AreEqual("gold", transport.Events[0].Payload["tier"], "name-only event carries the context");
            Assert.AreEqual("gold", transport.Events[1].Payload["tier"], "parameterized event carries the context");
        }

        [Test]
        public void EventSpecificKey_WinsOverContext_OnCollision()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SetContextProperty("tier", "context");
            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["tier"] = "event-wins" });
            tracker.Flush();

            Assert.AreEqual("event-wins", transport.Events[0].Payload["tier"]);
        }

        [Test]
        public void NullValue_RemovesTheProperty()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SetContextProperty("tier", "gold");
            tracker.SetContextProperty("tier", null);
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("tier"), "a null value unsets the property");
        }

        [Test]
        public void ClearContextProperties_RemovesEverything()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SetContextProperty("tier", "gold");
            tracker.SetContextProperty("cohort", "b");
            tracker.ClearContextProperties();
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("tier"));
            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("cohort"));
        }

        [Test]
        public void EmptyKey_IsRejected()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport _);

            Assert.IsFalse(tracker.SetContextProperty(" ", "value"));
            Assert.IsFalse(tracker.SetContextProperty(null, "value"));
        }

        [Test]
        public void ContextIsStampedAtSendTime_NotRetroactively()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SendEvent("before");
            tracker.SetContextProperty("tier", "gold");
            tracker.SendEvent("after");
            tracker.Flush();

            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("tier"), "already-queued events are untouched");
            Assert.AreEqual("gold", transport.Events[1].Payload["tier"]);
        }

        [Test]
        public void NestedContextValue_IsSnapshotted_AtSetTime()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            Dictionary<string, object> nested = new Dictionary<string, object> { ["group"] = "A" };

            tracker.SetContextProperty("experiment", nested);
            nested["group"] = "B";
            tracker.SendEvent("a");
            tracker.Flush();

            // Coercion snapshots the nested value to a JSON string at set time, so the later mutation is invisible.
            Assert.AreEqual("{\"group\":\"A\"}", transport.Events[0].Payload["experiment"],
                "the context owns a snapshot taken at set time");
        }

        [Test]
        public void Disable_ClearsContextProperties_LikeTheRestOfTheUserData()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SetContextProperty("tier", "gold");
            tracker.SetEnabled(false);
            tracker.SetEnabled(true);
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("tier"), "opt-out wipes context properties");
        }

        [Test]
        public void SetUserId_AffectsOnlySubsequentEvents()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, userId: "old-user");

            tracker.SendEvent("first");
            Assert.IsTrue(tracker.SetUserId("new-user"));
            tracker.SendEvent("second");
            tracker.Flush();

            Assert.AreEqual("old-user", transport.Events[0].UserId, "buffered events keep their stamp");
            Assert.AreEqual("new-user", transport.Events[1].UserId, "new events carry the new user");
            Assert.AreEqual("new-user", tracker.UserId, "the property reflects the switch");
        }

        [Test]
        public void SetUserId_RejectsEmptyInput_AndKeepsTheCurrentUser()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport _, userId: "user-1");

            Assert.IsFalse(tracker.SetUserId(" "));
            Assert.IsFalse(tracker.SetUserId(null));
            Assert.AreEqual("user-1", tracker.UserId);
        }

        [Test]
        public void PrivacyMode_StillAnonymizes_AfterSetUserId()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, userId: "user-1");

            tracker.SetPrivacyMode(true);
            tracker.SetUserId("new-user");
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual("anonymous", transport.Events[0].UserId, "privacy mode outranks the user switch");
        }

        [Test]
        public void Facade_ForwardsContextAndUserApis()
        {
            TrackingSystem instance = NewTracker(out RecordingTransport transport);
            Tracker.Init(instance, attachLifecycle: false);
            try
            {
                Assert.IsTrue(Tracker.SetContextProperty("tier", "gold"));
                Assert.IsTrue(Tracker.SetUserId("switched"));
                Tracker.SendEvent("a");
                Tracker.FlushAsync().GetAwaiter().GetResult();

                Assert.AreEqual("gold", transport.Events[0].Payload["tier"]);
                Assert.AreEqual("switched", transport.Events[0].UserId);

                Tracker.ClearContextProperties();
                Tracker.SendEvent("b");
                Tracker.FlushAsync().GetAwaiter().GetResult();
                Assert.IsFalse(transport.Events[1].Payload.ContainsKey("tier"));
            }
            finally
            {
                Tracker.Dispose();
            }
        }

        [Test]
        public void Facade_BeforeInit_ReturnsFalse_ForContextAndUserApis()
        {
            Tracker.Dispose();
            Assert.IsFalse(Tracker.SetUserId("u"));
            Assert.IsFalse(Tracker.SetContextProperty("k", "v"));
            Task<bool> deletion = Tracker.RequestDataDeletionAsync();
            Assert.IsTrue(deletion.IsCompleted, "must not hang before Init");
            Assert.IsFalse(deletion.GetAwaiter().GetResult());
        }
    }
}
