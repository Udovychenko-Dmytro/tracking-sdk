# API Reference

All public types are in the `DmytroUdovychenko.Tracking` namespace.

---

## Tracker (static facade)

The primary entry point. A static class that wraps a single global `TrackingSystem` instance.
Thread-safe. All methods are no-ops (returning safe defaults) before `Init` is called.

### Initialization

```csharp
// Sync — immediate, no reachability check
public static void Init(string userId,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)

public static void Init(string userId, ServerEnvironment server,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)

public static void Init(string userId, string endpoint,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)

// Async — probes server reachability first; returns false if unreachable
public static Task<bool> InitAsync(string userId, ServerEnvironment server,
    CancellationToken cancellationToken = default,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)

public static Task<bool> InitAsync(string userId, string endpoint,
    CancellationToken cancellationToken = default,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null, string encryptionKey = null)

// Fire-and-forget — comes up now and buffers; flushes when the server is reachable,
// or persists the buffer for a future session on give-up
public static void InitWhenOnline(string userId, ServerEnvironment server,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
    TimeSpan? retryInterval = null, TimeSpan? timeout = null,
    CancellationToken cancellationToken = default, string apiKey = null, string encryptionKey = null)

public static void InitWhenOnline(string userId, string endpoint,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning,
    TimeSpan? retryInterval = null, TimeSpan? timeout = null,
    CancellationToken cancellationToken = default, string apiKey = null, string encryptionKey = null)

// From the project's TrackingSdkSettings asset (Resources/TrackingSdkSettings) — see Editor Tooling
public static void InitFromSettings(string userIdOverride = null)

// Adopt a pre-built instance (advanced DI / tests)
public static void Init(TrackingSystem tracker, bool attachLifecycle = true)
```

**Sync overloads** initialize immediately. The `ServerEnvironment` overload selects a named target;
the `string endpoint` overload uses real HTTP to a custom URL. The parameterless-endpoint variant
defaults to `FakeServer` (simulated, no network).

**Async overloads** first check device connectivity, then send a HEAD ping to the target. If
unreachable, nothing is initialized and `false` is returned. `FakeServer` variants skip the probe.

**`InitWhenOnline`** is fire-and-forget and offline-first: the tracker comes up **immediately** and
**buffers** events while it probes the server in the background (every `retryInterval`, default 10 s). When
the server answers, the buffered events are flushed and the tracker keeps running; if it never answers
within the `timeout` wall-clock deadline (default 60 s; `Timeout.InfiniteTimeSpan` buffers indefinitely;
zero/negative probes once, then gives up), the buffer is **persisted for a future online session**
(pending `SendEventAsync` awaiters resolve `false` — "not delivered in this session") and the tracker is
torn down. A later `Init`/`InitWhenOnline` supersedes a still-pending wait. Cancel via the
`CancellationToken` or `Dispose()`. `FakeServer*` targets initialize immediately (no probing).

