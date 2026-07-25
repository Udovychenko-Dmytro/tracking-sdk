using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Real HTTP transport: POSTs the JSON-serialized batch to the configured endpoint.
    /// </summary>
    /// <remarks>
    /// Built on <see cref="HttpClient"/> rather than <c>UnityWebRequest</c> because the delivery worker
    /// runs on a background thread and <c>UnityWebRequest</c> is main-thread-only; <see cref="HttpClient"/>
    /// is thread-safe and thread-agnostic. (WebGL is the exception — it has no socket stack, so
    /// <see cref="TrackingSystem.CreateDefaultTransport"/> selects <see cref="WebGlHttpTransport"/> there instead.)
    /// <para>For tests, a fake <see cref="HttpMessageHandler"/> can be injected via <paramref name="client"/>
    /// so the serialize → POST → status-mapping path is verified without any real network.</para>
    /// </remarks>
    public sealed class HttpTransport : ITransport, IDisposable
    {
        private readonly string m_endpoint;
        private readonly HttpClient m_client;
        private readonly ITrackingLogger m_logger;
        private readonly bool m_ownsClient;
        private readonly string m_apiKey;
        private readonly bool m_useGzip;
        private readonly TimeSpan m_httpTimeout;
        private readonly Func<TimeSpan, CancellationTokenSource> m_timeoutSourceFactory;

        /// <param name="useGzip">Gzip-compress the POST body (<c>Content-Encoding: gzip</c>); the server
        /// must accept compressed bodies (see <see cref="TrackingConfig.UseGzipCompression"/>).</param>
        public HttpTransport(
            string endpoint,
            TimeSpan? timeout = null,
            ITrackingLogger logger = null,
            HttpClient client = null,
            string apiKey = null,
            bool useGzip = false)
            : this(endpoint, timeout, logger, client, apiKey, useGzip, CreateTimeoutSource)
        {
        }

        internal HttpTransport(
            string endpoint,
            TimeSpan? timeout,
            ITrackingLogger logger,
            HttpClient client,
            string apiKey,
            bool useGzip,
            Func<TimeSpan, CancellationTokenSource> timeoutSourceFactory)
        {
            m_endpoint = string.IsNullOrEmpty(endpoint) ? TrackingConfig.DEFAULT_ENDPOINT : endpoint;
            m_logger = logger ?? NullTrackingLogger.Instance;
            m_useGzip = useGzip;
            m_timeoutSourceFactory = timeoutSourceFactory ?? CreateTimeoutSource;

            // Own one budget for headers + body even with an injected client: ResponseHeadersRead ends
            // HttpClient.Timeout at the headers, so SendAsync carries a linked token through the ack read.
            TimeSpan resolvedTimeout = timeout ?? TrackingConfig.DEFAULT_HTTP_TIMEOUT;
            m_httpTimeout = resolvedTimeout > TimeSpan.Zero && resolvedTimeout.TotalMilliseconds <= int.MaxValue
                ? resolvedTimeout
                : TrackingConfig.DEFAULT_HTTP_TIMEOUT;

            if (client != null)
            {
                m_client = client;
                m_ownsClient = false;
            }
            else
            {
                // The linked CTS below owns the timeout so one budget spans headers and response content.
                m_client = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
                m_ownsClient = true;
            }

            // Attached per-request in SendAsync, never via DefaultRequestHeaders: an injected client is
            // caller-owned shared state — mutating it would leak the credential onto unrelated requests.
            if (!string.IsNullOrEmpty(apiKey))
            {
                m_apiKey = ValidateApiKeyOrNull(apiKey);
            }
        }

        private static CancellationTokenSource CreateTimeoutSource(TimeSpan timeout)
        {
            CancellationTokenSource source = new CancellationTokenSource();
            source.CancelAfter(timeout);
            return source;
        }

        // Validates the header value once (against a throwaway message), so a malformed key logs a single
        // warning here instead of failing every send. Never log the exception — it embeds the value.
        private string ValidateApiKeyOrNull(string apiKey)
        {
            try
            {
                using (HttpRequestMessage probe = new HttpRequestMessage())
                {
                    probe.Headers.Add(TrackingConfig.API_KEY_HEADER_NAME, apiKey);
                }
                return apiKey;
            }
            catch (Exception)
            {
                m_logger.Log(TrackingLogLevel.Warning, $"HttpTransport: {TrackingConfig.API_KEY_HEADER_NAME} header rejected (malformed apiKey) — sending without it.");
                return null;
            }
        }

        public async Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
        {
            if (batch == null || batch.Count == 0) return TransportSendOutcome.DeliveredWithoutAcknowledgement;

            CancellationTokenSource timeoutSource = m_timeoutSourceFactory(m_httpTimeout);
            CancellationTokenSource requestSource =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutSource.Token);
            CancellationToken requestToken = requestSource.Token;
            try
            {
                string json = EventSerializer.ToJson(batch);
                using (HttpContent content = BuildContent(json))
                using (HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, m_endpoint) { Content = content })
                {
                    if (m_apiKey != null)
                    {
                        request.Headers.Add(TrackingConfig.API_KEY_HEADER_NAME, m_apiKey); // pre-validated in the ctor
                    }
                    using (HttpResponseMessage response = await m_client.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false))
                    {
                        if (response.IsSuccessStatusCode)
                        {
                            return await ReadOutcomeAsync(response, requestToken).ConfigureAwait(false);
                        }

                        TransportSendResult classified = HttpStatusClassifier.ClassifyFailureStatus((int)response.StatusCode);
                        m_logger.Log(TrackingLogLevel.Warning,
                            $"POST {m_endpoint} failed: HTTP {(int)response.StatusCode} ({(classified == TransportSendResult.PermanentFailure ? "permanent" : "transient")})",
                            new Dictionary<string, object>
                            {
                                ["endpoint"] = m_endpoint,
                                ["status"] = (int)response.StatusCode,
                                ["permanent"] = classified == TransportSendResult.PermanentFailure,
                            });
                        return classified == TransportSendResult.PermanentFailure
                            ? TransportSendOutcome.PermanentFailure
                            : TransportSendOutcome.TransientFailure;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                m_logger.Log(TrackingLogLevel.Warning,
                    $"POST {m_endpoint} timed out (configured full-response budget: {m_httpTimeout.TotalSeconds:0.###}s)");
                return TransportSendOutcome.TransientFailure;
            }
            catch (OperationCanceledException)
            {
                return TransportSendOutcome.TransientFailure;
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Warning, $"POST {m_endpoint} threw: {e.Message}");
                return TransportSendOutcome.TransientFailure;
            }
            finally
            {
                requestSource.Dispose();
                timeoutSource.Dispose();
            }
        }

        // Bounds the 2xx acknowledgement: empty/valid foreign JSON stays legacy; invalid content violates
        // the protocol. Do not retry because the server may already have accepted part of the batch.
        private static async Task<TransportSendOutcome> ReadOutcomeAsync(
            HttpResponseMessage response, CancellationToken cancellationToken)
        {
            if (response.Content == null)
            {
                return TransportSendOutcome.DeliveredWithoutAcknowledgement;
            }
            long? contentLength = response.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > AcknowledgementParser.MAX_BODY_UTF8_BYTES)
            {
                return TransportSendOutcome.Delivered(AcknowledgementParser.MalformedAcknowledgement);
            }

            try
            {
                Task<Stream> openStream = response.Content.ReadAsStreamAsync();
                using (Stream stream = await AwaitWithCancellation(
                    openStream, cancellationToken, abandoned => abandoned.Dispose()).ConfigureAwait(false))
                using (MemoryStream bounded = new MemoryStream())
                {
                    byte[] buffer = new byte[4_096];
                    int remaining = AcknowledgementParser.MAX_BODY_UTF8_BYTES + 1;
                    while (remaining > 0)
                    {
                        Task<int> readTask = stream.ReadAsync(
                            buffer, 0, Math.Min(buffer.Length, remaining), cancellationToken);
                        int read = await AwaitWithCancellation(readTask, cancellationToken).ConfigureAwait(false);
                        if (read == 0)
                        {
                            string body = Encoding.UTF8.GetString(bounded.ToArray());
                            return AcknowledgementParser.TryParse(body, out ServerAcknowledgement acknowledgement)
                                ? TransportSendOutcome.Delivered(acknowledgement)
                                : TransportSendOutcome.DeliveredWithoutAcknowledgement;
                        }
                        bounded.Write(buffer, 0, read);
                        remaining -= read;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                return TransportSendOutcome.Delivered(AcknowledgementParser.MalformedAcknowledgement);
            }
            return TransportSendOutcome.Delivered(AcknowledgementParser.MalformedAcknowledgement);
        }

        // Some HttpContent/Stream implementations ignore their cancellation token. Race them explicitly
        // so caller cancellation and the configured timeout can still release the dispatcher's send slot.
        private static async Task<T> AwaitWithCancellation<T>(
            Task<T> operation,
            CancellationToken cancellationToken,
            Action<T> disposeAbandonedResult = null)
        {
            if (operation.IsCompleted || !cancellationToken.CanBeCanceled)
            {
                return await operation.ConfigureAwait(false);
            }

            TaskCompletionSource<bool> cancelledSignal =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (cancellationToken.Register(() => cancelledSignal.TrySetResult(true)))
            {
                Task winner = await Task.WhenAny(operation, cancelledSignal.Task).ConfigureAwait(false);
                if (winner == operation)
                {
                    return await operation.ConfigureAwait(false);
                }
            }

            ObserveAbandonedOperation(operation, disposeAbandonedResult);
            throw new OperationCanceledException(cancellationToken);
        }

        private static void ObserveAbandonedOperation<T>(
            Task<T> operation,
            Action<T> disposeAbandonedResult)
        {
            operation.ContinueWith(
                completed =>
                {
                    if (completed.IsFaulted)
                    {
                        _ = completed.Exception;
                    }
                    else if (completed.Status == TaskStatus.RanToCompletion && disposeAbandonedResult != null)
                    {
                        try
                        {
                            disposeAbandonedResult(completed.Result);
                        }
                        catch (Exception)
                        {
                            // Best-effort cleanup of a result that arrived after cancellation.
                        }
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // Failed compression degrades to the plain body for this send (logged) — never a lost batch.
        private HttpContent BuildContent(string json)
        {
            if (m_useGzip)
            {
                try
                {
                    ByteArrayContent content = new ByteArrayContent(Gzip(Encoding.UTF8.GetBytes(json)));
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                    content.Headers.ContentEncoding.Add("gzip");
                    return content;
                }
                catch (Exception e)
                {
                    m_logger.Log(TrackingLogLevel.Warning, "gzip compression failed; sending uncompressed", e);
                }
            }
            return new StringContent(json, Encoding.UTF8, "application/json");
        }

        private static byte[] Gzip(byte[] payload)
        {
            using (MemoryStream output = new MemoryStream())
            {
                using (GZipStream compressor = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    compressor.Write(payload, 0, payload.Length);
                }
                return output.ToArray();
            }
        }

        public void Dispose()
        {
            if (m_ownsClient)
            {
                m_client.Dispose();
            }
        }
    }
}
