# Architecture

## Pipeline overview

```
   Caller code
       |
       v
   Public API (ITracker)
   SendEvent(name[, parameters])  /  SendEventAsync(name[, parameters])
       |
       |  1. Validate name (trim, non-empty, <=128 UTF-8 bytes)
       |  2. Coerce parameters to the primitive whitelist (nested -> JSON string; drop invalid entries)
       |  3. Enrich with metadata (timestamp, sessionId, userId,
       |     sdkVersion, platform, appVersion, device context, idempotency key)
       |  4. Wrap as TrackingEvent (name + read-only payload)
       |
       v
   EventQueue (bounded, thread-safe, lock-guarded)
       |
       |  Overflow policy: DropOldest or RejectNew
       |  SendEventAsync receives a TaskCompletionSource that resolves on per-event delivery/acceptance
       |
       v
   EventDispatcher (background worker; cooperative frame pump on WebGL)
       |
       |  Batch triggers: BatchSize reached OR FlushInterval elapsed OR explicit FlushAsync
       |
       |  Under the single-send gate:
       |    - Check connectivity + circuit eligibility (offline/open = leave events queued)
       |    - Dequeue and register the active batch atomically
       |    - Attempt delivery via ITransport
       |    - On failure: retry with exponential backoff + jitter
       |    - After MaxRetryAttempts: dead-letter the event
       |    - Resolve each event's TaskCompletionSource (true/false)
       |
       v
   ITransport
       |
       +-- SimulatedHttpTransport (in-process, no network, optional chaos)
       +-- HttpTransport (real HTTP POST, System.Net.Http.HttpClient)
       +-- WebGlHttpTransport (real HTTP POST via UnityWebRequest — WebGL builds only)
       +-- NullTransport (always succeeds, discards — for tests)
       +-- (your custom ITransport)

   TrackingSystem + TrackingLifecycle
       +-- pause/focus/quit/periodic: atomic queue + active-batch snapshot to IEventStore
       +-- startup: reload valid persisted events before accepting new work
```

## Components

### EventQueue

Thread-safe bounded buffer. The hot path (enqueue from the main thread) is non-blocking — it never
waits on the network. Supports two overflow policies:

- **DropOldest** — evicts the oldest event to make room. Recent events are always accepted.
- **RejectNew** — rejects the incoming event. Preserves the order of what's already buffered.

The queue is the boundary between callers and the delivery loop.

### EventDispatcher

Delivery loop that drains the queue in batches: a background worker on threaded platforms and a
cooperative main-thread frame pump on WebGL. Sequencing (queue polling, wake signal, the single-send
gate) lives here; per-batch delivery — the retry loop, breaker bookkeeping,
dead-lettering, awaiter completion — lives in the internal `BatchSender` it delegates to.
Together they are responsible for:

- **Batching** — collects up to `BatchSize` events, or flushes after `FlushInterval`.
- **Retry with backoff** — exponential delay (doubled each attempt, with random jitter, capped at
  `MaxRetryDelay`) up to `MaxRetryAttempts`.
- **Circuit breaker** — after `CircuitBreakerThreshold` consecutive failures, stops attempting
  delivery for `CircuitBreakerCooldown`, then sends a trial batch. Success closes the circuit.
- **Connectivity gate** — for real HTTP transport, delivery is held while the device is offline.
  When connectivity returns, buffered events flush automatically.
- **Dead-letter** — events that exhaust retries are moved to `IDeadLetterSink` for inspection.
- **Observer callbacks** — each batch's outcome (delivered / attempt failed / given up /
  dead-lettered) is reported to the optional `ITrackingObserver` seam.

### ITransport

Pluggable delivery backend. Four built-in implementations:

- **SimulatedHttpTransport** — in-process, no network. Validates the JSON payload, optionally
  injects transient failures (chaos mode). Default for `FakeServer` / `FakeServerChaos`.
- **HttpTransport** — real HTTP POST using `System.Net.Http.HttpClient` (process-lifetime, reused).
  Default for `HttpTestServer` / `HttpTestServerChaos` and custom endpoints — on every platform
  except WebGL. `TrackingConfig.HttpTimeout` is one budget for the complete exchange, including the
  bounded acknowledgement-body read after response headers arrive.
