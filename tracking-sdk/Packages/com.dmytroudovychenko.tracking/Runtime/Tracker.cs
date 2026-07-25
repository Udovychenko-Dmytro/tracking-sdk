using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Static front door to the SDK: <c>Tracker.Init(userId)</c> once, then <c>Tracker.SendEvent(...)</c> —
    /// no instance to hold or pass around.
    /// </summary>
    /// <remarks>
    /// A thin facade over the DI'd <see cref="TrackingSystem"/>, never a replacement — the instance core
    /// stays public for tests/advanced DI and multiple trackers. Design + edge-case policy (call-before-Init,
    /// double-Init, lifecycle, domain-reload reset): KnowledgeBase/Documentation/STATIC_FACADE.md.
    /// The <c>Init</c>/<c>InitAsync</c>/<c>InitWhenOnline</c> family must be called from the Unity main
    /// thread (they build main-thread-only Unity objects); the send/flush API is thread-safe.
    /// </remarks>
    public static class Tracker
    {
        private static readonly object s_gate = new object();
        private static volatile TrackingSystem s_instance;
        private static TrackingLifecycle s_lifecycle;
        private static bool s_lifecycleWired;
        private static int s_notInitWarned;
        // Shared server-reachability probe for InitAsync/IsServerReachableAsync; HttpClient is process-lifetime by design.
        private static IConnectivityProbe s_defaultProbe;
        // Cancels the in-flight InitWhenOnline retry loop (a newer call supersedes the old one; Dispose stops it).
        private static CancellationTokenSource s_initWhenOnlineCts;
        // The adopted tracker while its InitWhenOnline probe loop is still pending — the only state a later
        // Init/InitWhenOnline may supersede. Cleared when the probe succeeds (MarkLive) or on any detach.
        private static TrackingSystem s_bufferingInstance;

        /// <summary>Whether a tracker has been initialized and is accepting calls.</summary>
        public static bool IsInitialized => s_instance != null;

        /// <summary>Explicit lifecycle state of the facade (see <see cref="TrackerState"/> for transitions).</summary>
        public static TrackerState State
        {
            get
            {
                lock (s_gate)
                {
                    return StateLocked();
                }
            }
        }

        // Single source of truth for the state derivation (must hold s_gate).
        private static TrackerState StateLocked()
        {
            if (s_instance == null) return TrackerState.Uninitialized;
            return ReferenceEquals(s_instance, s_bufferingInstance) ? TrackerState.Buffering : TrackerState.Live;
        }

        /// <summary>The underlying global tracker, or <c>null</c> before <see cref="Init(string)"/> (advanced/testing).</summary>
        public static TrackingSystem Current => s_instance;

        /// <summary>Whether tracking is currently accepting events (<c>false</c> before <see cref="Init(string)"/>).</summary>
        public static bool IsEnabled => s_instance?.IsEnabled ?? false;

        /// <summary>Whether anonymous (privacy) mode is on (<c>false</c> before <see cref="Init(string)"/>).</summary>
        public static bool IsPrivacyMode => s_instance?.IsPrivacyMode ?? false;

        /// <summary>Live diagnostic counters (all-zero before <see cref="Init(string)"/>).</summary>
        public static TrackingMetricsSnapshot Metrics => s_instance?.Metrics ?? default;

        /// <summary>Events that exhausted their retries, or <c>null</c> before <see cref="Init(string)"/>.</summary>
        public static IDeadLetterSink DeadLetter => s_instance?.DeadLetter;

        /// <summary>Stable id shared by every event of the current session, or <c>null</c> before <see cref="Init(string)"/>.</summary>
        public static string SessionId => s_instance?.SessionId;

        /// <summary>Configured identity for new ordinary events, or <c>null</c> before <see cref="Init(string)"/>.</summary>
        public static string UserId => s_instance?.UserId;

        /// <summary>Initializes the global tracker for <paramref name="userId"/> against the default endpoint (simulated).
        /// Lower <paramref name="minLogLevel"/> (e.g. <c>Debug</c>) to trace each step and event payload through the logger.</summary>
        public static void Init(
            string userId, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)
        {
            lock (s_gate)
            {
                if (!PrepareForInitLocked())
                {
                    return;
                }
                AdoptIfBuilt(TrackingSystem.Init(userId, minLogLevel, apiKey, encryptionKey));
            }
        }

        /// <summary>Initializes the global tracker for <paramref name="userId"/> against a named <paramref name="server"/>.
        /// Lower <paramref name="minLogLevel"/> (e.g. <c>Debug</c>) to trace each step and event payload through the logger.</summary>
        public static void Init(
            string userId, ServerEnvironment server, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            string apiKey = null, string encryptionKey = null)
        {
            lock (s_gate)
            {
                if (!PrepareForInitLocked()) return;
                AdoptIfBuilt(TrackingSystem.Init(userId, server, minLogLevel, apiKey, encryptionKey));
            }
        }

        /// <summary>Initializes the global tracker for <paramref name="userId"/> against a custom <paramref name="endpoint"/> (real HTTP).
        /// Lower <paramref name="minLogLevel"/> (e.g. <c>Debug</c>) to trace each step and event payload through the logger.</summary>
        public static void Init(
            string userId, string endpoint, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            string apiKey = null, string encryptionKey = null)
        {
            lock (s_gate)
            {
                if (!PrepareForInitLocked()) return;
                AdoptIfBuilt(TrackingSystem.Init(userId, endpoint, minLogLevel, apiKey, encryptionKey));
            }
        }

        /// <summary>Initializes the global tracker from the project's <see cref="TrackingSdkSettings"/> asset
        /// (<c>Resources/TrackingSdkSettings</c>), falling back to <paramref name="userIdOverride"/> when given.
        /// Uses <see cref="TrackingSdkSettings.CustomEndpoint"/> when set, else <see cref="TrackingSdkSettings.DefaultServer"/>.
        /// No-op (logged) when no settings asset exists or no userId is available from either source.</summary>
        public static void InitFromSettings(string userIdOverride = null)
        {
            TrackingSdkSettings settings = TrackingSdkSettings.LoadDefault();
            if (settings == null)
            {
                UnityTrackingLogger.Instance.Log(TrackingLogLevel.Warning,
                    "Tracker.InitFromSettings: no TrackingSdkSettings asset found at Resources/TrackingSdkSettings.");
                return;
            }
            string userId = string.IsNullOrWhiteSpace(userIdOverride) ? settings.DefaultUserId : userIdOverride;
            // This asset-driven convenience entry point fails soft (like the missing-asset case above) rather
            // than letting a blank userId reach Init's deliberate ArgumentException.
            if (string.IsNullOrWhiteSpace(userId))
            {
                UnityTrackingLogger.Instance.Log(TrackingLogLevel.Warning,
                    "Tracker.InitFromSettings: no userId available (settings asset has no DefaultUserId and no override was passed).");
                return;
            }
            if (!string.IsNullOrWhiteSpace(settings.CustomEndpoint))
            {
                Init(userId, settings.CustomEndpoint, settings.MinLogLevel, settings.ApiKey, settings.EncryptionKey);
            }
            else
            {
                Init(userId, settings.DefaultServer, settings.MinLogLevel, settings.ApiKey, settings.EncryptionKey);
            }
        }

        /// <summary>
        /// Like <see cref="Init(string, ServerEnvironment)"/>, but first confirms the target server is reachable
        /// (interface check, then a HEAD ping) when a live server is targeted; if not, nothing is initialized.
        /// <c>FakeServer</c> skips the check.
        /// </summary>
        /// <returns><c>true</c> if a tracker is now initialized (including already-initialized); <c>false</c> if
        /// there is no internet or the server did not respond (the reason is logged).</returns>
        /// <remarks>Lower <paramref name="minLogLevel"/> (e.g. <c>Debug</c>) to trace the initialized tracker's
        /// pipeline; the pre-init reachability probe keeps its own always-on diagnostics.</remarks>
        public static Task<bool> InitAsync(string userId, ServerEnvironment server,
            CancellationToken cancellationToken = default, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            string apiKey = null, string encryptionKey = null)
        {
            TrackingSystem.RequireUserId(userId);
            return InitAsync(userId, server, DefaultProbe(), cancellationToken, minLogLevel, apiKey, encryptionKey);
        }

        /// <summary>Like <see cref="Init(string, string)"/>, but first confirms the custom <paramref name="endpoint"/>
        /// is reachable; if not, nothing is initialized.</summary>
        /// <returns><c>true</c> if a tracker is now initialized; <c>false</c> if the server was unreachable.</returns>
        /// <remarks>Lower <paramref name="minLogLevel"/> (e.g. <c>Debug</c>) to trace the initialized tracker's pipeline.</remarks>
        public static Task<bool> InitAsync(string userId, string endpoint,
            CancellationToken cancellationToken = default, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            string apiKey = null, string encryptionKey = null)
        {
            TrackingSystem.RequireUserId(userId);
            return InitAsync(userId, endpoint, DefaultProbe(), cancellationToken, minLogLevel, apiKey, encryptionKey);
        }

        /// <summary>Checks whether <paramref name="endpoint"/> is reachable (interface up + the server answers a
        /// HEAD ping with any HTTP status). Gate your own Init with it, or rely on <see cref="InitAsync(string,
        /// ServerEnvironment, CancellationToken)"/> which calls it for live servers.</summary>
        public static Task<bool> IsServerReachableAsync(string endpoint, CancellationToken cancellationToken = default)
            => IsServerReachableAsync(endpoint, DefaultProbe(), cancellationToken);

        /// <summary>
        /// Brings the tracker up <b>immediately</b> against a named <paramref name="server"/> and <b>buffers</b>
        /// events while it probes the server in the background. Fire-and-forget.
        /// </summary>
        /// <param name="retryInterval">Wait between probes (default <see cref="TrackingConfig.DEFAULT_INIT_RETRY_INTERVAL"/>).</param>
        /// <param name="timeout">Wall-clock give-up budget (default <see cref="TrackingConfig.DEFAULT_INIT_WHEN_ONLINE_TIMEOUT"/>).
        /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> buffers indefinitely; zero/negative probes once, then gives up.</param>
        /// <remarks>Once the server answers, the buffer flushes and the tracker keeps running. On give-up the
        /// buffer is <b>persisted</b> for a future online session, pending <c>SendEventAsync</c> awaiters resolve
        /// <c>false</c>, and the tracker is torn down. Cancel via <paramref name="cancellationToken"/> or
        /// <see cref="Dispose"/>; a later <c>InitWhenOnline</c>/<c>Init</c> supersedes a pending wait.
        /// <c>FakeServer*</c> targets just initialize normally (no probing).</remarks>
        public static void InitWhenOnline(string userId, ServerEnvironment server,
            TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            TimeSpan? retryInterval = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default,
            string apiKey = null, string encryptionKey = null)
        {
            TrackingSystem.RequireUserId(userId);
            // Simulated targets never block on connectivity — bring the tracker up immediately, no buffering wait.
            if (TrackingSystem.TransportModeFor(server) != TransportMode.Http)
            {
                Init(userId, server, minLogLevel, apiKey, encryptionKey);
                return;
            }
            StartBufferingInit(
                userId, TrackingConfig.EndpointFor(server), minLogLevel, retryInterval, timeout, cancellationToken, apiKey, encryptionKey);
        }

        /// <summary>
        /// Brings the tracker up immediately against a custom <paramref name="endpoint"/> (real HTTP) and buffers
        /// events until the server is reachable — same semantics as the <see cref="ServerEnvironment"/> overload.
        /// </summary>
        public static void InitWhenOnline(string userId, string endpoint,
            TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            TimeSpan? retryInterval = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default,
            string apiKey = null, string encryptionKey = null)
        {
            TrackingSystem.RequireUserId(userId);
            StartBufferingInit(userId, endpoint, minLogLevel, retryInterval, timeout, cancellationToken, apiKey, encryptionKey);
        }

        // Probe-injecting cores (tests pass a fake IConnectivityProbe; the public methods pass the shared probe).
        // No ConfigureAwait(false) on the probe await: the continuation builds main-thread-only Unity objects.
        internal static async Task<bool> InitAsync(
            string userId, ServerEnvironment server, IConnectivityProbe probe, CancellationToken cancellationToken,
            TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)
        {
            if (TrackingSystem.TransportModeFor(server) == TransportMode.Http)
            {
                // The probe logs each step (online/reachable at Debug, failure at Error).
                if (!await IsServerReachableAsync(TrackingConfig.EndpointFor(server), probe, cancellationToken))
                {
                    return false;
                }
            }
            else
            {
                UnityTrackingLogger.Instance.Log(
                    TrackingLogLevel.Debug, $"Init: simulated server ({server}) — skipping reachability probe.");
            }
            bool initialized = AdoptUnderGate(() => TrackingSystem.Init(userId, server, minLogLevel, apiKey, encryptionKey));
            UnityTrackingLogger.Instance.Log(
                TrackingLogLevel.Debug, $"Init: {(initialized ? "succeeded" : "failed")} (server {server}).");
            return initialized;
        }

        internal static async Task<bool> InitAsync(
            string userId, string endpoint, IConnectivityProbe probe, CancellationToken cancellationToken,
            TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)
        {
            // The probe logs each step (online/reachable at Debug, failure at Error).
            if (!await IsServerReachableAsync(endpoint, probe, cancellationToken))
            {
                return false;
            }
            bool initialized = AdoptUnderGate(() => TrackingSystem.Init(userId, endpoint, minLogLevel, apiKey, encryptionKey));
            UnityTrackingLogger.Instance.Log(
                TrackingLogLevel.Debug, $"Init: {(initialized ? "succeeded" : "failed")} (endpoint '{endpoint}').");
            return initialized;
        }

        internal static async Task<bool> IsServerReachableAsync(
            string endpoint, IConnectivityProbe probe, CancellationToken cancellationToken)
        {
            if (probe == null)
            {
                return false;
            }
            try
            {
                return await probe.IsReachableAsync(endpoint, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Error isolation: a misbehaving probe must never throw into caller code — treat as unreachable.
                UnityTrackingLogger.Instance.Log(TrackingLogLevel.Warning, "Tracker connectivity probe threw; treating as unreachable", e);
                return false;
            }
        }

        // Brings the tracker up NOW behind a DeferredConnectivity gate (events buffer), then launches the
        // background probe loop that opens the gate on reachability or gives up at the deadline. Fire-and-forget.
        private static void StartBufferingInit(
            string userId, string endpoint, TrackingLogLevel minLogLevel,
            TimeSpan? retryInterval, TimeSpan? timeout, CancellationToken cancellationToken,
            string apiKey = null, string encryptionKey = null)
        {
            _ = StartBufferingInitCore(
                userId, endpoint, minLogLevel, retryInterval, timeout, cancellationToken, apiKey, encryptionKey,
                DefaultProbe(), TaskDelayer.Instance, SystemClock.Instance);
        }

        // Seam-injecting core: tests pass fakes and await the returned probe-loop task; production fire-and-forgets.
        internal static Task StartBufferingInitCore(
            string userId, string endpoint, TrackingLogLevel minLogLevel,
            TimeSpan? retryInterval, TimeSpan? timeout, CancellationToken cancellationToken,
            string apiKey, string encryptionKey, IConnectivityProbe probe, IDelayer delayer, IClock clock)
        {
            DeferredConnectivity deferred;
            TrackingSystem tracker;
            CancellationToken probeToken;
            lock (s_gate)
            {
                if (!PrepareForInitLocked()) return Task.CompletedTask;
                s_initWhenOnlineCts?.Cancel();
                s_initWhenOnlineCts?.Dispose();
                CancellationTokenSource cts = s_initWhenOnlineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                // Read the token before releasing the gate: a racing Dispose cancels+disposes this CTS, and
                // CancellationTokenSource.Token on a disposed source throws into the public InitWhenOnline caller.
                probeToken = cts.Token;

                // Build the tracker NOW (bypassing the offline gate) behind a deferred connectivity that holds the
                // dispatcher until the server is confirmed reachable — events buffer from this point on.
                deferred = new DeferredConnectivity(new UnityConnectivity());
                tracker = TrackingSystem.CreateWired(
                    userId, endpoint, TransportMode.Http, minLogLevel, 0, apiKey, encryptionKey, deferred);
                Adopt(tracker, attachLifecycle: true);
                s_bufferingInstance = tracker;
            }
            TimeSpan interval = retryInterval ?? TrackingConfig.DEFAULT_INIT_RETRY_INTERVAL;
            TimeSpan limit = timeout ?? TrackingConfig.DEFAULT_INIT_WHEN_ONLINE_TIMEOUT;
            return BufferingProbeLoopAsync(tracker, deferred, endpoint, probe, delayer, clock, interval, limit, probeToken);
        }

        // Probes until reachable (opens the gate + flushes) or gives up at the deadline/cancel (persists the
        // buffer + tears down). No ConfigureAwait(false): the flush touches the tracker built on the main thread.
        internal static async Task BufferingProbeLoopAsync(
            TrackingSystem tracker, DeferredConnectivity deferred, string endpoint,
            IConnectivityProbe probe, IDelayer delayer, IClock clock, TimeSpan retryInterval, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            try
            {
                // Wall-clock deadline (not a per-iteration sum), so slow probes count against the budget.
                // InfiniteTimeSpan waits forever; a zero/negative budget means one probe, then give up.
                bool waitForever = timeout == Timeout.InfiniteTimeSpan;
                TimeSpan budget = waitForever || timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout;
                DateTimeOffset deadline = clock.UtcNow + budget;
                while (true)
                {
                    if (!IsCurrent(tracker)) return; // disposed/replaced elsewhere — its own teardown already ran
                    if (cancellationToken.IsCancellationRequested)
                    {
                        GiveUp(tracker, "the wait was cancelled before the server became reachable");
                        return;
                    }
                    if (await IsServerReachableAsync(endpoint, probe, cancellationToken))
                    {
                        if (!IsCurrent(tracker)) return;
                        MarkLive(tracker);
                        deferred.Release();            // open the gate — buffered events may now deliver
                        tracker.RefreshConnectivity();  // re-poll the inner interface on the main thread
                        await tracker.FlushAsync();      // flush the buffer now
                        UnityTrackingLogger.Instance.Log(TrackingLogLevel.Info,
                            $"InitWhenOnline: server '{endpoint}' reachable — buffered events flushed; tracker is live.");
                        return;
                    }
                    if (!waitForever && clock.UtcNow >= deadline)
                    {
                        GiveUp(tracker, $"the server '{endpoint}' was unreachable after ~{timeout.TotalSeconds:0}s");
                        return;
                    }
                    await delayer.DelayAsync(retryInterval, cancellationToken);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                // Shutdown/cancellation is normal here (Dispose cancels + disposes the CTS) — not an error;
                // give up cleanly (persist + tear down) instead of logging a spurious Error stack trace.
                GiveUp(tracker, "the wait was cancelled");
            }
            catch (Exception e)
            {
                UnityTrackingLogger.Instance.Log(TrackingLogLevel.Error, "InitWhenOnline failed", e);
                GiveUp(tracker, "an unexpected error");
            }
        }

        private static bool IsCurrent(TrackingSystem tracker) => ReferenceEquals(s_instance, tracker);

        // The buffering tracker survived its probe phase — from here on it is a plain live tracker
        // (no longer supersedable by a later Init).
        private static void MarkLive(TrackingSystem tracker)
        {
            lock (s_gate)
            {
                if (ReferenceEquals(s_bufferingInstance, tracker))
                {
                    s_bufferingInstance = null;
                }
            }
        }

        // Buffered-but-never-connected: persist the buffer durably (at-least-once — a future online session
        // reloads and delivers it), resolve awaiters false, and return to uninitialized. The detach is atomic
        // under s_gate, so teardown can never hit a tracker a racing Init/Dispose swapped in.
        private static void GiveUp(TrackingSystem tracker, string reason)
        {
            TrackingSystem detached = null;
            lock (s_gate)
            {
                if (ReferenceEquals(s_instance, tracker))
                {
                    detached = DetachCurrentLocked();
                }
            }
            if (detached == null) return; // a later Init/Dispose won the race — its own teardown governs
            UnityTrackingLogger.Instance.Log(TrackingLogLevel.Warning,
                $"InitWhenOnline gave up: {reason}. Buffered events persisted for a future session; the tracker stays uninitialized.");
            try
            {
                detached.Persist();
                detached.Dispose();
            }
            catch (Exception e)
            {
                // GiveUp runs on a fire-and-forget task — a throwing teardown (e.g. a custom seam) must be
                // observed here, not surface as an UnobservedTaskException.
                UnityTrackingLogger.Instance.Log(TrackingLogLevel.Error, "InitWhenOnline give-up teardown failed", e);
            }
        }

        /// <summary>
        /// Adopts a pre-built <paramref name="tracker"/> as the global instance (advanced / DI / tests).
        /// </summary>
        /// <param name="attachLifecycle">When <c>true</c> (default) auto-wires lifecycle persistence and
        /// shutdown-on-quit; tests pass <c>false</c> to avoid touching the Unity scene/quit events.</param>
        public static void Init(TrackingSystem tracker, bool attachLifecycle = true)
        {
            if (tracker == null)
            {
                throw new ArgumentNullException(nameof(tracker));
            }
            lock (s_gate)
            {
                if (!PrepareForInitLocked())
                {
                    // Already initialized: dispose the rejected pre-built tracker so its worker/HttpClient
                    // don't leak (the caller can't tell it wasn't adopted). Never the live instance.
                    if (!ReferenceEquals(tracker, s_instance))
                    {
                        tracker.Dispose();
                    }
                    return;
                }
                Adopt(tracker, attachLifecycle);
            }
        }

        /// <summary>Records a named event, fire-and-forget. No-op returning <c>false</c> before <see cref="Init(string)"/>.</summary>
        public static bool SendEvent(string name) => SendEvent(name, null);

        /// <summary>Records a named event with parameters, fire-and-forget. No-op returning <c>false</c> before <see cref="Init(string)"/>.</summary>
        public static bool SendEvent(string name, Dictionary<string, object> parameters)
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(SendEvent));
                return false;
            }
            return tracker.SendEvent(name, parameters);
        }

        /// <summary>Records a named event and reports delivery. Resolves <c>false</c> (never hangs) before <see cref="Init(string)"/>.</summary>
        public static Task<bool> SendEventAsync(string name) => SendEventAsync(name, null);

        /// <summary>Records a named event with parameters and reports delivery. Resolves <c>false</c> before <see cref="Init(string)"/>.</summary>
        public static Task<bool> SendEventAsync(string name, Dictionary<string, object> parameters)
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(SendEventAsync));
                return Task.FromResult(false);
            }
            return tracker.SendEventAsync(name, parameters);
        }

        /// <summary>Forces delivery of everything buffered. Completed no-op before <see cref="Init(string)"/>.</summary>
        public static Task FlushAsync()
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(FlushAsync));
                return Task.CompletedTask;
            }
            return tracker.FlushAsync();
        }

        /// <summary>Snapshots buffered events to durable storage. No-op before <see cref="Init(string)"/>.</summary>
        public static void Persist()
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(Persist));
                return;
            }
            tracker.Persist();
        }

        /// <summary>Enables/disables tracking; disabling immediately pauses delivery and purges local
        /// event/context data. No-op before <see cref="Init(string)"/>.</summary>
        public static void SetEnabled(bool enabled)
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(SetEnabled));
                return;
            }
            tracker.SetEnabled(enabled);
        }

        /// <summary>Turns anonymous (privacy) mode on/off — ordinary events use <c>"anonymous"</c>.
        /// A GDPR deletion signal still carries the real userId so the backend can erase it.
        /// No-op before <see cref="Init(string)"/>.</summary>
        public static void SetPrivacyMode(bool enabled)
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(SetPrivacyMode));
                return;
            }
            tracker.SetPrivacyMode(enabled);
        }

        /// <summary>Switches the user new events are attributed to (login/logout) without re-initializing;
        /// buffered events keep their original userId. Returns <c>false</c> before <see cref="Init(string)"/>.</summary>
        public static bool SetUserId(string userId)
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(SetUserId));
                return false;
            }
            return tracker.SetUserId(userId);
        }

        /// <summary>Sets context stamped into subsequent ordinary named events; <c>null</c> removes it.
        /// Returns <c>false</c> before <see cref="Init(string)"/>.</summary>
        public static bool SetContextProperty(string key, object value)
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(SetContextProperty));
                return false;
            }
            return tracker.SetContextProperty(key, value);
        }

        /// <summary>Removes every context property set via <see cref="SetContextProperty"/>. No-op before <see cref="Init(string)"/>.</summary>
        public static void ClearContextProperties()
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(ClearContextProperties));
                return;
            }
            tracker.ClearContextProperties();
        }

        /// <summary>Purges local events and context properties, queues a GDPR deletion signal carrying
        /// the real userId, and writes it through when the configured durable store saves successfully.
        /// The signal bypasses context, enrichers, filters, and privacy anonymization. Resolves
        /// <c>false</c> (never hangs) before <see cref="Init(string)"/>.</summary>
        public static Task<bool> RequestDataDeletionAsync()
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(RequestDataDeletionAsync));
                return Task.FromResult(false);
            }
            return tracker.RequestDataDeletionAsync();
        }

        /// <summary>Discards all buffered, dead-lettered, and persisted events. No-op before <see cref="Init(string)"/>.</summary>
        public static void Purge()
        {
            TrackingSystem tracker = s_instance;
            if (tracker == null)
            {
                WarnNotInitialized(nameof(Purge));
                return;
            }
            tracker.Purge();
        }

        /// <summary>
        /// Disposes the global tracker and clears all static state. Safe when not initialized; call it
        /// before a second <see cref="Init(string)"/> to reconfigure (e.g. a new user).
        /// </summary>
        public static void Dispose()
        {
            TrackingSystem tracker;
            lock (s_gate)
            {
                tracker = DetachCurrentLocked();
            }
            // Dispose outside the lock: Dispose may block on the worker's final drain.
            tracker?.Dispose();
        }

        // Clears every piece of facade state (must hold s_gate) and returns the detached tracker (null when
        // none). Callers dispose it outside the lock — teardown then targets exactly the detached instance.
        private static TrackingSystem DetachCurrentLocked()
        {
            TrackingSystem tracker = s_instance;
            s_instance = null;
            s_bufferingInstance = null;
            // Stop any pending InitWhenOnline retry loop.
            s_initWhenOnlineCts?.Cancel();
            s_initWhenOnlineCts?.Dispose();
            s_initWhenOnlineCts = null;
            if (s_lifecycleWired)
            {
                Application.quitting -= Dispose;
                s_lifecycleWired = false;
            }
            try
            {
                DestroyLifecycle();
            }
            catch (Exception e)
            {
                // Best-effort: lifecycle teardown must never strand Dispose or escape into the caller.
                UnityTrackingLogger.Instance.Log(TrackingLogLevel.Error, "Tracker.Dispose lifecycle teardown failed", e);
            }
            Interlocked.Exchange(ref s_notInitWarned, 0);
            return tracker;
        }

        // Domain reload off ("Enter Play Mode Options") leaves statics alive between play sessions; dispose
        // any leftover so the previous run's worker/HttpClient don't leak and each play starts clean.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetOnEnterPlayMode() => Dispose();

        // Gatekeeper for every Init entry point (call under s_gate). Init proceeds from Uninitialized, or
        // from Buffering — a still-pending InitWhenOnline tracker, which the newer call supersedes.
        private static bool PrepareForInitLocked()
        {
            switch (StateLocked())
            {
                case TrackerState.Uninitialized:
                    return true;
                case TrackerState.Buffering:
                {
                    // Persist its buffer BEFORE the successor is built, so the successor reloads those events.
                    TrackingSystem pending = DetachCurrentLocked();
                    pending.Persist();
                    pending.Dispose();
                    UnityTrackingLogger.Instance.Log(
                        TrackingLogLevel.Info,
                        "Tracker.Init superseded a pending InitWhenOnline wait; its buffered events were persisted for the new tracker.");
                    return true;
                }
                default:
                    UnityTrackingLogger.Instance.Log(
                        TrackingLogLevel.Warning,
                        "Tracker.Init called twice; keeping the existing tracker. Call Tracker.Dispose() before re-initializing.");
                    return false;
            }
        }

        // Adopts a factory-built tracker, or stays uninitialized when Init was gated offline (null).
        // The factory already logged the actionable warning, so this path is a silent no-op.
        private static void AdoptIfBuilt(TrackingSystem tracker)
        {
            if (tracker == null)
            {
                return;
            }
            Adopt(tracker, attachLifecycle: true);
        }

        // Builds the tracker under the gate and reports whether a tracker is now live (incl. already-init).
        private static bool AdoptUnderGate(Func<TrackingSystem> factory)
        {
            lock (s_gate)
            {
                if (!PrepareForInitLocked())
                {
                    return true;
                }
                AdoptIfBuilt(factory());
                return IsInitialized;
            }
        }

        private static IConnectivityProbe DefaultProbe()
        {
            lock (s_gate)
            {
                // Lazily built once on the main thread (UnityConnectivity snapshots reachability in its ctor);
                // logs the unreachable reason through the Unity logger so Init failures are visible.
                return s_defaultProbe ?? (s_defaultProbe =
                    new HttpConnectivityProbe(new UnityConnectivity(), logger: UnityTrackingLogger.Instance));
            }
        }

        private static void Adopt(TrackingSystem tracker, bool attachLifecycle)
        {
            TrackingLifecycle lifecycle = null;
            if (attachLifecycle)
            {
                try
                {
                    lifecycle = TrackingLifecycle.Attach(tracker);
                    Application.quitting += Dispose;
                }
                catch
                {
                    // Roll back partial wiring so a failed Init leaves no global and no leaked worker.
                    Application.quitting -= Dispose;
                    DestroyLifecycleGameObject(lifecycle);
                    tracker.Dispose();
                    throw;
                }
            }
            // Publish the fully-wired global last, so IsInitialized never observes a half-built state.
            s_instance = tracker;
            s_lifecycle = lifecycle;
            s_lifecycleWired = attachLifecycle;
            Interlocked.Exchange(ref s_notInitWarned, 0);
        }

        private static void DestroyLifecycle()
        {
            TrackingLifecycle lifecycle = s_lifecycle;
            s_lifecycle = null;
            DestroyLifecycleGameObject(lifecycle);
        }

        private static void DestroyLifecycleGameObject(TrackingLifecycle lifecycle)
        {
            if (lifecycle == null) return;
            GameObject go = lifecycle.gameObject;
            if (go == null) return; // already torn down (e.g. exiting play mode)
            if (Application.isPlaying)
            {
                UnityEngine.Object.Destroy(go);
            }
            else
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static void WarnNotInitialized(string op)
        {
            // Warn once per session — these calls land in hot loops (Update), so don't spam.
            if (Interlocked.Exchange(ref s_notInitWarned, 1) != 0) return;
            UnityTrackingLogger.Instance.Log(
                TrackingLogLevel.Warning,
                "Tracker." + op + " called before Init(); the call was ignored. Call Tracker.Init(userId) at startup.");
        }
    }
}
