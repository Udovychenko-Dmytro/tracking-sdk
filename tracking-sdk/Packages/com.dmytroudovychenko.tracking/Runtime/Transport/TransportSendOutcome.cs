namespace DmytroUdovychenko.Tracking
{
    /// <summary>What <see cref="ITransport.SendAsync"/> returns to the pipeline: the retry/circuit
    /// classification plus an optional parsed <see cref="ServerAcknowledgement"/>. Constructed via the
    /// factories only, so its invariants hold by construction.</summary>
    public readonly struct TransportSendOutcome
    {
        private TransportSendOutcome(TransportSendResult result, ServerAcknowledgement acknowledgement)
        {
            Result = result;
            Acknowledgement = acknowledgement;
        }

        /// <summary>Delivered with no acknowledgement report (simulated/null/test transports, legacy receivers).</summary>
        public static TransportSendOutcome DeliveredWithoutAcknowledgement
            => new TransportSendOutcome(TransportSendResult.Delivered, default);

        public static TransportSendOutcome Delivered(ServerAcknowledgement acknowledgement)
            => new TransportSendOutcome(TransportSendResult.Delivered, acknowledgement);

        public static TransportSendOutcome TransientFailure
            => new TransportSendOutcome(TransportSendResult.TransientFailure, default);

        public static TransportSendOutcome PermanentFailure
            => new TransportSendOutcome(TransportSendResult.PermanentFailure, default);

        /// <summary>Classification — drives retry/circuit exactly as today.</summary>
        public TransportSendResult Result { get; }

        /// <summary>Acknowledgement.ReportVersion == 0 → none present.</summary>
        public ServerAcknowledgement Acknowledgement { get; }
    }
}