- **WebGlHttpTransport** — real HTTP POST for WebGL builds, where `HttpClient` has no socket stack to
  run on. Posts via `UnityWebRequest` (honoring `TrackingConfig.HttpTimeout`), marshaled onto the main
  thread through `IMainThreadPoster` (production default: `MainThreadDispatcher`, a hidden singleton
  that drains queued work in `Update()`).
  `TrackingSystem.CreateDefaultTransport` selects it automatically for `TransportMode.Http` on WebGL
  (`#if UNITY_WEBGL && !UNITY_EDITOR`) — no API change needed by consumers. Because WebGL has no
  threads or timers, the whole dispatcher runs in **cooperative mode** there: no background worker —
  `MainThreadDispatcher` pumps `EventDispatcher.TickFromMainThread()` once per frame and retry backoff
  waits on a frame-driven `FrameDelayer`, with every await resuming through the Unity main-thread
  synchronization context.

Both real transports send `TrackingConfig.ApiKey` (when set) as the `X-Project-Token` header on every
batch POST — see [configuration.md](configuration.md#project-authtoken).
They accept at most 64 KiB of acknowledgement body; malformed, unreadable, or oversized non-empty
content is a protocol violation rather than an unbounded allocation or false legacy success.

Implement `ITransport` for custom delivery (e.g., WebSocket, gRPC, custom auth).

### IEventStore (persistence)

Durable storage for events that survive app restarts:

- **FileEventStore** — writes JSON to `Application.persistentDataPath`. Default in production. Also
  implements `IRawEventStore` (raw string read/write), the seam encryption wraps.
- **InMemoryEventStore** — volatile, for tests.
- **NullEventStore** — no-op, for tests that don't need persistence.
- **EncryptingEventStore** — optional decorator over an `IRawEventStore` that encrypts the backlog at
  rest (AES-256-CBC + HMAC-SHA256) when `TrackingConfig.EncryptionKey` is set. See
  [configuration.md](configuration.md#encryption-at-rest) for the honest security caveat — it's a
  compliance checkbox, not protection against an attacker with app-binary access.

The lifecycle hook (`TrackingLifecycle` MonoBehaviour) snapshots the backlog — the queue **plus any
batch currently mid-send/mid-retry** — to the store on `OnApplicationPause(true)`, focus loss,
`OnApplicationQuit`, and on a periodic checkpoint every `TrackingConfig.PersistInterval` (default
30 s), so a hard kill loses at most that window. `TrackingSystem.Dispose` writes a final snapshot
before tearing the pipeline down. On next startup, persisted events are reloaded into the queue
ahead of new events. Queue-to-active handoff and snapshotting share one gate, so persistence cannot
observe the transient state where a batch has left the queue but is not yet registered as active.
Wrong envelope versions reject the backlog as a unit; malformed records inside a valid v2 envelope
are skipped and counted while valid batch-mates still load.

Each checkpoint attempts the dead-letter backlog **before** the main backlog, and still attempts the
main store when the DLQ side fails. If a known DLQ snapshot cannot reach its destination, the main
checkpoint saves an ID-deduplicated union of that terminal set and the live queue/active tail. If the
custom DLQ cannot even be snapshotted, the prior main snapshot is preserved alongside new work and the
old durable DLQ is left untouched. A successful destination followed by a failed main save can instead
leave the same stable id in both stores. Store exceptions are logged and every partial result remains
retry-dirty for a later manual, lifecycle, or periodic retry (a failed periodic attempt retries at the
next configured interval, not every frame). Purge attempts the main and dead-letter clears
independently. Failed main, durable-DLQ, and in-memory-DLQ clears each keep an authoritative erase retry
armed; those flags suppress normal retention fallback, so a later checkpoint cannot merge privacy-cleared
data back into storage.

Both durable backlogs reload even when the tracker starts with `Enabled=false`, but the dispatcher is
held before reload and cannot deliver them until `SetEnabled(true)`. A late pause/focus persistence
callback after facade detachment also cannot replace the final dispose snapshot: persistence and
dispose share a gate, and post-dispose persistence is a no-op.

### Connectivity

Two-level reachability checking:

1. **IConnectivity** — device-level: "is a network interface up?" (`UnityConnectivity` wraps
   `Application.internetReachability`).
2. **IConnectivityProbe** — server-level: "does the endpoint answer?" (`HttpConnectivityProbe`
   sends a HEAD request).

The dispatcher checks `IConnectivity` before each batch (real HTTP only). `InitAsync` additionally
runs `IConnectivityProbe` to confirm the target server is reachable before initializing.

### Circuit breaker

Three states: **Closed** (normal), **Open** (halted), **HalfOpen** (trial).

```
Closed --[threshold failures]--> Open --[cooldown]--> HalfOpen
HalfOpen --[trial succeeds]--> Closed
HalfOpen --[trial fails]--> Open
```

Prevents hammering a down server. While open, batches are held (not discarded), so events are
delivered once the server recovers.

### Dead-letter queue

Bounded store for events that exhausted retries (or were rejected permanently — see below). Capacity
is `DeadLetterCapacity` (default 1000; capacity eviction logs a warning). Inspect via
`Tracker.DeadLetter.Snapshot()`, clear via `Tracker.DeadLetter.Clear()`. Events in the dead-letter
queue are never retried automatically — they're preserved for diagnostics. The queue is **durable**:
every persistence snapshot also writes it to a sibling file (`tracking-deadletter.json`, encrypted
when `EncryptionKey` is set), and the next launch reloads it back into the DLQ, so a restart never
silently discards dead-lettered events. `Purge()` clears the file too.

### Failure classification

`ITransport.SendAsync` returns a `TransportSendOutcome` — a `TransportSendResult` classification
(`Delivered`; `TransientFailure` — network error, timeout, 5xx, 408/429, retried with exponential
backoff; or `PermanentFailure` — other 4xx, the dispatcher skips the remaining retries and dead-letters
after a single attempt) plus an optional parsed `ServerAcknowledgement`.

### Per-event acknowledgement

On a delivered batch, `BatchSender` reads the receiver's versioned acknowledgement report and completes
each event's awaiter truthfully: accepted → `true`, `rejectedIndices` → `false` (counted under
`RejectedByServer`, not dead-lettered). An empty body or valid foreign JSON without `reportVersion` is
legacy success. An inconsistent, malformed, unreadable, or oversized non-empty report cannot be trusted,
so the whole batch completes `false` and increments `AckProtocolErrors` — the HTTP delivery still
happened, so there is no retry or dead-letter. "True only when certainly accepted."

`ServerAcknowledgement.HasQuarantineStatus` distinguishes an explicit receiver
`quarantineStored` field from a legacy/custom report; `QuarantineStored` remains `true` when that
optional field is absent. On one trustworthy explicit `false`, the SDK logs one Warning, increments
`QuarantineIncompleteBatches` once for the report, and calls
`OnRejectedEventsQuarantineIncomplete` with every rejected candidate because the failed-write subset
is unknown. The candidates remain known-invalid: no retry and no dead-letter.

### Metadata enrichment

Every event is automatically enriched with:

| Field | Source |
|---|---|
| `timestamp` | `IClock.UtcNow` (ISO 8601) |
| `sessionId` | Stable GUID per tracker instance |
| `userId` | Ordinary named events: current user (or `"anonymous"` in privacy mode); GDPR deletion control: real current user |
| `sdkVersion` | `TrackingSdk.VERSION` constant |
| `platform` | `Application.platform` |
| `appVersion` | `Application.version` |
| `id` | Stable GUID per event — the event `Id`, which doubles as the server-side dedup key |

---

## Delivery semantics

**At-least-once.** An event may be delivered more than once (e.g., if the server received it but
the response was lost). Each event carries a stable `Id` that doubles as the key for server-side deduplication.

**Non-blocking.** `SendEvent` returns immediately. `SendEventAsync` returns a `Task<bool>` that
resolves when the batch is delivered and the server accepted the event (or give-up), but the caller
doesn't have to await it.

**Linearized acceptance and privacy boundaries.** Queue insertion is the `SendEvent` acceptance point.
If `Dispose` wins before insertion, the call returns `false`; if insertion wins but dispatcher
notification races teardown, the call remains `true` and the final snapshot owns the event.
`SendEventAsync` still resolves `false` for the ending session, while the event can deliver after
restart. Event construction carries a lifecycle generation that is advanced by purge, opt-out, and
data deletion, preventing work started before one of those boundaries from appearing after re-enable.

**Cast-proof hook batches.** The list passed to custom transports, observers, and dead-letter sinks is a
read-only wrapper over an SDK-private copy. It cannot be cast back to the mutable retry list, so host
code cannot clear or reorder events between attempts or before terminal bookkeeping.

**Ordered within a batch.** Events within a single batch are delivered in FIFO order. Cross-batch
ordering is best-effort (retries may reorder batches).

---

## Lifecycle

```
Application start
    |
    v
Tracker.Init(userId)
    |  -> TrackingSystem created
    |  -> TrackingLifecycle MonoBehaviour attached (hidden GameObject)
    |  -> Persisted queue and DLQ reloaded from their IEventStore instances
    |  -> Enabled=false: dispatcher held until SetEnabled(true)
    |  -> Background worker started
    |
    v
Running (accepting events)
    |
    +-- OnApplicationPause(true) --> Persist() snapshot
    +-- OnApplicationFocus(false) --> Persist() snapshot
    +-- every PersistInterval (default 30 s) --> periodic checkpoint
    +-- OnApplicationPause(false) --> continue
    |
    v
Application.quitting
    |  -> Tracker.Dispose()
    |  -> Global instance detached + lifecycle GameObject destroyed
    |  -> Persist() final snapshot
    |  -> Normal worker cancellation
    |  -> Real eligible-tail drain (up to ShutdownDrainTimeout; privacy cancellation still wins)
    |  -> HttpClient disposed
```

The facade detaches under its static lock, then disposes that exact tracker outside the lock. Concurrent
`Dispose` callers wait for the teardown owner; returning means the final checkpoint, bounded drain,
resource disposal, and any purge that raced teardown have completed. The final drain ignores ordinary
shutdown cancellation so an online tail below normal size/time thresholds can still send. It retains an
independent privacy token: observer or Dispose-owner re-entry into `SetEnabled(false)` pauses delivery
immediately, avoids waiting on its own worker, and leaves the final destructive clear to the teardown
owner after its checkpoint.

---

## DI seams

Every constructor seam is optional. A bare `TrackingSystem` deliberately uses safe/test-friendly
fallbacks (`NullEventStore`, `AlwaysOnlineConnectivity`, simulated transport); the static `Init`
factories add production persistence and Unity connectivity.

```csharp
// Deterministic test: fake clock, recording transport, no delays, no persistence
var config = new TrackingConfig { UserId = "test-user" };
var clock = new FakeClock();
var transport = new RecordingTransport();
var tracker = new TrackingSystem(
    config,
    transport:    transport,
    clock:        clock,
    delayer:      Delayers.Immediate,      // no real delays
    store:        NullEventStore.Instance,  // no disk I/O
    connectivity: new FakeConnectivity()   // always online
);

// Advance time, trigger flush, inspect what was sent
clock.Advance(config.FlushInterval);
await tracker.FlushAsync();
Assert.AreEqual(1, transport.SentBatches.Count);
```

| Interface | Default | Inject to control |
|---|---|---|
| `ITransport` | Config/platform-selected simulated / HTTP / WebGL HTTP | Where events go |
| `IEventStore` | `NullEventStore` (bare DI); `FileEventStore` via `Init` | Durable persistence |
| `IClock` | `SystemClock` | Timestamps and time-based decisions |
| `IDelayer` | `Task.Delay` on threaded platforms / `FrameDelayer` on WebGL | Retry backoff timing |
| `IRuntimeInfo` | `UnityRuntimeInfo` | Device/app metadata |
| `IConnectivity` | `AlwaysOnlineConnectivity` (bare DI); `UnityConnectivity` via `Init` | Network reachability |
| `ITrackingLogger` | `UnityTrackingLogger` | Log output destination |
| `IDeadLetterSink` | `InMemoryDeadLetterQueue` | Give-up event storage |
| `IEventEnricher` (list) | none | Ordinary named-event enrichment (A/B labels, scrubbing) |
| `IEventFilter` (list) | none | Pre-queue drop decisions (sampling, consent) |
| `ITrackingObserver` | no-op | Batch-lifecycle callbacks (APM integration) |

---

## Error isolation

Runtime/hot-path methods isolate failures and return a safe default (`false`, completed task, etc.).
Initialization still rejects invalid required setup such as a blank `userId` with `ArgumentException`.
Runtime errors are routed through `ITrackingLogger`; a misbehaving transport, store, or probe cannot
crash the delivery loop. A thrown store operation does not mark the corresponding checkpoint clean, so
the next manual/lifecycle checkpoint — or the next periodic interval — can retry it.

---

## Thread safety

- `EventQueue.Enqueue` is thread-safe (multiple threads can call `SendEvent` concurrently).
- The send gate permits one active delivery attempt at a time, including the single half-open probe.
  WebGL preserves the same invariant through its cooperative frame pump.
- Lifecycle generation rechecks serialize enqueue with purge, opt-out, and data-deletion boundaries.
- Persistence, final dispose, and late lifecycle callbacks share a gate; a stale callback cannot
  overwrite the final checkpoint.
- `TrackingConfig` properties are not thread-safe after construction; set them before `Init`.
- `Tracker` (static facade) uses `lock` for initialization; `SendEvent`/`SendEventAsync` are
  lock-free reads of a `volatile` field.
