using System;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class ConnectivityTests
    {
        [Test]
        public void UnityConnectivity_IsOnline_DoesNotThrow_FromWorkerThread()
        {
            // Snapshot is taken on the main (test) thread; the worker must only read the cached value.
            UnityConnectivity connectivity = new UnityConnectivity();
            Exception captured = null;
            Task.Run(() =>
            {
                try
                {
                    bool unused = connectivity.IsOnline;
                }
                catch (Exception e)
                {
                    captured = e;
                }
            }).GetAwaiter().GetResult();
            Assert.IsNull(captured, "IsOnline must read a cached snapshot, not a main-thread-only Unity API");
        }

        [Test]
        public void ThrowingConnectivity_DoesNotKillTheWorker_DeliveryRecovers()
        {
            // The first IsOnline reads throw (a broken custom seam); the worker must survive and deliver
            // once the seam behaves.
            ThrowingThenOnlineConnectivity connectivity = new ThrowingThenOnlineConnectivity(throwCount: 2);
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: true,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                connectivity: connectivity);

            Task<bool> delivered = tracker.SendEventAsync("evt", new System.Collections.Generic.Dictionary<string, object> { ["k"] = "v" });

            Assert.IsTrue(delivered.Wait(TimeSpan.FromSeconds(5)),
                "the worker survived the throwing seam and still delivered");
            Assert.IsTrue(delivered.GetAwaiter().GetResult());
            tracker.Dispose();
        }

        private sealed class ThrowingThenOnlineConnectivity : IConnectivity
        {
            private readonly int m_throwCount;
            private int m_calls;

            public ThrowingThenOnlineConnectivity(int throwCount) => m_throwCount = throwCount;

            public bool IsOnline
            {
                get
                {
                    if (System.Threading.Interlocked.Increment(ref m_calls) <= m_throwCount)
                    {
                        throw new InvalidOperationException("broken connectivity seam");
                    }
                    return true;
                }
            }
        }

        [Test]
        public void Events_AreHeld_WhileOffline_AndDelivered_WhenBackOnline()
        {
            FakeConnectivity connectivity = new FakeConnectivity { IsOnline = false };
            RecordingTransport transport = new RecordingTransport();
            FakeClock clock = new FakeClock(TestEvents.T0);
            TrackingConfig config = new TrackingConfig { BatchSize = 10, FlushInterval = TimeSpan.FromSeconds(1) };
            EventQueue queue = new EventQueue(TestConstants.DEFAULT_QUEUE_CAPACITY, config.OverflowPolicy);
            EventDispatcher dispatcher = new EventDispatcher(queue, transport, clock, config, connectivity: connectivity);

            for (int i = 0; i < 3; i++)
            {
                queue.TryEnqueue(new QueuedEvent { Event = TestEvents.Message("m" + i, clock.UtcNow) }, out _);
            }

            dispatcher.DrainAsync().GetAwaiter().GetResult();
            Assert.AreEqual(0, transport.Events.Count, "nothing sent while offline");
            Assert.AreEqual(3, queue.Count, "events remain buffered");

            connectivity.IsOnline = true;
            dispatcher.DrainAsync().GetAwaiter().GetResult();
            Assert.AreEqual(3, transport.Events.Count, "flushed once back online");
        }
    }
}
