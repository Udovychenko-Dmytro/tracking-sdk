using System;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class WebGlTransportTests
    {
        [Test]
        public void SendAsync_PostsSerializedBatch_ToConfiguredEndpoint()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TrackingEvent[] batch = { TestEvents.Message("hello") };
            TransportSendResult result = transport.SendAsync(batch).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.Delivered, result);
            Assert.AreEqual(1, sender.CallCount);
            Assert.AreEqual(TestConstants.FAKE_ENDPOINT_TRACK, sender.LastUrl);
            Assert.AreEqual(EventSerializer.ToJson(batch), sender.LastJsonBody);
        }

        [Test]
        public void SendAsync_MarshalsThroughInjectedMainThreadPoster()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            SynchronousMainThreadPoster poster = new SynchronousMainThreadPoster();
            WebGlHttpTransport transport = new WebGlHttpTransport(TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: poster);

            transport.SendAsync(new[] { TestEvents.Message("via-poster") }).GetAwaiter().GetResult();

            Assert.AreEqual(1, poster.PostCount);
            Assert.AreEqual(1, sender.CallCount, "sender only runs once the poster actually invokes the action");
        }

        [Test]
        public void SendAsync_ReturnsTrue_WhenSenderSucceeds()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender { NextResult = TransportSendResult.Delivered };
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.Delivered, result);
        }

        [Test]
        public void SendAsync_ReturnsFalse_WhenSenderFails()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender { NextResult = TransportSendResult.TransientFailure };
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.TransientFailure, result);
        }

        [Test]
        public void SendAsync_EmptyBatch_IsNoOp()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TransportSendResult result = transport.SendAsync(new TrackingEvent[0]).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.Delivered, result);
            Assert.AreEqual(0, sender.CallCount, "no request for an empty batch");
        }

        [Test]
        public void SendAsync_NullBatch_IsNoOp()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TransportSendResult result = transport.SendAsync(null).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.Delivered, result);
            Assert.AreEqual(0, sender.CallCount);
        }

        [Test]
        public void SendAsync_ApiKeyConfigured_HeaderReachesSender()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            System.Collections.Generic.IReadOnlyDictionary<string, string> headers =
                new System.Collections.Generic.Dictionary<string, string>
                {
                    [TrackingConfig.API_KEY_HEADER_NAME] = "test-api-key-placeholder",
                };
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster(), headers: headers);

            transport.SendAsync(new[] { TestEvents.Message("hello") }).GetAwaiter().GetResult();

            Assert.IsNotNull(sender.LastHeaders);
            Assert.AreEqual("test-api-key-placeholder", sender.LastHeaders[TrackingConfig.API_KEY_HEADER_NAME]);
        }

        [Test]
        public void SendAsync_PlumbsHttpTimeout_ToTheSender()
        {
            // A stalled UnityWebRequest must be bounded: the transport forwards the per-request budget so the
            // dispatcher's single send slot can never be held forever by a black-holed request.
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster(),
                httpTimeout: TimeSpan.FromSeconds(7));

            transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult();

            Assert.AreEqual(TimeSpan.FromSeconds(7), sender.LastTimeout);
        }

        [Test]
        public void SendAsync_NoTimeoutConfigured_DefaultsToDefaultHttpTimeout()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult();

            Assert.AreEqual(TrackingConfig.DEFAULT_HTTP_TIMEOUT, sender.LastTimeout);
        }

        [Test]
        public void SendAsync_OversizedTimeout_DefaultsToDefaultHttpTimeout()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster(),
                httpTimeout: TimeSpan.FromMilliseconds((double)int.MaxValue + 1));

            transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult();

            Assert.AreEqual(TrackingConfig.DEFAULT_HTTP_TIMEOUT, sender.LastTimeout);
        }

        [Test]
        public void SendAsync_ParsesAcknowledgementBody()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender
            {
                NextResponseBody =
                    "{\"reportVersion\":1,\"ok\":false,\"received\":1,\"invalid\":1,\"rejectedIndices\":[1]}",
            };
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TransportSendOutcome outcome = transport.SendAsync(
                new[] { TestEvents.Message("accepted"), TestEvents.Message("rejected") }).GetAwaiter().GetResult();

            Assert.AreEqual(TransportSendResult.Delivered, outcome.Result);
            Assert.AreEqual(1, outcome.Acknowledgement.ReportVersion);
            Assert.IsFalse(outcome.Acknowledgement.Ok);
            Assert.AreEqual(1, outcome.Acknowledgement.Received);
            Assert.AreEqual(1, outcome.Acknowledgement.Invalid);
            CollectionAssert.AreEqual(new[] { 1 }, outcome.Acknowledgement.RejectedIndices);
        }

        [Test]
        public void SendAsync_MalformedAcknowledgementBody_IsNotLegacySuccess()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender
            {
                NextResponseBody = "{\"reportVersion\":1",
            };
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            TransportSendOutcome outcome = transport.SendAsync(
                new[] { TestEvents.Message("uncertain") }).GetAwaiter().GetResult();

            Assert.AreEqual(TransportSendResult.Delivered, outcome.Result);
            Assert.AreEqual(AcknowledgementParser.MALFORMED_REPORT_VERSION, outcome.Acknowledgement.ReportVersion,
                "a present but truncated report must be rejected by the acknowledgement validator");
        }

        [Test]
        public void SendAsync_NoApiKey_HeadersAbsent()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender();
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, poster: new SynchronousMainThreadPoster());

            transport.SendAsync(new[] { TestEvents.Message("hello") }).GetAwaiter().GetResult();

            Assert.IsNull(sender.LastHeaders);
        }

        [Test]
        public void SendAsync_SenderThrows_IsCaughtLoggedAndResolvesFalse()
        {
            FakeWebRequestSender sender = new FakeWebRequestSender { ThrowOnPost = new InvalidOperationException("boom") };
            WebGlHttpTransport transport = new WebGlHttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, sender, logger: NullTrackingLogger.Instance, poster: new SynchronousMainThreadPoster());

            TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.TransientFailure, result,
                "an exception in the sender must never propagate — error isolation");
        }
    }
}
