using System;
using System.Collections.Generic;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers <see cref="TrackingConfig.Validate"/>: all problems surface together (no throwing), and
    /// <see cref="TrackingSystem"/> reports them as warnings at construction.
    /// </summary>
    public class ConfigValidationTests
    {
        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<(TrackingLogLevel level, string message)> Entries =
                new List<(TrackingLogLevel, string)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => Entries.Add((level, message));
        }

        [Test]
        public void DefaultConfig_WithAUserId_HasNoIssues()
        {
            Assert.AreEqual(0, new TrackingConfig { UserId = TestConstants.TEST_USER_ID }.Validate().Count);
        }

        [Test]
        public void EmptyUserId_IsFlagged()
        {
            // The static Init entry points throw on an empty userId; the DI constructor cannot, so the
            // only signal a host on that path gets is this warning — without it events ship unattributed.
            Assert.IsTrue(HasIssueMentioning(new TrackingConfig().Validate(), "UserId"),
                "the default config has no user attribution");
            Assert.IsTrue(HasIssueMentioning(new TrackingConfig { UserId = "   " }.Validate(), "UserId"),
                "whitespace is not attribution either");
            Assert.IsFalse(HasIssueMentioning(new TrackingConfig { UserId = "player-1" }.Validate(), "UserId"));
        }

        [Test]
        public void BrokenConfig_ReportsEveryProblem_InOnePass()
        {
            TrackingConfig config = new TrackingConfig
            {
                Endpoint = " ",
                BatchSize = -5,
                MaxQueueCapacity = 0,
                MaxRetryAttempts = 0,
                InitialRetryDelay = TimeSpan.FromSeconds(-1),
                CircuitBreakerThreshold = 0,
                DeadLetterCapacity = 0,
                SimulatedFailPercent = 250,
                HttpTimeout = TimeSpan.Zero,
            };

            IReadOnlyList<string> issues = config.Validate();

            // MaxRetryDelay < InitialRetryDelay is NOT flagged here: the negative InitialRetryDelay already is.
            Assert.GreaterOrEqual(issues.Count, 9, "every misconfiguration surfaces, not just the first");
            Assert.IsTrue(HasIssueMentioning(issues, "BatchSize"));
            Assert.IsTrue(HasIssueMentioning(issues, "MaxQueueCapacity"));
            Assert.IsTrue(HasIssueMentioning(issues, "MaxRetryAttempts"));
            Assert.IsTrue(HasIssueMentioning(issues, "Endpoint"));
            Assert.IsTrue(HasIssueMentioning(issues, "SimulatedFailPercent"));
            Assert.IsTrue(HasIssueMentioning(issues, "HttpTimeout"));
        }

        [Test]
        public void PayloadCaps_OutOfRange_AreFlagged()
        {
            TrackingConfig config = new TrackingConfig
            {
                MaxEventNameUtf8Bytes = 999,
                MaxParametersPerEvent = 0,
                MaxNestedItemsPerValue = 0,
                MaxSerializedValueUtf8Bytes = 0,
                MaxLogicalPayloadUtf8Bytes = 0,
            };

            IReadOnlyList<string> issues = config.Validate();
            Assert.IsTrue(HasIssueMentioning(issues, "MaxEventNameUtf8Bytes"));
            Assert.IsTrue(HasIssueMentioning(issues, "MaxParametersPerEvent"));
            Assert.IsTrue(HasIssueMentioning(issues, "MaxNestedItemsPerValue"));
            Assert.IsTrue(HasIssueMentioning(issues, "MaxSerializedValueUtf8Bytes"));
            Assert.IsTrue(HasIssueMentioning(issues, "MaxLogicalPayloadUtf8Bytes"));
        }

        [Test]
        public void PayloadCaps_OutOfRange_FallBackToTheirDefaults_SoTrackingStillWorks()
        {
            // A config typo must not turn the SDK into a black hole. Validate() warns (covered above);
            // the caps themselves then fall back to the shipped defaults rather than rejecting everything.
            TrackingConfig config = new TrackingConfig
            {
                UserId = TestConstants.TEST_USER_ID,
                MaxParametersPerEvent = 0,
                MaxNestedItemsPerValue = -5,
                MaxSerializedValueUtf8Bytes = 0,
                MaxLogicalPayloadUtf8Bytes = -1,
            };

            Assert.AreEqual(TrackingConfig.DEFAULT_MAX_PARAMETERS_PER_EVENT, config.EffectiveMaxParametersPerEvent);
            Assert.AreEqual(TrackingConfig.DEFAULT_MAX_NESTED_ITEMS_PER_VALUE, config.EffectiveMaxNestedItemsPerValue);
            Assert.AreEqual(
                TrackingConfig.DEFAULT_MAX_SERIALIZED_VALUE_UTF8_BYTES, config.EffectiveMaxSerializedValueUtf8Bytes);
            Assert.AreEqual(
                TrackingConfig.DEFAULT_MAX_LOGICAL_PAYLOAD_UTF8_BYTES, config.EffectiveMaxLogicalPayloadUtf8Bytes);

            // End to end: the event still reaches the transport, payload intact.
            RecordingTransport transport = new RecordingTransport();
            using (TrackingSystem tracker = new TrackingSystem(
                config, transport, startWorker: false))
            {
                Assert.IsTrue(
                    tracker.SendEvent("still_works", new Dictionary<string, object> { ["value"] = 1 }),
                    "a misconfigured cap must not reject every event");
                tracker.FlushAsync().GetAwaiter().GetResult();
            }

            Assert.AreEqual(1, transport.Events.Count, "the event was delivered, not silently dropped");
            Assert.AreEqual(1, transport.Events[0].Payload["value"]);
        }

        [Test]
        public void RetryDelayInversion_IsFlagged()
        {
            TrackingConfig config = new TrackingConfig
            {
                InitialRetryDelay = TimeSpan.FromSeconds(10),
                MaxRetryDelay = TimeSpan.FromSeconds(1),
            };

            Assert.IsTrue(HasIssueMentioning(config.Validate(), "MaxRetryDelay"));
        }

        [Test]
        public void TrackingSystem_LogsEachIssue_AsAWarning_AtConstruction()
        {
            RecordingLogger logger = new RecordingLogger();
            TrackingConfig config = new TrackingConfig { BatchSize = -1 };

            TrackingSystem tracker = new TrackingSystem(
                config,
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: logger);

            Assert.IsTrue(
                logger.Entries.Exists(e => e.level == TrackingLogLevel.Warning && e.message.Contains("config:") && e.message.Contains("BatchSize")),
                "a misconfigured value is called out at Init instead of silently clamping somewhere deep");
        }

        [Test]
        public void ValidConfig_ProducesNoConstructionWarnings()
        {
            RecordingLogger logger = new RecordingLogger();

            TrackingSystem tracker = new TrackingSystem(
                // Fully specified: the defaults alone carry no userId, which is itself a reported issue.
                new TrackingConfig { UserId = TestConstants.TEST_USER_ID },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: logger);

            Assert.IsFalse(logger.Entries.Exists(e => e.message.Contains("config:")));
        }

        private static bool HasIssueMentioning(IReadOnlyList<string> issues, string fragment)
        {
            for (int i = 0; i < issues.Count; i++)
            {
                if (issues[i].Contains(fragment)) return true;
            }
            return false;
        }
    }
}
