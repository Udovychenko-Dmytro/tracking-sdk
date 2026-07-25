using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers <see cref="Tracker.InitWhenOnline"/>: the tracker comes up immediately behind a
    /// <see cref="DeferredConnectivity"/> gate and <b>buffers</b> events; the internal
    /// <c>BufferingProbeLoopAsync</c> core (driven here with a fake probe/delayer/clock) then either opens
    /// the gate and flushes when the server becomes reachable, or — at the wall-clock deadline / on cancel —
    /// persists the buffer and tears down. <c>TearDown</c> disposes the facade so static state can't leak.
    /// </summary>
    public class InitWhenOnlineTests
    {
        private static readonly TimeSpan INTERVAL = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan TIMEOUT = TimeSpan.FromSeconds(60);

        [TearDown]
        public void TearDown() => Tracker.Dispose();

        // Builds + adopts a deterministic buffering tracker (no worker, no network): events accumulate while the
        // deferred gate reports offline, and flush once it is released.
        private static TrackingSystem AdoptBuffering(out DeferredConnectivity deferred, out RecordingTransport transport)
        {
            deferred = new DeferredConnectivity(new FakeConnectivity { IsOnline = true });
            transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { UserId = "u", Endpoint = TrackingConfig.HTTP_TEST_ENDPOINT, TransportMode = TransportMode.Http },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance,
                connectivity: deferred);
            Tracker.Init(tracker, attachLifecycle: false);
            return tracker;
        }

        [Test]
        public void SimulatedTarget_InitializesImmediately()
        {
            Tracker.InitWhenOnline("u", ServerEnvironment.FakeServer);
            Assert.IsTrue(Tracker.IsInitialized, "a simulated target comes up immediately, no probing/buffering");
        }

        [Test]
        public void BuffersThenFlushes_WhenServerBecomesReachable()
        {
            TrackingSystem tracker = AdoptBuffering(out DeferredConnectivity deferred, out RecordingTransport transport);

            Assert.IsTrue(Tracker.SendEvent("a"), "accepted into the buffer");
            Task<bool> mapTask = Tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            Assert.AreEqual(0, transport.Events.Count, "events are held while the server is unconfirmed");
            Assert.IsFalse(mapTask.IsCompleted, "the map awaiter stays pending while buffering");

            FakeConnectivityProbe probe = new FakeConnectivityProbe { BecomesReachableAtCall = 2 };
            RecordingDelayer delayer = new RecordingDelayer();
            Tracker.BufferingProbeLoopAsync(tracker, deferred, TrackingConfig.HTTP_TEST_ENDPOINT, probe, delayer,
                new FakeClock(TestEvents.T0), INTERVAL, TIMEOUT, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsTrue(deferred.IsReleased, "the gate opened on reachability");
            Assert.IsTrue(Tracker.IsInitialized, "the tracker stays live after connecting");
            Assert.AreEqual(2, transport.Events.Count, "buffered events flushed once reachable");
            Assert.IsTrue(mapTask.GetAwaiter().GetResult(), "the buffered map delivered");
            Assert.AreEqual(2, probe.CallCount, "probed until the server answered on the 2nd attempt");
        }

        [Test]
        public void GivesUpAndUninitializes_WhenServerNeverReachable()
        {
            TrackingSystem tracker = AdoptBuffering(out DeferredConnectivity deferred, out RecordingTransport transport);
            Task<bool> mapTask = Tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });

            FakeConnectivityProbe probe = new FakeConnectivityProbe { Reachable = false };
            FakeClock clock = new FakeClock(TestEvents.T0);
            ClockAdvancingDelayer delayer = new ClockAdvancingDelayer(clock);
            LogAssert.Expect(LogType.Warning, new Regex("InitWhenOnline gave up"));
            Tracker.BufferingProbeLoopAsync(tracker, deferred, TrackingConfig.HTTP_TEST_ENDPOINT, probe, delayer,
                clock, INTERVAL, TimeSpan.FromSeconds(30), CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsFalse(Tracker.IsInitialized, "gave up => uninitialized");
            Assert.AreEqual(0, transport.Events.Count, "nothing delivered");
            Assert.IsTrue(mapTask.IsCompleted, "the buffered awaiter resolves on give-up");
            Assert.IsFalse(mapTask.GetAwaiter().GetResult(), "undelivered in this session => false");
            Assert.AreEqual(4, probe.CallCount, "probed at ~0/10/20/30s (wall-clock deadline), then gave up");
        }

        [Test]
        public void ZeroTimeout_GivesUpAfterSingleProbe()
        {
            TrackingSystem tracker = AdoptBuffering(out DeferredConnectivity deferred, out _);

            FakeConnectivityProbe probe = new FakeConnectivityProbe { Reachable = false };
            FakeClock clock = new FakeClock(TestEvents.T0);
            LogAssert.Expect(LogType.Warning, new Regex("InitWhenOnline gave up"));
            Tracker.BufferingProbeLoopAsync(tracker, deferred, TrackingConfig.HTTP_TEST_ENDPOINT, probe,
                new ClockAdvancingDelayer(clock), clock, INTERVAL, TimeSpan.Zero, CancellationToken.None)
                .GetAwaiter().GetResult();

            Assert.IsFalse(Tracker.IsInitialized, "a zero budget means probe once, then give up — never wait forever");
            Assert.AreEqual(1, probe.CallCount);
        }

        [Test]
        public void GiveUp_PersistsBufferedBacklog_ForAFutureSession()
        {
            InMemoryRawEventStore store = new InMemoryRawEventStore();
            DeferredConnectivity deferred = new DeferredConnectivity(new FakeConnectivity { IsOnline = true });
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { UserId = "u", Endpoint = TrackingConfig.HTTP_TEST_ENDPOINT, TransportMode = TransportMode.Http },
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                store: store,
                logger: NullTrackingLogger.Instance,
                connectivity: deferred);
            Tracker.Init(tracker, attachLifecycle: false);
            Tracker.SendEvent("keep-me");
            Task<bool> mapTask = Tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });

            FakeClock clock = new FakeClock(TestEvents.T0);
            LogAssert.Expect(LogType.Warning, new Regex("InitWhenOnline gave up"));
            Tracker.BufferingProbeLoopAsync(tracker, deferred, TrackingConfig.HTTP_TEST_ENDPOINT,
                new FakeConnectivityProbe { Reachable = false }, new ClockAdvancingDelayer(clock), clock,
                INTERVAL, TimeSpan.Zero, CancellationToken.None).GetAwaiter().GetResult();

            Assert.IsFalse(Tracker.IsInitialized);
            Assert.IsFalse(mapTask.GetAwaiter().GetResult(), "not delivered in this session");
            Assert.AreEqual(2, store.Load().Count, "the buffer is persisted durably, not destroyed (at-least-once)");
        }

        [Test]
        public void Cancelled_GivesUpAndUninitializes()
        {
            TrackingSystem tracker = AdoptBuffering(out DeferredConnectivity deferred, out _);
            Task<bool> mapTask = Tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });

            CancellationTokenSource cts = new CancellationTokenSource();
            FakeConnectivityProbe probe = new FakeConnectivityProbe { Reachable = false };
            CancelOnFirstDelay delayer = new CancelOnFirstDelay(cts);
            LogAssert.Expect(LogType.Warning, new Regex("InitWhenOnline gave up"));
            Tracker.BufferingProbeLoopAsync(tracker, deferred, TrackingConfig.HTTP_TEST_ENDPOINT, probe, delayer,
                new FakeClock(TestEvents.T0), INTERVAL, TIMEOUT, cts.Token).GetAwaiter().GetResult();

            Assert.IsFalse(Tracker.IsInitialized, "cancelled => torn down + uninitialized");
            Assert.IsFalse(mapTask.GetAwaiter().GetResult(), "undelivered on cancel => false");
            Assert.AreEqual(1, probe.CallCount, "stopped after the first failed probe + cancel");
        }

        [Test]
        public void LaterInit_SupersedesPendingWait()
        {
            // Run without a captured sync context: the suspended probe loop then resumes inline on cancel,
            // so a plain [Test] can observe its completion without pumping the editor loop.
            SynchronizationContext original = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(null);
            try
            {
                FakeConnectivityProbe probe = new FakeConnectivityProbe { Reachable = false };
                Task loopTask = Tracker.StartBufferingInitCore(
                    "u1", TrackingConfig.HTTP_TEST_ENDPOINT, TrackingLogLevel.Warning,
                    retryInterval: INTERVAL, timeout: Timeout.InfiniteTimeSpan, cancellationToken: CancellationToken.None,
                    apiKey: null, encryptionKey: null,
                    probe: probe, delayer: new PendUntilCancelledDelayer(), clock: new FakeClock(TestEvents.T0));
                Assert.IsTrue(Tracker.IsInitialized, "the buffering tracker is adopted immediately");
                string pendingSessionId = Tracker.SessionId;

                Tracker.Init("u2", ServerEnvironment.FakeServer); // documented: a later Init supersedes the pending wait

                Assert.IsTrue(Tracker.IsInitialized);
                Assert.AreEqual("u2", Tracker.UserId, "the new Init won; the pending wait was superseded");
                Assert.AreNotEqual(pendingSessionId, Tracker.SessionId, "a fresh tracker instance was adopted");
                loopTask.GetAwaiter().GetResult(); // the cancelled probe loop must exit without touching the new tracker
                Assert.IsTrue(Tracker.IsInitialized, "the superseding tracker survives the old loop's teardown path");
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(original);
            }
        }

        [Test]
        public void AlreadyInitialized_DoesNothing()
        {
            TrackingSystem instance = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance);
            Tracker.Init(instance, attachLifecycle: false);

            Tracker.InitWhenOnline("u", ServerEnvironment.HttpTestServer); // already initialized => no-op (no probing)

            Assert.AreSame(instance, Tracker.Current, "the existing tracker is kept");
        }

        [Test]
        public void BlankUserId_Throws()
        {
            Assert.Throws<ArgumentException>(() => Tracker.InitWhenOnline("", ServerEnvironment.HttpTestServer));
            Assert.IsFalse(Tracker.IsInitialized);
        }
    }
}
