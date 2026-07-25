using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// End-to-end acknowledgement handling through <c>BatchSender</c> (DESIGN.md §16): legacy
    /// (no report), a consistent partial-rejection report, and an inconsistent (protocol-violation) report —
    /// with the per-event completion, metrics split, and observer callback each verified.
    /// </summary>
    public class AcknowledgementDeliveryTests
    {
        private sealed class RecordingObserver : ITrackingObserver
        {
            public readonly List<IReadOnlyList<TrackingEvent>> Rejected = new List<IReadOnlyList<TrackingEvent>>();
            public readonly List<IReadOnlyList<TrackingEvent>> NotQuarantined =
                new List<IReadOnlyList<TrackingEvent>>();
            public int DeliveredCount { get; private set; }

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) => DeliveredCount++;
            public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
            public void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected) => Rejected.Add(rejected);
            public void OnRejectedEventsQuarantineIncomplete(IReadOnlyList<TrackingEvent> rejected)
                => NotQuarantined.Add(rejected);
        }

        /// <summary>Observer whose rejection callback throws — a host bug must not disturb bookkeeping.</summary>
        private sealed class ThrowingRejectionObserver : ITrackingObserver
        {
            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }

            public void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected)
                => throw new InvalidOperationException("host observer bug");
        }

        private sealed class ThrowingQuarantineObserver : ITrackingObserver
        {
            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchAttemptFailed(
                IReadOnlyList<TrackingEvent> events,
                int attempt,
                TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
            public void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected) { }

            public void OnRejectedEventsQuarantineIncomplete(IReadOnlyList<TrackingEvent> rejected)
                => throw new InvalidOperationException("host quarantine observer bug");
        }

        private sealed class ReentrantDisableObserver : ITrackingObserver
        {
            public Action Disable { get; set; }

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) => Disable?.Invoke();
            public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
        }

        /// <summary>Misbehaving custom transport: returns <c>default(TransportSendOutcome)</c>, whose
        /// <c>Result == 0</c> is the reserved unset classification.</summary>
        private sealed class UnsetOutcomeTransport : ITransport
        {
            public int SendCount { get; private set; }

            public Task<TransportSendOutcome> SendAsync(
                IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
            {
                SendCount++;
                return Task.FromResult(default(TransportSendOutcome));
            }
        }

        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<(TrackingLogLevel level, string message)> Entries =
                new List<(TrackingLogLevel, string)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => Entries.Add((level, message));
        }

        private static TrackingSystem NewTracker(RecordingTransport transport, RecordingObserver observer)
        {
            // One roomy batch so the three events share a batch and the ack indices line up with send order.
            return new TrackingSystem(
                new TrackingConfig { BatchSize = 10 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance,
                observer: observer);
        }

        [Test]
        public void LegacyDelivery_NoReport_AllEventsAccepted()
        {
            RecordingTransport transport = new RecordingTransport(); // NextAcknowledgement null → legacy path
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(transport, observer);

            Task<bool> a = tracker.SendEventAsync("a");
            Task<bool> b = tracker.SendEventAsync("b");
            tracker.Flush();

            Assert.IsTrue(a.GetAwaiter().GetResult());
            Assert.IsTrue(b.GetAwaiter().GetResult());
            Assert.AreEqual(2, tracker.Metrics.Sent);
            Assert.AreEqual(0, tracker.Metrics.RejectedByServer);
            Assert.AreEqual(0, observer.Rejected.Count);
        }

        [Test]
        public void ConsistentReport_RejectsOnlyTheNamedIndex()
        {
            RecordingTransport transport = new RecordingTransport
            {
                // Batch of 3: index 1 rejected, 0 and 2 accepted.
                NextAcknowledgement = new ServerAcknowledgement(1, true, 2, 1, new[] { 1 }),
            };
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(transport, observer);

            Task<bool> a = tracker.SendEventAsync("a");
            Task<bool> b = tracker.SendEventAsync("b");
            Task<bool> c = tracker.SendEventAsync("c");
            tracker.Flush();

            Assert.IsTrue(a.GetAwaiter().GetResult(), "index 0 accepted");
            Assert.IsFalse(b.GetAwaiter().GetResult(), "index 1 rejected by server");
            Assert.IsTrue(c.GetAwaiter().GetResult(), "index 2 accepted");

            Assert.AreEqual(2, tracker.Metrics.Sent, "accepted-only");
            Assert.AreEqual(1, tracker.Metrics.RejectedByServer);
            Assert.AreEqual(0, tracker.Metrics.AckProtocolErrors);
            Assert.AreEqual(0, tracker.DeadLetter.Count, "server-rejected events are not dead-lettered");
            Assert.AreEqual(1, observer.Rejected.Count, "the rejection callback reaches the host observer");
            Assert.AreEqual("b", observer.Rejected[0][0].Name);
        }

        [Test]
        public void QuarantineWriteFailure_IsVisibleWithoutRetryingKnownInvalidEvents()
        {
            RecordingTransport transport = new RecordingTransport
            {
                NextAcknowledgement =
                    new ServerAcknowledgement(1, true, 1, 2, new[] { 1, 2 }, quarantineStored: false),
            };
            RecordingObserver observer = new RecordingObserver();
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 10 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: logger,
                observer: observer);
            Task<bool> accepted = tracker.SendEventAsync("accepted");
            Task<bool> rejectedA = tracker.SendEventAsync("invalid_on_server_a");
            Task<bool> rejectedB = tracker.SendEventAsync("invalid_on_server_b");

            tracker.Flush();

            Assert.IsTrue(accepted.GetAwaiter().GetResult());
            Assert.IsFalse(rejectedA.GetAwaiter().GetResult());
            Assert.IsFalse(rejectedB.GetAwaiter().GetResult());
            Assert.AreEqual(1, transport.SendCount,
                "retrying the unchanged, known-invalid payload would not repair receiver diagnostics");
            Assert.AreEqual(1, tracker.Metrics.QuarantineIncompleteBatches,
                "the unit is one trustworthy incomplete report, not the number of rejected candidates");
            Assert.AreEqual(1, observer.NotQuarantined.Count);
            Assert.AreEqual(2, observer.NotQuarantined[0].Count,
                "the report cannot identify which rejected diagnostics failed, so the callback carries all");
            Assert.IsTrue(
                logger.Entries.Any(e => e.level == TrackingLogLevel.Warning
                    && e.message.Contains("quarantine diagnostics")),
                "the SDK warning makes a receiver log-storage failure visible by default");
            Assert.AreEqual(
                1,
                logger.Entries.Count(e => e.level == TrackingLogLevel.Warning
                    && e.message.Contains("quarantine diagnostics")));
            Assert.AreEqual(0, tracker.DeadLetter.Count);
            tracker.Dispose();
        }

        [Test]
        public void QuarantineStoredTrue_DoesNotEmitAnIncompleteSignal()
        {
            RecordingTransport transport = new RecordingTransport
            {
                NextAcknowledgement =
                    new ServerAcknowledgement(1, true, 1, 1, new[] { 1 }, quarantineStored: true),
            };
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(transport, observer);
            tracker.SendEvent("accepted");
            tracker.SendEvent("rejected_but_quarantined");

            tracker.Flush();

            Assert.AreEqual(0, tracker.Metrics.QuarantineIncompleteBatches);
            Assert.AreEqual(0, observer.NotQuarantined.Count);
            tracker.Dispose();
        }

        [Test]
        public void ThrowingQuarantineObserver_IsIsolatedFromDeliveryBookkeeping()
        {
            RecordingTransport transport = new RecordingTransport
            {
                NextAcknowledgement =
                    new ServerAcknowledgement(1, true, 1, 1, new[] { 1 }, quarantineStored: false),
            };
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 10 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: logger,
                observer: new ThrowingQuarantineObserver());
            Task<bool> accepted = tracker.SendEventAsync("accepted");
            Task<bool> rejected = tracker.SendEventAsync("rejected");

            tracker.Flush();

            Assert.IsTrue(accepted.GetAwaiter().GetResult());
            Assert.IsFalse(rejected.GetAwaiter().GetResult());
            Assert.AreEqual(1, tracker.Metrics.Sent);
            Assert.AreEqual(1, tracker.Metrics.RejectedByServer);
            Assert.AreEqual(1, tracker.Metrics.QuarantineIncompleteBatches);
            Assert.IsTrue(
                logger.Entries.Any(e => e.level == TrackingLogLevel.Error
                    && e.message.Contains("OnRejectedEventsQuarantineIncomplete")),
                "SafeTrackingObserver isolates the new optional callback too");
            tracker.Dispose();
        }

        [Test]
        public void InconsistentReport_CompletesWholeBatchFalse_AndCountsProtocolError()
        {
            RecordingTransport transport = new RecordingTransport
            {
                // received/invalid/indices are internally inconsistent for a batch of 2 → cannot be trusted.
                NextAcknowledgement =
                    new ServerAcknowledgement(1, true, 2, 1, new[] { 5 }, quarantineStored: false),
            };
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(transport, observer);

            Task<bool> a = tracker.SendEventAsync("a");
            Task<bool> b = tracker.SendEventAsync("b");
            tracker.Flush();

            Assert.IsFalse(a.GetAwaiter().GetResult(), "true only when certainly accepted");
            Assert.IsFalse(b.GetAwaiter().GetResult());
            Assert.AreEqual(0, tracker.Metrics.Sent);
            Assert.AreEqual(0, tracker.Metrics.RejectedByServer);
            Assert.AreEqual(1, tracker.Metrics.AckProtocolErrors);
            Assert.AreEqual(0, tracker.Metrics.QuarantineIncompleteBatches,
                "an untrustworthy acknowledgement cannot drive quarantine diagnostics");
            Assert.AreEqual(0, tracker.DeadLetter.Count, "an ack violation stays Delivered — no dead-letter, no retry");
            Assert.AreEqual(0, observer.Rejected.Count);
        }

        [Test]
        public void ThrowingRejectionObserver_IsIsolated_AndBookkeepingStillSplits()
        {
            RecordingTransport transport = new RecordingTransport
            {
                // Batch of 2: index 1 rejected, index 0 accepted.
                NextAcknowledgement = new ServerAcknowledgement(1, true, 1, 1, new[] { 1 }),
            };
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 10 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: logger,
                observer: new ThrowingRejectionObserver());

            Task<bool> a = tracker.SendEventAsync("a");
            Task<bool> b = tracker.SendEventAsync("b");
            tracker.Flush();

            Assert.IsTrue(a.GetAwaiter().GetResult(), "the throwing callback must not flip an accepted event");
            Assert.IsFalse(b.GetAwaiter().GetResult());
            Assert.AreEqual(1, tracker.Metrics.Sent);
            Assert.AreEqual(1, tracker.Metrics.RejectedByServer);
            Assert.AreEqual(0, tracker.Metrics.AckProtocolErrors);
            Assert.IsTrue(
                logger.Entries.Any(e => e.level == TrackingLogLevel.Error && e.message.Contains("OnEventsRejectedByServer")),
                "SafeTrackingObserver logs the host observer's exception");
        }

        [Test]
        public void PartialReport_BookkeepingCompletesBeforeAReentrantOptOutObserver()
        {
            RecordingTransport transport = new RecordingTransport
            {
                NextAcknowledgement = new ServerAcknowledgement(1, true, 1, 1, new[] { 1 }),
            };
            ReentrantDisableObserver observer = new ReentrantDisableObserver();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 10 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance,
                observer: observer);
            observer.Disable = () => tracker.SetEnabled(false);

            Task<bool> accepted = tracker.SendEventAsync("accepted");
            Task<bool> rejected = tracker.SendEventAsync("rejected");
            tracker.Flush();

            Assert.IsFalse(accepted.GetAwaiter().GetResult(),
                "the re-entrant opt-out resolves the still-active batch false even though the server accepted it");
            Assert.IsFalse(rejected.GetAwaiter().GetResult());
            Assert.AreEqual(1, tracker.Metrics.Sent,
                "server acknowledgement bookkeeping must complete before the observer can cancel delivery");
            Assert.AreEqual(1, tracker.Metrics.RejectedByServer);
            Assert.AreEqual(0, tracker.Metrics.AckProtocolErrors);
            Assert.AreEqual(0, tracker.DeadLetter.Count);
            tracker.Dispose();
        }

        [Test]
        public void UnsetOutcomeFromCustomTransport_IsTreatedAsTransient_AndLogsTheTransportName()
        {
            UnsetOutcomeTransport transport = new UnsetOutcomeTransport();
            RecordingLogger logger = new RecordingLogger();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 10, MaxRetryAttempts = 2 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: logger);

            Task<bool> sent = tracker.SendEventAsync("a");
            tracker.Flush();

            Assert.IsFalse(sent.GetAwaiter().GetResult(), "an unset classification must never complete as delivered");
            Assert.Greater(transport.SendCount, 1, "transient is the fallback, so the batch is retried (not a permanent give-up)");
            Assert.AreEqual(0, tracker.Metrics.Sent);
            Assert.AreEqual(1, tracker.DeadLetter.Count, "retries exhausted → dead-lettered like any transient failure");
            Assert.IsTrue(
                logger.Entries.Any(e => e.level == TrackingLogLevel.Error
                    && e.message.Contains(nameof(UnsetOutcomeTransport))
                    && e.message.Contains("unset")),
                "the Error names the misbehaving transport");
        }
    }
}
