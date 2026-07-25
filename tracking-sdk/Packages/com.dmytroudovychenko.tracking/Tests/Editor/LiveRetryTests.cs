using System;
using System.Net.Http;
using NUnit.Framework;
using UnityEngine;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Opt-in live retry test: configured fail-first is deterministic; otherwise <c>?fail=20</c> is used.
    /// </summary>
    /// <remarks>Drives a full <see cref="TrackingSystem"/> over real HTTP and requires recovery after
    /// at least one transient failure; excluded from the default/CI run.</remarks>
    public sealed class LiveRetryTests
    {
        private const string PROJECT_TOKEN_ENVIRONMENT_VARIABLE = "TRACKING_LIVE_PROJECT_TOKEN";
        private const string CONTROL_TOKEN_ENVIRONMENT_VARIABLE = "TRACKING_LIVE_CHAOS_CONTROL_TOKEN";
        private const string FAIL_FIRST_TEMPLATE_ENVIRONMENT_VARIABLE =
            "TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE";
        private const string CONTROL_TOKEN_HEADER_NAME = "X-Tracking-Control-Token";
        private const string RUN_ID_PLACEHOLDER = "{runId}";
        private const int DETERMINISTIC_EVENT_COUNT = 8;
        private const int RANDOM_EVENT_COUNT = 80;

        [Test, Category("Live"), Explicit("Hits a configured live receiver over HTTP; run on demand, not in the default/CI suite.")]
        public void Retries_RecoverFrom_A_FlakyServer()
        {
            string runId = Guid.NewGuid().ToString("N");
            string endpointTemplate = Environment.GetEnvironmentVariable(
                FAIL_FIRST_TEMPLATE_ENVIRONMENT_VARIABLE);
            string controlToken = Environment.GetEnvironmentVariable(CONTROL_TOKEN_ENVIRONMENT_VARIABLE);
            bool hasEndpointTemplate = !string.IsNullOrWhiteSpace(endpointTemplate);
            if (hasEndpointTemplate && !endpointTemplate.Contains(RUN_ID_PLACEHOLDER))
            {
                Assert.Fail(
                    "TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE must contain the {runId} placeholder");
            }
            bool deterministic = hasEndpointTemplate;
            string endpoint = deterministic
                ? endpointTemplate.Replace(RUN_ID_PLACEHOLDER, runId)
                : Environment.GetEnvironmentVariable("TRACKING_LIVE_CHAOS_ENDPOINT")
                    ?? TestConstants.CHAOS_ENDPOINT;
            int eventCount = deterministic ? DETERMINISTIC_EVENT_COUNT : RANDOM_EVENT_COUNT;
            string projectToken = Environment.GetEnvironmentVariable(PROJECT_TOKEN_ENVIRONMENT_VARIABLE);
            TrackingConfig config = new TrackingConfig
            {
                BatchSize = 1,
                MaxRetryAttempts = 12,
                UserId = "live-test",
            };

            using (HttpClient client = new HttpClient())
            {
                if (deterministic && !string.IsNullOrWhiteSpace(controlToken))
                {
                    Assert.IsTrue(
                        client.DefaultRequestHeaders.TryAddWithoutValidation(
                            CONTROL_TOKEN_HEADER_NAME,
                            controlToken),
                        "TRACKING_LIVE_CHAOS_CONTROL_TOKEN must be a valid HTTP header value");
                }
                using (HttpTransport transport = new HttpTransport(
                    endpoint,
                    logger: NullTrackingLogger.Instance,
                    client: client,
                    apiKey: projectToken))
                using (TrackingSystem tracker = new TrackingSystem(
                    config,
                    transport,
                    startWorker: false,
                    delayer: new RecordingDelayer(),
                    logger: NullTrackingLogger.Instance))
                {
                    for (int i = 0; i < eventCount; i++)
                    {
                        tracker.SendEvent("retry_live_" + i);
                    }

                    tracker.FlushAsync().GetAwaiter().GetResult();

                    TrackingMetricsSnapshot metrics = tracker.Metrics;
                    string mode = deterministic ? "fail-first" : "random";
                    Debug.Log($"[live-retry] mode={mode} runId={runId} {metrics}");

                    Assert.AreEqual(
                        eventCount,
                        metrics.Sent,
                        "every event delivered despite transient failures");
                    Assert.Greater(metrics.Retried, 0L, "the live run must exercise at least one retry");
                    if (deterministic)
                    {
                        Assert.AreEqual(1L, metrics.Retried, "fail-first should inject exactly one retry");
                    }
                    Assert.AreEqual(0, metrics.GivenUp, "nothing given up after retries");
                    Assert.AreEqual(0, tracker.DeadLetter.Count, "nothing dead-lettered");
                }
            }
        }
    }
}
