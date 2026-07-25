using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Pipeline seam that adds or overrides payload fields on ordinary named events before enqueue —
    /// A/B labels, server-driven context, or PII scrubbing without touching SDK code.
    /// </summary>
    /// <remarks>Runs on the caller's thread after the context-property merge. A throwing enricher is
    /// logged and skipped; it never fails the send. Inject via the <see cref="TrackingSystem"/> constructor.</remarks>
    public interface IEventEnricher
    {
        /// <summary>Mutates <paramref name="payload"/> in place for the event named <paramref name="name"/>.</summary>
        void Enrich(string name, IDictionary<string, object> payload);
    }
}
