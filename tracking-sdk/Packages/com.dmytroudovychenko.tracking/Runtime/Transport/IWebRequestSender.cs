using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Abstraction over "POST a JSON body over HTTP". The test seam for <see cref="WebGlHttpTransport"/>
    /// so it can be unit-tested without touching real <c>UnityWebRequest</c> or the network.
    /// </summary>
    public interface IWebRequestSender
    {
        /// <param name="timeout">Per-request budget; a stalled request must fail, never pend forever.</param>
        /// <returns>The low-level <see cref="WebRequestResult"/> — classification, HTTP status, and response
        /// body — so the transport can parse a receiver acknowledgement from the body.</returns>
        Task<WebRequestResult> PostAsync(
            string url, string jsonBody, IReadOnlyDictionary<string, string> headers, TimeSpan timeout,
            CancellationToken cancellationToken);
    }
}
