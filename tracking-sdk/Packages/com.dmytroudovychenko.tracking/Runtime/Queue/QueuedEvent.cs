using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// A queued event plus its optional delivery awaiter. <see cref="Completion"/> is non-null for
    /// <see cref="ITracker.SendEventAsync"/> events and GDPR deletion requests, correlating an async
    /// result to actual delivery; <see cref="ITracker.SendEvent"/> events are fire-and-forget.
    /// </summary>
    internal sealed class QueuedEvent
    {
        public TrackingEvent Event;
        public TaskCompletionSource<bool> Completion;
        public long EnqueuedAtTicks;
    }
}
