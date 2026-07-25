using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Test <see cref="IWebRequestSender"/> that records every call and returns a configurable result,
    /// so <see cref="WebGlHttpTransport"/> is testable without a real <c>UnityWebRequest</c>/network.
    /// </summary>
    public sealed class FakeWebRequestSender : IWebRequestSender
    {
        /// <summary>One recorded <see cref="PostAsync"/> invocation.</summary>
        public sealed class Call
        {
            public string Url;
            public string JsonBody;
            public IReadOnlyDictionary<string, string> Headers;
            public System.TimeSpan Timeout;
        }

        private readonly List<Call> m_calls = new List<Call>();

        /// <summary>Classification returned by every <see cref="PostAsync"/> call.</summary>
        public TransportSendResult NextResult { get; set; } = TransportSendResult.Delivered;

        /// <summary>HTTP status stamped on the returned <see cref="WebRequestResult"/>.</summary>
        public int NextStatus { get; set; } = 200;

        /// <summary>Response body stamped on the returned <see cref="WebRequestResult"/> (e.g. an acknowledgement JSON).</summary>
        public string NextResponseBody { get; set; }

        /// <summary>When set, <see cref="PostAsync"/> throws this instead of returning a result.</summary>
        public System.Exception ThrowOnPost { get; set; }

        public string LastUrl => m_calls.Count == 0 ? null : m_calls[m_calls.Count - 1].Url;
        public string LastJsonBody => m_calls.Count == 0 ? null : m_calls[m_calls.Count - 1].JsonBody;
        public IReadOnlyDictionary<string, string> LastHeaders => m_calls.Count == 0 ? null : m_calls[m_calls.Count - 1].Headers;
        public System.TimeSpan? LastTimeout => m_calls.Count == 0 ? (System.TimeSpan?)null : m_calls[m_calls.Count - 1].Timeout;
        public int CallCount => m_calls.Count;
        public IReadOnlyList<Call> Calls => m_calls;

        public Task<WebRequestResult> PostAsync(
            string url, string jsonBody, IReadOnlyDictionary<string, string> headers, System.TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            m_calls.Add(new Call { Url = url, JsonBody = jsonBody, Headers = headers, Timeout = timeout });
            if (ThrowOnPost != null)
            {
                throw ThrowOnPost;
            }
            return Task.FromResult(new WebRequestResult(NextResult, NextStatus, NextResponseBody));
        }
    }
}
