namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Pipeline seam that decides whether a fully-built event enters the queue at all — sampling,
    /// rate limiting, consent rules. Inject via the <see cref="TrackingSystem"/> constructor.
    /// </summary>
    /// <remarks>A filtered event resolves its <c>SendEventAsync</c> task <c>false</c> and counts under the
    /// <c>Filtered</c> metric. A throwing filter is logged and the event is kept (fail-open — silently
    /// losing data is worse than sending it).</remarks>
    public interface IEventFilter
    {
        /// <summary>Returns <c>false</c> to drop <paramref name="trackingEvent"/> before it is queued.</summary>
        bool ShouldTrack(TrackingEvent trackingEvent);
    }
}
