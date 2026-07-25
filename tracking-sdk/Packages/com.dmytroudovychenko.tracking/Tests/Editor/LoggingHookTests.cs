using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class LoggingHookTests
    {
        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<(TrackingLogLevel level, string message)> Entries =
                new List<(TrackingLogLevel, string)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => Entries.Add((level, message));
        }

        [Test]
        public void DeadLetter_RoutesAWarning_ThroughTheInjectedLogger()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingConfig config = new TrackingConfig { MaxRetryAttempts = 1 };
            TrackingSystem tracker = new TrackingSystem(
                config,
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: logger);

            tracker.SendEvent("a");
            tracker.Flush();

            Assert.IsTrue(
                logger.Entries.Exists(e => e.level == TrackingLogLevel.Warning && e.message.Contains("dead-letter")),
                "give-up should emit a warning through the logging hook");
        }

        [Test]
        public void Logger_IsNotInvoked_OnTheHappyPath()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                // A userId is set so the config-validation warning does not break "the happy path is silent".
                new TrackingConfig { UserId = TestConstants.TEST_USER_ID },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: logger);

            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual(0, logger.Entries.Count, "successful delivery is silent");
        }

        [Test]
        public void MinLogLevel_Info_LogsLifecycleSteps_WithoutPayloadDetail()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { MinLogLevel = TrackingLogLevel.Info },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: logger);

            tracker.SendEvent("hello");
            tracker.Flush();

            Assert.IsTrue(logger.Entries.Exists(e => e.level == TrackingLogLevel.Info && e.message.Contains("initialized")),
                "init step should log at Info");
            Assert.IsTrue(logger.Entries.Exists(e => e.level == TrackingLogLevel.Info && e.message.Contains("enqueued")),
                "enqueue step should log at Info");
            Assert.IsTrue(logger.Entries.Exists(e => e.level == TrackingLogLevel.Info && e.message.Contains("delivered")),
                "delivery step should log at Info");
            Assert.IsFalse(logger.Entries.Exists(e => e.level == TrackingLogLevel.Debug),
                "payload/JSON Debug traces are suppressed at Info");
        }

        [Test]
        public void MinLogLevel_Debug_LogsPayloadContentAndWireJson()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { MinLogLevel = TrackingLogLevel.Debug },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: logger);

            tracker.SendEventAsync("evt", new Dictionary<string, object> { ["sku"] = "coins_500" });
            tracker.Flush();

            Assert.IsTrue(logger.Entries.Exists(e => e.level == TrackingLogLevel.Debug && e.message.Contains("sku")),
                "event payload content should log at Debug");
            Assert.IsTrue(logger.Entries.Exists(e => e.level == TrackingLogLevel.Debug && e.message.Contains("sending")),
                "the serialized wire JSON should log at Debug");
        }

        private sealed class ThrowingLogger : ITrackingLogger
        {
            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => throw new InvalidOperationException("host logger is broken");
        }

        [Test]
        public void ThrowingHostLogger_NeverBreaksTheSdkOrItsCallers()
        {
            // Error isolation: every public path ends in a log call — a hostile logger must not escape.
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { MinLogLevel = TrackingLogLevel.Debug, MaxRetryAttempts = 1 },
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: new ThrowingLogger());

            Assert.DoesNotThrow(() => tracker.SendEvent(null), "invalid input logs — must be swallowed");
            Assert.IsTrue(tracker.SendEvent("ok"), "a throwing logger must not fail a valid enqueue");
            Assert.DoesNotThrow(() => tracker.Flush(), "give-up + dead-letter logging must be swallowed");
            Assert.DoesNotThrow(() => tracker.Persist());
            Assert.DoesNotThrow(() => tracker.Purge());
            Assert.DoesNotThrow(() => tracker.Dispose());
        }

        [Test]
        public void LevelFilteringTrackingLogger_ForwardsAtOrAboveMinLevel_DropsBelow()
        {
            RecordingLogger inner = new RecordingLogger();
            LevelFilteringTrackingLogger filtered =
                new LevelFilteringTrackingLogger(inner, TrackingLogLevel.Warning);

            filtered.Log(TrackingLogLevel.Debug, "debug");
            filtered.Log(TrackingLogLevel.Info, "info");
            filtered.Log(TrackingLogLevel.Warning, "warn");
            filtered.Log(TrackingLogLevel.Error, "error");

            Assert.AreEqual(2, inner.Entries.Count, "only Warning and above pass a Warning threshold");
            Assert.IsTrue(inner.Entries.Exists(e => e.level == TrackingLogLevel.Warning && e.message == "warn"));
            Assert.IsTrue(inner.Entries.Exists(e => e.level == TrackingLogLevel.Error && e.message == "error"));
            Assert.IsFalse(
                inner.Entries.Exists(e => e.level == TrackingLogLevel.Debug || e.level == TrackingLogLevel.Info),
                "Debug/Info below the threshold are dropped");

            // A null inner logger falls back to NullTrackingLogger — must not throw.
            LevelFilteringTrackingLogger nullBacked =
                new LevelFilteringTrackingLogger(null, TrackingLogLevel.Debug);
            Assert.DoesNotThrow(() => nullBacked.Log(TrackingLogLevel.Error, "no inner"));
        }
    }
}
