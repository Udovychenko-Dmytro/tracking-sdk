using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Abstraction over "sending a batch of events to a server". Built-ins are
    /// <see cref="SimulatedHttpTransport"/>, <see cref="HttpTransport"/>,
    /// <see cref="WebGlHttpTransport"/>, and <see cref="NullTransport"/>. This is the primary test
    /// seam: fakes stand in for the network so batching, retries and backoff are deterministic.
    /// </summary>
    public interface ITransport
    {
        /// <summary>
        /// Attempts to deliver a cast-proof read-only batch view backed by an SDK-private copy.
        /// </summary>
        /// <returns>A <see cref="TransportSendOutcome"/> carrying the retry/circuit classification and,
        /// when the receiver answered with one, a parsed <see cref="ServerAcknowledgement"/>. Transports
        /// with no receiver protocol (simulated/null/legacy) return
        /// <see cref="TransportSendOutcome.DeliveredWithoutAcknowledgement"/>.</returns>
        Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default);
    }
}
