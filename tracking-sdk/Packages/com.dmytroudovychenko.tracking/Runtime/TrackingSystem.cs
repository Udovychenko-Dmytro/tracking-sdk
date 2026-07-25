using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Default <see cref="ITracker"/> implementation.
    /// </summary>
    /// <remarks>
    /// Pipeline: validate &amp; enrich on the caller's thread → push to a bounded, thread-safe
    /// <see cref="EventQueue"/> → an <see cref="EventDispatcher"/> batches, retries, and delivers via
    /// <see cref="ITransport"/> from a worker on threaded platforms or a cooperative frame pump on
    /// WebGL. The <c>SendEvent*</c> hot path never touches the network. Every external concern is
    /// injectable, so tests can pass <c>startWorker: false</c> and pump via <see cref="FlushAsync"/>.
    /// </remarks>
    public sealed class TrackingSystem : ITracker, IDisposable
    {
        // BLI-006 privacy mode: stamped in place of the real userId while anonymous mode is on.
        private const string PRIVACY_ANONYMOUS_USER_ID = "anonymous";
        // Wire payload key carrying the user to scrub in a data_deletion_request event.
        private const string DELETION_USER_PAYLOAD_KEY = "userId";

        private readonly TrackingConfig m_config;
        // Payload size caps, built once from the config (no static/global limit state — see PayloadLimits).
        private readonly PayloadLimits m_limits;
        private readonly IClock m_clock;
        private readonly IRuntimeInfo m_runtime;
        private readonly ITrackingLogger m_logger;
        private readonly TrackingMetrics m_metrics;
        // Owns the durable stores, the dead-letter sink reference, and the persist gate.
        private readonly DurabilityCheckpoint m_durability;
        private readonly EventQueue m_queue;
        private readonly EventDispatcher m_dispatcher;
        private readonly IConnectivity m_connectivity;
        private readonly IDisposable m_ownedTransport;
        private readonly string m_sessionId;
        // Serializes the enabled-gate and enqueue with privacy purge/write-through, so no event can cross
        // a completed deletion boundary in either direction.
        private readonly object m_lifecycleGate = new object();
        private readonly IReadOnlyList<IEventEnricher> m_enrichers;
        private readonly IReadOnlyList<IEventFilter> m_filters;
        private readonly ITrackingObserver m_observer;
        // Context ("super") properties stamped into ordinary named events; own gate — hot-path only.
        private readonly object m_contextGate = new object();
        private readonly Dictionary<string, object> m_contextProperties = new Dictionary<string, object>();

        private volatile bool m_enabled;
        private volatile bool m_privacyMode;
        private volatile bool m_disposed;
        private readonly ManualResetEventSlim m_disposeCompleted = new ManualResetEventSlim(false);
        private int m_disposeOwnerThreadId;
        private bool m_purgeAfterDispose;
        // The user new events are attributed to; SetUserId swaps it at runtime (login/logout).
        private volatile string m_userId;
        // Invalidates event builds that started before a purge/opt-out boundary but enqueue afterwards.
        private long m_lifecycleGeneration;

#if UNITY_WEBGL && !UNITY_EDITOR
        // Cooperative (threadless) delivery seams — WebGL only; see the ctor's dispatcher wiring.
        private readonly MainThreadDispatcher m_cooperativeTicker;
        private readonly FrameDelayer m_frameDelayer;

        // Runs once per frame on the main thread: release due retry backoffs, then pump the dispatcher.
        private void CooperativeTick()
        {
            m_frameDelayer.Tick();
            m_dispatcher.TickFromMainThread();
        }
#endif

        /// <summary>
        /// Creates a tracker. Every dependency is optional; bare DI uses safe fallbacks (including
        /// null persistence and always-online connectivity), while static factories add production wiring.
        /// </summary>
        /// <param name="startWorker">When <c>true</c> (default) the delivery loop starts immediately
        /// (a background worker, or the cooperative frame pump on WebGL).</param>
        public TrackingSystem(
            TrackingConfig config = null,
            ITransport transport = null,
            IClock clock = null,
            IRuntimeInfo runtime = null,
            bool startWorker = true,
            IDelayer delayer = null,
            IEventStore store = null,
            ITrackingLogger logger = null,
            IConnectivity connectivity = null,
            IDeadLetterSink deadLetter = null,
            IEventStore deadLetterStore = null,
            IReadOnlyList<IEventEnricher> enrichers = null,
            IReadOnlyList<IEventFilter> filters = null,
            ITrackingObserver observer = null)
        {
            m_config = config ?? new TrackingConfig();
            m_limits = PayloadLimits.FromConfig(m_config);
            m_clock = clock ?? SystemClock.Instance;
            m_runtime = runtime ?? new UnityRuntimeInfo();
            // Filter by config severity so MinLogLevel governs every SDK component fed this logger
            // (this system, the dispatcher, the default transport) uniformly.
            m_logger = new LevelFilteringTrackingLogger(logger ?? UnityTrackingLogger.Instance, m_config.MinLogLevel);
            IEventStore resolvedStore = store ?? NullEventStore.Instance;
            IEventStore mainStore = WrapWithEncryptionIfConfigured(resolvedStore, m_config, m_logger);
            // The Null default is left unwrapped, so a set EncryptionKey doesn't log a spurious
            // "store does not support raw access" warning for the do-nothing dead-letter store.
            IEventStore resolvedDeadLetterStore = deadLetterStore ?? NullEventStore.Instance;
            IEventStore durableDeadLetterStore = ReferenceEquals(resolvedDeadLetterStore, NullEventStore.Instance)
                ? resolvedDeadLetterStore
                : WrapWithEncryptionIfConfigured(resolvedDeadLetterStore, m_config, m_logger);
            m_metrics = new TrackingMetrics();
            IDeadLetterSink resolvedDeadLetter =
                deadLetter ?? new InMemoryDeadLetterQueue(m_config.DeadLetterCapacity, m_logger);
            m_sessionId = Guid.NewGuid().ToString("N");
            m_enabled = m_config.Enabled;
            m_privacyMode = m_config.PrivacyMode;
            m_userId = m_config.UserId ?? string.Empty;
            m_enrichers = enrichers ?? Array.Empty<IEventEnricher>();
            m_filters = filters ?? Array.Empty<IEventFilter>();
            // Wrapped once here so the dispatcher can call it bare — a throwing host observer is isolated.
            m_observer = observer == null
                ? (ITrackingObserver)NullTrackingObserver.Instance
                : new SafeTrackingObserver(observer, m_logger);

            foreach (string issue in m_config.Validate())
            {
                m_logger.Log(TrackingLogLevel.Warning, "config: " + issue);
            }

            ITransport resolvedTransport = transport ?? CreateDefaultTransport(m_config, m_logger);
            m_ownedTransport = transport == null ? resolvedTransport as IDisposable : null;
            IConnectivity resolvedConnectivity = connectivity ?? AlwaysOnlineConnectivity.Instance;
            m_connectivity = resolvedConnectivity;
            RetryPolicy retryPolicy = new RetryPolicy(
                m_config.MaxRetryAttempts, m_config.InitialRetryDelay, m_config.MaxRetryDelay);
            CircuitBreaker breaker = new CircuitBreaker(
                m_config.CircuitBreakerThreshold, m_config.CircuitBreakerCooldown, m_clock);

            m_queue = new EventQueue(m_config.MaxQueueCapacity, m_config.OverflowPolicy);
#if UNITY_WEBGL && !UNITY_EDITOR
            // WebGL has no threads or timers: Task.Run never executes there, so the dispatcher runs in
            // cooperative mode, pumped from the main-thread frame tick (rationale: DESIGN.md §11).
            m_cooperativeTicker = MainThreadDispatcher.GetOrCreate();
            m_frameDelayer = new FrameDelayer(m_clock);
            m_dispatcher = new EventDispatcher(
                m_queue, resolvedTransport, m_clock, m_config,
                retryPolicy, delayer ?? m_frameDelayer, m_metrics, resolvedConnectivity, breaker, resolvedDeadLetter, m_logger,
                m_observer, cooperative: true);
#else
            m_dispatcher = new EventDispatcher(
                m_queue, resolvedTransport, m_clock, m_config,
                retryPolicy, delayer, m_metrics, resolvedConnectivity, breaker, resolvedDeadLetter, m_logger,
                m_observer);
#endif
            // Lifecycle state is read live through the accessors, never copied into the collaborator.
            m_durability = new DurabilityCheckpoint(
                m_config, m_clock, m_logger, m_dispatcher, mainStore, durableDeadLetterStore, resolvedDeadLetter,
                isDisposed: () => m_disposed, isEnabled: () => m_enabled);

            if (!m_enabled)
            {
                // A startup-disabled tracker may reload an older durable backlog, but it must not deliver
                // anything until the host explicitly enables tracking.
                m_dispatcher.CancelInFlight();
            }

            ReloadPersistedBacklog();
            ReloadPersistedDeadLetter();

            if (startWorker)
            {
                m_dispatcher.Start();
            }
#if UNITY_WEBGL && !UNITY_EDITOR
            m_cooperativeTicker.AddTicker(CooperativeTick);
#endif

            if (ShouldLog(TrackingLogLevel.Info))
            {
                m_logger.Log(
                    TrackingLogLevel.Info,
                    $"initialized: endpoint={m_config.Endpoint}, transport={m_config.TransportMode}, " +
                    $"enabled={m_enabled}");
            }
        }

        // True when a message at this severity passes the configured MinLogLevel — guards verbose-only
        // logs so their interpolation/serialization is skipped when filtered out.
        private bool ShouldLog(TrackingLogLevel level) => level >= m_config.MinLogLevel;

        private static string FormatPayload(IReadOnlyDictionary<string, object> payload)
        {
            List<string> parts = new List<string>(payload.Count);
            foreach (KeyValuePair<string, object> entry in payload)
            {
                parts.Add(entry.Key + "=" + entry.Value);
            }
            return "{" + string.Join(", ", parts) + "}";
        }

        /// <summary>
        /// Initializes a tracker for <paramref name="userId"/> against the default endpoint (simulated delivery).
        /// </summary>
        /// <remarks>Init is the production entry point: it wires durable persistence and
        /// connectivity-awareness; the DI constructor stays bare (Null store, always-online) for tests.</remarks>
        public static TrackingSystem Init(
            string userId, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)
        {
            return CreateConfigured(
                userId, TrackingConfig.DEFAULT_ENDPOINT, TransportMode.Simulated, minLogLevel, apiKey: apiKey, encryptionKey: encryptionKey);
        }

        /// <summary>
        /// Initializes a tracker for <paramref name="userId"/> against a named <paramref name="server"/>.
        /// </summary>
        /// <remarks>The <c>FakeServer*</c> values are the offline fakes (simulated, no network);
        /// the <c>HttpTestServer*</c> values use real HTTP delivery and so require connectivity at Init.</remarks>
        /// <returns>The tracker, or <c>null</c> when a live server is targeted while the device is offline.</returns>
        public static TrackingSystem Init(
            string userId, ServerEnvironment server, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            string apiKey = null, string encryptionKey = null)
        {
            return CreateConfigured(
                userId, TrackingConfig.EndpointFor(server), TransportModeFor(server), minLogLevel,
                TrackingConfig.SimulatedFailPercentFor(server), apiKey, encryptionKey);
        }

        /// <summary>Single source of truth for server → transport mode: the <c>FakeServer*</c> values are
        /// simulated (no network); every <c>HttpTestServer*</c> value delivers over real HTTP.</summary>
        internal static TransportMode TransportModeFor(ServerEnvironment server)
            => (server == ServerEnvironment.FakeServer || server == ServerEnvironment.FakeServerChaos)
                ? TransportMode.Simulated : TransportMode.Http;

        /// <summary>
        /// Initializes a tracker for <paramref name="userId"/> against a custom <paramref name="endpoint"/> (real HTTP).
        /// </summary>
        /// <returns>The tracker, or <c>null</c> when the device is offline (real HTTP requires connectivity).</returns>
        public static TrackingSystem Init(
            string userId, string endpoint, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            string apiKey = null, string encryptionKey = null)
        {
            return CreateConfigured(userId, endpoint, TransportMode.Http, minLogLevel, apiKey: apiKey, encryptionKey: encryptionKey);
        }

        private static TrackingSystem CreateConfigured(
            string userId, string endpoint, TransportMode transportMode, TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
            int simulatedFailPercent = 0, string apiKey = null, string encryptionKey = null)
        {
            RequireUserId(userId);

            // One snapshot drives both the offline gate and the running tracker (built on the main thread).
            UnityConnectivity connectivity = new UnityConnectivity();
            if (IsBlockedOffline(transportMode, connectivity))
            {
                UnityTrackingLogger.Instance.Log(
                    TrackingLogLevel.Warning,
                    "TrackingSystem.Init skipped: device offline and the target requires connectivity. " +
                    "Retry when online, or use ServerEnvironment.FakeServer for offline buffering.");
                return null;
            }
            return CreateWired(userId, endpoint, transportMode, minLogLevel, simulatedFailPercent, apiKey, encryptionKey, connectivity);
        }

        /// <summary>Single source of production wiring (config + durable store + connectivity), shared by
        /// <see cref="CreateConfigured"/> and <c>Tracker.InitWhenOnline</c>'s buffering path.</summary>
        internal static TrackingSystem CreateWired(
            string userId, string endpoint, TransportMode transportMode, TrackingLogLevel minLogLevel,
            int simulatedFailPercent, string apiKey, string encryptionKey, IConnectivity connectivity)
        {
            TrackingConfig config = new TrackingConfig
            {
                UserId = userId,
                Endpoint = endpoint,
                TransportMode = transportMode,
                MinLogLevel = minLogLevel,
                SimulatedFailPercent = simulatedFailPercent,
                ApiKey = apiKey ?? string.Empty,
                EncryptionKey = string.IsNullOrEmpty(encryptionKey) ? null : encryptionKey,
            };
            // Production seams: durable persistence (backlog + dead-letter) + connectivity-awareness.
            // (Logger/runtime-info already default to the Unity-backed implementations in the constructor.)
            return new TrackingSystem(
                config,
                store: new FileEventStore(),
                connectivity: connectivity,
                deadLetterStore: new FileEventStore(FileEventStore.DefaultDeadLetterPath));
        }

        /// <summary>Shared userId guard for every Init entry point — one canonical
        /// <see cref="ArgumentException"/> instead of a copy per overload.</summary>
        internal static void RequireUserId(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                throw new ArgumentException("userId is required and must be non-empty.", nameof(userId));
            }
        }

        /// <summary>Init blocks only when real HTTP delivery is requested while the device is offline;
        /// the simulated path always proceeds (offline buffering is its whole point).</summary>
        internal static bool IsBlockedOffline(TransportMode transportMode, IConnectivity connectivity)
            => transportMode == TransportMode.Http && connectivity != null && !connectivity.IsOnline;

        /// <summary>Stable identifier shared by every event produced by this tracker instance.</summary>
        public string SessionId => m_sessionId;

        /// <summary>Re-polls connectivity on the main thread; no-op unless the wired connectivity is refreshable.</summary>
        internal void RefreshConnectivity() => (m_connectivity as IRefreshableConnectivity)?.Refresh();

        /// <summary>Configured identity for new ordinary events (see <see cref="SetUserId"/>).</summary>
        public string UserId => m_userId;

        /// <summary>Live diagnostic counters (enqueued / sent / dropped / retried / given-up / dead-lettered).</summary>
        public TrackingMetricsSnapshot Metrics => m_metrics.Snapshot();

        /// <summary>Events that exhausted their retries — available for inspection or replay.</summary>
        public IDeadLetterSink DeadLetter => m_durability.DeadLetter;

        /// <summary>Whether tracking is currently accepting events.</summary>
        public bool IsEnabled => m_enabled && !m_disposed;

        /// <summary>Whether ordinary named events use userId <c>"anonymous"</c>.</summary>
        public bool IsPrivacyMode => m_privacyMode;

        /// <summary>
        /// Switches the user new events are attributed to (login/logout) without re-initializing the
        /// pipeline. Already-buffered events keep the userId they were stamped with at creation.
        /// </summary>
        /// <returns><c>false</c> on empty input or after disposal (the current user is kept).</returns>
        public bool SetUserId(string userId)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(userId))
                {
                    m_logger.Log(TrackingLogLevel.Error, "SetUserId: empty userId, keeping the current user");
                    return false;
                }
                bool userChanged;
                lock (m_lifecycleGate)
                {
                    if (m_disposed)
                    {
                        return false;
                    }
                    userChanged = !string.Equals(m_userId, userId, StringComparison.Ordinal);
                    m_userId = userId;
                }
                if (userChanged && ShouldLog(TrackingLogLevel.Info))
                {
                    m_logger.Log(TrackingLogLevel.Info, "user changed");
                }
                return true;
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "SetUserId failed", e);
                return false;
            }
        }

        /// <summary>
        /// Sets a context ("super") property stamped into subsequent ordinary named events — semi-static
        /// data like player tier or cohort. Event-specific keys win; <c>null</c> removes the property.
        /// </summary>
        /// <returns><c>false</c> when the key/value is invalid, after disposal, or when a concurrent
        /// purge invalidates the update before it commits.</returns>
        public bool SetContextProperty(string key, object value)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    m_logger.Log(TrackingLogLevel.Error, "SetContextProperty: empty key");
                    return false;
                }
                long lifecycleGeneration;
                lock (m_lifecycleGate)
                {
                    if (m_disposed)
                    {
                        return false;
                    }
                    lifecycleGeneration = m_lifecycleGeneration;
                }
                if (value == null)
                {
                    lock (m_lifecycleGate)
                    {
                        if (m_disposed || lifecycleGeneration != m_lifecycleGeneration)
                        {
                            return false;
                        }
                        lock (m_contextGate)
                        {
                            m_contextProperties.Remove(key);
                        }
                    }
                    return true;
                }
                // Choke point 2: coerce at set time, so MergeContextProperties needs no per-event re-copy.
                if (!PayloadCoercion.TryCoerce(value, in m_limits, out object coerced))
                {
                    m_logger.Log(TrackingLogLevel.Warning, "SetContextProperty: unsupported / over-cap value dropped (key: " + key + ")");
                    return false;
                }
                lock (m_lifecycleGate)
                {
                    if (m_disposed || lifecycleGeneration != m_lifecycleGeneration)
                    {
                        return false;
                    }
                    lock (m_contextGate)
                    {
                        m_contextProperties[key] = coerced;
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "SetContextProperty failed", e);
                return false;
            }
        }

        /// <summary>Removes every context property set via <see cref="SetContextProperty"/>.</summary>
        public void ClearContextProperties()
        {
            lock (m_lifecycleGate)
            {
                lock (m_contextGate)
                {
                    m_contextProperties.Clear();
                }
            }
        }

        /// <inheritdoc />
        public bool SendEvent(string name) => SendEvent(name, null);

        /// <inheritdoc />
        public bool SendEvent(string name, Dictionary<string, object> parameters)
        {
            try
            {
                if (!TryCaptureLifecycleGeneration(out long lifecycleGeneration)) return false;
                if (!TryBuildEvent(name, parameters, nameof(SendEvent), out TrackingEvent trackingEvent)) return false;
                if (!PassesFilters(trackingEvent)) return false;

                // Fire-and-forget: no completion source; a RejectNew drop is reflected in metrics only.
                if (Enqueue(
                    trackingEvent,
                    completion: null,
                    expectedLifecycleGeneration: lifecycleGeneration))
                {
                    LogEventEnqueued(trackingEvent);
                    return true;
                }
                return false;
            }
            catch (Exception e)
            {
                // Error isolation: tracking must never throw into game code.
                m_logger.Log(TrackingLogLevel.Error, "SendEvent failed", e);
                return false;
            }
        }

        /// <inheritdoc />
        public Task<bool> SendEventAsync(string name) => SendEventAsync(name, null);

        /// <inheritdoc />
        public Task<bool> SendEventAsync(string name, Dictionary<string, object> parameters)
        {
            try
            {
                if (!TryCaptureLifecycleGeneration(out long lifecycleGeneration)) return Task.FromResult(false);
                if (!TryBuildEvent(name, parameters, nameof(SendEventAsync), out TrackingEvent trackingEvent)) return Task.FromResult(false);
                if (!PassesFilters(trackingEvent)) return Task.FromResult(false);

                TaskCompletionSource<bool> completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!Enqueue(trackingEvent, completion, lifecycleGeneration))
                {
                    completion.TrySetResult(false); // rejected: queue full under RejectNew
                }
                else
                {
                    LogEventEnqueued(trackingEvent);
                }

                return completion.Task;
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "SendEventAsync failed", e);
                return Task.FromResult(false);
            }
        }

        // Validates the name, coerces the raw parameters, then builds the final event (context merge +
        // enrichers + final validation pass). false → nothing to send (already logged).
        private bool TryBuildEvent(string name, Dictionary<string, object> parameters, string operation, out TrackingEvent trackingEvent)
        {
            trackingEvent = null;
            if (!EventNamePolicy.TryNormalize(name, m_config.EffectiveMaxEventNameUtf8Bytes, out string normalizedName))
            {
                m_logger.Log(TrackingLogLevel.Error,
                    $"{operation}: invalid event name (null / whitespace / over {m_config.EffectiveMaxEventNameUtf8Bytes}-byte cap); nothing sent");
                return false;
            }
            // A name-only event is valid: a null/empty parameter map yields an empty payload that still sends.
            Dictionary<string, object> coerced = BuildCoercedPayload(parameters, operation);
            return TryCreateEvent(TrackingEventType.EVENT, normalizedName, coerced, out trackingEvent);
        }

        // Choke point 1: coerce the caller's raw parameters to the primitive whitelist at enqueue.
        private Dictionary<string, object> BuildCoercedPayload(Dictionary<string, object> parameters, string operation)
        {
            Dictionary<string, object> result = new Dictionary<string, object>(parameters?.Count ?? 0);
            if (parameters == null) return result;
            foreach (KeyValuePair<string, object> entry in parameters)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    m_logger.Log(TrackingLogLevel.Warning, operation + ": dropping parameter with empty key");
                    continue;
                }
                if (!PayloadCoercion.TryCoerce(entry.Value, in m_limits, out object coercedValue))
                {
                    m_logger.Log(TrackingLogLevel.Warning,
                        operation + ": dropping parameter '" + entry.Key + "' (null / unsupported / over-cap value)");
                    continue;
                }
                result[entry.Key] = coercedValue;
            }
            return result;
        }

        // Tiered enqueue trace: lifecycle at Info, payload at Debug.
        private void LogEventEnqueued(TrackingEvent trackingEvent)
        {
            if (ShouldLog(TrackingLogLevel.Info))
            {
                m_logger.Log(TrackingLogLevel.Info,
                    $"enqueued '{trackingEvent.Name}' event {trackingEvent.Id} ({trackingEvent.Payload.Count} field(s))");
            }
            if (ShouldLog(TrackingLogLevel.Debug))
            {
                m_logger.Log(TrackingLogLevel.Debug, "  content: " + FormatPayload(trackingEvent.Payload));
            }
        }

        /// <summary>
        /// Attempts all currently eligible buffered work, ignoring batch thresholds. Returns when the
        /// queue is empty or delivery cannot progress (offline, open circuit, cancellation, or shutdown).
        /// </summary>
        public async Task FlushAsync()
        {
            try
            {
                // Linked to the dispatcher's shutdown token, so a flush caller can't hang past Dispose
                // behind a transport that ignores cancellation.
                await m_dispatcher.DrainAsync(m_dispatcher.ShutdownToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Error isolation: an explicit flush must never throw into game code (e.g. a drain racing Dispose).
                m_logger.Log(TrackingLogLevel.Error, "FlushAsync failed", e);
            }
        }

        /// <summary>
        /// Snapshots the currently-buffered (undelivered) events — including any batch mid-send/mid-retry —
        /// to durable storage. Called on the app lifecycle (pause/focus-loss/quit) via
        /// <see cref="TrackingLifecycle"/> so the tail survives a kill.
        /// Non-destructive: the events stay in the pipeline and are still delivered if the app continues.
        /// </summary>
        public void Persist()
        {
            try
            {
                // Fast path only; the checkpoint repeats this check under its persist gate to close a
                // Persist-versus-Dispose TOCTOU window.
                if (m_disposed) return;
                m_durability.Checkpoint(skipWhenStillEmpty: false);
            }
            catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "Persist failed", e); }
        }

        /// <summary>Periodic durability checkpoint pumped by <see cref="TrackingLifecycle"/>'s Update:
        /// persists the backlog every <see cref="TrackingConfig.PersistInterval"/>, so a hard kill
        /// (crash/OOM/power loss — no pause/quit callback) loses at most that window, not the session.</summary>
        internal void PersistIfDue() => m_durability.CheckpointIfDue();

        /// <summary>
        /// Enables/disables tracking. Disabling pauses delivery immediately and purges buffered,
        /// dead-lettered, persisted, and context data (privacy opt-out).
        /// </summary>
        public void SetEnabled(bool enabled)
        {
            try
            {
                bool waitForDispose = false;
                bool purgeCompletedDispose = false;
                bool cancelDeferredPrivacy = false;
                lock (m_lifecycleGate)
                {
                    if (m_disposed)
                    {
                        if (enabled)
                        {
                            return;
                        }
                        if (m_disposeCompleted.IsSet)
                        {
                            purgeCompletedDispose = true;
                        }
                        else
                        {
                            m_purgeAfterDispose = true;
                            bool isDisposeOwner =
                                m_disposeOwnerThreadId == Thread.CurrentThread.ManagedThreadId;
                            bool isOwnObserverCallback =
                                m_observer is SafeTrackingObserver safeObserver
                                && safeObserver.IsInsideCallback;
                            waitForDispose = !isDisposeOwner && !isOwnObserverCallback;
                            // A callback/owner cannot wait for the Dispose it is currently part of. It
                            // must still establish the privacy boundary immediately so neither the normal
                            // worker loop nor the newly independent shutdown drain can send a queued tail.
                            cancelDeferredPrivacy = !waitForDispose;
                        }
                    }
                    else if (enabled)
                    {
                        m_enabled = true;
                        m_dispatcher.ResumeAfterOptOut();
                        return;
                    }
                    else
                    {
                        // The generation rejects event builds that began before this boundary but finish after
                        // a later re-enable; the same lock covers purge and context erasure.
                        m_enabled = false;
                        m_lifecycleGeneration++;
                        PurgeLocked();
                        ClearContextProperties();
                        return;
                    }
                }
                if (cancelDeferredPrivacy)
                {
                    m_dispatcher.CancelInFlight();
                }
                if (waitForDispose)
                {
                    m_disposeCompleted.Wait();
                }
                else if (purgeCompletedDispose)
                {
                    Purge();
                    ClearContextProperties();
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "SetEnabled failed", e);
            }
        }

        /// <summary>
        /// Turns anonymous mode on/off: ordinary named events use userId <c>"anonymous"</c>
        /// (sessionId + context kept); deletion controls retain the real user. Forward-only.
        /// </summary>
        public void SetPrivacyMode(bool enabled) => m_privacyMode = enabled;

        /// <summary>
        /// Discards all buffered, dead-lettered, and persisted events (a "delete my data" operation).
        /// Pending async awaiters resolve <c>false</c>.
        /// </summary>
        public void Purge()
        {
            try
            {
                lock (m_lifecycleGate)
                {
                    m_lifecycleGeneration++;
                    PurgeLocked();
                    if (m_enabled && !m_disposed)
                    {
                        m_dispatcher.ResumeAfterOptOut();
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "Purge failed", e);
            }
        }

        // The caller holds m_lifecycleGate; the persist gate keeps snapshot/save wholly before or after the
        // wipe. This lifecycle -> persist order is the only correct one — never invert it.
        private void PurgeLocked()
        {
            m_durability.RunUnderGate(() =>
            {
                TryPurgeAction("cancelling in-flight delivery", m_dispatcher.CancelInFlight);
                TryPurgeAction("clearing the buffered queue", () =>
                {
                    List<QueuedEvent> removed = m_queue.RemoveAll();
                    for (int i = 0; i < removed.Count; i++)
                    {
                        removed[i].Completion?.TrySetResult(false);
                    }
                });
                bool deadLetterMemoryCleared =
                    TryPurgeAction("clearing the in-memory dead-letter queue", m_durability.ClearDeadLetterMemory);
                bool mainStoreCleared =
                    TryPurgeAction("clearing the persisted backlog", m_durability.ClearPersistedBacklog);
                bool deadLetterStoreCleared =
                    TryPurgeAction("clearing the persisted dead-letter backlog", m_durability.ClearPersistedDeadLetter);
                m_durability.MarkPurgeOutcome(mainStoreCleared, deadLetterStoreCleared, deadLetterMemoryCleared);
            });
        }

        private bool TryPurgeAction(string description, Action action)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "Purge: " + description + " failed", e);
                return false;
            }
        }

        /// <summary>
        /// GDPR "right to be forgotten": purges queued, in-flight, dead-lettered, and persisted events
        /// plus context properties locally, then sends a <see cref="TrackingEventType.DATA_DELETION_REQUEST"/>
        /// carrying the real userId so the backend can scrub its records. Server-side deletion remains
        /// the host backend's responsibility.
        /// </summary>
        /// <returns>Resolves <c>true</c> when the deletion signal is delivered; <c>false</c> when tracking
        /// is disabled or the signal is given up. With a configured durable store and successful save,
        /// the queued signal also survives restart; persistence failures are logged.</returns>
        /// <remarks>The signal bypasses context, enrichers, filters, and privacy anonymization. Call
        /// while the tracker is still enabled; to also stop tracking, call <see cref="SetEnabled"/>
        /// (<c>false</c>) after the returned task completes — disabling first would purge the queued
        /// signal itself.</remarks>
        public Task<bool> RequestDataDeletionAsync()
        {
            try
            {
                // Treat capture + purge + context clear + durable signal enqueue as one lifecycle transition.
                // Otherwise a racing SendEvent can cross the deletion boundary or inherit erased context.
                lock (m_lifecycleGate)
                {
                    if (m_disposed)
                    {
                        m_logger.Log(TrackingLogLevel.Error,
                            "RequestDataDeletionAsync: tracker is disposed — the deletion signal cannot be sent");
                        return Task.FromResult(false);
                    }
                    if (!m_enabled)
                    {
                        m_logger.Log(TrackingLogLevel.Error,
                            "RequestDataDeletionAsync: tracking is disabled — the deletion signal cannot be sent");
                        return Task.FromResult(false);
                    }
                    // Capture the identity BEFORE the purge so a concurrent SetUserId (login race) can never
                    // make the backend scrub a different account than the one whose data was just wiped.
                    string userId = m_userId;
                    m_lifecycleGeneration++;
                    PurgeLocked();
                    ClearContextProperties();
                    if (!m_disposed)
                    {
                        m_dispatcher.ResumeAfterOptOut();
                    }
                    // Built directly (not CreateEvent): the signal must carry the real user even in privacy
                    // mode — the server cannot scrub "anonymous" — and must skip context/enrichers/filters.
                    TrackingEvent deletionEvent = CreateEventWithUser(
                        TrackingEventType.DATA_DELETION_REQUEST,
                        string.Empty,
                        userId,
                        new Dictionary<string, object> { [DELETION_USER_PAYLOAD_KEY] = userId });
                    TaskCompletionSource<bool> completion =
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    if (!Enqueue(
                        deletionEvent,
                        completion,
                        m_lifecycleGeneration,
                        () => m_durability.SaveDeletionSignal(deletionEvent)))
                    {
                        completion.TrySetResult(false);
                    }
                    else
                    {
                        // No userId here: this Warning is visible at the default MinLogLevel, and a GDPR
                        // deletion log line must not itself leak the identity being erased.
                        m_logger.Log(TrackingLogLevel.Warning,
                            "data deletion requested: local data purged, deletion signal queued");
                    }
                    return completion.Task;
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "RequestDataDeletionAsync failed", e);
                return Task.FromResult(false);
            }
        }

        private bool Enqueue(
            TrackingEvent trackingEvent,
            TaskCompletionSource<bool> completion,
            long expectedLifecycleGeneration,
            Action onEnqueuedBeforeSignal = null)
        {
            QueuedEvent queued = new QueuedEvent { Event = trackingEvent, Completion = completion, EnqueuedAtTicks = m_clock.MonotonicTicks };

            QueuedEvent evicted;
            lock (m_lifecycleGate)
            {
                // Authoritative enabled/disposed check (the public methods' check is just a fast path). Done
                // with the enqueue under one lock so a racing opt-out/Dispose can't leave this event un-purged
                // or stranded in a dead queue.
                if (m_disposed || !m_enabled || expectedLifecycleGeneration != m_lifecycleGeneration)
                {
                    return false;
                }
                if (!m_queue.TryEnqueue(queued, out evicted))
                {
                    m_metrics.IncDropped(); // rejected (queue full under RejectNew)
                    return false;
                }
                onEnqueuedBeforeSignal?.Invoke();
            }

            if (evicted != null)
            {
                m_metrics.IncDropped(); // evicted (DropOldest)
                evicted.Completion?.TrySetResult(false);
            }

            m_metrics.IncEnqueued();
            try
            {
                m_dispatcher.Signal();
            }
            catch (ObjectDisposedException)
            {
                // Queue acceptance is the linearization point. Dispose already checkpointed this event, so
                // preserve true acceptance while resolving the non-persistable awaiter for this session.
                completion?.TrySetResult(false);
                return true;
            }
            return true;
        }

        private bool TryCaptureLifecycleGeneration(out long lifecycleGeneration)
        {
            lock (m_lifecycleGate)
            {
                lifecycleGeneration = m_lifecycleGeneration;
                return !m_disposed && m_enabled;
            }
        }

        // internal (not private) so the dual-mode selection can be unit-tested without a live network.
        internal static ITransport CreateDefaultTransport(TrackingConfig config, ITrackingLogger logger)
        {
            switch (config.TransportMode)
            {
                case TransportMode.Http:
                    // #if, not DI, because this decides *which default to construct* — platform selection
                    // can't be expressed as a constructor seam the way the rest of the SDK is.
#if UNITY_WEBGL && !UNITY_EDITOR
                    // Runs during Init on the main thread, so the ctor may resolve MainThreadDispatcher itself.
                    return new WebGlHttpTransport(
                        config.Endpoint, logger: logger, httpTimeout: config.HttpTimeout, headers: BuildAuthHeaders(config));
#else
                    return new HttpTransport(
                        config.Endpoint, config.HttpTimeout, logger, apiKey: config.ApiKey, useGzip: config.UseGzipCompression);
#endif
                default:
                    if (!string.Equals(config.Endpoint, TrackingConfig.DEFAULT_ENDPOINT, StringComparison.Ordinal))
                    {
                        // Integration trap: a custom endpoint was configured but TransportMode was left at
                        // Simulated/unset — events "deliver" successfully while nothing ever hits the wire.
                        logger.Log(TrackingLogLevel.Warning,
                            $"TransportMode is {config.TransportMode}; using the SIMULATED transport (no network) despite endpoint '{config.Endpoint}'. Set TransportMode = TransportMode.Http for real delivery.");
                    }
                    return new SimulatedHttpTransport(config.Endpoint, logger: logger, failPercent: config.SimulatedFailPercent);
            }
        }

        // Builds the X-Project-Token header map for WebGlHttpTransport; null (not empty) when unset so
        // IWebRequestSender implementations see "no headers" rather than an empty dictionary.
        private static IReadOnlyDictionary<string, string> BuildAuthHeaders(TrackingConfig config)
        {
            if (string.IsNullOrEmpty(config.ApiKey)) return null;
            return new Dictionary<string, string> { [TrackingConfig.API_KEY_HEADER_NAME] = config.ApiKey };
        }

        // internal (not private) so the store-wrapping decision can be unit-tested directly.
        internal static IEventStore WrapWithEncryptionIfConfigured(IEventStore store, TrackingConfig config, ITrackingLogger logger)
        {
            if (string.IsNullOrEmpty(config.EncryptionKey))
            {
                return store;
            }
            if (store is IRawEventStore rawStore)
            {
                return new EncryptingEventStore(rawStore, config.EncryptionKey, logger);
            }
            logger.Log(TrackingLogLevel.Warning, "EncryptionKey is set but the configured event store does not support raw byte access; encryption was not applied.");
            return store;
        }

        // Merges context, applies enrichers, then runs the final validation pass (§4.3) — false → reject.
        private bool TryCreateEvent(string type, string name, Dictionary<string, object> payload, out TrackingEvent trackingEvent)
        {
            trackingEvent = null;
            MergeContextProperties(payload);
            ApplyEnrichers(name, payload);

            // Choke point 3: an enricher can inject an empty key or a non-primitive / retained-reference value,
            // so re-validate keys and re-coerce values into a fresh dictionary before enqueue.
            Dictionary<string, object> finalPayload = new Dictionary<string, object>(payload.Count);
            foreach (KeyValuePair<string, object> entry in payload)
            {
                if (string.IsNullOrWhiteSpace(entry.Key))
                {
                    m_logger.Log(TrackingLogLevel.Warning, "dropping enriched parameter with empty key");
                    continue;
                }
                if (!PayloadCoercion.TryCoerce(entry.Value, in m_limits, out object coercedValue))
                {
                    m_logger.Log(TrackingLogLevel.Warning,
                        "dropping enriched parameter '" + entry.Key + "' (unsupported / over-cap value)");
                    continue;
                }
                finalPayload[entry.Key] = coercedValue;
            }

            if (finalPayload.Count > m_limits.MaxParametersPerEvent)
            {
                m_logger.Log(TrackingLogLevel.Error,
                    $"event '{name}' rejected: {finalPayload.Count} parameters exceed MaxParametersPerEvent ({m_limits.MaxParametersPerEvent})");
                return false;
            }
            if (!WithinLogicalPayloadBudget(name, finalPayload))
            {
                m_logger.Log(TrackingLogLevel.Error,
                    $"event '{name}' rejected: logical payload exceeds MaxLogicalPayloadUtf8Bytes ({m_limits.MaxLogicalPayloadUtf8Bytes})");
                return false;
            }

            // Privacy mode drops only the person (userId → "anonymous"); sessionId + all device context stay.
            string userId = m_privacyMode ? PRIVACY_ANONYMOUS_USER_ID : m_userId;
            trackingEvent = CreateEventWithUser(type, name, userId, finalPayload);
            return true;
        }

        // Approximate hot-path budget: name + Σ(key + coerced value) UTF-8 bytes over the final entries.
        private bool WithinLogicalPayloadBudget(string name, Dictionary<string, object> payload)
        {
            long bytes = Encoding.UTF8.GetByteCount(name ?? string.Empty);
            foreach (KeyValuePair<string, object> entry in payload)
            {
                bytes += Encoding.UTF8.GetByteCount(entry.Key);
                bytes += SerializedValueByteSize(entry.Value);
                if (bytes > m_limits.MaxLogicalPayloadUtf8Bytes) return false;
            }
            return bytes <= m_limits.MaxLogicalPayloadUtf8Bytes;
        }

        private static int SerializedValueByteSize(object value)
        {
            if (value is string s) return Encoding.UTF8.GetByteCount(s);
            return Encoding.UTF8.GetByteCount(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
        }

        // Control-signal events (data_deletion_request) use this directly: no context merge, no enrichers,
        // and an explicit userId that ignores privacy mode. Control events carry an empty name.
        private TrackingEvent CreateEventWithUser(string type, string name, string userId, Dictionary<string, object> payload)
        {
            return new TrackingEvent(
                id: Guid.NewGuid().ToString("N"),
                type: type,
                name: name,
                timestampUtc: m_clock.UtcNow,
                sessionId: m_sessionId,
                userId: userId,
                sdkVersion: TrackingSdk.VERSION,
                platform: m_runtime.Platform,
                appVersion: m_runtime.AppVersion,
                deviceModel: m_runtime.DeviceModel,
                osVersion: m_runtime.OsVersion,
                networkType: m_runtime.NetworkType,
                timezone: m_runtime.Timezone,
                locale: m_runtime.Locale,
                bundleId: m_runtime.BundleId,
                payload: payload);
        }

        // Context properties enrich ordinary named events; event-specific keys win on collision. Values were
        // already coerced (immutable) at set time, so they can be assigned directly.
        private void MergeContextProperties(Dictionary<string, object> payload)
        {
            lock (m_contextGate)
            {
                if (m_contextProperties.Count == 0) return;
                foreach (KeyValuePair<string, object> entry in m_contextProperties)
                {
                    if (!payload.ContainsKey(entry.Key))
                    {
                        payload[entry.Key] = entry.Value;
                    }
                }
            }
        }

        private void ApplyEnrichers(string name, Dictionary<string, object> payload)
        {
            for (int i = 0; i < m_enrichers.Count; i++)
            {
                try
                {
                    m_enrichers[i]?.Enrich(name, payload);
                }
                catch (Exception e)
                {
                    // A throwing host enricher is skipped — it must never fail the send.
                    m_logger.Log(TrackingLogLevel.Error, "event enricher threw; skipping it", e);
                }
            }
        }

        // Fail-open: a throwing filter keeps the event — silently losing data is worse than sending it.
        private bool PassesFilters(TrackingEvent trackingEvent)
        {
            for (int i = 0; i < m_filters.Count; i++)
            {
                try
                {
                    if (m_filters[i] != null && !m_filters[i].ShouldTrack(trackingEvent))
                    {
                        m_metrics.IncFiltered();
                        if (ShouldLog(TrackingLogLevel.Debug))
                        {
                            m_logger.Log(TrackingLogLevel.Debug,
                                $"filtered out {trackingEvent.Type} event {trackingEvent.Id}");
                        }
                        return false;
                    }
                }
                catch (Exception e)
                {
                    m_logger.Log(TrackingLogLevel.Error, "event filter threw; keeping the event", e);
                }
            }
            return true;
        }

        // Dead-lettered events reload into the DLQ (not the queue): still terminal/diagnostic — the host
        // inspects/replays them — but no longer silently discarded by a restart.
        private void ReloadPersistedDeadLetter()
        {
            try
            {
                IReadOnlyList<TrackingEvent> persisted = m_durability.LoadPersistedDeadLetter();
                if (persisted == null || persisted.Count == 0) return;
                m_durability.DeadLetter.DeadLetter(persisted);
                m_logger.Log(TrackingLogLevel.Warning,
                    $"reloaded {persisted.Count} dead-lettered event(s) from a previous session — inspect/replay via DeadLetter");
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "reloading the persisted dead-letter backlog failed", e);
            }
        }

        private void ReloadPersistedBacklog()
        {
            try
            {
                IReadOnlyList<TrackingEvent> persisted = m_durability.LoadPersistedBacklog();
                if (persisted == null) return;
                int dropped = 0;
                int expired = 0;
                TimeSpan timeToLive = m_config.EventTtl;
                bool applyTimeToLive = timeToLive > TimeSpan.Zero;
                DateTimeOffset expiryCutoffUtc = applyTimeToLive ? m_clock.UtcNow - timeToLive : default;
                for (int i = 0; i < persisted.Count; i++)
                {
                    // At-least-once within EventTtl: an event that outlived its TTL while offline is stale
                    // analytics — discard it on reload instead of uploading it days later.
                    if (applyTimeToLive && persisted[i].TimestampUtc < expiryCutoffUtc)
                    {
                        m_metrics.IncDropped();
                        expired++;
                        continue;
                    }
                    // Mirror the live Enqueue accounting so a backlog larger than the queue (rejected, or an
                    // earlier reloaded event evicted under DropOldest) isn't dropped silently on reload.
                    if (!m_queue.TryEnqueue(new QueuedEvent { Event = persisted[i], Completion = null, EnqueuedAtTicks = 0 }, out QueuedEvent evicted)
                        || evicted != null)
                    {
                        m_metrics.IncDropped();
                        dropped++;
                    }
                }
                if (expired > 0)
                {
                    m_logger.Log(
                        TrackingLogLevel.Warning,
                        $"discarded {expired} expired event(s) from the persisted backlog (older than EventTtl {timeToLive})");
                }
                if (dropped > 0)
                {
                    m_logger.Log(
                        TrackingLogLevel.Warning,
                        $"persisted backlog ({persisted.Count}) exceeded queue capacity; dropped {dropped} event(s) on reload");
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "reloading persisted backlog failed", e);
            }
        }

        public void Dispose()
        {
            // Reject any concurrent/late enqueue before teardown, so nothing lands in a dead queue.
            // Concurrent callers wait for the owner so returning from Dispose always means teardown finished.
            bool ownsDispose = false;
            int currentThreadId = Thread.CurrentThread.ManagedThreadId;
            lock (m_lifecycleGate)
            {
                if (!m_disposed)
                {
                    m_disposed = true;
                    m_disposeOwnerThreadId = currentThreadId;
                    ownsDispose = true;
                }
                else if (m_disposeOwnerThreadId == currentThreadId)
                {
                    return;
                }
            }
            if (!ownsDispose)
            {
                // A delivery observer can race an owning Dispose and is itself part of the worker the
                // owner is waiting for. Returning lets that worker unwind; the owner still completes teardown.
                if (m_observer is SafeTrackingObserver safeObserver && safeObserver.IsInsideCallback)
                {
                    return;
                }
                m_disposeCompleted.Wait();
                return;
            }
            try
            {
                // Final durable snapshot (in-flight + queue) BEFORE the drain empties the queue: an offline or
                // undelivered backlog survives Dispose; whatever the drain still delivers is deduped by event id.
                try { m_durability.Checkpoint(skipWhenStillEmpty: false, allowDisposedFinalSnapshot: true); }
                catch (Exception e) { m_logger.Log(TrackingLogLevel.Error, "Persist failed", e); }
#if UNITY_WEBGL && !UNITY_EDITOR
                m_cooperativeTicker.RemoveTicker(CooperativeTick);
#endif
                m_dispatcher.Dispose();
                // Dispose an owned transport even if the worker outlasted the drain budget: disposing the HttpClient
                // aborts the hung request, turning an uncancellable transport into a clean exit, not a leaked thread.
                m_ownedTransport?.Dispose();
            }
            finally
            {
                lock (m_lifecycleGate)
                {
                    m_enabled = false;
                    if (m_purgeAfterDispose)
                    {
                        m_lifecycleGeneration++;
                        PurgeLocked();
                        ClearContextProperties();
                        m_purgeAfterDispose = false;
                    }
                    m_disposeCompleted.Set();
                }
            }
        }
    }
}
