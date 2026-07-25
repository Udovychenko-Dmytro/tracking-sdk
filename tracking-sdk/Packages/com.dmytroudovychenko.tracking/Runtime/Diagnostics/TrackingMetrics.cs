using System.Threading;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>Immutable point-in-time view of the SDK's counters; quarantine incompleteness counts
    /// trustworthy reports/batches, not individual rejected events.</summary>
    public readonly struct TrackingMetricsSnapshot
    {
        public readonly long Enqueued;
        public readonly long Sent;
        public readonly long Dropped;
        public readonly long Retried;
        public readonly long GivenUp;
        public readonly long DeadLettered;
        public readonly long Filtered;
        public readonly long RejectedByServer;
        public readonly long AckProtocolErrors;
        /// <summary>Trustworthy acknowledgement reports with incomplete quarantine, one per batch/report.</summary>
        public readonly long QuarantineIncompleteBatches;

        public TrackingMetricsSnapshot(
            long enqueued, long sent, long dropped, long retried, long givenUp, long deadLettered,
            long filtered = 0, long rejectedByServer = 0, long ackProtocolErrors = 0)
            : this(
                enqueued,
                sent,
                dropped,
                retried,
                givenUp,
                deadLettered,
                filtered,
                rejectedByServer,
                ackProtocolErrors,
                quarantineIncompleteBatches: 0)
        {
        }

        public TrackingMetricsSnapshot(
            long enqueued,
            long sent,
            long dropped,
            long retried,
            long givenUp,
            long deadLettered,
            long filtered,
            long rejectedByServer,
            long ackProtocolErrors,
            long quarantineIncompleteBatches)
        {
            Enqueued = enqueued;
            Sent = sent;
            Dropped = dropped;
            Retried = retried;
            GivenUp = givenUp;
            DeadLettered = deadLettered;
            Filtered = filtered;
            RejectedByServer = rejectedByServer;
            AckProtocolErrors = ackProtocolErrors;
            QuarantineIncompleteBatches = quarantineIncompleteBatches;
        }

        public override string ToString() =>
            $"enqueued={Enqueued} sent={Sent} dropped={Dropped} retried={Retried} givenUp={GivenUp} " +
            $"deadLettered={DeadLettered} filtered={Filtered} rejectedByServer={RejectedByServer} " +
            $"ackProtocolErrors={AckProtocolErrors} quarantineIncompleteBatches={QuarantineIncompleteBatches}";
    }

    /// <summary>
    /// Thread-safe diagnostic counters for the pipeline. Cheap (interlocked) and exposed as an
    /// immutable <see cref="TrackingMetricsSnapshot"/> for dashboards / the demo's live counters.
    /// </summary>
    public sealed class TrackingMetrics
    {
        private long m_enqueued;
        private long m_sent;
        private long m_dropped;
        private long m_retried;
        private long m_givenUp;
        private long m_deadLettered;
        private long m_filtered;
        private long m_rejectedByServer;
        private long m_ackProtocolErrors;
        private long m_quarantineIncompleteBatches;

        public void IncEnqueued() => Interlocked.Increment(ref m_enqueued);
        public void IncDropped() => Interlocked.Increment(ref m_dropped);
        public void IncRetried() => Interlocked.Increment(ref m_retried);
        public void IncFiltered() => Interlocked.Increment(ref m_filtered);
        public void IncAckProtocolError() => Interlocked.Increment(ref m_ackProtocolErrors);
        public void AddSent(long count) => Interlocked.Add(ref m_sent, count);
        public void AddGivenUp(long count) => Interlocked.Add(ref m_givenUp, count);
        public void AddDeadLettered(long count) => Interlocked.Add(ref m_deadLettered, count);
        public void AddRejectedByServer(long count) => Interlocked.Add(ref m_rejectedByServer, count);
        public void IncQuarantineIncompleteBatch() =>
            Interlocked.Increment(ref m_quarantineIncompleteBatches);

        public TrackingMetricsSnapshot Snapshot() => new TrackingMetricsSnapshot(
            Interlocked.Read(ref m_enqueued),
            Interlocked.Read(ref m_sent),
            Interlocked.Read(ref m_dropped),
            Interlocked.Read(ref m_retried),
            Interlocked.Read(ref m_givenUp),
            Interlocked.Read(ref m_deadLettered),
            Interlocked.Read(ref m_filtered),
            Interlocked.Read(ref m_rejectedByServer),
            Interlocked.Read(ref m_ackProtocolErrors),
            Interlocked.Read(ref m_quarantineIncompleteBatches));
    }
}
