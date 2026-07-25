using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// The single exhaustive predicate deciding whether a present <see cref="ServerAcknowledgement"/> can
    /// be trusted to drive per-event completion. An inconsistent report (the transport is misbehaving)
    /// resolves the whole batch <c>false</c> — "true only when certainly accepted".
    /// </summary>
    internal static class ServerAcknowledgementValidator
    {
        /// <summary>Whether the report is internally consistent for a batch of <paramref name="batchCount"/> events:
        /// version 1, ok, non-negative counts, rejected count == invalid, received == batchCount − rejected,
        /// and every rejected index in <c>[0, batchCount)</c> and unique.</summary>
        public static bool IsConsistent(int batchCount, in ServerAcknowledgement acknowledgement)
        {
            if (acknowledgement.ReportVersion != AcknowledgementParser.SUPPORTED_REPORT_VERSION) return false;
            if (!acknowledgement.Ok) return false;
            if (acknowledgement.Received < 0) return false;
            if (acknowledgement.Invalid < 0) return false;

            IReadOnlyList<int> rejected = acknowledgement.RejectedIndices; // never null
            if (rejected.Count != acknowledgement.Invalid) return false;
            if (acknowledgement.Received != batchCount - rejected.Count) return false;

            HashSet<int> seen = new HashSet<int>();
            for (int i = 0; i < rejected.Count; i++)
            {
                int index = rejected[i];
                if (index < 0 || index >= batchCount) return false;
                if (!seen.Add(index)) return false; // duplicate index
            }
            return true;
        }
    }
}
