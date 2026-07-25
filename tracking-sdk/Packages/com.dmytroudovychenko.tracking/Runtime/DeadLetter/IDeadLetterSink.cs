using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Destination for events that could not be delivered after exhausting all retries. Keeping them
    /// (rather than silently dropping) lets a host app inspect, alert on, or replay failed events.
    /// </summary>
    /// <remarks>
    /// Implementations must be thread-safe and complete each mutation synchronously before returning.
    /// They must not synchronously call back into the owning <see cref="TrackingSystem"/> or
    /// <see cref="Tracker"/> from any member: terminal writes are coordinated with the privacy purge
    /// boundary, so re-entering lifecycle/persistence APIs can create a cross-thread lock cycle.
    /// <see cref="DeadLetter"/> receives a cast-proof read-only view over an SDK-private batch copy.
    /// </remarks>
    public interface IDeadLetterSink
    {
        void DeadLetter(IReadOnlyList<TrackingEvent> events);

        IReadOnlyList<TrackingEvent> Snapshot();

        int Count { get; }

        void Clear();
    }

    /// <summary>Default bounded, thread-safe in-memory dead-letter queue (drops oldest when full).</summary>
    public sealed class InMemoryDeadLetterQueue : IDeadLetterSink
    {
        private readonly object m_gate = new object();
        private readonly Queue<TrackingEvent> m_items;
        private readonly int m_capacity;
        private readonly ITrackingLogger m_logger;

        public InMemoryDeadLetterQueue(int capacity = TrackingConfig.DEFAULT_DEAD_LETTER_CAPACITY, ITrackingLogger logger = null)
        {
            m_capacity = capacity < 1 ? 1 : capacity;
            m_logger = logger ?? NullTrackingLogger.Instance;
            // Grow on demand (no capacity preallocation): the DLQ fills only on give-up, rarely
            // reaching capacity — unlike EventQueue, which routinely buffers to capacity when offline.
            m_items = new Queue<TrackingEvent>();
        }

        public int Count
        {
            get { lock (m_gate) { return m_items.Count; } }
        }

        public void DeadLetter(IReadOnlyList<TrackingEvent> events)
        {
            if (events == null)
            {
                return;
            }
            int evicted = 0;
            lock (m_gate)
            {
                foreach (TrackingEvent e in events)
                {
                    if (e == null)
                    {
                        continue;
                    }
                    while (m_items.Count >= m_capacity)
                    {
                        m_items.Dequeue();
                        evicted++;
                    }
                    m_items.Enqueue(e);
                }
            }
            if (evicted > 0)
            {
                // Never silent: past capacity the oldest dead-lettered events are gone for good.
                m_logger.Log(TrackingLogLevel.Warning, $"dead-letter queue full; evicted {evicted} oldest event(s)");
            }
        }

        public IReadOnlyList<TrackingEvent> Snapshot()
        {
            lock (m_gate) { return new List<TrackingEvent>(m_items); }
        }

        public void Clear()
        {
            lock (m_gate) { m_items.Clear(); }
        }
    }
}
