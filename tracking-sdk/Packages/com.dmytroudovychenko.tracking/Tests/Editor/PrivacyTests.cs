using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class PrivacyTests
    {
        private static TrackingSystem NewTracker(out RecordingTransport transport, IEventStore store = null)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store ?? new InMemoryEventStore(),
                logger: NullTrackingLogger.Instance);
        }

        [Test]
        public void SetEnabledFalse_RejectsSubsequentSends()
        {
            TrackingSystem tracker = NewTracker(out _);

            tracker.SetEnabled(false);

            Assert.IsFalse(tracker.IsEnabled);
            Assert.IsFalse(tracker.SendEvent("a"));
            Assert.IsFalse(tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" }).GetAwaiter().GetResult());
        }

        [Test]
        public void SetEnabledFalse_PurgesPendingQueue_AndFailsAwaiters()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SendEvent("a");
            Task<bool> pending = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });

            tracker.SetEnabled(false); // purges buffered data

            Assert.IsTrue(pending.IsCompleted);
            Assert.IsFalse(pending.GetAwaiter().GetResult(), "purged awaiter resolves false");

            tracker.SetEnabled(true);
            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count, "purged events are gone");
        }

        [Test]
        public void Purge_ClearsQueueDeadLetterAndStore()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, store);

            tracker.SendEvent("a");
            tracker.Persist();
            Assert.AreEqual(1, store.Load().Count);

            tracker.Purge();

            Assert.AreEqual(0, store.Load().Count, "persisted backlog cleared");
            Assert.AreEqual(0, tracker.DeadLetter.Count);
            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count, "queue cleared");

            Assert.IsTrue(tracker.SendEvent("after_purge"));
            tracker.Flush();
            Assert.AreEqual(1, transport.Events.Count, "bare Purge keeps an enabled tracker usable");
        }

        [Test]
        public void Purge_ContinuesClearingDurableStores_WhenDeadLetterClearThrows()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            store.Save(new[] { TestEvents.Message("queued") });
            deadLetterStore.Save(new[] { TestEvents.Message("dead-lettered") });
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance,
                deadLetter: new ThrowingClearDeadLetterSink(),
                deadLetterStore: deadLetterStore);

            Assert.DoesNotThrow(tracker.Purge);

            Assert.AreEqual(0, store.Load().Count,
                "a broken in-memory sink must not prevent clearing the durable send backlog");
            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "a broken in-memory sink must not prevent clearing the durable dead-letter backlog");
            tracker.Dispose();
        }

        [Test]
        public void Purge_ContinuesToDeadLetterStore_WhenMainStoreClearThrows()
        {
            ThrowingClearEventStore store = new ThrowingClearEventStore();
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            store.Save(new[] { TestEvents.Message("queued") });
            deadLetterStore.Save(new[] { TestEvents.Message("dead-lettered") });
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                new RecordingTransport(),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance,
                deadLetterStore: deadLetterStore);

            Assert.DoesNotThrow(tracker.Purge);

            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "a broken main store must not prevent clearing the independent dead-letter store");
            tracker.Dispose();
        }

        [Test]
        public void ReEnabling_AllowsSendingAgain()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            tracker.SetEnabled(false);
            tracker.SetEnabled(true);

            Assert.IsTrue(tracker.SendEvent("hello"));
            tracker.Flush();
            Assert.AreEqual(1, transport.Events.Count);
        }

        [Test]
        public void DisableThenReEnable_InvalidatesSendThatAlreadyCapturedOldContext()
        {
            GatedEnricher enricher = new GatedEnricher("consent", "granted");
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: new InMemoryEventStore(),
                logger: NullTrackingLogger.Instance,
                enrichers: new[] { enricher });
            tracker.SetContextProperty("consent", "granted");

            Task<bool> send = Task.Run(() => tracker.SendEvent("racing_event"));
            Assert.IsTrue(enricher.Entered.Wait(TimeSpan.FromSeconds(2)),
                "the send must pause after context merge but before enqueue");

            tracker.SetEnabled(false);
            tracker.SetEnabled(true);
            enricher.Release.Set();

            Assert.IsTrue(send.Wait(TimeSpan.FromSeconds(2)), "the gated send must finish");
            Assert.IsFalse(send.GetAwaiter().GetResult(),
                "a send built before opt-out must not become accepted merely because tracking was re-enabled");
            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count, "the event carrying pre-opt-out context must not be delivered");
            tracker.Dispose();
        }

        [Test]
        public void ReEnable_WaitsUntilDisableHasClearedContext()
        {
            SignallingClearEventStore store = new SignallingClearEventStore();
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, store);
            tracker.SetContextProperty("consent", "granted");
            object contextGate = GetPrivateContextGate(tracker);
            ManualResetEventSlim reEnableStarted = new ManualResetEventSlim(false);
            Task disable = null;
            Task reEnable = null;
            bool reEnabledBeforeContextClear;

            Monitor.Enter(contextGate);
            try
            {
                disable = Task.Run(() => tracker.SetEnabled(false));
                Assert.IsTrue(store.ClearEntered.Wait(TimeSpan.FromSeconds(2)),
                    "disable must reach durable purge while the test holds the context gate");
                reEnable = Task.Run(() =>
                {
                    reEnableStarted.Set();
                    tracker.SetEnabled(true);
                });
                Assert.IsTrue(reEnableStarted.Wait(TimeSpan.FromSeconds(2)), "the re-enable call must start");
                reEnabledBeforeContextClear = reEnable.Wait(TimeSpan.FromMilliseconds(100));
            }
            finally
            {
                Monitor.Exit(contextGate);
            }

            Assert.IsTrue(disable.Wait(TimeSpan.FromSeconds(2)), "disable must finish after context clear is released");
            Assert.IsTrue(reEnable.Wait(TimeSpan.FromSeconds(2)), "re-enable must finish after the disable transition");
            Assert.IsFalse(reEnabledBeforeContextClear,
                "re-enable must not complete while disable is blocked between purge and context clear");

            Assert.IsTrue(tracker.SendEvent("after_re_enable"));
            tracker.Flush();
            Assert.AreEqual(1, transport.Events.Count);
            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("consent"),
                "the first event after re-enable must not inherit pre-opt-out context");
            tracker.Dispose();
        }

        [Test]
        public void Disable_AfterDispose_StillPurgesTheFinalDurableSnapshot()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            TrackingSystem tracker = NewTracker(out _, store);
            Assert.IsTrue(tracker.SendEvent("sensitive_before_dispose"));

            tracker.Dispose();
            Assert.AreEqual(1, store.Load().Count, "Dispose checkpoints the accepted event");

            tracker.SetEnabled(false);

            Assert.AreEqual(0, store.Load().Count,
                "a late privacy opt-out must still erase the final snapshot even after delivery shuts down");
        }

        [Test]
        public void InitiallyDisabled_HoldsReloadedBacklogUntilExplicitlyEnabled()
        {
            InMemoryEventStore store = new InMemoryEventStore();
            store.Save(new[] { TestEvents.Message("persisted_before_disabled_start") });
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { Enabled = false, BatchSize = 1 },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: store,
                logger: NullTrackingLogger.Instance);

            tracker.Flush();
            Assert.AreEqual(0, transport.Events.Count,
                "Enabled=false is a delivery gate for a backlog reloaded from an earlier session");

            tracker.SetEnabled(true);
            tracker.Flush();

            Assert.AreEqual(1, transport.Events.Count);
            tracker.Dispose();
        }

        [Test]
        public void Disable_DoesNotWaitForObserver_AndSkipsItsLateDeadLetterCommit()
        {
            BlockingGiveUpObserver observer = new BlockingGiveUpObserver();
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1, MaxRetryAttempts = 1 },
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                deadLetterStore: deadLetterStore,
                observer: observer);
            tracker.SendEvent("sensitive_terminal_failure");
            Task flush = Task.Run(() => tracker.Flush());
            Assert.IsTrue(observer.GiveUpEntered.Wait(TimeSpan.FromSeconds(2)));
            ManualResetEventSlim disableStarted = new ManualResetEventSlim(false);
            Task disable = Task.Run(() =>
            {
                disableStarted.Set();
                tracker.SetEnabled(false);
            });
            Assert.IsTrue(disableStarted.Wait(TimeSpan.FromSeconds(2)));
            try
            {
                Assert.IsTrue(disable.Wait(TimeSpan.FromSeconds(2)),
                    "host callbacks run outside the terminal gate so they cannot deadlock opt-out");
                Assert.AreEqual(0, tracker.DeadLetter.Count,
                    "opt-out clears the queue while the pre-commit observer is still blocked");
            }
            finally
            {
                observer.ReleaseGiveUp.Set();
            }

            Assert.IsTrue(flush.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(0, tracker.DeadLetter.Count,
                "the late give-up must observe cancellation and skip its terminal commit");
            tracker.Persist();
            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "the skipped terminal batch must not be resurrected by a later checkpoint");
            tracker.Dispose();
        }

        [Test]
        public void ReentrantDeadLetterSink_LateOptOutAfterDispose_IsCompensated()
        {
            ReentrantDeadLetterSink deadLetter = new ReentrantDeadLetterSink();
            InMemoryEventStore deadLetterStore = new InMemoryEventStore();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { BatchSize = 1, MaxRetryAttempts = 1 },
                new FlakyTransport(failuresBeforeSuccess: TestConstants.NEVER_SUCCEEDS),
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance,
                deadLetter: deadLetter,
                deadLetterStore: deadLetterStore);
            deadLetter.BeforeWrite = () =>
            {
                tracker.Dispose();
                tracker.SetEnabled(false);
            };

            Assert.IsTrue(tracker.SendEvent("sensitive_reentrant_sink"));
            tracker.Flush();

            Assert.IsFalse(tracker.IsEnabled);
            Assert.AreEqual(0, deadLetter.Count,
                "a sink that mutates after a re-entrant late opt-out is defensively cleared again");
            tracker.Persist();
            Assert.AreEqual(0, deadLetterStore.Load().Count,
                "the compensated terminal write must not return in a later checkpoint");
            tracker.Dispose();
        }

        // ---- BLI-006 anonymous (privacy) mode ----

        private static TrackingSystem NewTrackerWithUser(string userId, out RecordingTransport transport, bool privacyMode = false)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                new TrackingConfig { UserId = userId, PrivacyMode = privacyMode },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: new InMemoryEventStore(),
                logger: NullTrackingLogger.Instance);
        }

        [Test]
        public void PrivacyModeOff_StampsRealUserId()
        {
            TrackingSystem tracker = NewTrackerWithUser("player-42", out RecordingTransport transport);

            Assert.IsFalse(tracker.IsPrivacyMode);
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual("player-42", transport.Events[0].UserId);
        }

        [Test]
        public void SetPrivacyModeOn_StampsAnonymous_KeepsSessionAndContext()
        {
            TrackingSystem tracker = NewTrackerWithUser("player-42", out RecordingTransport transport);

            tracker.SetPrivacyMode(true);
            Assert.IsTrue(tracker.IsPrivacyMode);

            tracker.SendEvent("a");
            tracker.Flush();

            TrackingEvent e = transport.Events[0];
            Assert.AreEqual("anonymous", e.UserId, "user identity dropped");
            Assert.AreEqual(tracker.SessionId, e.SessionId, "sessionId kept (per-session, not a person)");
            Assert.AreEqual(TestConstants.TEST_DEVICE_MODEL, e.DeviceModel, "device context kept");
            Assert.IsFalse(string.IsNullOrEmpty(e.Id), "event id kept");
        }

        [Test]
        public void PrivacyModeConfigDefaultOn_StampsAnonymous()
        {
            TrackingSystem tracker = NewTrackerWithUser("player-42", out RecordingTransport transport, privacyMode: true);

            Assert.IsTrue(tracker.IsPrivacyMode);
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual("anonymous", transport.Events[0].UserId);
        }

        [Test]
        public void SetPrivacyModeOff_RestoresRealUserId()
        {
            TrackingSystem tracker = NewTrackerWithUser("player-42", out RecordingTransport transport, privacyMode: true);

            tracker.SetPrivacyMode(false);
            tracker.SendEvent("a");
            tracker.Flush();

            Assert.AreEqual("player-42", transport.Events[0].UserId);
        }

        [Test]
        public void SetPrivacyModeOn_DoesNotRetroactivelyAnonymizeBufferedEvents()
        {
            // Forward-only (BLI-006 decision e): flipping privacy ON only affects events built afterwards.
            TrackingSystem tracker = NewTrackerWithUser("player-42", out RecordingTransport transport);

            tracker.SendEvent("before"); // buffered while still identified
            tracker.SetPrivacyMode(true);  // flip AFTER the first event is enqueued
            tracker.SendEvent("after");  // built under privacy mode
            tracker.Flush();

            Assert.AreEqual("player-42", transport.Events[0].UserId, "already-buffered event keeps its identity");
            Assert.AreEqual("anonymous", transport.Events[1].UserId, "new event is anonymized");
        }

        [Test]
        public void SetEnabledFalse_CancelsActiveInFlightSendAndRetryLoop()
        {
            DelayingTransport transport = new DelayingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { InitialRetryDelay = System.TimeSpan.FromSeconds(1) },
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                store: new InMemoryEventStore(),
                logger: NullTrackingLogger.Instance);

            Task<bool> sendTask = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });

            // Start the dispatch:
            Task pumpTask = tracker.FlushAsync();

            // Ensure the transport has started sending:
            Assert.IsTrue(transport.SendStarted.Task.IsCompleted);

            // Set enabled to false, which purges the queue and cancels in-flight sends:
            tracker.SetEnabled(false);

            // The active batch should get cancelled, resolving the sendTask completion to false:
            Assert.IsTrue(sendTask.IsCompleted);
            Assert.IsFalse(sendTask.GetAwaiter().GetResult());
            Assert.IsTrue(transport.ObservedToken.IsCancellationRequested);
        }

        private sealed class DelayingTransport : ITransport
        {
            public readonly TaskCompletionSource<bool> SendStarted = new TaskCompletionSource<bool>();
            public readonly TaskCompletionSource<TransportSendOutcome> SendResult = new TaskCompletionSource<TransportSendOutcome>();
            public CancellationToken ObservedToken { get; private set; }

            public async Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
            {
                ObservedToken = cancellationToken;
                SendStarted.TrySetResult(true);

                // Wait until the result is set or cancellationToken is cancelled.
                using (cancellationToken.Register(() => SendResult.TrySetCanceled()))
                {
                    try
                    {
                        return await SendResult.Task;
                    }
                    catch (TaskCanceledException)
                    {
                        return TransportSendOutcome.TransientFailure;
                    }
                }
            }
        }

        private sealed class ThrowingClearDeadLetterSink : IDeadLetterSink
        {
            public void DeadLetter(IReadOnlyList<TrackingEvent> events) { }
            public IReadOnlyList<TrackingEvent> Snapshot() => Array.Empty<TrackingEvent>();
            public int Count => 0;
            public void Clear() => throw new InvalidOperationException("simulated dead-letter clear failure");
        }

        private sealed class ThrowingClearEventStore : IEventStore
        {
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();

            public void Save(IReadOnlyList<TrackingEvent> events) => m_inner.Save(events);
            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();
            public void Clear() => throw new InvalidOperationException("simulated store clear failure");
        }

        private static object GetPrivateContextGate(TrackingSystem tracker)
        {
            FieldInfo field = typeof(TrackingSystem).GetField(
                "m_contextGate", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "the test needs the context gate to pin the purge-to-clear boundary");
            return field.GetValue(tracker);
        }

        private sealed class GatedEnricher : IEventEnricher
        {
            private readonly string m_expectedKey;
            private readonly object m_expectedValue;

            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Release = new ManualResetEventSlim(false);

            public GatedEnricher(string expectedKey, object expectedValue)
            {
                m_expectedKey = expectedKey;
                m_expectedValue = expectedValue;
            }

            public void Enrich(string name, IDictionary<string, object> payload)
            {
                Assert.IsTrue(payload.TryGetValue(m_expectedKey, out object value));
                Assert.AreEqual(m_expectedValue, value, "the send must have captured the pre-opt-out context");
                Entered.Set();
                Assert.IsTrue(Release.Wait(TimeSpan.FromSeconds(2)), "the test must release the gated send");
            }
        }

        private sealed class SignallingClearEventStore : IEventStore
        {
            private readonly InMemoryEventStore m_inner = new InMemoryEventStore();

            public readonly ManualResetEventSlim ClearEntered = new ManualResetEventSlim(false);

            public void Save(IReadOnlyList<TrackingEvent> events) => m_inner.Save(events);
            public IReadOnlyList<TrackingEvent> Load() => m_inner.Load();

            public void Clear()
            {
                ClearEntered.Set();
                m_inner.Clear();
            }
        }

        private sealed class BlockingGiveUpObserver : ITrackingObserver
        {
            public readonly ManualResetEventSlim GiveUpEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim ReleaseGiveUp = new ManualResetEventSlim(false);

            public void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts) { }
            public void OnBatchAttemptFailed(
                IReadOnlyList<TrackingEvent> events,
                int attempt,
                TransportSendResult result) { }

            public void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts)
            {
                GiveUpEntered.Set();
                Assert.IsTrue(ReleaseGiveUp.Wait(TimeSpan.FromSeconds(5)),
                    "the test must release the terminal observer");
            }

            public void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events) { }
        }

        private sealed class ReentrantDeadLetterSink : IDeadLetterSink
        {
            private readonly List<TrackingEvent> m_events = new List<TrackingEvent>();

            public Action BeforeWrite { get; set; }

            public int Count
            {
                get { lock (m_events) { return m_events.Count; } }
            }

            public void DeadLetter(IReadOnlyList<TrackingEvent> events)
            {
                BeforeWrite?.Invoke();
                lock (m_events)
                {
                    for (int i = 0; i < events.Count; i++)
                    {
                        m_events.Add(events[i]);
                    }
                }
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
    }
}
