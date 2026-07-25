using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Durable storage for snapshots of undelivered events, so checkpointed work can survive a crash,
    /// kill, or quit and be resent on next start. Successfully checkpointed events are eligible for
    /// <em>at-least-once</em> delivery unless purged or expired by <see cref="TrackingConfig.EventTtl"/>;
    /// <see cref="TrackingEvent.Id"/> is the server deduplication key.
    /// </summary>
    /// <remarks>Writes and clears must throw when durable storage was not updated. Runtime-facing tracker
    /// methods isolate those failures, while the owner can keep a retry checkpoint armed.</remarks>
    public interface IEventStore
    {
        /// <summary>Overwrites the stored backlog with the given snapshot (oldest first), or throws
        /// when the snapshot was not committed.</summary>
        void Save(IReadOnlyList<TrackingEvent> events);

        /// <summary>Returns the persisted backlog (oldest first); empty if there is none.</summary>
        IReadOnlyList<TrackingEvent> Load();

        /// <summary>Discards the persisted backlog, or throws when the durable data was not cleared.</summary>
        void Clear();
    }
}
