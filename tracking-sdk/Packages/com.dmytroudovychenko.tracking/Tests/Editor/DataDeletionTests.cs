using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the GDPR deletion flow (<see cref="TrackingSystem.RequestDataDeletionAsync"/>): local
    /// purge + a durable <c>data_deletion_request</c> signal to the backend.
    /// </summary>
    public class DataDeletionTests
    {
        private sealed class DropAllFilter : IEventFilter
        {
            public bool ShouldTrack(TrackingEvent trackingEvent) => false;
        }

        private static TrackingSystem NewTracker(
            out RecordingTransport transport,
            out InMemoryRawEventStore store,
            IReadOnlyList<IEventFilter> filters = null)
        {
            transport = new RecordingTransport();
            store = new InMemoryRawEventStore();
            return new TrackingSystem(
                new TrackingConfig { UserId = "doomed-user" },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                store: store,
                logger: NullTrackingLogger.Instance,
                filters: filters);
        }

        [Test]
        public void RequestDataDeletion_PurgesBufferedData_AndDeliversTheSignal()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, out InMemoryRawEventStore store);
            Task<bool> pendingMap = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["secret"] = "data" });
            tracker.Persist();
            Assert.IsNotNull(store.RawPayload, "precondition: the backlog was persisted");

            Task<bool> deletion = tracker.RequestDataDeletionAsync();

            Assert.IsTrue(pendingMap.IsCompleted, "purged awaiters resolve immediately");
            Assert.IsFalse(pendingMap.GetAwaiter().GetResult(), "purged events resolve false");
            Assert.IsFalse(deletion.IsCompleted, "the write-through signal is durable but still awaits delivery");
            IReadOnlyList<TrackingEvent> persisted = store.Load();
            Assert.AreEqual(1, persisted.Count, "the deletion signal is written through before delivery");
            Assert.AreEqual(TrackingEventType.DATA_DELETION_REQUEST, persisted[0].Type,
                "the old user backlog was replaced by only the deletion control event");

            tracker.Flush();

            Assert.IsTrue(deletion.GetAwaiter().GetResult(), "the signal's task resolves true on delivery");
            Assert.AreEqual(1, transport.Events.Count, "only the deletion signal reaches the wire");
            TrackingEvent signal = transport.Events[0];
            Assert.AreEqual(TrackingEventType.DATA_DELETION_REQUEST, signal.Type);
            Assert.AreEqual("doomed-user", signal.UserId);
            Assert.AreEqual("doomed-user", signal.Payload["userId"], "the payload names the user to scrub");
        }

        [Test]
        public void RequestDataDeletion_ClearsContext_WithoutAddingItToTheSignalOrLaterEvents()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, out InMemoryRawEventStore _);
            Assert.IsTrue(tracker.SetContextProperty("personal-context", "secret"));

            Task<bool> deletion = tracker.RequestDataDeletionAsync();
            Assert.IsTrue(tracker.SendEvent("post-deletion"));
            tracker.Flush();

            Assert.IsTrue(deletion.GetAwaiter().GetResult());
            Assert.AreEqual(2, transport.Events.Count);
            TrackingEvent signal = transport.Events[0];
            Assert.AreEqual(TrackingEventType.DATA_DELETION_REQUEST, signal.Type);
            Assert.IsFalse(signal.Payload.ContainsKey("personal-context"),
                "the deletion control event must continue to bypass context");
            TrackingEvent laterEvent = transport.Events[1];
            Assert.AreEqual("post-deletion", laterEvent.Name);
            Assert.IsFalse(laterEvent.Payload.ContainsKey("personal-context"),
                "erased context must not leak into an ordinary event after deletion");
        }

        [Test]
        public void RequestDataDeletion_LinearizesPurgeAndDurableSignalAgainstEnqueue()
        {
            BlockingDeletionClock clock = new BlockingDeletionClock(TestEvents.T0);
            InMemoryRawEventStore store = new InMemoryRawEventStore();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { UserId = "doomed-user" },
                new RecordingTransport(),
                clock,
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                store: store,
                logger: NullTrackingLogger.Instance);

            Task<Task<bool>> deletionInvocation = Task.Factory.StartNew(
                tracker.RequestDataDeletionAsync,
                CancellationToken.None,
                TaskCreationOptions.None,
                TaskScheduler.Default);
            Task<bool> racingSend = null;
            ManualResetEventSlim racingSendStarted = new ManualResetEventSlim(false);
            try
            {
                Assert.IsTrue(clock.DeletionTimestampRequested.Wait(TimeSpan.FromSeconds(5)),
                    "the deletion request reached the deterministic post-purge interleaving point");
                racingSend = Task.Run(() =>
                {
                    racingSendStarted.Set();
                    return tracker.SendEvent("racing-post-purge-event");
                });
                Assert.IsTrue(racingSendStarted.Wait(TimeSpan.FromSeconds(5)),
                    "the ordinary send must start while deletion owns the lifecycle transition");
                Assert.IsFalse(racingSend.Wait(TimeSpan.FromMilliseconds(250)),
                    "ordinary event construction must remain behind the deletion lifecycle transition");
            }
            finally
            {
                clock.ReleaseDeletionTimestamp();
            }

            Assert.IsTrue(deletionInvocation.Wait(TimeSpan.FromSeconds(5)));
            Task<bool> deletion = deletionInvocation.GetAwaiter().GetResult();
            Assert.IsTrue(racingSend.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(racingSend.GetAwaiter().GetResult());

            IReadOnlyList<TrackingEvent> persisted = store.Load();
            Assert.AreEqual(1, persisted.Count,
                "the deletion checkpoint must not absorb an ordinary event racing after the purge");
            Assert.AreEqual(TrackingEventType.DATA_DELETION_REQUEST, persisted[0].Type);

            tracker.Flush();
            Assert.IsTrue(deletion.GetAwaiter().GetResult());
        }

        [Test]
        public void DeletionSignal_CarriesTheRealUserId_EvenInPrivacyMode()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, out InMemoryRawEventStore _);
            tracker.SetPrivacyMode(true);

            Task<bool> deletion = tracker.RequestDataDeletionAsync();
            tracker.Flush();

            Assert.IsTrue(deletion.GetAwaiter().GetResult());
            Assert.AreEqual("doomed-user", transport.Events[0].UserId,
                "the server cannot scrub 'anonymous' — the signal must name the real user");
        }

        [Test]
        public void DeletionSignal_BypassesFilters()
        {
            TrackingSystem tracker = NewTracker(
                out RecordingTransport transport, out InMemoryRawEventStore _,
                filters: new IEventFilter[] { new DropAllFilter() });

            Task<bool> deletion = tracker.RequestDataDeletionAsync();
            tracker.Flush();

            Assert.IsTrue(deletion.GetAwaiter().GetResult(), "a sampling/consent filter must not eat the deletion signal");
            Assert.AreEqual(1, transport.Events.Count);
        }

        [Test]
        public void WhileDisabled_ResolvesFalse_AndSendsNothing()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, out InMemoryRawEventStore _);
            tracker.SetEnabled(false);

            Task<bool> deletion = tracker.RequestDataDeletionAsync();
            tracker.Flush();

            Assert.IsTrue(deletion.IsCompleted, "must not hang while disabled");
            Assert.IsFalse(deletion.GetAwaiter().GetResult());
            Assert.AreEqual(0, transport.Events.Count);
        }

        [Test]
        public void AfterDispose_ResolvesFalse_WithoutErasingTheFinalSnapshot()
        {
            TrackingSystem tracker = NewTracker(
                out RecordingTransport transport,
                out InMemoryRawEventStore store);
            tracker.SendEvent("durable_before_dispose");
            tracker.Dispose();
            Assert.AreEqual(1, store.Load().Count);

            Task<bool> deletion = tracker.RequestDataDeletionAsync();

            Assert.IsTrue(deletion.IsCompleted);
            Assert.IsFalse(deletion.GetAwaiter().GetResult());
            Assert.AreEqual(1, store.Load().Count,
                "a disposed tracker cannot send the backend signal and must not hide a local purge side effect");
            Assert.AreEqual(0, transport.Events.Count);
        }

        private sealed class BlockingDeletionClock : IClock
        {
            private readonly DateTimeOffset m_now;
            private readonly ManualResetEventSlim m_releaseDeletionTimestamp = new ManualResetEventSlim(false);
            private int m_utcNowReadCount;
            public readonly ManualResetEventSlim DeletionTimestampRequested = new ManualResetEventSlim(false);

            public BlockingDeletionClock(DateTimeOffset now)
            {
                m_now = now;
            }

            public DateTimeOffset UtcNow
            {
                get
                {
                    int readCount = Interlocked.Increment(ref m_utcNowReadCount);
                    if (readCount == 2)
                    {
                        DeletionTimestampRequested.Set();
                        if (!m_releaseDeletionTimestamp.Wait(TimeSpan.FromSeconds(10)))
                        {
                            throw new TimeoutException("test did not release the deletion timestamp");
                        }
                    }
                    return m_now;
                }
            }

            public long MonotonicTicks => m_now.Ticks;

            public void ReleaseDeletionTimestamp() => m_releaseDeletionTimestamp.Set();
        }

    }
}
