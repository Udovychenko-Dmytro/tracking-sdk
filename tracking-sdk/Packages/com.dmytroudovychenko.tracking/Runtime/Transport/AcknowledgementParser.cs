using System;
using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Best-effort parse of the receiver's acknowledgement report from an HTTP response body. An absent or
    /// empty body — or a valid foreign JSON body with <c>reportVersion == 0</c> — yields no acknowledgement
    /// (the legacy success path). A malformed non-empty body becomes an invalid acknowledgement so the
    /// pipeline cannot silently promote a truncated receiver report to success.
    /// </summary>
    internal static class AcknowledgementParser
    {
        internal const int MALFORMED_REPORT_VERSION = -1;

        /// <summary>Protocol cap on the acknowledgement body. Owned here — the single limit every
        /// transport bounds its read by, so the two cannot drift apart.</summary>
        internal const int MAX_BODY_UTF8_BYTES = 65_536;

        /// <summary>The only report version the pipeline trusts; mirrors <c>REPORT_VERSION</c> in <c>track.php</c>.</summary>
        internal const int SUPPORTED_REPORT_VERSION = 1;

        [Serializable]
        private sealed class ReportDto
        {
            public int reportVersion;
            public bool ok;
            public int received;
            public int invalid;
            public int[] rejectedIndices;
            public bool quarantineStored;
        }

        /// <summary><c>false</c> — empty body, or valid foreign JSON with <c>reportVersion == 0</c> — means
        /// "no acknowledgement present". Malformed non-empty input returns a version -1 report, which the
        /// acknowledgement validator deliberately rejects.</summary>
        public static bool TryParse(string body, out ServerAcknowledgement acknowledgement)
        {
            acknowledgement = default;
            if (string.IsNullOrWhiteSpace(body))
            {
                return false;
            }
            try
            {
                ReportDto dto = JsonUtility.FromJson<ReportDto>(body);
                if (dto == null)
                {
                    acknowledgement = MalformedAcknowledgement;
                    return true;
                }
                if (dto.reportVersion == 0)
                {
                    return false;
                }
                // JsonUtility maps a missing bool to false. Parse over a true seed as well: only a
                // top-level field overwrites both instances to the same value. This distinguishes
                // missing (and a same-named nested field) from an explicit false without a JSON scanner.
                ReportDto quarantineProbe = new ReportDto { quarantineStored = true };
                JsonUtility.FromJsonOverwrite(body, quarantineProbe);
                bool hasQuarantineStatus =
                    dto.quarantineStored == quarantineProbe.quarantineStored;
                acknowledgement = hasQuarantineStatus
                    ? new ServerAcknowledgement(
                        dto.reportVersion,
                        dto.ok,
                        dto.received,
                        dto.invalid,
                        dto.rejectedIndices,
                        dto.quarantineStored)
                    : new ServerAcknowledgement(
                        dto.reportVersion,
                        dto.ok,
                        dto.received,
                        dto.invalid,
                        dto.rejectedIndices);
                return true;
            }
            catch (Exception)
            {
                acknowledgement = MalformedAcknowledgement;
                return true;
            }
        }

        public static ServerAcknowledgement MalformedAcknowledgement
            => new ServerAcknowledgement(MALFORMED_REPORT_VERSION, false, 0, 0, null);
    }
}
