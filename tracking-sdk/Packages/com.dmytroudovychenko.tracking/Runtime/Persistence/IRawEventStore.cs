namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Raw-bytes seam over an <see cref="IEventStore"/>'s backing storage, so a decorator (e.g.
    /// <see cref="EncryptingEventStore"/>) can transform the serialized payload before it is persisted.
    /// </summary>
    public interface IRawEventStore : IEventStore
    {
        /// <summary>Overwrites the backing storage with the given already-serialized payload, or throws
        /// when the payload was not committed.</summary>
        void SaveRaw(string serializedPayload);

        /// <summary>Reads the raw persisted payload. Returns <c>false</c> (never throws) when there is
        /// none — same missing/corrupt-is-empty resilience contract as <see cref="IEventStore.Load"/>.</summary>
        bool TryLoadRaw(out string serializedPayload);
    }
}
