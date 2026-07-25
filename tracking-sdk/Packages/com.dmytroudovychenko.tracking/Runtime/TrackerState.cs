namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Lifecycle state of the static <see cref="Tracker"/> facade — makes the init-orchestration
    /// transitions explicit instead of implied by which private statics happen to be set.
    /// </summary>
    /// <remarks>Transitions: <c>Uninitialized → Live</c> (Init/InitAsync), <c>Uninitialized → Buffering</c>
    /// (InitWhenOnline against an HTTP target), <c>Buffering → Live</c> (probe succeeded),
    /// <c>Buffering → Uninitialized</c> (give-up/cancel), any <c>→ Uninitialized</c> (Dispose). A pending
    /// <c>Buffering</c> tracker is the only state a later Init may supersede.</remarks>
    public enum TrackerState
    {
        /// <summary>No tracker adopted. The safe default(0) sentinel — documented exception to start-at-1:
        /// a freshly loaded domain is genuinely uninitialized.</summary>
        Uninitialized = 0,

        /// <summary>An <c>InitWhenOnline</c> tracker is live-and-buffering while its probe loop runs;
        /// supersedable by a later Init.</summary>
        Buffering = 1,

        /// <summary>A tracker is adopted and delivering (or gated only by connectivity/breaker).</summary>
        Live = 2,
    }
}
