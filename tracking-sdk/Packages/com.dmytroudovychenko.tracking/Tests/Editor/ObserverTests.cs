using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the batch-lifecycle observer seam (<see cref="ITrackingObserver"/>) and the structured
    /// logging overload (<see cref="ITrackingLogger"/> with context).
    /// </summary>
    public class ObserverTests
    {
        private sealed class RecordingObserver : ITrackingObserver
        {
            public readonly List<(int count, int attempts)> Delivered = new List<(int, int)>();
            public readonly List<(int attempt, TransportSendResult result)> FailedAttempts =
                new List<(int, TransportSendResult)>();
            public readonly List<(int count, int attempts)> GivenUp = new List<(int, int)>();
            public readonly List<int> DeadLettered = new List<int>();

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts)
                => Delivered.Add((events.Count, attempts));

            public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result)
                => FailedAttempts.Add((attempt, result));

            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts)
                => GivenUp.Add((events.Count, attempts));

            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events)
                => DeadLettered.Add(events.Count);
        }

        private sealed class ThrowingObserver : ITrackingObserver
        {
            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts)
                => throw new InvalidOperationException("host observer bug");

            public void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result)
                => throw new InvalidOperationException("host observer bug");

            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts)
                => throw new InvalidOperationException("host observer bug");

            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events)
                => throw new InvalidOperationException("host observer bug");
        }

        private sealed class ActionObserver : ITrackingObserver
        {
            public Action Delivered { get; set; }

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) => Delivered?.Invoke();
            public void OnBatchAttemptFailed(
                IReadOnlyList<TrackingEvent> events,
                int attempt,
                TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
        }

        private sealed class CastMutatingObserver : ITrackingObserver
        {
            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) { }

            public void OnBatchAttemptFailed(
                IReadOnlyList<TrackingEvent> events,
                int attempt,
                TransportSendResult result)
            {
                if (events is List<TrackingEvent> mutable)
                {
                    mutable.Clear();
                }
            }

            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts)
            {
                if (events is List<TrackingEvent> mutable)
                {
                    mutable.Clear();
                }
            }

            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
        }

        private sealed class BatchRecordingFlakyTransport : ITransport
        {
            private int m_failuresRemaining;

            public BatchRecordingFlakyTransport(int failuresBeforeSuccess)
            {
                m_failuresRemaining = failuresBeforeSuccess;
            }

            public readonly List<IReadOnlyList<TrackingEvent>> Attempts =
                new List<IReadOnlyList<TrackingEvent>>();

            public Task<TransportSendOutcome> SendAsync(
                IReadOnlyList<TrackingEvent> batch,
                CancellationToken cancellationToken = default)
            {
                Attempts.Add(new List<TrackingEvent>(batch));
                if (m_failuresRemaining > 0)
                {
                    m_failuresRemaining--;
                    return Task.FromResult(TransportSendOutcome.TransientFailure);
                }
                return Task.FromResult(TransportSendOutcome.DeliveredWithoutAcknowledgement);
            }
        }

        private sealed class CastMutatingTransport : ITransport
        {
            public int CountAfterAttemptedMutation { get; private set; }

            public Task<TransportSendOutcome> SendAsync(
                IReadOnlyList<TrackingEvent> batch,
                CancellationToken cancellationToken = default)
            {
                if (batch is List<TrackingEvent> mutable)
                {
                    mutable.Clear();
                }
                CountAfterAttemptedMutation = batch.Count;
                return Task.FromResult(TransportSendOutcome.DeliveredWithoutAcknowledgement);
            }
        }

        private sealed class CastMutatingDeadLetterSink : IDeadLetterSink
        {
            private readonly InMemoryDeadLetterQueue m_inner = new InMemoryDeadLetterQueue();

            public int Count => m_inner.Count;

            public void DeadLetter(IReadOnlyList<TrackingEvent> events)
            {
                if (events is List<TrackingEvent> mutable)
                {
                    mutable.Clear();
                }
                m_inner.DeadLetter(events);
            }

            public IReadOnlyList<TrackingEvent> Snapshot() => m_inner.Snapshot();
            public void Clear() => m_inner.Clear();
        }

        private sealed class ContextRecordingLogger : ITrackingLogger
        {
            public readonly List<(string message, IReadOnlyDictionary<string, object> context)> Structured =
                new List<(string, IReadOnlyDictionary<string, object>)>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null) { }

            public void Log(TrackingLogLevel level, string message, IReadOnlyDictionary<string, object> context, Exception exception = null)
                => Structured.Add((message, context));
        }

        private static TrackingSystem NewTracker(
            ITransport transport, ITrackingObserver observer, int maxRetryAttempts = 5, ITrackingLogger logger = null)
        {
            return new TrackingSystem(
                new TrackingConfig { MaxRetryAttempts = maxRetryAttempts },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: logger ?? NullTrackingLogger.Instance,
                observer: observer);
        }

        [Test]
        public void Delivery_ReportsOnBatchDelivered_WithTheAttemptCount()
        {
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(new RecordingTransport(), observer);

            tracker.SendEvent("a");
            tracker.SendEvent("b");
            tracker.Flush();

            Assert.AreEqual(1, observer.Delivered.Count, "one batch");
            Assert.AreEqual((2, 1), observer.Delivered[0], "two events, first attempt");
            Assert.AreEqual(0, observer.FailedAttempts.Count);
        }

        [Test]
        public void TransientFailures_ReportEachFailedAttempt_ThenTheDelivery()
        {
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(new FlakyTransport(failuresBeforeSuccess: 2), observer);

            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual(2, observer.FailedAttempts.Count, "both failed attempts observed");
            Assert.AreEqual((1, TransportSendResult.TransientFailure), observer.FailedAttempts[0]);
            Assert.AreEqual((2, TransportSendResult.TransientFailure), observer.FailedAttempts[1]);
            Assert.AreEqual((1, 3), observer.Delivered[0], "delivered on the third attempt");
            Assert.AreEqual(0, observer.GivenUp.Count);
        }

        [Test]
        public void PermanentRejection_ReportsGiveUpAndDeadLetter()
        {
            RecordingObserver observer = new RecordingObserver();
            TrackingSystem tracker = NewTracker(
                new RecordingTransport { NextResult = TransportSendResult.PermanentFailure }, observer);

            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual(1, observer.FailedAttempts.Count);
            Assert.AreEqual((1, TransportSendResult.PermanentFailure), observer.FailedAttempts[0]);
            Assert.AreEqual(1, observer.GivenUp.Count, "the batch is given up after one permanent rejection");
            Assert.AreEqual((1, 1), observer.GivenUp[0]);
            Assert.AreEqual(1, observer.DeadLettered.Count, "the give-up lands in the dead-letter sink");
            Assert.AreEqual(0, observer.Delivered.Count);
        }

        [Test]
        public void ThrowingObserver_IsIsolated_DeliveryStillSucceeds()
        {
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = NewTracker(transport, new ThrowingObserver());

            tracker.SendEvent("a");
            Assert.DoesNotThrow(() => tracker.Flush());

            Assert.AreEqual(1, transport.Events.Count, "a broken host observer never disturbs delivery");
            Assert.AreEqual(1, tracker.Metrics.Sent);
        }

        [Test]
        public void ObserverCannotMutateTheBatchBetweenRetryAttempts()
        {
            BatchRecordingFlakyTransport transport =
                new BatchRecordingFlakyTransport(failuresBeforeSuccess: 1);
            TrackingSystem tracker = NewTracker(transport, new CastMutatingObserver());
            Assert.IsTrue(tracker.SendEvent("survives_observer_cast"));

            tracker.Flush();

            Assert.AreEqual(2, transport.Attempts.Count);
            Assert.AreEqual(1, transport.Attempts[0].Count);
            Assert.AreEqual(1, transport.Attempts[1].Count,
                "the observer only receives a cast-proof view of the private retry batch");
            Assert.AreEqual("survives_observer_cast", transport.Attempts[1][0].Name);
            tracker.Dispose();
        }

        [Test]
        public void ObserverCannotEmptyTheBatchBeforeDeadLetterCommit()
        {
            TrackingSystem tracker = NewTracker(
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new CastMutatingObserver(),
                maxRetryAttempts: 1);
            Assert.IsTrue(tracker.SendEvent("survives_give_up_observer_cast"));

            tracker.Flush();

            Assert.AreEqual(1, tracker.DeadLetter.Count);
            Assert.AreEqual(
                "survives_give_up_observer_cast",
                tracker.DeadLetter.Snapshot()[0].Name);
            tracker.Dispose();
        }

        [Test]
        public void TransportCannotCastAndEmptyTheSdkOwnedBatch()
        {
            CastMutatingTransport transport = new CastMutatingTransport();
            TrackingSystem tracker = NewTracker(transport, observer: null);
            Assert.IsTrue(tracker.SendEvent("survives_transport_cast"));

            tracker.Flush();

            Assert.AreEqual(1, transport.CountAfterAttemptedMutation);
            Assert.AreEqual(1, tracker.Metrics.Sent);
            tracker.Dispose();
        }

        [Test]
        public void DeadLetterSinkCannotCastAndEmptyTheSdkOwnedBatch()
        {
            CastMutatingDeadLetterSink deadLetter = new CastMutatingDeadLetterSink();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { MaxRetryAttempts = 1 },
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                deadLetter: deadLetter);
            Assert.IsTrue(tracker.SendEvent("survives_sink_cast"));

            tracker.Flush();

            Assert.AreEqual(1, deadLetter.Count);
            Assert.AreEqual("survives_sink_cast", deadLetter.Snapshot()[0].Name);
            tracker.Dispose();
        }

        [Test]
        public void CallbackScope_IsOwnerScoped_AndFlowsToSynchronouslyWaitedWork()
        {
            ActionObserver innerA = new ActionObserver();
            SafeTrackingObserver observerA =
                new SafeTrackingObserver(innerA, NullTrackingLogger.Instance);
            SafeTrackingObserver observerB =
                new SafeTrackingObserver(new ActionObserver(), NullTrackingLogger.Instance);
            bool childSawExpectedScope = false;
            innerA.Delivered = () =>
            {
                Assert.IsTrue(observerA.IsInsideCallback);
                Assert.IsFalse(observerB.IsInsideCallback,
                    "one tracker's callback must not alter another tracker's lifecycle decisions");
                childSawExpectedScope = Task.Run(
                    () => observerA.IsInsideCallback && !observerB.IsInsideCallback).GetAwaiter().GetResult();
            };

            observerA.OnBatchDelivered(Array.Empty<TrackingEvent>(), 1);

            Assert.IsTrue(childSawExpectedScope,
                "synchronously waited work belongs to the callback's execution context");
            Assert.IsFalse(observerA.IsInsideCallback);
            Assert.IsFalse(observerB.IsInsideCallback);
        }

        [Test]
        public void CallbackScope_BecomesInactiveForDetachedWorkAfterCallbackReturns()
        {
            ActionObserver inner = new ActionObserver();
            SafeTrackingObserver observer =
                new SafeTrackingObserver(inner, NullTrackingLogger.Instance);
            ManualResetEventSlim childStarted = new ManualResetEventSlim(false);
            ManualResetEventSlim releaseChild = new ManualResetEventSlim(false);
            Task<bool> detachedScope = null;
            inner.Delivered = () =>
            {
                detachedScope = Task.Run(() =>
                {
                    childStarted.Set();
                    Assert.IsTrue(releaseChild.Wait(TimeSpan.FromSeconds(2)));
                    return observer.IsInsideCallback;
                });
                Assert.IsTrue(childStarted.Wait(TimeSpan.FromSeconds(2)));
            };

            observer.OnBatchDelivered(Array.Empty<TrackingEvent>(), 1);
            releaseChild.Set();

            Assert.IsFalse(detachedScope.GetAwaiter().GetResult(),
                "a detached continuation must not retain lifecycle re-entry privileges");
        }

        [Test]
        public void DeadLetterWarning_CarriesStructuredContext()
        {
            ContextRecordingLogger logger = new ContextRecordingLogger();
            TrackingSystem tracker = NewTracker(
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                observer: null, maxRetryAttempts: 1, logger: logger);

            tracker.SendEvent("a");
            tracker.Flush();

            (string message, IReadOnlyDictionary<string, object> context) entry =
                logger.Structured.Find(e => e.message.Contains("dead-lettered"));
            Assert.IsNotNull(entry.context, "the dead-letter warning carries machine-readable context");
            Assert.AreEqual(1, entry.context["count"]);
            Assert.AreEqual(1, entry.context["attempts"]);
        }

        [Test]
        public void PlainLoggers_ReceiveStructuredMessages_ViaTheDefaultOverload()
        {
            // A host logger that only implements the 2-arg overload must still see the message text.
            List<string> messages = new List<string>();
            ITrackingLogger plain = new PlainLogger(messages);
            plain.Log(TrackingLogLevel.Warning, "hello", new Dictionary<string, object> { ["k"] = 1 });

            Assert.AreEqual(1, messages.Count, "the default interface method forwards to the plain overload");
            Assert.AreEqual("hello", messages[0]);
        }

        private sealed class PlainLogger : ITrackingLogger
        {
            private readonly List<string> m_messages;

            public PlainLogger(List<string> messages)
            {
                m_messages = messages;
            }

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
                => m_messages.Add(message);
        }
    }
}
