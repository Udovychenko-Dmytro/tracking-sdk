using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>Parsed acknowledgement report; <see cref="ReportVersion"/> 0 means none was present
    /// (legacy/foreign body). See DESIGN.md §16 for the protocol.</summary>
    public readonly struct ServerAcknowledgement
    {
        // ReadOnlyCollection over a private copy: cast-proof (an int[] exposed as IReadOnlyList could be
        // cast back and mutated); null on default(ServerAcknowledgement) — guarded by the getter.
        private readonly ReadOnlyCollection<int> m_rejectedIndices;
        private readonly bool m_hasQuarantineStatus;
        private readonly bool m_quarantineStored;

        public ServerAcknowledgement(
            int reportVersion, bool ok, int received, int invalid, IReadOnlyList<int> rejectedIndices)
            : this(
                reportVersion,
                ok,
                received,
                invalid,
                rejectedIndices,
                hasQuarantineStatus: false,
                quarantineStored: true)
        {
        }

        /// <summary>Creates a report that explicitly carries whether every rejected-event diagnostic
        /// reached receiver quarantine storage.</summary>
        public ServerAcknowledgement(
            int reportVersion,
            bool ok,
            int received,
            int invalid,
            IReadOnlyList<int> rejectedIndices,
            bool quarantineStored)
            : this(
                reportVersion,
                ok,
                received,
                invalid,
                rejectedIndices,
                hasQuarantineStatus: true,
                quarantineStored: quarantineStored)
        {
        }

        private ServerAcknowledgement(
            int reportVersion,
            bool ok,
            int received,
            int invalid,
            IReadOnlyList<int> rejectedIndices,
            bool hasQuarantineStatus,
            bool quarantineStored)
        {
            ReportVersion = reportVersion;
            Ok = ok;
            Received = received;
            Invalid = invalid;
            m_hasQuarantineStatus = hasQuarantineStatus;
            m_quarantineStored = quarantineStored;
            if (rejectedIndices == null || rejectedIndices.Count == 0)
            {
                m_rejectedIndices = null;
            }
            else
            {
                int[] copy = new int[rejectedIndices.Count];
                for (int i = 0; i < copy.Length; i++)
                {
                    copy[i] = rejectedIndices[i];
                }
                m_rejectedIndices = new ReadOnlyCollection<int>(copy);
            }
        }

        /// <summary>0 = absent/legacy; 1 = the only strict version; anything else = protocol violation.</summary>
        public int ReportVersion { get; }
        public bool Ok { get; }
        public int Received { get; }
        public int Invalid { get; }

        /// <summary>Cast-proof, empty, and never null — safe on default(ServerAcknowledgement) too.</summary>
        public IReadOnlyList<int> RejectedIndices => (IReadOnlyList<int>)m_rejectedIndices ?? Array.Empty<int>();

        /// <summary>Whether the receiver included a <c>quarantineStored</c> status. False for
        /// legacy/foreign acknowledgements and for values built with the original constructor.</summary>
        public bool HasQuarantineStatus => m_hasQuarantineStatus;

        /// <summary>True when every rejected-event diagnostic was stored, or when a legacy report did
        /// not provide this optional status. Check <see cref="HasQuarantineStatus"/> to distinguish those.</summary>
        public bool QuarantineStored => !m_hasQuarantineStatus || m_quarantineStored;
    }
}
