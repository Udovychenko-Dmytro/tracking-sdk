using System;
using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// In-memory <see cref="IRawEventStore"/> fake: backs raw string payloads with a field instead of
    /// disk, so <see cref="EncryptingEventStore"/> tests never touch the filesystem.
    /// </summary>
    public sealed class InMemoryRawEventStore : IRawEventStore
    {
        private readonly object m_gate = new object();
        private string m_raw;

        public void SaveRaw(string serializedPayload)
        {
            lock (m_gate) { m_raw = serializedPayload; }
        }

        public bool TryLoadRaw(out string serializedPayload)
        {
            lock (m_gate)
            {
                serializedPayload = m_raw;
                return m_raw != null;
            }
        }

        /// <summary>Direct view of the stored payload (<c>null</c> when empty) for test assertions.</summary>
        public string RawPayload
        {
            get { lock (m_gate) { return m_raw; } }
        }

        public void Save(IReadOnlyList<TrackingEvent> events) => SaveRaw(EventSerializer.ToJson(events));

        public IReadOnlyList<TrackingEvent> Load() => EventSerializer.FromJson(RawPayload);

        public void Clear()
        {
            lock (m_gate) { m_raw = null; }
        }
    }
}
