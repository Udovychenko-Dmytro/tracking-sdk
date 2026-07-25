using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the explicit facade lifecycle state (<see cref="Tracker.State"/>):
    /// Uninitialized → Live / Buffering → Live / back to Uninitialized on Dispose.
    /// </summary>
    public class TrackerStateTests
    {
        [TearDown]
        public void TearDown() => Tracker.Dispose();

        private static TrackingSystem NewInstance()
        {
            return new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance);
        }

        [Test]
        public void Uninitialized_BeforeInit_AndAfterDispose()
        {
            Assert.AreEqual(TrackerState.Uninitialized, Tracker.State);

            Tracker.Init(NewInstance(), attachLifecycle: false);
            Assert.AreEqual(TrackerState.Live, Tracker.State, "a plain Init adopts straight to Live");

            Tracker.Dispose();
            Assert.AreEqual(TrackerState.Uninitialized, Tracker.State, "Dispose returns the facade to Uninitialized");
        }

        [Test]
        public void Buffering_WhileTheProbeLoopPends_ThenLive_OnReachability()
        {
            // Run without a captured sync context (see InitWhenOnlineTests.LaterInit_SupersedesPendingWait):
            // the probe loop's continuations then resume inline/on the pool, never behind the blocked runner.
            SynchronizationContext original = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                FakeConnectivityProbe probe = new FakeConnectivityProbe { BecomesReachableAtCall = 2 };
                FakeClock clock = new FakeClock(TestEvents.T0);

                Task loop = Tracker.StartBufferingInitCore(
                    "state-user", TestConstants.FAKE_ENDPOINT_TRACK, TrackingLogLevel.Error,
                    retryInterval: TimeSpan.FromMilliseconds(1), timeout: Timeout.InfiniteTimeSpan,
                    cancellationToken: CancellationToken.None, apiKey: null, encryptionKey: null,
                    probe: probe, delayer: new ClockAdvancingDelayer(clock), clock: clock);

                // The tracker is adopted synchronously (buffering) before the loop task is returned.
                Assert.IsTrue(Tracker.IsInitialized);

                loop.GetAwaiter().GetResult();

                Assert.AreEqual(TrackerState.Live, Tracker.State, "reachability promotes Buffering to Live");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        [Test]
        public void Buffering_IsReported_WhileThePendingProbeWaits()
        {
            SynchronizationContext original = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                FakeConnectivityProbe probe = new FakeConnectivityProbe { Reachable = false };
                FakeClock clock = new FakeClock(TestEvents.T0);
                Task loop = Tracker.StartBufferingInitCore(
                    "state-user", TestConstants.FAKE_ENDPOINT_TRACK, TrackingLogLevel.Error,
                    retryInterval: TimeSpan.FromMilliseconds(1), timeout: Timeout.InfiniteTimeSpan,
                    cancellationToken: CancellationToken.None, apiKey: null, encryptionKey: null,
                    probe: probe, delayer: new PendUntilCancelledDelayer(), clock: clock);

                Assert.AreEqual(TrackerState.Buffering, Tracker.State, "a pending InitWhenOnline reports Buffering");

                // End the wait from the main thread (like production teardown): Dispose detaches +
                // cancels the loop; its pool-side give-up then no-ops (the tracker is no longer current).
                Tracker.Dispose();
                loop.GetAwaiter().GetResult();
                Assert.AreEqual(TrackerState.Uninitialized, Tracker.State, "Dispose returns to Uninitialized");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }
    }
}
