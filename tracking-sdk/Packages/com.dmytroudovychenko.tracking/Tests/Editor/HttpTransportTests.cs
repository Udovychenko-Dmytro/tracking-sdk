using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class HttpTransportTests
    {
        [Test]
        public void Send_PostsJsonBatch_ToEndpoint_AndReturnsTrue_On2xx()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.OK };
            using (HttpTransport transport = new HttpTransport(TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler)))
            {
                TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("hello") }).GetAwaiter().GetResult().Result;

                Assert.AreEqual(TransportSendResult.Delivered, result);
                Assert.AreEqual(1, handler.CallCount);
                StringAssert.Contains("hello", handler.LastBody);
                StringAssert.Contains("track.php", handler.LastUrl);
            }
        }

        [Test]
        public void Send_ParsesAcknowledgementBody_On2xx()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler
            {
                StatusCode = HttpStatusCode.OK,
                ResponseBody =
                    "{\"reportVersion\":1,\"ok\":false,\"received\":1,\"invalid\":1,\"rejectedIndices\":[1]}",
            };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler)))
            {
                TransportSendOutcome outcome = transport.SendAsync(
                    new[] { TestEvents.Message("accepted"), TestEvents.Message("rejected") }).GetAwaiter().GetResult();

                Assert.AreEqual(TransportSendResult.Delivered, outcome.Result);
                Assert.AreEqual(1, outcome.Acknowledgement.ReportVersion);
                Assert.IsFalse(outcome.Acknowledgement.Ok);
                Assert.AreEqual(1, outcome.Acknowledgement.Received);
                Assert.AreEqual(1, outcome.Acknowledgement.Invalid);
                CollectionAssert.AreEqual(new[] { 1 }, outcome.Acknowledgement.RejectedIndices);
            }
        }

        [Test]
        public void Send_MalformedAcknowledgementBody_CompletesEventFalse()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler
            {
                StatusCode = HttpStatusCode.OK,
                ResponseBody = "{\"reportVersion\":1",
            };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler)))
            {
                TrackingSystem tracker = new TrackingSystem(
                    new TrackingConfig(),
                    transport,
                    new FakeClock(TestEvents.T0),
                    new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                    startWorker: false,
                    logger: NullTrackingLogger.Instance);

                Task<bool> delivered = tracker.SendEventAsync("uncertain");
                tracker.Flush();

                Assert.IsFalse(delivered.GetAwaiter().GetResult(),
                    "a truncated acknowledgement must never be promoted to legacy success");
                Assert.AreEqual(0, tracker.Metrics.Sent);
                Assert.AreEqual(1, tracker.Metrics.AckProtocolErrors);
            }
        }

        [Test]
        public void Send_OversizedAcknowledgementBody_IsNotLegacySuccess()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler
            {
                StatusCode = HttpStatusCode.OK,
                ResponseBody = new string('x', 65_537),
            };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler)))
            {
                TransportSendOutcome outcome = transport.SendAsync(
                    new[] { TestEvents.Message("uncertain") }).GetAwaiter().GetResult();

                Assert.AreEqual(TransportSendResult.Delivered, outcome.Result);
                Assert.AreEqual(
                    AcknowledgementParser.MALFORMED_REPORT_VERSION,
                    outcome.Acknowledgement.ReportVersion);
            }
        }

        [Test]
        public void Send_ValidForeignJsonWithoutReportVersion_RemainsLegacySuccess()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler
            {
                StatusCode = HttpStatusCode.OK,
                ResponseBody = "{\"status\":\"accepted\"}",
            };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler)))
            {
                TransportSendOutcome outcome = transport.SendAsync(
                    new[] { TestEvents.Message("legacy") }).GetAwaiter().GetResult();

                Assert.AreEqual(TransportSendResult.Delivered, outcome.Result);
                Assert.AreEqual(0, outcome.Acknowledgement.ReportVersion);
            }
        }

        [Test]
        public void Send_ReturnsFalse_OnServerError()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.InternalServerError };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, logger: NullTrackingLogger.Instance, client: new HttpClient(handler)))
            {
                TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult().Result;
                Assert.AreEqual(TransportSendResult.TransientFailure, result, "5xx is retryable");
            }
        }

        [Test]
        public void Send_EmptyBatch_IsNoOp()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler();
            using (HttpTransport transport = new HttpTransport(TestConstants.FAKE_ENDPOINT, client: new HttpClient(handler)))
            {
                TransportSendResult result = transport.SendAsync(new TrackingEvent[0]).GetAwaiter().GetResult().Result;
                Assert.AreEqual(TransportSendResult.Delivered, result);
                Assert.AreEqual(0, handler.CallCount, "no request for an empty batch");
            }
        }

        [Test]
        public void DualMode_Factory_SelectsTransport_ByConfiguredMode()
        {
            ITransport simulated = TrackingSystem.CreateDefaultTransport(
                new TrackingConfig { TransportMode = TransportMode.Simulated }, NullTrackingLogger.Instance);
            ITransport http = TrackingSystem.CreateDefaultTransport(
                new TrackingConfig { TransportMode = TransportMode.Http }, NullTrackingLogger.Instance);

            Assert.IsInstanceOf<SimulatedHttpTransport>(simulated);
            Assert.IsInstanceOf<HttpTransport>(http);

            (http as IDisposable)?.Dispose();
        }

        [Test]
        public void SendAsync_ApiKeyConfigured_AddsHeader()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.OK };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler), apiKey: "test-api-key-placeholder"))
            {
                TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("hello") }).GetAwaiter().GetResult().Result;

                Assert.AreEqual(TransportSendResult.Delivered, result);
                Assert.IsTrue(handler.LastRequestHeaders.Contains(TrackingConfig.API_KEY_HEADER_NAME));
                Assert.AreEqual(
                    "test-api-key-placeholder",
                    handler.LastRequestHeaders.GetValues(TrackingConfig.API_KEY_HEADER_NAME).First());
            }
        }

        [Test]
        public void Constructor_InjectedClient_NeverMutatesItsDefaultHeaders()
        {
            // The injected client is caller-owned shared state: the credential must ride each request, never
            // leak onto DefaultRequestHeaders (where it would tag the caller's unrelated requests and stack up).
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.OK };
            using (HttpClient shared = new HttpClient(handler))
            {
                HttpTransport first = new HttpTransport(
                    TestConstants.FAKE_ENDPOINT_TRACK, client: shared, apiKey: "key-one");
                HttpTransport second = new HttpTransport(
                    TestConstants.FAKE_ENDPOINT_TRACK, client: shared, apiKey: "key-two");

                Assert.IsFalse(shared.DefaultRequestHeaders.Contains(TrackingConfig.API_KEY_HEADER_NAME),
                    "constructing transports must not mutate the caller's client");

                first.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult();
                Assert.AreEqual(
                    "key-one",
                    handler.LastRequestHeaders.GetValues(TrackingConfig.API_KEY_HEADER_NAME).Single(),
                    "exactly one value — no cross-transport header stacking");
            }
        }

        [Test]
        public void SendAsync_NoApiKey_HeaderAbsent()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.OK };
            using (HttpTransport transport = new HttpTransport(TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler)))
            {
                TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("hello") }).GetAwaiter().GetResult().Result;

                Assert.AreEqual(TransportSendResult.Delivered, result);
                Assert.IsFalse(handler.LastRequestHeaders.Contains(TrackingConfig.API_KEY_HEADER_NAME));
            }
        }

        [Test]
        public void Constructor_MalformedApiKey_DoesNotThrow_AndNeverLogsTheKey()
        {
            // Error isolation: an invalid header value must not escape the constructor into Tracker.Init,
            // and the rejected key must never reach the log (the FormatException message embeds the value).
            RecordingLogger logger = new RecordingLogger();
            const string MALFORMED_KEY = "secrettoken\r\ninjected";
            HttpTransport transport = null;
            Assert.DoesNotThrow(() =>
                transport = new HttpTransport(TestConstants.FAKE_ENDPOINT_TRACK, logger: logger, apiKey: MALFORMED_KEY));

            Assert.IsFalse(
                logger.LoggedText.Any(text => text.Contains("secrettoken")),
                "the rejected apiKey value must never appear in any logged message or exception");
            (transport as IDisposable)?.Dispose();
        }

        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<string> LoggedText = new List<string>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
            {
                LoggedText.Add(message ?? string.Empty);
                if (exception != null)
                {
                    LoggedText.Add(exception.ToString());
                }
            }
        }

        [TestCase(HttpStatusCode.BadRequest, TransportSendResult.PermanentFailure)]          // 400
        [TestCase(HttpStatusCode.Unauthorized, TransportSendResult.PermanentFailure)]        // 401
        [TestCase(HttpStatusCode.RequestEntityTooLarge, TransportSendResult.PermanentFailure)] // 413
        [TestCase(HttpStatusCode.RequestTimeout, TransportSendResult.TransientFailure)]      // 408
        [TestCase((HttpStatusCode)429, TransportSendResult.TransientFailure)]                // 429
        [TestCase(HttpStatusCode.ServiceUnavailable, TransportSendResult.TransientFailure)]  // 503
        public void Send_ClassifiesFailureStatus_PermanentVsTransient(HttpStatusCode status, TransportSendResult expected)
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = status };
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, logger: NullTrackingLogger.Instance, client: new HttpClient(handler)))
            {
                TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult().Result;
                Assert.AreEqual(expected, result,
                    "a deterministic 4xx rejection must not be retried like a transient outage");
            }
        }

        [Test]
        public void Constructor_NonPositiveTimeout_FallsBackToDefault_NeverThrows()
        {
            // HttpClient's Timeout setter rejects zero/negative — a misconfig must not escape into Init.
            HttpTransport transport = null;
            Assert.DoesNotThrow(() =>
                transport = new HttpTransport(TestConstants.FAKE_ENDPOINT, timeout: TimeSpan.Zero));
            (transport as IDisposable)?.Dispose();
        }

        [Test]
        public void Send_Timeout_IsLogged_NotSilent()
        {
            RecordingLogger logger = new RecordingLogger();
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK, logger: logger, client: new HttpClient(new TimeoutThrowingHandler())))
            {
                TransportSendResult result = transport.SendAsync(new[] { TestEvents.Message("x") }).GetAwaiter().GetResult().Result;

                Assert.AreEqual(TransportSendResult.TransientFailure, result);
                Assert.IsTrue(logger.LoggedText.Any(text => text.Contains("timed out")),
                    "a black-holed endpoint must be visible in the logs, not indistinguishable from silence");
            }
        }

        [Test]
        public void Send_TimeoutBudget_CoversHanging2xxAcknowledgementBody_WithInjectedClient()
        {
            HangingBodyHandler handler = new HangingBodyHandler();
            ManualTimeoutSource timeout = new ManualTimeoutSource();
            RecordingLogger logger = new RecordingLogger();
            using (HttpClient client = new HttpClient(handler))
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK,
                TimeSpan.FromSeconds(7),
                logger,
                client,
                null,
                false,
                timeout.Create))
            {
                Task<TransportSendOutcome> send = transport.SendAsync(
                    new[] { TestEvents.Message("hanging-ack") });

                Assert.IsTrue(handler.Body.ReadStarted.Wait(TimeSpan.FromSeconds(1)),
                    "the handler returned 2xx headers and the transport entered the acknowledgement read");
                Assert.AreEqual(TimeSpan.FromSeconds(7), timeout.ConfiguredBudget);
                timeout.Expire();
                Assert.IsTrue(send.Wait(TimeSpan.FromSeconds(1)),
                    "expiring the configured budget must end a body read even when the stream ignores cancellation");
                Assert.AreEqual(TransportSendResult.TransientFailure, send.GetAwaiter().GetResult().Result);
                Assert.IsTrue(logger.LoggedText.Any(text => text.Contains("timed out")));
            }
        }

        [Test]
        public void Send_TimeoutWhileOpeningAcknowledgementStream_DisposesLateStream()
        {
            DeferredBodyHandler handler = new DeferredBodyHandler();
            ManualTimeoutSource timeout = new ManualTimeoutSource();
            using (HttpClient client = new HttpClient(handler))
            using (HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK,
                TimeSpan.FromSeconds(7),
                NullTrackingLogger.Instance,
                client,
                null,
                false,
                timeout.Create))
            {
                Task<TransportSendOutcome> send = transport.SendAsync(
                    new[] { TestEvents.Message("deferred-ack-stream") });

                Assert.IsTrue(handler.Body.OpenStarted.Wait(TimeSpan.FromSeconds(1)));
                timeout.Expire();
                Assert.IsTrue(send.Wait(TimeSpan.FromSeconds(1)));
                Assert.AreEqual(TransportSendResult.TransientFailure, send.GetAwaiter().GetResult().Result);

                handler.Body.CompleteOpen();
                Assert.IsTrue(handler.Body.LateStream.Disposed.Wait(TimeSpan.FromSeconds(1)),
                    "a stream produced after cancellation is abandoned and must be disposed");
            }
        }

        private sealed class ManualTimeoutSource
        {
            private CancellationTokenSource m_source;

            public TimeSpan ConfiguredBudget { get; private set; }

            public CancellationTokenSource Create(TimeSpan budget)
            {
                ConfiguredBudget = budget;
                m_source = new CancellationTokenSource();
                return m_source;
            }

            public void Expire()
            {
                Assert.IsNotNull(m_source, "the transport must create its timeout source before sending");
                m_source.Cancel();
            }
        }

        // Simulates HttpClient.Timeout expiry: SendAsync surfaces it as a TaskCanceledException while the
        // caller's token is NOT cancelled.
        private sealed class TimeoutThrowingHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new TaskCanceledException("simulated HttpClient.Timeout expiry");
        }

        private sealed class HangingBodyHandler : HttpMessageHandler
        {
            public HangingReadStream Body { get; } = new HangingReadStream();

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                HttpResponseMessage response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(Body),
                };
                return Task.FromResult(response);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Body.ReadStarted.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class DeferredBodyHandler : HttpMessageHandler
        {
            public DeferredStreamContent Body { get; } = new DeferredStreamContent();

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = Body });
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Body.OpenStarted.Dispose();
                    Body.LateStream.Disposed.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class DeferredStreamContent : HttpContent
        {
            private readonly TaskCompletionSource<Stream> m_pendingOpen =
                new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);

            public ManualResetEventSlim OpenStarted { get; } = new ManualResetEventSlim(false);
            public DisposalTrackingStream LateStream { get; } = new DisposalTrackingStream();

            public void CompleteOpen()
            {
                m_pendingOpen.TrySetResult(LateStream);
            }

            protected override Task<Stream> CreateContentReadStreamAsync()
            {
                OpenStarted.Set();
                return m_pendingOpen.Task;
            }

            protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
            {
                throw new NotSupportedException();
            }

            protected override bool TryComputeLength(out long length)
            {
                length = 0;
                return false;
            }
        }

        private sealed class DisposalTrackingStream : MemoryStream
        {
            public ManualResetEventSlim Disposed { get; } = new ManualResetEventSlim(false);

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Disposed.Set();
                }
                base.Dispose(disposing);
            }
        }

        private sealed class HangingReadStream : Stream
        {
            private readonly TaskCompletionSource<int> m_pendingRead =
                new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

            public ManualResetEventSlim ReadStarted { get; } = new ManualResetEventSlim(false);

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            public override Task<int> ReadAsync(
                byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                ReadStarted.Set();
                return m_pendingRead.Task;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                throw new NotSupportedException();
            }

            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    m_pendingRead.TrySetException(new ObjectDisposedException(nameof(HangingReadStream)));
                }
                base.Dispose(disposing);
            }
        }

        [Test]
        public void DualMode_Factory_Warns_WhenACustomEndpointFallsBackToSimulated()
        {
            RecordingLogger logger = new RecordingLogger();

            ITransport transport = TrackingSystem.CreateDefaultTransport(
                new TrackingConfig { Endpoint = "https://real-server.example" }, logger);

            Assert.IsInstanceOf<SimulatedHttpTransport>(transport);
            Assert.IsTrue(logger.LoggedText.Any(text => text.Contains("SIMULATED")),
                "the silent no-delivery integration trap must be logged");
        }

        [Test]
        public void Tracker_RoutesEvents_ThroughInjectedHttpTransport()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler { StatusCode = HttpStatusCode.OK };
            HttpTransport http = new HttpTransport(TestConstants.FAKE_ENDPOINT_TRACK, client: new HttpClient(handler));
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig { TransportMode = TransportMode.Http },
                http,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                delayer: new RecordingDelayer(),
                logger: NullTrackingLogger.Instance);

            tracker.SendEvent("routed");
            tracker.Flush();

            Assert.AreEqual(1, handler.CallCount);
            StringAssert.Contains("routed", handler.LastBody);
        }
    }
}
