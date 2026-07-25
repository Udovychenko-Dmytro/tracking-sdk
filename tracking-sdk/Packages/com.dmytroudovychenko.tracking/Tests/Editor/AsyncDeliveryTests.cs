using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class AsyncDeliveryTests
    {
        private static TrackingSystem NewTracker(out RecordingTransport transport, TrackingConfig config = null)
        {
            transport = new RecordingTransport();
            return new TrackingSystem(
                config ?? new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,                  // deterministic: delivery is pumped via FlushAsync
                delayer: new RecordingDelayer(),     // retries (if any) incur no real delay
                logger: NullTrackingLogger.Instance); // silence expected give-up warnings
        }

        [Test]
        public void SendEventAsync_DoesNotComplete_UntilBatchIsDelivered()
        {
            TrackingSystem tracker = NewTracker(out _);

            Task<bool> task = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            Assert.IsFalse(task.IsCompleted, "no delivery yet (worker not running)");

            tracker.Flush();

            Assert.IsTrue(task.IsCompleted);
            Assert.IsTrue(task.GetAwaiter().GetResult(), "resolves true once its batch is delivered");
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenTransportReportsFailure()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);
            transport.NextResult = TransportSendResult.TransientFailure;

            Task<bool> task = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            tracker.Flush();

            Assert.IsTrue(task.IsCompleted);
            Assert.IsFalse(task.GetAwaiter().GetResult());
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenEvictedByDropOldest()
        {
            TrackingConfig config = new TrackingConfig { MaxQueueCapacity = 1, OverflowPolicy = OverflowPolicy.DropOldest };
            TrackingSystem tracker = NewTracker(out _, config);

            Task<bool> evicted = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["n"] = 1 });
            Task<bool> survivor = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["n"] = 2 }); // evicts the first

            Assert.IsTrue(evicted.IsCompleted, "an evicted event's awaiter resolves immediately");
            Assert.IsFalse(evicted.GetAwaiter().GetResult(), "evicted => false");
            Assert.IsFalse(survivor.IsCompleted, "survivor stays pending until flush");

            tracker.Flush();
            Assert.IsTrue(survivor.GetAwaiter().GetResult());
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenRejectedByRejectNew()
        {
            TrackingConfig config = new TrackingConfig { MaxQueueCapacity = 1, OverflowPolicy = OverflowPolicy.RejectNew };
            TrackingSystem tracker = NewTracker(out _, config);

            Task<bool> accepted = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["n"] = 1 });
            Task<bool> rejected = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["n"] = 2 }); // queue full => rejected

            Assert.IsTrue(rejected.IsCompleted, "a rejected event's awaiter resolves immediately (never hangs)");
            Assert.IsFalse(rejected.GetAwaiter().GetResult(), "RejectNew => Task resolves false");
            Assert.IsFalse(accepted.IsCompleted, "the accepted event stays pending until flush");

            tracker.Flush();
            Assert.IsTrue(accepted.GetAwaiter().GetResult(), "the buffered event still delivers");
        }

        [Test]
        public void SendEventAsync_WithNullValue_DropsEntry_KeepsValidOnes()
        {
            TrackingSystem tracker = NewTracker(out RecordingTransport transport);

            Task<bool> task = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = null, ["n"] = 1 });
            tracker.Flush();

            Assert.IsTrue(task.GetAwaiter().GetResult(), "valid entry remains — accepted");
            Assert.AreEqual(1, transport.Events.Count);
            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("k"), "null-value entry filtered out");
            Assert.IsTrue(transport.Events[0].Payload.ContainsKey("n"), "valid entry kept");
        }

        [Test]
        public void SendEvent_ReturnsFalse_WhenQueueFull_UnderRejectNew()
        {
            TrackingConfig config = new TrackingConfig { MaxQueueCapacity = 2, OverflowPolicy = OverflowPolicy.RejectNew };
            TrackingSystem tracker = NewTracker(out _, config);

            Assert.IsTrue(tracker.SendEvent("a"));
            Assert.IsTrue(tracker.SendEvent("b"));
            Assert.IsFalse(tracker.SendEvent("c"), "queue full + RejectNew => false");
        }

        [Test]
        public void SendEvent_ReturnsTrue_WhenQueueFull_UnderDropOldest()
        {
            TrackingConfig config = new TrackingConfig { MaxQueueCapacity = 2, OverflowPolicy = OverflowPolicy.DropOldest };
            TrackingSystem tracker = NewTracker(out RecordingTransport transport, config);

            Assert.IsTrue(tracker.SendEvent("a"));
            Assert.IsTrue(tracker.SendEvent("b"));
            Assert.IsTrue(tracker.SendEvent("c"), "DropOldest never rejects the producer");

            tracker.Flush();

            // 'a' was evicted; 'b' and 'c' survive, in order.
            Assert.AreEqual(2, transport.Events.Count);
            Assert.AreEqual("b", transport.Events[0].Name);
            Assert.AreEqual("c", transport.Events[1].Name);
        }

        [Test]
        public void SendEventAsync_ResolvesFalse_WhenDeliveryPathThrows_NeverStrands()
        {
            // A delayer throwing a non-cancellation exception mid-backoff escapes the send path before the
            // delivery bookkeeping; the method-wide finally must still resolve the awaiter + unregister the batch.
            RecordingTransport transport = new RecordingTransport { NextResult = TransportSendResult.TransientFailure };
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new ThrowingDelayer(),
                logger: NullTrackingLogger.Instance);

            Task<bool> pending = tracker.SendEventAsync("evt", new Dictionary<string, object> { ["k"] = "v" });
            tracker.Flush(); // reaches the throwing delayer on the first retry; FlushAsync swallows the throw

            Assert.IsTrue(pending.IsCompleted, "the awaiter must be resolved by the send finally, never stranded");
            Assert.IsFalse(pending.GetAwaiter().GetResult(), "an undeliverable batch resolves false");
        }

        // Throws a non-OperationCanceledException from the retry-backoff wait to exercise the exception path
        // that must not leak the active batch or strand its awaiter.
        private sealed class ThrowingDelayer : IDelayer
        {
            public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
                => throw new InvalidOperationException("simulated misbehaving delayer");
        }
    }
}
