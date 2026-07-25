using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the cooperative (threadless) dispatch mode used on WebGL: no worker task runs; delivery is
    /// pumped via <see cref="EventDispatcher.TickFromMainThread"/> and retry backoff completes through a
    /// <see cref="FrameDelayer"/> tick instead of a timer — the exact seams the WebGL wiring relies on.
    /// </summary>
    public class CooperativeDispatchTests
    {
        private static QueuedEvent Queued(string message, TaskCompletionSource<bool> completion = null)
            => new QueuedEvent { Event = TestEvents.Message(message), Completion = completion };

        private static EventDispatcher CreateCooperative(
            out EventQueue queue, out RecordingTransport transport, FakeClock clock,
            IDelayer delayer = null, IConnectivity connectivity = null, TrackingConfig config = null)
        {
            config = config ?? new TrackingConfig { BatchSize = 1 };
            queue = new EventQueue(config.MaxQueueCapacity, config.OverflowPolicy);
            transport = new RecordingTransport();
            return new EventDispatcher(
                queue, transport, clock, config,
                delayer: delayer, connectivity: connectivity, logger: NullTrackingLogger.Instance,
                cooperative: true);
        }

        [Test]
        public void CooperativeStart_DeliversOnlyWhenTicked_NeverViaWorker()
        {
            FakeClock clock = new FakeClock(TestEvents.T0);
            EventDispatcher dispatcher = CreateCooperative(out EventQueue queue, out RecordingTransport transport, clock);
            dispatcher.Start();
            queue.TryEnqueue(Queued("a"), out QueuedEvent _);

            Assert.AreEqual(0, transport.Events.Count, "cooperative mode starts no worker — nothing sends before a tick");

            dispatcher.TickFromMainThread();

            Assert.AreEqual(1, transport.Events.Count, "one tick pumps the due batch");
            dispatcher.Dispose();
        }

        [Test]
        public void Tick_BeforeStart_IsNoOp()
        {
            FakeClock clock = new FakeClock(TestEvents.T0);
            EventDispatcher dispatcher = CreateCooperative(out EventQueue queue, out RecordingTransport transport, clock);
            queue.TryEnqueue(Queued("a"), out QueuedEvent _);

            dispatcher.TickFromMainThread();

            Assert.AreEqual(0, transport.Events.Count, "not started => the pump must not run");
            dispatcher.Dispose();
        }

        [Test]
        public void Tick_HoldsWhileOffline_DeliversOnceOnline()
        {
            FakeClock clock = new FakeClock(TestEvents.T0);
            FakeConnectivity connectivity = new FakeConnectivity { IsOnline = false };
            EventDispatcher dispatcher = CreateCooperative(
                out EventQueue queue, out RecordingTransport transport, clock, connectivity: connectivity);
            dispatcher.Start();
            queue.TryEnqueue(Queued("a"), out QueuedEvent _);

            dispatcher.TickFromMainThread();
            Assert.AreEqual(0, transport.Events.Count, "offline => the tick holds the buffer");

            connectivity.IsOnline = true;
            dispatcher.TickFromMainThread();
            Assert.AreEqual(1, transport.Events.Count, "back online => the next tick flushes");
            dispatcher.Dispose();
        }

        [Test]
        public void RetryBackoff_CompletesAcrossTicks_ViaFrameDelayer()
        {
            // Run without a captured sync context so the suspended pump resumes inline on the tick — a plain
            // [Test] can then assert synchronously. (In production the Unity context pumps these resumes.)
            SynchronizationContext original = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                FakeClock clock = new FakeClock(TestEvents.T0);
                FrameDelayer frameDelayer = new FrameDelayer(clock);
                TrackingConfig config = new TrackingConfig
                {
                    BatchSize = 1,
                    MaxRetryAttempts = 2,
                    InitialRetryDelay = TimeSpan.FromSeconds(1),
                    MaxRetryDelay = TimeSpan.FromSeconds(1),
                };
                EventDispatcher dispatcher = CreateCooperative(
                    out EventQueue queue, out RecordingTransport transport, clock, delayer: frameDelayer, config: config);
                dispatcher.Start();
                transport.NextResult = TransportSendResult.TransientFailure;
                TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                queue.TryEnqueue(Queued("retry-me", completion), out QueuedEvent _);

                dispatcher.TickFromMainThread(); // attempt 1 fails; the pump is now suspended in frame-based backoff
                Assert.AreEqual(1, transport.SendCount);
                Assert.IsFalse(completion.Task.IsCompleted, "still mid-backoff");

                transport.NextResult = TransportSendResult.Delivered;
                clock.Advance(config.MaxRetryDelay); // past any jittered delay (delay <= MaxRetryDelay)
                frameDelayer.Tick();                 // the next frame releases the backoff; the retry resumes

                Assert.AreEqual(2, transport.SendCount, "attempt 2 ran without any timer or worker thread");
                Assert.IsTrue(completion.Task.GetAwaiter().GetResult(), "delivered on the retry");
                dispatcher.Dispose();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        [Test]
        public void Dispose_Cooperative_FailsPendingAwaiters()
        {
            FakeClock clock = new FakeClock(TestEvents.T0);
            EventDispatcher dispatcher = CreateCooperative(
                out EventQueue queue, out RecordingTransport _, clock,
                connectivity: new FakeConnectivity { IsOnline = false });
            dispatcher.Start();
            TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.TryEnqueue(Queued("stuck", completion), out QueuedEvent _);

            dispatcher.Dispose();

            Assert.IsTrue(completion.Task.IsCompleted, "no awaiter may hang across a cooperative Dispose");
            Assert.IsFalse(completion.Task.GetAwaiter().GetResult());
        }
    }

    /// <summary>Covers <see cref="FrameDelayer"/> itself: tick-driven completion, cancellation, zero waits.</summary>
    public class FrameDelayerTests
    {
        [Test]
        public void Wait_CompletesOnlyOnceTheDeadlinePasses()
        {
            FakeClock clock = new FakeClock(TestEvents.T0);
            FrameDelayer delayer = new FrameDelayer(clock);

            Task wait = delayer.DelayAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            delayer.Tick();
            Assert.IsFalse(wait.IsCompleted, "deadline not reached — the tick must not complete it");

            clock.Advance(TimeSpan.FromSeconds(5));
            delayer.Tick();
            Assert.IsTrue(wait.IsCompletedSuccessfully);
        }

        [Test]
        public void Wait_ZeroOrNegativeDuration_CompletesImmediately()
        {
            FrameDelayer delayer = new FrameDelayer(new FakeClock(TestEvents.T0));
            Assert.IsTrue(delayer.DelayAsync(TimeSpan.Zero, CancellationToken.None).IsCompletedSuccessfully);
            Assert.IsTrue(delayer.DelayAsync(TimeSpan.FromSeconds(-1), CancellationToken.None).IsCompletedSuccessfully);
        }

        [Test]
        public void Wait_CancelledToken_CancelsWithoutATick()
        {
            FrameDelayer delayer = new FrameDelayer(new FakeClock(TestEvents.T0));
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                Task wait = delayer.DelayAsync(TimeSpan.FromSeconds(5), cts.Token);
                cts.Cancel();
                Assert.IsTrue(wait.IsCanceled, "cancellation must release the wait even if no frame ever ticks");
            }
        }
    }
}
