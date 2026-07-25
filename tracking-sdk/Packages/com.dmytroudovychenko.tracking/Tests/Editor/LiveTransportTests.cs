using System;
using System.Net;
using System.Net.Http;
using System.Text;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Opt-in end-to-end tests against a configured PHP receiver; excluded from the default/CI run.
    /// </summary>
    public sealed class LiveTransportTests
    {
        private const string PROJECT_TOKEN_ENVIRONMENT_VARIABLE = "TRACKING_LIVE_PROJECT_TOKEN";

        [Test, Category("Live")]
        [Explicit("Hits a configured live receiver over HTTP; run on demand, not in the default/CI suite.")]
        public void Posts_RealBatch_AndServerAccepts()
        {
            string endpoint = Environment.GetEnvironmentVariable("TRACKING_LIVE_ENDPOINT")
                ?? TestConstants.LIVE_ENDPOINT;
            string projectToken = Environment.GetEnvironmentVariable(PROJECT_TOKEN_ENVIRONMENT_VARIABLE);
            using (HttpTransport transport = new HttpTransport(
                endpoint,
                logger: NullTrackingLogger.Instance,
                apiKey: projectToken))
            {
                TransportSendResult result = transport.SendAsync(new[]
                {
                    TestEvents.Message("live-smoke-1"),
                    TestEvents.Message("live-smoke-2"),
                }).GetAwaiter().GetResult().Result;

                Assert.AreEqual(TransportSendResult.Delivered, result,
                    "the live endpoint should accept the batch with a 2xx response");
            }
        }

        [Test, Category("Live")]
        [Explicit("Posts one intentionally invalid wire event to the configured live receiver.")]
        public void Posts_MixedBatch_ServerQuarantinesInvalidEvent()
        {
            string endpoint = Environment.GetEnvironmentVariable("TRACKING_LIVE_ENDPOINT")
                ?? TestConstants.LIVE_ENDPOINT;
            string validId = Guid.NewGuid().ToString("N");
            string invalidId = Guid.NewGuid().ToString("N");
            long timestampMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string validEvent = $"{{\"id\":\"{validId}\",\"type\":\"event\"," +
                $"\"name\":\"live-invalid-control\",\"ts\":{timestampMs},\"payload\":[]}}";
            string invalidEvent = $"{{\"id\":\"{invalidId}\",\"type\":\"event\"," +
                $"\"name\":\"\",\"ts\":{timestampMs},\"payload\":[]}}";
            string body = $"{{\"version\":2,\"events\":[{validEvent},{invalidEvent}]}}";
            string projectToken = Environment.GetEnvironmentVariable(PROJECT_TOKEN_ENVIRONMENT_VARIABLE);

            using (HttpClient client = new HttpClient())
            using (StringContent content = new StringContent(body, Encoding.UTF8, "application/json"))
            {
                client.Timeout = new TrackingConfig().HttpTimeout;
                if (!string.IsNullOrEmpty(projectToken))
                {
                    Assert.IsTrue(
                        client.DefaultRequestHeaders.TryAddWithoutValidation(
                            TrackingConfig.API_KEY_HEADER_NAME,
                            projectToken),
                        "TRACKING_LIVE_PROJECT_TOKEN must be a valid HTTP header value");
                }
                using (HttpResponseMessage response = client.PostAsync(endpoint, content).GetAwaiter().GetResult())
                {
                    string responseBody = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, responseBody);
                    Assert.IsTrue(
                        AcknowledgementParser.TryParse(responseBody, out ServerAcknowledgement acknowledgement),
                        "receiver should return a versioned acknowledgement: " + responseBody);
                    Assert.IsTrue(ServerAcknowledgementValidator.IsConsistent(2, acknowledgement), responseBody);
                    Assert.AreEqual(1, acknowledgement.Received);
                    Assert.AreEqual(1, acknowledgement.Invalid);
                    CollectionAssert.AreEqual(new[] { 1 }, acknowledgement.RejectedIndices);
                    Assert.IsTrue(acknowledgement.HasQuarantineStatus);
                    Assert.IsTrue(acknowledgement.QuarantineStored);
                    StringAssert.Contains(
                        "\"quarantineStored\":true",
                        responseBody,
                        "receiver should confirm that every rejected event reached private quarantine storage");
                    StringAssert.Contains(
                        "\"reason\":\"invalid event name\"",
                        responseBody,
                        "receiver should identify the intentionally invalid event-name failure");
                    TestContext.WriteLine(
                        $"[live-invalid] validId={validId} invalidId={invalidId} " +
                        $"received={acknowledgement.Received} invalid={acknowledgement.Invalid} quarantine=confirmed");
                }
            }
        }
    }
}
