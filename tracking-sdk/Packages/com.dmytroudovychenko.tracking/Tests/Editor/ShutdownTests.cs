using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class ShutdownTests
    {
        private sealed class BlockingSaveEventStore : IEventStore
        {
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();

            public readonly ManualResetEventSlim SaveEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim ReleaseSave = new ManualResetEventSlim(false);
            public bool BlockSave { get; set; }

            public void Save(IReadOnlyList<TrackingEvent> events)
            {
                if (BlockSave)
                {
                    SaveEntered.Set();
                    Assert.IsTrue(ReleaseSave.Wait(TimeSpan.FromSeconds(5)),
                        "the test must release the final checkpoint");
                }
                m_inner.Save(events);
            }

            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();
            public void Clear() => m_inner.Clear();
        }

        private sealed class BlockingDeadLetterSink : IDeadLetterSink
        {
            private readonly List<TrackingEvent> m_events = new List<TrackingEvent>();

            public readonly ManualResetEventSlim WriteEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim ReleaseWrite = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim WriteCompleted = new ManualResetEventSlim(false);
            public bool BlockWrite { get; set; }

            public int Count
            {
                get { lock (m_events) { return m_events.Count; } }
            }

            public void DeadLetter(IReadOnlyList<TrackingEvent> events)
            {
                if (BlockWrite)
                {
                    WriteEntered.Set();
                    Assert.IsTrue(ReleaseWrite.Wait(TimeSpan.FromSeconds(5)),
                        "the test must release the terminal write");
                }
                lock (m_events)
                {
                    for (int i = 0; i < events.Count; i++)
                    {
                        m_events.Add(events[i]);
                    }
                }
                WriteCompleted.Set();
            }

            public IReadOnlyList<TrackingEvent> Snapshot()
            {
                lock (m_events) { return new List<TrackingEvent>(m_events); }
            }

            public void Clear()
            {
                lock (m_events) { m_events.Clear(); }
            }
        }

        private sealed class ActionObserver : ITrackingObserver
        {
            public Action Delivered { get; set; }
            public int DeadLetteredCount { get; private set; }

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) => Delivered?.Invoke();
            public void OnBatchAttemptFailed(
                IReadOnlyList<TrackingEvent> events,
                int attempt,
                TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) => DeadLetteredCount++;
        }

        private sealed class GatedDisableObserver : ITrackingObserver
        {
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim DisableReturned = new ManualResetEventSlim(false);
            public Action Disable { get; set; }

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts)
            {
                Entered.Set();
                Assert.IsTrue(Release.Wait(TimeSpan.FromSeconds(5)),
                    "the test must release the observer");
                Disable?.Invoke();
                DisableReturned.Set();
            }

            public void OnBatchAttemptFailed(
                IReadOnlyList<TrackingEvent> events,
                int attempt,
                TransportSendResult result) { }
            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
        }

        private sealed class ThrowingCancellationTransport : ITransport
        {
            private readonly TaskCompletionSource<TransportSendOutcome> m_never =
                new TaskCompletionSource<TransportSendOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int m_calls;

            public readonly ManualResetEventSlim FirstSendEntered = new ManualResetEventSlim(false);
            public int Calls => Volatile.Read(ref m_calls);

            public Task<TransportSendOutcome> SendAsync(
                IReadOnlyList<TrackingEvent> batch,
                CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref m_calls) == 1)
                {
                    cancellationToken.Register(
                        () => throw new InvalidOperationException("simulated transport cancellation callback failure"));
                    FirstSendEntered.Set();
                    return m_never.Task;
                }
                return Task.FromResult(TransportSendOutcome.DeliveredWithoutAcknowledgement);
            }
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenDisposedWhileOffline_NeverHangs()
        {
            FakeConnectivity connectivity = new FakeConnectivity { IsOnline = false };
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,                    // real worker: only the shutdown path can fail the awaiter
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                connectivity: connectivity);

            Task<bool> pending = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            Assert.IsFalse(pending.IsCompleted, "offline: nothing delivered yet");

            tracker.Dispose(); // final drain can't send while offline -> it must fail the awaiter, not strand it

            Assert.IsTrue(pending.Wait(TimeSpan.FromSeconds(5)), "the awaiter must complete on dispose, never hang");
            Assert.IsFalse(pending.GetAwaiter().GetResult(), "undeliverable-at-shutdown resolves false");
        }

        [Test]
        public void Dispose_DrainsAnOnlineQueuedTail_WithinShutdownBudget()
        {
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig
                {
                    BatchSize = 100,
                    FlushInterval = TimeSpan.FromHours(1),
                    ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
                },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);
            Task<bool> pending = tracker.SendEventAsync("shutdown_tail");
            Assert.IsFalse(pending.IsCompleted,
                "the event stays below both normal flush thresholds before shutdown");

            tracker.Dispose();

            Assert.IsTrue(pending.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsTrue(pending.GetAwaiter().GetResult(),
                "ordinary shutdown cancellation must not suppress the bounded final drain");
            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual("shutdown_tail", transport.Events[0].Name);
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenDisposedBeforeWorkerStarted_NeverHangs()
        {
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,                   // worker never runs -> only Dispose can fail the awaiter
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            Task<bool> pending = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            Assert.IsFalse(pending.IsCompleted, "not flushed: nothing delivered yet");

            tracker.Dispose(); // never-started dispatcher must still fail buffered awaiters, not strand them

            Assert.IsTrue(pending.IsCompleted, "Dispose completes the awaiter even when the worker never started");
            Assert.IsFalse(pending.GetAwaiter().GetResult(), "undelivered-at-dispose resolves false");
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenTransportHangsThroughDispose_NeverStrands()
        {
            HangingTransport transport = new HangingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1, ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100) },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,                    // real worker so a batch reaches the (hanging) transport
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            Task<bool> pending = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            Assert.IsTrue(transport.Entered.Wait(TimeSpan.FromSeconds(2)),
                "the worker should dequeue the batch and enter the transport send");
            Assert.IsFalse(pending.IsCompleted, "the hanging send leaves the awaiter pending");

            tracker.Dispose(); // worker stuck in transport.SendAsync past the drain budget -> the in-flight awaiter must still fail

            Assert.IsTrue(pending.Wait(TimeSpan.FromSeconds(5)),
                "an in-flight batch at dispose must complete its awaiter, never strand it");
            Assert.IsFalse(pending.GetAwaiter().GetResult(), "an undeliverable in-flight batch resolves false");
        }

        [Test]
        public void SendEventAsync_BothResolve_WhenWorkerAndFlushAsyncRaceOnDequeue()
        {
            GatedTransport transport = new GatedTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1, ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100) },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,                    // real worker so it genuinely races an external FlushAsync
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            Task<bool> first = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "1" });
            Assert.IsTrue(transport.FirstCallEntered.Wait(TimeSpan.FromSeconds(2)),
                "the worker should dequeue and enter the transport send for the first batch");

            // Race an external FlushAsync against the worker's in-flight batch: it blocks behind the held
            // send gate while the second event remains queued, and both awaiters must still be resolved.
            Task<bool> second = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "2" });
            Task flush = tracker.FlushAsync();
            Assert.IsFalse(flush.IsCompleted, "FlushAsync should be blocked behind the send gate the worker holds");
            Assert.IsFalse(first.IsCompleted, "the first batch is still genuinely in-flight inside the transport");

            tracker.Dispose(); // cancels the abandoned first attempt, then final-drains the online queued tail

            Assert.IsTrue(second.Wait(TimeSpan.FromSeconds(5)),
                "the second (queued-behind-the-gate) batch must resolve, never hang");
            Assert.IsTrue(second.GetAwaiter().GetResult(),
                "the bounded final drain delivers the online queued tail at shutdown");

            Assert.IsTrue(first.Wait(TimeSpan.FromSeconds(2)),
                "the truly in-flight first batch must also be force-failed by Dispose, not stranded by a "
                + "single active-batch tracker overwritten by the racing FlushAsync dequeue");
            Assert.IsFalse(first.GetAwaiter().GetResult());

            transport.ReleaseFirstCall.Set(); // let the background worker task finish so it doesn't leak
        }

        [Test]
        public void FlushAsync_Completes_AtDispose_WhenACustomTransportIgnoresCancellation()
        {
            GatedTransport transport = new GatedTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1, ShutdownDrainTimeout = TimeSpan.FromMilliseconds(100) },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,                    // real worker wedges inside the transport holding the send gate
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            Task<bool> first = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "1" });
            Assert.IsTrue(transport.FirstCallEntered.Wait(TimeSpan.FromSeconds(2)),
                "the worker should dequeue and wedge inside the transport");

            Task<bool> second = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "2" });
            Task flush = tracker.FlushAsync();
            Assert.IsFalse(flush.IsCompleted, "flush is blocked behind the send gate the wedged worker holds");

            tracker.Dispose();

            Assert.IsTrue(flush.Wait(TimeSpan.FromSeconds(5)),
                "FlushAsync must complete at Dispose — a wedged custom transport cannot hang the caller forever");
            Assert.IsTrue(first.Wait(TimeSpan.FromSeconds(2)) && second.Wait(TimeSpan.FromSeconds(2)),
                "both awaiters resolve too");
            transport.ReleaseFirstCall.Set(); // let the abandoned transport call finish so nothing leaks
        }

        [Test]
        public void Dispose_IsIdempotent_ASecondCallIsANoOp()
        {
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            tracker.Dispose();
            Assert.IsFalse(tracker.IsEnabled, "a disposed tracker cannot report that it accepts events");
            Assert.DoesNotThrow(() => tracker.Dispose(), "double-dispose (quit hook + manual) must be safe");
        }

        [Test]
        public void ConcurrentDispose_WaitsUntilTheOwningTeardownCompletes()
        {
            BlockingSaveEventStore store = new BlockingSaveEventStore();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);
            tracker.SendEvent("persist_before_shutdown");
            store.BlockSave = true;

            Task firstDispose = Task.Run(tracker.Dispose);
            Assert.IsTrue(store.SaveEntered.Wait(TimeSpan.FromSeconds(2)),
                "the owning Dispose must reach its final checkpoint");
            Task secondDispose = Task.Run(tracker.Dispose);
            try
            {
                Assert.IsFalse(secondDispose.Wait(TimeSpan.FromMilliseconds(100)),
                    "a concurrent Dispose must not return while final persistence is still blocked");
            }
            finally
            {
                store.ReleaseSave.Set();
            }

            Assert.IsTrue(firstDispose.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(secondDispose.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(1, store.Load().Count);
        }

        [Test]
        public void ObserverCanDisposeItsOwnDeliveryWithoutWaitingForTheWorkerTimeout()
        {
            ActionObserver observer = new ActionObserver();
            ManualResetEventSlim disposeReturned = new ManualResetEventSlim(false);
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig
                {
                    BatchSize = 1,
                    ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
                },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                logger: NullTrackingLogger.Instance,
                observer: observer);
            observer.Delivered = () =>
            {
                tracker.Dispose();
                disposeReturned.Set();
            };

            Task<bool> pending = tracker.SendEventAsync("observer_disposes");

            Assert.IsTrue(disposeReturned.Wait(TimeSpan.FromMilliseconds(500)),
                "observer re-entry must not make Dispose wait for the worker executing that observer");
            Assert.IsTrue(pending.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsFalse(pending.GetAwaiter().GetResult(),
                "Dispose resolves its still-active delivery awaiter false");
        }

        [Test]
        public void ObserverOptOut_DoesNotCycleWithAConcurrentDispose()
        {
            BlockingSaveEventStore store = new BlockingSaveEventStore { BlockSave = true };
            GatedDisableObserver observer = new GatedDisableObserver();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig
                {
                    BatchSize = 1,
                    ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
                },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                store: store,
                logger: NullTrackingLogger.Instance,
                observer: observer);
            observer.Disable = () =>
            {
                tracker.Dispose();
                tracker.SetEnabled(false);
            };
            tracker.SendEvent("observer_opt_out");
            Assert.IsTrue(observer.Entered.Wait(TimeSpan.FromSeconds(2)));

            Task dispose = Task.Run(tracker.Dispose);
            Assert.IsTrue(store.SaveEntered.Wait(TimeSpan.FromSeconds(2)),
                "Dispose must own the final checkpoint before the observer re-enters opt-out");
            store.ReleaseSave.Set();
            observer.Release.Set();

            Assert.IsTrue(observer.DisableReturned.Wait(TimeSpan.FromMilliseconds(500)),
                "the observer must defer the purge to Dispose instead of waiting for its own worker");
            Assert.IsTrue(dispose.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, store.Load().Count,
                "the deferred privacy purge runs after the final checkpoint and erases it");
        }

        [Test]
        public void ObserverOptOutDuringDispose_ImmediatelyStopsTheQueuedTail()
        {
            BlockingSaveEventStore store = new BlockingSaveEventStore { BlockSave = true };
            GatedDisableObserver observer = new GatedDisableObserver();
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig
                {
                    BatchSize = 1,
                    ShutdownDrainTimeout = TimeSpan.FromSeconds(2),
                },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                store: store,
                logger: NullTrackingLogger.Instance,
                observer: observer);
            observer.Disable = () => tracker.SetEnabled(false);
            Task<bool> first = tracker.SendEventAsync("observer_batch");
            Assert.IsTrue(observer.Entered.Wait(TimeSpan.FromSeconds(2)));
            Task<bool> sensitiveTail = tracker.SendEventAsync("must_not_send_after_opt_out");

            Task dispose = Task.Run(tracker.Dispose);
            Assert.IsTrue(store.SaveEntered.Wait(TimeSpan.FromSeconds(2)),
                "the owning Dispose is in progress before the observer withdraws consent");
            observer.Release.Set();
            try
            {
                Assert.IsTrue(observer.DisableReturned.Wait(TimeSpan.FromMilliseconds(500)),
                    "observer opt-out cannot wait for the worker that is executing it");
                Assert.AreEqual(1, transport.Events.Count,
                    "returning from opt-out must immediately pause both normal and shutdown delivery");
            }
            finally
            {
                store.ReleaseSave.Set();
            }

            Assert.IsTrue(dispose.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(first.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsTrue(sensitiveTail.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsFalse(sensitiveTail.GetAwaiter().GetResult());
            Assert.AreEqual(1, transport.Events.Count);
            Assert.AreEqual(0, store.Load().Count,
                "the deferred destructive clear still runs after the final checkpoint");
        }

        [Test]
        public void ThrowingTransportCancellationCallback_DoesNotPoisonReenabledDelivery()
        {
            ThrowingCancellationTransport transport = new ThrowingCancellationTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                logger: NullTrackingLogger.Instance);
            Task<bool> cancelled = tracker.SendEventAsync("cancel_callback_throws");
            Assert.IsTrue(transport.FirstSendEntered.Wait(TimeSpan.FromSeconds(2)));

            tracker.SetEnabled(false);

            Assert.IsTrue(cancelled.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsFalse(cancelled.GetAwaiter().GetResult());
            tracker.SetEnabled(true);
            Task<bool> delivered = tracker.SendEventAsync("after_reenable");
            tracker.Flush();

            Assert.IsTrue(delivered.GetAwaiter().GetResult(),
                "CancelInFlight must replace the poisoned token source before re-enable");
            Assert.GreaterOrEqual(transport.Calls, 2);
            tracker.Dispose();
        }

        [Test]
        public void DisposeCancellation_DoesNotPrivacyClearACompletedDeadLetterWrite()
        {
            BlockingDeadLetterSink deadLetter = new BlockingDeadLetterSink();
            ActionObserver observer = new ActionObserver();
            deadLetter.DeadLetter(new[] { TestEvents.Event("older_dead_letter") });
            deadLetter.BlockWrite = true;
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig
                {
                    BatchSize = 1,
                    MaxRetryAttempts = 1,
                    ShutdownDrainTimeout = TimeSpan.FromMilliseconds(50),
                },
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                deadLetter: deadLetter,
                observer: observer);
            Assert.IsTrue(tracker.SendEvent("terminal_during_dispose"));

            Task flush = Task.Run(tracker.Flush);
            Assert.IsTrue(deadLetter.WriteEntered.Wait(TimeSpan.FromSeconds(2)),
                "the explicit flush must reach the synchronous custom sink");

            tracker.Dispose();
            deadLetter.ReleaseWrite.Set();

            Assert.IsTrue(deadLetter.WriteCompleted.Wait(TimeSpan.FromSeconds(2)));
            Assert.IsTrue(flush.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(2, deadLetter.Count,
                "shutdown cancellation is not an opt-out and must not clear older or newly committed DLQ data");
            Assert.AreEqual(1, tracker.Metrics.DeadLettered,
                "a physically committed dead letter remains observable despite shutdown cancellation");
            Assert.AreEqual(1, observer.DeadLetteredCount);
        }

        [Test]
        public void Dispose_WithExtremeShutdownDrainTimeout_ReturnsWithoutThrowing()
        {
            // TimeSpan.MaxValue used to overflow the millisecond conversions (negative wait / CTS ctor throw).
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { ShutdownDrainTimeout = TimeSpan.MaxValue },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            tracker.SendEvent("a");
            Assert.DoesNotThrow(() => tracker.Dispose());
        }

        [Test]
        public void Enqueue_ReturnsAccepted_WhenDisposePersistsItBeforeDispatcherSignal()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);
            MethodInfo enqueue = typeof(TrackingSystem).GetMethod(
                "Enqueue", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(enqueue, "the regression pins the queue-acceptance boundary inside Enqueue");

            // The callback disposes after queue acceptance but before Signal, pinning the losing side of
            // the enqueue/Dispose race while Dispose durably snapshots the accepted event.
            bool accepted = (bool)enqueue.Invoke(
                tracker,
                new object[] { TestEvents.Event("accepted_before_dispose"), null, 0L, (Action)tracker.Dispose });

            Assert.IsTrue(accepted,
                "queue acceptance is the linearization point; a later failed wake signal cannot change it to false");
            Assert.AreEqual(1, store.Load().Count,
                "Dispose durably snapshotted the accepted event for delivery after restart");
            tracker.Dispose();
        }

        // A transport that ignores cancellation and outlasts the shutdown drain budget, then completes — a
        // misbehaving custom transport, without leaking the worker for the rest of the suite.
        private sealed class HangingTransport : ITransport
        {
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);

            public async Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
            {
                Entered.Set();
                await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                return TransportSendOutcome.DeliveredWithoutAcknowledgement;
            }
        }

        // First send blocks until the test releases it (simulates a transport ignoring cancellation while
        // genuinely in-flight); any later send just returns immediately.
        private sealed class GatedTransport : ITransport
        {
            public readonly ManualResetEventSlim FirstCallEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim ReleaseFirstCall = new ManualResetEventSlim(false);
            private int m_callCount;

            public async Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref m_callCount) == 1)
                {
                    FirstCallEntered.Set();
                    await Task.Run(() => ReleaseFirstCall.Wait()).ConfigureAwait(false);
                    return TransportSendOutcome.DeliveredWithoutAcknowledgement;
                }
                return TransportSendOutcome.DeliveredWithoutAcknowledgement;
            }
        }
    }
}