**`apiKey`** (every overload above) is an optional per-app project/tenant credential — see
[configuration.md](configuration.md#project-authtoken) — sent as the `X-Project-Token` header on every
batch POST. `null`/omitted (default) sends no header at all.

**`encryptionKey`** (every overload above) opts the persisted backlog into encryption at rest — see
[configuration.md](configuration.md#encryption-at-rest). `null`/omitted (default) persists plaintext.

**Double Init** is safe — the second call is ignored (with a warning), unless the live tracker is a
still-buffering `InitWhenOnline` wait, which the new call supersedes. Call `Dispose()` first to
re-initialize with a different user or target.

### Event recording

The entire recording surface is four overloads. Every event has a **first-class `name`** — trimmed,
non-empty, and at most **128 UTF-8 bytes** (the protocol cap; tighten via
`TrackingConfig.MaxEventNameUtf8Bytes`). Parameter values are **coerced to a primitive whitelist at
enqueue** (see [configuration.md](configuration.md#payload-limits) and the coercion table below); a
name-only event (null/empty `parameters`) is valid.

```csharp
public static bool SendEvent(string name)                                       // fire-and-forget, name only
public static bool SendEvent(string name, Dictionary<string, object> parameters) // fire-and-forget with params
public static Task<bool> SendEventAsync(string name)                            // delivery-awaitable, name only
public static Task<bool> SendEventAsync(string name, Dictionary<string, object> parameters)
```

`SendEvent` is non-blocking: it validates the name, coerces the parameters, enriches with metadata,
enqueues, and returns immediately. Queue insertion is the acceptance point: it returns `true` once
that insertion succeeds, including when dispatcher notification subsequently races `Dispose` (the
final dispose checkpoint then owns the accepted event). It returns `false` before `Init`, when
disabled, on an invalid name/final payload, when a filter excludes the event, when `RejectNew` finds
the queue full, or when disposal wins before insertion.

Event construction captures a lifecycle generation and rechecks it at queue insertion. `Purge`,
`SetEnabled(false)`, and the local phase of data deletion advance that generation, so an expensive
build that began before the privacy boundary is rejected even if tracking has already been re-enabled.

`SendEventAsync` records the same event and returns a `Task<bool>` that resolves `true` when the batch
is delivered **and the server accepted this event**. It resolves `false` for the immediate rejection
cases above, retries exhausted, queue eviction, purge/opt-out, cancellation/disposal, **server rejection
of this event**, or an inconsistent acknowledgement (see [DI interfaces](#di-interfaces)). Never hangs —
all code paths complete the task. If insertion wins but `Dispose` starts before the accepted event can
be delivered in the current session, its async result resolves `false` while the final checkpoint
keeps the event for restart.

**Parameters** may be null/empty. Each value is coerced to `string` / `bool` / `int` / `long` / `float`
/ `double`; a nested **materialized** map/list becomes a JSON **string**; a lazy `IEnumerable`, a null
value, an empty/whitespace key, or an over-cap value is **dropped** with a Warning (the event still
sends). An event whose final payload exceeds `MaxParametersPerEvent` or `MaxLogicalPayloadUtf8Bytes` is
**rejected** with an Error. The parameter dictionary is snapshotted synchronously — later caller mutation
never affects the recorded event.

### Identity & context

```csharp
public static bool SetUserId(string userId)                    // Runtime user switch (login/logout)
public static bool SetContextProperty(string key, object value) // Context ("super") property; null removes
public static void ClearContextProperties()                     // Remove every context property
```

`SetUserId` switches the user **new** events are attributed to without re-initializing — buffered
events keep the userId they were stamped with. Privacy mode still outranks the switch.

`SetContextProperty` registers a semi-static property (player tier, cohort, A/B group) stamped into
subsequent ordinary named events. Event-specific payload keys win on collision; the value is **coerced**
at set time (same whitelist as event parameters — an unsupported value is dropped with a Warning);
`SetEnabled(false)` clears all context properties.

### Pipeline control

```csharp
public static Task FlushAsync()            // Attempt all currently eligible buffered work now
public static void Persist()               // Snapshot to durable storage
public static void SetEnabled(bool)        // Master switch (disabling purges data + context properties)
public static void SetPrivacyMode(bool)    // Ordinary events -> "anonymous"; deletion control keeps real userId
public static void Purge()                 // Discard all events everywhere
public static Task<bool> RequestDataDeletionAsync() // GDPR: purge locally + send a deletion signal
public static void Dispose()               // Dispose tracker, clear global state
```

`FlushAsync` bypasses the batch timer, but it is deliberately bounded: if connectivity is offline or
the circuit is open, held events stay buffered and the task completes instead of waiting indefinitely.

`Persist` is a non-destructive checkpoint of the queue, active batch, and dead-letter backlog. Pause,
focus-loss, quit, and periodic lifecycle callbacks invoke the same operation. DLQ and main persistence
are attempted independently. If the known DLQ snapshot cannot reach its store, the main checkpoint
retains an ID-deduplicated union of those terminal events and the live tail; a partial failure keeps the
checkpoint retry-dirty. A null/throwing custom DLQ snapshot still permits main durability and leaves the
prior durable DLQ untouched.

`SetEnabled(false)` advances the privacy generation, pauses delivery, purges queued/active,
dead-lettered, and persisted data, and clears context properties before returning. `SetEnabled(true)`
resumes delivery. A tracker constructed with `TrackingConfig.Enabled=false` still reloads its durable
queue and dead-letter backlog, but holds them without network delivery until explicitly enabled; new
event calls remain rejected while disabled. If an observer callback or the Dispose owner calls
`SetEnabled(false)` during teardown, the call cannot wait on its own worker: it establishes the privacy
pause immediately and the teardown owner completes the deferred purge after its final checkpoint.

`RequestDataDeletionAsync` purges queued/active, dead-lettered, and persisted event data plus context
properties, then sends a durable `data_deletion_request` carrying the **real** userId so the backend
can scrub server-side records — server-side deletion is the host backend's responsibility. Identity
capture, purge, enqueue, and the store write are one lifecycle transition, and the write is attempted
before dispatch is notified. With the default `Tracker.Init` durable store and a successful save, the
signal survives restart; a custom/no-op/failing store is logged and live-session delivery still
proceeds, with later lifecycle/manual/periodic checkpoints able to retry the save. The task resolves
`true` once the signal is delivered. Call it while tracking is enabled; disabling first would purge
the queued signal itself.

`Dispose` is completion-synchronous: concurrent callers wait for the one teardown owner, so return
means the final checkpoint/drain and any deferred purge are complete. The static facade atomically
detaches its global instance and lifecycle hook, then disposes that exact instance outside the facade
lock. A stale pause/focus callback may race the detach, but a post-dispose `Persist` is a no-op and
cannot overwrite the final checkpoint. After cancelling the normal worker, the dispatcher gives
eligible online work a real final drain for up to `ShutdownDrainTimeout`; this drain ignores ordinary
shutdown cancellation but still stops on the independent privacy-purge token.

### Reachability

```csharp
public static Task<bool> IsServerReachableAsync(string endpoint,
    CancellationToken cancellationToken = default)
```

Checks whether an endpoint is reachable (network interface up + server answers a HEAD ping). Used
internally by `InitAsync`; exposed for manual gating.

### Properties

| Property | Type | Description |
|---|---|---|
| `IsInitialized` | `bool` | Whether a tracker is live |
| `State` | `TrackerState` | Explicit lifecycle state: `Uninitialized` / `Buffering` / `Live` |
| `Current` | `TrackingSystem` | The underlying instance, or `null` |
| `IsEnabled` | `bool` | Whether events are being accepted |
| `IsPrivacyMode` | `bool` | Whether anonymous mode is on |
| `Metrics` | `TrackingMetricsSnapshot` | Live diagnostic counters |
| `DeadLetter` | `IDeadLetterSink` | Events that exhausted retries |
| `SessionId` | `string` | Stable session identifier |
| `UserId` | `string` | Current user identifier (reflects `SetUserId`) |

---

## ITracker (interface)

The minimal public contract. Implement this for custom tracker wrappers.

```csharp
public interface ITracker
{
    bool SendEvent(string name);
    bool SendEvent(string name, Dictionary<string, object> parameters);
    Task<bool> SendEventAsync(string name);
    Task<bool> SendEventAsync(string name, Dictionary<string, object> parameters);
}
```

---

## TrackingSystem (implementation)

The concrete `ITracker` implementation. Also implements `IDisposable`. Public for advanced DI,
multiple tracker instances, and deterministic testing.

### Static factories

```csharp
public static TrackingSystem Init(string userId,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null,
    string encryptionKey = null)

public static TrackingSystem Init(string userId, ServerEnvironment server,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null,
    string encryptionKey = null)

public static TrackingSystem Init(string userId, string endpoint,
    TrackingLogLevel minLogLevel = TrackingLogLevel.Warning, string apiKey = null,
    string encryptionKey = null)
```

### Constructor (full DI)

```csharp
public TrackingSystem(
    TrackingConfig       config          = null,  // default: new TrackingConfig
    ITransport           transport       = null,  // default: per config.TransportMode + platform
    IClock               clock           = null,  // default: SystemClock
    IRuntimeInfo         runtime         = null,  // default: UnityRuntimeInfo
    bool                 startWorker     = true,
    IDelayer             delayer         = null,  // Task.Delay; frame-driven on WebGL
    IEventStore          store           = null,  // default: NullEventStore
    ITrackingLogger      logger          = null,  // default: UnityTrackingLogger
    IConnectivity        connectivity    = null,  // default: AlwaysOnlineConnectivity
    IDeadLetterSink      deadLetter      = null,  // default: bounded InMemoryDeadLetterQueue
    IEventStore          deadLetterStore = null,  // default: NullEventStore
    IReadOnlyList<IEventEnricher> enrichers = null, // ordinary named-event enrichment hooks
    IReadOnlyList<IEventFilter>   filters   = null, // pre-queue drop hooks (sampling, consent)
    ITrackingObserver    observer        = null   // batch-lifecycle callbacks (APM integration)
)
```

Every constructor parameter is optional. The bare DI constructor uses non-durable null stores and assumes
the device is online; the static production factories wire `FileEventStore` and `UnityConnectivity`.
Tests inject fakes for deterministic control over time, transport, storage, and connectivity.

### Methods

Same as `Tracker` but instance-level: `SendEvent` (×2), `SendEventAsync` (×2), `FlushAsync`, `Persist`,
`SetEnabled`, `SetPrivacyMode`, `SetUserId`, `SetContextProperty`, `ClearContextProperties`,
`Purge`, `RequestDataDeletionAsync`, `Dispose`.

### Properties

`SessionId`, `UserId`, `Metrics`, `DeadLetter`, `IsEnabled`, `IsPrivacyMode`.

---

## TrackingEvent (model)

The read-only event model exposed to transport, enrichment/filter, observer, persistence, and
dead-letter seams. Its constructor copies and read-only-wraps the payload dictionary, so later changes
to the caller's dictionary structure cannot alter the event. It deliberately does **not** deep-freeze
arbitrary reference-type values supplied directly to that public constructor. Normal
`Tracker.SendEvent*` calls are fully isolated because the pipeline first coerces every payload value to
an immutable primitive or string.

---

## ServerEnvironment (enum)

Named target servers for `Init`. Two groups (100-block scheme): simulated/offline (0-block) and
real-HTTP (100-block), each with clean and chaos variants.

```csharp
public enum ServerEnvironment
{
    FakeServer          = 0,    // simulated, offline, clean
    FakeServerChaos     = 1,    // simulated, offline, ~20% failures
    HttpTestServer      = 101,  // real HTTP, clean
    HttpTestServerChaos = 102   // real HTTP, ~20% 503s
}
```

| Value | Transport | Network | Chaos | Endpoint |
|---|---|---|---|---|
| `FakeServer` | `SimulatedHttpTransport` | No | No | `https://fakeserver.com` |
| `FakeServerChaos` | `SimulatedHttpTransport` | No | ~20% | `https://fakeserver.com` |
| `HttpTestServer` | `HttpTransport` | Yes | No | `https://udovychenko.xyz/test/track.php` |
| `HttpTestServerChaos` | `HttpTransport` | Yes | ~20% | `https://udovychenko.xyz/test/track.php?fail=20` |

The `HttpTestServer` variants target a bundled developer **live test receiver (stub)**, not a
production backend. Its disposition logs default to a private OS-temp directory and compact event
identity; raw envelopes and request IPs are opt-in. `TrackingConfig.ApiKey` supplies
`X-Project-Token` when receiver-side `TRACKING_PROJECT_TOKEN` is enabled. Deterministic fail-first
test control and its optional `X-Tracking-Control-Token` credential are documented under
[Bundled live receiver and live-test environment](configuration.md#bundled-live-receiver-and-live-test-environment).

---

## TrackingConfig

See [configuration.md](configuration.md) for the complete reference.

---

## OverflowPolicy (enum)

What happens when an event arrives and the queue is full.

```csharp
public enum OverflowPolicy
{
    // 0 reserved as the unset/None sentinel
    DropOldest = 1,   // Evict the oldest event to make room (default)
    RejectNew  = 2    // Reject the incoming event
}
```

---

## TransportMode (enum)

Which built-in transport to use when none is injected.

```csharp
public enum TransportMode
{
    // 0 reserved as the unset/None sentinel
    Simulated = 1,   // In-process, no network
    Http      = 2    // Real HTTP POST
}
```

---

## TrackingLogLevel (enum)

Severity levels for the logging hook.

```csharp
public enum TrackingLogLevel
{
    // 0 reserved as the unset/None sentinel
    Debug   = 1,   // Most verbose — per-step traces, event payloads
    Info    = 2,
    Warning = 3,   // Default MinLogLevel
    Error   = 4    // Least verbose — errors only
}
```

---

## ITrackingLogger (interface)

Logging hook for SDK diagnostics. Implement to route SDK logs to your own system.

```csharp
public interface ITrackingLogger
{
    void Log(TrackingLogLevel level, string message, Exception exception = null);

    // Structured overload — context carries machine-readable key/values (endpoint, status,
    // attempt counts). Default implementation forwards to the plain overload, so existing
    // loggers keep compiling; override it to feed a structured backend (Sentry/Datadog).
    void Log(TrackingLogLevel level, string message,
        IReadOnlyDictionary<string, object> context, Exception exception = null)
        => Log(level, message, exception);
}
```

The default implementation (`UnityTrackingLogger`) routes to `Debug.Log` / `Debug.LogWarning` /
`Debug.LogError` (appending the context as `(key=value, …)`).

---

## IEventEnricher / IEventFilter (interfaces)

Pipeline seams injected via the `TrackingSystem` constructor:

```csharp
public interface IEventEnricher
{
    void Enrich(string name, IDictionary<string, object> payload); // mutate in place; keyed by event name
}

public interface IEventFilter
{
    bool ShouldTrack(TrackingEvent trackingEvent); // false drops the event before the queue
}
```

Enrichers run after the context-property merge (they can override); a throwing enricher is logged
and skipped. After enrichment, a final pass re-validates keys and re-coerces values (an enricher can
add an empty key or a non-primitive). Filters decide whether the fully-built event enters the queue at
all — a filtered event resolves its `SendEventAsync` task `false` and counts under the `Filtered`
metric; a throwing filter fails **open** (the event is kept). The built-in `SamplingEventFilter`
implements per-event-**name** probabilistic sampling:

```csharp
IEventFilter sampler = new SamplingEventFilter(
    ratesByName: new Dictionary<string, double> { ["heartbeat"] = 0.1 }, // keep ~10% of "heartbeat"
    defaultRate: 1.0);                                                    // keep everything else
```

The GDPR deletion signal bypasses filters/enrichers by design.

---

## ITrackingObserver (interface)

Batch-lifecycle hook for APM/observability integrations (constructor seam; no-op default). Callbacks
run on the active delivery execution context (background worker, WebGL frame pump, or explicit flush),
are throw-isolated, and execute outside the internal terminal-commit gate. Every event list is a
cast-proof read-only view over an SDK-private copy:

```csharp
public interface ITrackingObserver
{
    void OnBatchDelivered(IReadOnlyList<TrackingEvent> events, int attempts);
    void OnBatchAttemptFailed(IReadOnlyList<TrackingEvent> events, int attempt, TransportSendResult result);
    void OnBatchGivenUp(IReadOnlyList<TrackingEvent> events, int attempts);
    void OnBatchDeadLettered(IReadOnlyList<TrackingEvent> events);

    // Fires on partial acceptance: the batch was delivered but the server rejected these events
    // (per-event acknowledgement). Optional — a default (empty) implementation keeps existing
    // observers compiling.
    void OnEventsRejectedByServer(IReadOnlyList<TrackingEvent> rejected) { }

    // Fires when a trustworthy acknowledgement says at least one rejected-event diagnostic was not
    // stored. The receiver does not identify the failed subset, so this carries all rejected candidates.
    // Optional and throw-isolated; known-invalid events are not retried or dead-lettered.
    void OnRejectedEventsQuarantineIncomplete(IReadOnlyList<TrackingEvent> rejected) { }
}
```

---

## TrackerState (enum)

Explicit lifecycle state of the static facade, returned by `Tracker.State`.

```csharp
public enum TrackerState
{
    Uninitialized = 0,  // no tracker adopted (safe default(0) sentinel)
    Buffering     = 1,  // InitWhenOnline pending — buffering while probing; supersedable
    Live          = 2   // adopted and delivering
}
```

---

## TrackingMetricsSnapshot (struct)

Live diagnostic counters returned by `Tracker.Metrics`.

Key fields (all `long`): `Enqueued`, `Sent` (accepted-only), `Dropped`, `Retried`, `GivenUp`,
`DeadLettered`, `Filtered`, `RejectedByServer` (events the server rejected on an otherwise-delivered
batch), `AckProtocolErrors` (batches whose acknowledgement report was inconsistent and could not be
trusted), and `QuarantineIncompleteBatches` (trustworthy reports with an explicit incomplete
quarantine status; increments once per report, not per rejected event).

---

## IDeadLetterSink (interface)

Inspect events that exhausted their retries.

```csharp
public interface IDeadLetterSink
{
    void DeadLetter(IReadOnlyList<TrackingEvent> events);
    IReadOnlyList<TrackingEvent> Snapshot();
    int Count { get; }
    void Clear();
}
```

Custom implementations must be thread-safe, complete mutations before returning, and must not
synchronously call tracker lifecycle or persistence APIs from their members. Terminal DLQ writes are
coordinated with opt-out; synchronous re-entry can otherwise create a cross-thread lock cycle. The
`events` argument is a cast-proof read-only view over a private SDK copy.

---

## DI interfaces

The SDK injects these seams for testability:

| Interface | Default | Purpose |
|---|---|---|
| `ITransport` | Config/platform-selected simulated / HTTP / WebGL HTTP | Pluggable event delivery |
| `IEventStore` | `NullEventStore` (bare DI) / `FileEventStore` (`Init`) | Durable persistence (backlog + the dead-letter sibling file) |
| `IClock` | `SystemClock` | Timestamps (injectable for deterministic tests) |
| `IDelayer` | `Task.Delay` on threaded platforms / `FrameDelayer` on WebGL | Retry backoff delays |
| `IRuntimeInfo` | `UnityRuntimeInfo` | Device/app metadata |
| `IConnectivity` | `AlwaysOnlineConnectivity` (bare DI) / `UnityConnectivity` (`Init`) | Network reachability |
| `IConnectivityProbe` | `HttpConnectivityProbe` | Server-level reachability (HEAD ping) |
| `ITrackingLogger` | `UnityTrackingLogger` | Log routing |
| `IDeadLetterSink` | `InMemoryDeadLetterQueue` | Give-up event storage |

`TrackingSystem.Persist` attempts `deadLetterStore` before the main `store`, but one failure does not
suppress the other attempt. If a known DLQ snapshot cannot be saved to its destination, the main store
receives the ID-deduplicated union of that snapshot and the live tail. If the custom DLQ snapshot itself
returns null or throws, the safest prior main snapshot is preserved with new work while the old durable
DLQ is not overwritten. Any partial checkpoint remains dirty, is logged, and can be retried by a later
manual/lifecycle save or periodic interval. Failed privacy clears are tracked independently for the main
store, durable DLQ, and in-memory DLQ; these authoritative erase flags suppress retention fallback until
the relevant empty/clear retry succeeds, preventing a stale snapshot from resurrecting PII.

`ITransport.SendAsync` returns a `TransportSendOutcome`: a `TransportSendResult` classification
(`Delivered`; `TransientFailure` — network error, timeout, 5xx, 408/429, retried with backoff; or
`PermanentFailure` — other 4xx, the dispatcher skips the remaining retries and dead-letters after one
attempt) **plus an optional parsed `ServerAcknowledgement`**. Transports with no receiver protocol
(simulated / null / legacy 2xx) return `TransportSendOutcome.DeliveredWithoutAcknowledgement`.

```csharp
public interface ITransport
{
    Task<TransportSendOutcome> SendAsync(IReadOnlyList<TrackingEvent> batch,
        CancellationToken cancellationToken = default);
}
```

`batch` is a cast-proof read-only view over an SDK-private copy. A custom transport cannot cast it to
the dispatcher's mutable `List<TrackingEvent>` and alter later retry/acknowledgement bookkeeping.

**Per-event acknowledgement.** When the receiver answers a 2xx with a versioned report
(`{ reportVersion, ok, received, invalid, rejectedIndices, errors, quarantineStored }`), the pipeline validates it
(`ServerAcknowledgementValidator`) and drives per-event delivery: accepted events complete `true`,
`rejectedIndices` complete `false` (counted under `RejectedByServer`, **not** dead-lettered because
unchanged semantically invalid payloads are not useful to replay). A missing/legacy report
(`reportVersion 0`) is plain success (all `true`); an
**inconsistent, malformed, unreadable, or oversized non-empty** report cannot be trusted, so the whole
batch completes `false` and increments
`AckProtocolErrors` (no retry, no dead-letter — the HTTP delivery still happened). "True only when
certainly accepted." The bundled receiver's `quarantineStored` is an additional diagnostic: `false`
means one or more invalid-event log appends failed. `ServerAcknowledgement.HasQuarantineStatus`
distinguishes that explicit status from a legacy/custom report; `QuarantineStored` is legacy-safe and
returns `true` when the optional field was absent. A trustworthy explicit `false` produces one Warning,
one `QuarantineIncompleteBatches` increment, and one
`OnRejectedEventsQuarantineIncomplete` callback containing every rejected candidate (the failed subset
is not reported). It does not alter disposition: the complete `rejectedIndices` list still identifies
every rejected event, and those known-invalid payloads are neither retried nor dead-lettered.
