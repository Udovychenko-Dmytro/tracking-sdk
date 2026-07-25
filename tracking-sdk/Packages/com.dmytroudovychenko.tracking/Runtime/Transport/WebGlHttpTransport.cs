using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Real HTTP transport for WebGL builds: POSTs the JSON-serialized batch via <see cref="UnityWebRequest"/>,
    /// marshaled onto the main thread. The counterpart to <see cref="HttpTransport"/> on platforms with a
    /// socket stack — WebGL has none, and <c>UnityWebRequest</c> is main-thread/engine-affinity restricted.
    /// </summary>
    /// <remarks>
    /// Two seams make this testable without a real Unity frame or network: <see cref="IWebRequestSender"/>
    /// (the POST itself) and <see cref="IMainThreadPoster"/> (the marshal). Construct on the main thread when
    /// omitting <paramref name="poster"/> — the default <see cref="MainThreadDispatcher"/> is resolved eagerly
    /// in the constructor, never from <see cref="SendAsync"/> (which may run on a worker thread).
    /// </remarks>
    public sealed class WebGlHttpTransport : ITransport
    {
        private readonly string m_endpoint;
        private readonly IWebRequestSender m_sender;
        private readonly ITrackingLogger m_logger;
        private readonly IReadOnlyDictionary<string, string> m_headers;
        private readonly TimeSpan m_httpTimeout;
        private readonly IMainThreadPoster m_poster;

        public WebGlHttpTransport(
            string endpoint,
            IWebRequestSender sender = null,
            ITrackingLogger logger = null,
            IMainThreadPoster poster = null,
            IReadOnlyDictionary<string, string> headers = null,
            TimeSpan? httpTimeout = null)
        {
            m_endpoint = string.IsNullOrEmpty(endpoint) ? TrackingConfig.DEFAULT_ENDPOINT : endpoint;
            m_sender = sender ?? new UnityWebRequestSender();
            m_logger = logger ?? NullTrackingLogger.Instance;
            m_poster = poster ?? MainThreadDispatcher.GetOrCreate();
            m_headers = headers;
            // A zero/negative or oversized timeout would disable UnityWebRequest's engine budget after its
            // integer-seconds conversion — a black-holed request could then hold the single send slot forever.
            TimeSpan resolvedTimeout = httpTimeout ?? TrackingConfig.DEFAULT_HTTP_TIMEOUT;
            m_httpTimeout = resolvedTimeout > TimeSpan.Zero && resolvedTimeout.TotalMilliseconds <= int.MaxValue
                ? resolvedTimeout
                : TrackingConfig.DEFAULT_HTTP_TIMEOUT;
        }

        public Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
        {
            if (batch == null || batch.Count == 0) return Task.FromResult(TransportSendOutcome.DeliveredWithoutAcknowledgement);

            string json;
            try
            {
                json = EventSerializer.ToJson(batch);
            }
            catch (Exception e)
            {
                // Error isolation: serialization must fail the send cleanly, not throw into the dispatcher.
                m_logger.Log(TrackingLogLevel.Warning, $"serializing batch for {m_endpoint} threw: {e.Message}");
                return Task.FromResult(TransportSendOutcome.TransientFailure);
            }
            // Inline completion (no RunContinuationsAsynchronously): on WebGL the awaiter's continuation must
            // run on the completing main thread — there is no ThreadPool to schedule it anywhere else.
            TaskCompletionSource<TransportSendOutcome> completion = new TaskCompletionSource<TransportSendOutcome>();

            async Task WorkAsync()
            {
                try
                {
                    // Context-preserving await (no ConfigureAwait(false)): on WebGL the main-thread sync
                    // context is the only scheduler that ever runs continuations — there is no ThreadPool.
                    WebRequestResult result = await m_sender.PostAsync(m_endpoint, json, m_headers, m_httpTimeout, cancellationToken);
                    completion.TrySetResult(BuildOutcome(result));
                }
                catch (Exception e)
                {
                    // Error isolation: a misbehaving sender must never fault the dispatcher's await.
                    m_logger.Log(TrackingLogLevel.Warning, $"POST {m_endpoint} threw: {e.Message}");
                    completion.TrySetResult(TransportSendOutcome.TransientFailure);
                }
            }

            m_poster.Post(() => { _ = WorkAsync(); });
            return completion.Task;
        }

        // Delivered → parse a receiver acknowledgement from the body. Empty/valid foreign JSON is legacy
        // success; malformed non-empty content becomes an invalid report for BatchSender to reject.
        // A failure classification carries through as transient/permanent.
        private static TransportSendOutcome BuildOutcome(WebRequestResult result)
        {
            if (result.Classification == TransportSendResult.Delivered)
            {
                return AcknowledgementParser.TryParse(result.ResponseBody, out ServerAcknowledgement acknowledgement)
                    ? TransportSendOutcome.Delivered(acknowledgement)
                    : TransportSendOutcome.DeliveredWithoutAcknowledgement;
            }
            return result.Classification == TransportSendResult.PermanentFailure
                ? TransportSendOutcome.PermanentFailure
                : TransportSendOutcome.TransientFailure;
        }
    }
}
