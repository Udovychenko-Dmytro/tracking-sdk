using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Production <see cref="IWebRequestSender"/>: POSTs via <see cref="UnityWebRequest"/>, the only HTTP
    /// path available on WebGL (no socket stack for <see cref="System.Net.Http.HttpClient"/>).
    /// </summary>
    /// <remarks>
    /// Must be called from the main thread — <see cref="UnityWebRequest"/> requires engine affinity.
    /// <see cref="WebGlHttpTransport"/> guarantees this via <see cref="IMainThreadPoster"/>.
    /// </remarks>
    public sealed class UnityWebRequestSender : IWebRequestSender
    {
        private const string CONTENT_TYPE_HEADER = "Content-Type";
        private const string CONTENT_TYPE_JSON = "application/json";
        private const string OVERSIZED_ACKNOWLEDGEMENT_MARKER = "{malformed:acknowledgement-too-large";

        public Task<WebRequestResult> PostAsync(
            string url, string jsonBody, IReadOnlyDictionary<string, string> headers, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            // Fast path: an already-cancelled token must not build/send a request — Register's callback would
            // fire synchronously before SendWebRequest(), leaving the request sent anyway and never disposed.
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(new WebRequestResult(TransportSendResult.TransientFailure, 0, null));
            }

            // Inline completion (no RunContinuationsAsynchronously): the completed callback runs on the main
            // thread, and on WebGL the awaiter's continuation must run there too (no ThreadPool exists).
            TaskCompletionSource<WebRequestResult> completion = new TaskCompletionSource<WebRequestResult>();

            UnityWebRequest request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
            CancellationTokenRegistration registration = default;
            try
            {
                byte[] bodyBytes = Encoding.UTF8.GetBytes(jsonBody ?? string.Empty);
                request.uploadHandler = new UploadHandlerRaw(bodyBytes);
                request.downloadHandler = new BoundedAcknowledgementDownloadHandler();
                request.SetRequestHeader(CONTENT_TYPE_HEADER, CONTENT_TYPE_JSON);

                // Engine-level budget so a black-holed request resolves false instead of pending forever —
                // the dispatcher awaits this task while holding its single send slot.
                int timeoutSeconds = (int)Math.Ceiling(timeout.TotalSeconds);
                if (timeoutSeconds > 0)
                {
                    request.timeout = timeoutSeconds;
                }

                if (headers != null)
                {
                    foreach (KeyValuePair<string, string> header in headers)
                    {
                        request.SetRequestHeader(header.Key, header.Value);
                    }
                }

                registration = cancellationToken.Register(() =>
                {
                    request.Abort();
                    completion.TrySetResult(new WebRequestResult(TransportSendResult.TransientFailure, 0, null));
                });

                UnityWebRequestAsyncOperation operation = request.SendWebRequest();
                operation.completed += _ =>
                {
                    completion.TrySetResult(Classify(request));
                    registration.Dispose();
                    request.Dispose();
                };
            }
            catch (Exception)
            {
                // Error isolation: a malformed header value / send failure must neither throw into the caller
                // (WebGlHttpTransport.Work) nor leak the request. Never log the exception — it can embed the value.
                registration.Dispose();
                request.Dispose();
                return Task.FromResult(new WebRequestResult(TransportSendResult.TransientFailure, 0, null));
            }

            return completion.Task;
        }

        // Success → Delivered (with the response body, so the transport can parse an acknowledgement); an HTTP
        // error status → transient-vs-permanent by code; connection/data errors and aborts → transient.
        private static WebRequestResult Classify(UnityWebRequest request)
        {
            int status = (int)request.responseCode;
            BoundedAcknowledgementDownloadHandler boundedHandler =
                request.downloadHandler as BoundedAcknowledgementDownloadHandler;
            string body = boundedHandler != null ? boundedHandler.ResponseText : request.downloadHandler?.text;
            if (request.result == UnityWebRequest.Result.Success)
            {
                return new WebRequestResult(TransportSendResult.Delivered, status, body);
            }
            if (request.result == UnityWebRequest.Result.ProtocolError)
            {
                return new WebRequestResult(HttpStatusClassifier.ClassifyFailureStatus(request.responseCode), status, body);
            }
            return new WebRequestResult(TransportSendResult.TransientFailure, status, body);
        }

        /// <summary>
        /// Scripted handler that keeps at most 64 KiB. Once the body crosses the cap it consumes and
        /// discards the rest, then exposes a malformed marker so the already-delivered request becomes an
        /// acknowledgement violation instead of a retry (which could duplicate accepted events).
        /// </summary>
        private sealed class BoundedAcknowledgementDownloadHandler : DownloadHandlerScript
        {
            private const int RECEIVE_BUFFER_BYTES = 4_096;

            private readonly MemoryStream m_content = new MemoryStream();
            private bool m_oversized;

            public BoundedAcknowledgementDownloadHandler()
                : base(new byte[RECEIVE_BUFFER_BYTES])
            {
            }

            public string ResponseText => m_oversized
                ? OVERSIZED_ACKNOWLEDGEMENT_MARKER
                : Encoding.UTF8.GetString(m_content.GetBuffer(), 0, (int)m_content.Length);

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0 || m_oversized)
                {
                    return true;
                }
                if (m_content.Length + dataLength > AcknowledgementParser.MAX_BODY_UTF8_BYTES)
                {
                    m_oversized = true;
                    m_content.SetLength(0);
                    return true;
                }
                m_content.Write(data, 0, dataLength);
                return true;
            }

            protected override byte[] GetData()
            {
                return m_oversized ? Array.Empty<byte>() : m_content.ToArray();
            }

            protected override string GetText() => ResponseText;
        }
    }
}
