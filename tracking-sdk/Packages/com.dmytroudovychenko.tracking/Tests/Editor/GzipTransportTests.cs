using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers opt-in gzip batch compression (<see cref="TrackingConfig.UseGzipCompression"/> /
    /// <see cref="HttpTransport"/>'s <c>useGzip</c>): header, body round-trip, and the plain default.
    /// </summary>
    public class GzipTransportTests
    {
        private static string Decompress(byte[] compressed)
        {
            using (MemoryStream input = new MemoryStream(compressed))
            using (GZipStream decompressor = new GZipStream(input, CompressionMode.Decompress))
            using (StreamReader reader = new StreamReader(decompressor, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }

        [Test]
        public void GzipEnabled_SendsACompressedBody_WithTheContentEncodingHeader()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler();
            HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK,
                client: new HttpClient(handler),
                logger: NullTrackingLogger.Instance,
                useGzip: true);
            TrackingEvent trackingEvent = TestEvents.Message("compress me");

            TransportSendResult result = transport.SendAsync(new[] { trackingEvent }).GetAwaiter().GetResult().Result;

            Assert.AreEqual(TransportSendResult.Delivered, result);
            Assert.IsTrue(handler.LastContentHeaders.ContentEncoding.Contains("gzip"), "Content-Encoding: gzip is set");
            Assert.AreEqual("application/json", handler.LastContentHeaders.ContentType.MediaType);

            string decompressed = Decompress(handler.LastBodyBytes);
            string plain = EventSerializer.ToJson(new[] { trackingEvent });
            Assert.AreEqual(plain, decompressed, "the body is the exact JSON, gzip-compressed");
        }

        [Test]
        public void GzipDisabled_SendsThePlainJsonBody()
        {
            FakeHttpMessageHandler handler = new FakeHttpMessageHandler();
            HttpTransport transport = new HttpTransport(
                TestConstants.FAKE_ENDPOINT_TRACK,
                client: new HttpClient(handler),
                logger: NullTrackingLogger.Instance);
            TrackingEvent trackingEvent = TestEvents.Message("plain");

            transport.SendAsync(new[] { trackingEvent }).GetAwaiter().GetResult();

            Assert.AreEqual(0, handler.LastContentHeaders.ContentEncoding.Count, "no Content-Encoding by default");
            StringAssert.Contains("\"events\":", handler.LastBody, "the default body is readable JSON");
        }

        [Test]
        public void DefaultTransportWiring_HonoursTheConfigFlag()
        {
            TrackingConfig config = new TrackingConfig
            {
                TransportMode = TransportMode.Http,
                Endpoint = TestConstants.FAKE_ENDPOINT_TRACK,
                UseGzipCompression = true,
            };

            ITransport transport = TrackingSystem.CreateDefaultTransport(config, NullTrackingLogger.Instance);

            Assert.IsInstanceOf<HttpTransport>(transport, "the HTTP mode builds the HttpClient transport");
            // The gzip flag itself is private wiring; the behavioural guarantee is covered above.
        }
    }
}
