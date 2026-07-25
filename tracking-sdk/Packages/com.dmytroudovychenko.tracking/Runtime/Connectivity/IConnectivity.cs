using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Reports whether the device currently has network access. The dispatcher consults this to avoid
    /// burning retry budget while known-offline — events are held in the queue and flushed when
    /// connectivity returns.
    /// </summary>
    public interface IConnectivity
    {
        bool IsOnline { get; }
    }

    /// <summary>
    /// Optional companion to <see cref="IConnectivity"/> for implementations whose cached snapshot must be
    /// re-polled from the main thread. Call sites refresh through this seam (and decorators forward it), so
    /// a new refreshable implementation never requires editing every refresh site.
    /// </summary>
    public interface IRefreshableConnectivity
    {
        /// <summary>Re-reads the underlying connectivity state; call only from the main thread.</summary>
        void Refresh();
    }

    /// <summary>Production <see cref="IConnectivity"/> over UnityEngine reachability. <see cref="Application.internetReachability"/>
    /// is main-thread-only, so the value is cached in a volatile snapshot (worker-safe) and re-polled by <see cref="Refresh"/>.</summary>
    public sealed class UnityConnectivity : IConnectivity, IRefreshableConnectivity
    {
        private volatile bool m_isOnline;

        /// <summary>Snapshots the initial reachability; must be constructed on the main thread.</summary>
        public UnityConnectivity() => Refresh();

        public bool IsOnline => m_isOnline;

        /// <summary>Re-reads reachability; call only from the main thread (driven by <see cref="TrackingLifecycle"/>).</summary>
        public void Refresh() => m_isOnline = Application.internetReachability != NetworkReachability.NotReachable;
    }

    /// <summary>
    /// Always reports online. The safe bare-DI default; production Init factories wire
    /// <see cref="UnityConnectivity"/> so hold-while-offline is enabled automatically.
    /// </summary>
    public sealed class AlwaysOnlineConnectivity : IConnectivity
    {
        public static readonly AlwaysOnlineConnectivity Instance = new AlwaysOnlineConnectivity();

        public bool IsOnline => true;
    }

    /// <summary>
    /// Reports offline until <see cref="Release"/>d, then delegates to an inner connectivity. Lets
    /// <c>Tracker.InitWhenOnline</c> hold the dispatcher (so events buffer) until a server-reachability probe
    /// succeeds, after which normal hold-while-offline tracking (the inner <see cref="UnityConnectivity"/>) governs.
    /// </summary>
    public sealed class DeferredConnectivity : IConnectivity, IRefreshableConnectivity
    {
        private readonly IConnectivity m_inner;
        private volatile bool m_released;

        public DeferredConnectivity(IConnectivity inner) => m_inner = inner ?? AlwaysOnlineConnectivity.Instance;

        /// <summary>Whether the gate has been opened (the inner connectivity now governs).</summary>
        public bool IsReleased => m_released;

        /// <summary>Offline until released; thereafter the inner connectivity's state.</summary>
        public bool IsOnline => m_released && m_inner.IsOnline;

        /// <summary>Opens the gate — buffered events may now flush, and the inner connectivity governs going forward.</summary>
        public void Release() => m_released = true;

        /// <summary>Re-polls the inner connectivity (forwarded by <see cref="TrackingSystem.RefreshConnectivity"/>).</summary>
        public void Refresh() => (m_inner as IRefreshableConnectivity)?.Refresh();
    }
}
