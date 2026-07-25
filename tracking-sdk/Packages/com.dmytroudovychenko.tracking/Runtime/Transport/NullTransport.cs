using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// No-op transport that silently accepts every batch. Available for custom DI/tests;
    /// default construction selects a configured simulated or real transport instead.
    /// </summary>
    public sealed class NullTransport : ITransport
    {
        public static readonly NullTransport Instance = new NullTransport();

        private NullTransport() { }

        public Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch, CancellationToken cancellationToken = default)
            => Task.FromResult(TransportSendOutcome.DeliveredWithoutAcknowledgement);
    }
}
