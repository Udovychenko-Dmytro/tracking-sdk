# Configuration Reference

All tunables are properties on `TrackingConfig`. Construct with object-initializer syntax:

```csharp
var config = new TrackingConfig
{
    UserId           = "user-123",
    Endpoint         = "https://your.host/track",
    TransportMode    = TransportMode.Http,
    BatchSize        = 10,
    MaxRetryAttempts = 3,
    MinLogLevel      = TrackingLogLevel.Debug,
};
var tracker = new TrackingSystem(config);
```

When using the static `Tracker.Init(...)` helpers, the config is built internally from the
arguments. For full control, build `TrackingConfig` + `TrackingSystem` yourself.

---

## Identity

| Property | Type | Default | Description |
|---|---|---|---|
| `UserId` | `string` | `""` | Identity stamped on ordinary named events and retained for deletion controls |

---

## Transport

| Property | Type | Default | Description |
|---|---|---|---|
| `Endpoint` | `string` | `"https://fakeserver.com"` | URL the transport posts batches to |
| `TransportMode` | `TransportMode` | `Simulated` | Which built-in transport to construct when none is injected |
| `HttpTimeout` | `TimeSpan` | 10 seconds | Full-exchange budget for real HTTP delivery, including the acknowledgement body |
| `SimulatedFailPercent` | `int` | `0` | Percent of simulated sends that fail transiently (chaos mode sets this to 20) |
| `UseGzipCompression` | `bool` | `false` | Gzip-compress batch POST bodies (`Content-Encoding: gzip`). Opt-in: the server must accept compressed bodies. `HttpClient` transport only — WebGL sends uncompressed; failed compression degrades to a plain body |

---

## Batching

| Property | Type | Default | Description |
|---|---|---|---|
| `BatchSize` | `int` | `20` | Maximum events per batch |
| `FlushInterval` | `TimeSpan` | 5 seconds | Maximum time a partial batch waits before being flushed |

The dispatcher sends a batch when either `BatchSize` events accumulate or `FlushInterval` elapses,
whichever comes first. `FlushAsync()` triggers an immediate attempt for all currently eligible work;
offline/open-circuit events remain buffered rather than making the call wait indefinitely.

---

## Buffering

| Property | Type | Default | Description |
|---|---|---|---|
| `MaxQueueCapacity` | `int` | `10,000` | Upper bound on buffered events |
| `OverflowPolicy` | `OverflowPolicy` | `DropOldest` | What happens when the queue is full |

`DropOldest` evicts the oldest event to make room for new ones (no data loss for recent events).
`RejectNew` rejects the incoming event (preserves order of what's already buffered).

---

## Payload limits

Event names and parameter values are validated/coerced at enqueue (all byte sizes are UTF-8 bytes).

| Property | Type | Default | On violation |
|---|---|---|---|
| `MaxEventNameUtf8Bytes` | `int` | `128` (clamped `1..128`) | reject the event + Error (128 is the protocol cap; a host may tighten, never exceed it) |
| `MaxParametersPerEvent` | `int` | `64` | reject the whole event + Error (a partial payload would depend on dictionary order) |
| `MaxNestedItemsPerValue` | `int` | `256` | drop that entry + Warning (nodes = dict entries + list items, counted during serialization) |
| `MaxSerializedValueUtf8Bytes` | `int` | `8,192` | drop that entry + Warning |
| `MaxLogicalPayloadUtf8Bytes` | `int` | `32,768` | reject the event + Error (an approximate hot-path budget: `name` + Σ(`key` + coerced value) over the final entries — deliberately not the exact wire size) |

**Coercion whitelist.** Each parameter value is coerced to a primitive the wire understands:
`string`/`bool`/`int`/`long`/`float`/`double` stay native; small integral types widen (`byte`→`int`,
`uint`→`long`); `decimal`/`char`/`DateTime`/`DateTimeOffset`/enum become invariant strings; a
**materialized** nested map/list becomes a JSON string; a **lazy `IEnumerable`** (LINQ query / iterator)
is rejected outright (its first traversal could block and can't be safely interrupted on the caller's
thread); a null value, an empty/whitespace key, or a throwing/null `ToString` drops the entry. The
resulting values are immutable, so the dictionary snapshot alone gives full isolation. Type-stability
guidance: keep one type per key across events (a `ulong` above `long.MaxValue`, or a `decimal`, arrives
as a string).

---

## Persistence

| Property | Type | Default | Description |
|---|---|---|---|
| `PersistInterval` | `TimeSpan` | 30 seconds | Periodic durability checkpoint pumped by `TrackingLifecycle` — bounds hard-kill loss (crash/OOM/power loss) to this window; zero/negative disables it |
| `EventTtl` | `TimeSpan` | `TimeSpan.Zero` (off) | Maximum age of a persisted event: on reload, backlog events older than this are discarded (logged + counted as dropped). Delivery becomes "at-least-once **within TTL**"; zero/negative keeps everything |

Independent of the interval, the backlog is also snapshotted on `OnApplicationPause(true)`, focus
loss, `OnApplicationQuit`, and inside `Dispose` — and every snapshot includes any batch currently
mid-send/mid-retry, not just the queue. These are non-destructive checkpoints: pause/focus persistence
does not remove work from memory. A facade `Dispose` first detaches the lifecycle hook; a late callback
that was already in flight observes the disposed state under the persistence gate and cannot overwrite
the final snapshot.

Each checkpoint attempts the dead-letter store before the main backlog store, and still attempts the
main store after a DLQ-side failure. When a known DLQ snapshot cannot reach its destination, the main
checkpoint saves an ID-deduplicated union of that terminal set and the live tail. If a custom DLQ
cannot be snapshotted (null/throw), the prior main snapshot is retained alongside new work and the old
durable DLQ is left untouched. A thrown store operation is logged and every partial result remains
retry-dirty for a later manual/lifecycle checkpoint or the next periodic interval. Purge clears the
stores and in-memory DLQ independently. A failed main, durable-DLQ, or in-memory-DLQ clear leaves its
own authoritative erase retry armed. While one is pending, the corresponding retention fallback is
suppressed, so an old snapshot cannot be merged back and resurrect privacy-cleared data.

Persisted files (and wire batches) carry a **strictly** versioned envelope —
`{"version":2,"events":[...]}` (`EventSerializer.FORMAT_VERSION`). The reader is strict in both
directions: a payload whose `version` is not the expected one is rejected wholesale (treated as no
backlog, logged) rather than half-parsed. Within a v2 batch, malformed records (identity/type/timestamp/
name/payload/tag/value) are skipped while valid batch-mates still load; the skip count is logged.
Nested values ride as JSON strings — there is no separate nested wire type.

---

## Retries

| Property | Type | Default | Description |
|---|---|---|---|
| `MaxRetryAttempts` | `int` | `5` | Delivery attempts before giving up |
| `InitialRetryDelay` | `TimeSpan` | 500 ms | Base delay for the first retry |
| `MaxRetryDelay` | `TimeSpan` | 30 seconds | Ceiling for exponential backoff |

Retries use exponential backoff with jitter: delay doubles each attempt (with random jitter) up to
`MaxRetryDelay`. After `MaxRetryAttempts` failures, the event is moved to the dead-letter queue.

---

## Circuit breaker

| Property | Type | Default | Description |
|---|---|---|---|
| `CircuitBreakerThreshold` | `int` | `5` | Consecutive batch failures before the circuit opens |
| `CircuitBreakerCooldown` | `TimeSpan` | 30 seconds | How long the circuit stays open before a trial request |

When the circuit is open, batches are held (not attempted) until the cooldown expires, then a single
trial batch is sent. If it succeeds, the circuit closes and normal delivery resumes.

---

## Dead letter

| Property | Type | Default | Description |
|---|---|---|---|
| `DeadLetterCapacity` | `int` | `1,000` | Maximum events preserved in the dead-letter queue |

Events that exhaust retries — or hit a permanent 4xx rejection — are moved here. Inspect via
`Tracker.DeadLetter.Snapshot()` and clear via `Tracker.DeadLetter.Clear()`. The queue is durable:
persistence snapshots write it to `tracking-deadletter.json` (encrypted when `EncryptionKey` is
set) and the next launch reloads it into the DLQ — never onto the wire. Capacity eviction logs a
warning. The DLQ destination is attempted before the independent main backlog during each checkpoint,
favouring possible at-least-once duplication over loss during a main-to-DLQ transition.

---

## Privacy

| Property | Type | Default | Description |
|---|---|---|---|
| `Enabled` | `bool` | `true` | Master switch — when `false`, all API calls are rejected |
| `PrivacyMode` | `bool` | `false` | Ordinary named events use `"anonymous"`; deletion controls retain the real userId |

`SetEnabled(false)` also purges all buffered, persisted, and dead-lettered events — and clears any
context properties set via `SetContextProperty` (they may carry personal data).
`SetPrivacyMode(true)` only changes the userId on future ordinary named events — existing buffered
events retain their original userId, and the GDPR deletion control retains the real userId.

`Purge`, `SetEnabled(false)`, and data deletion advance a lifecycle generation. Event/context work
captures that generation before its potentially expensive build and rechecks it at insertion, so work
started before the boundary is rejected even if tracking is re-enabled before the build finishes.

If an observer callback or the Dispose owner calls `SetEnabled(false)` during teardown, it cannot wait
for the worker/teardown it is currently executing. The SDK still pauses delivery and cancels the
independent privacy token immediately, then lets the teardown owner perform the deferred durable/context
clear after its final checkpoint.

When a tracker is constructed with `Enabled=false`, persisted queue and DLQ entries still reload for
later recovery, but dispatch is paused before reload and no network delivery occurs. New event calls
return `false` until an explicit `SetEnabled(true)`, which resumes the held backlog.

For GDPR "right to be forgotten", `Tracker.RequestDataDeletionAsync()` purges local event data and
context properties **and** sends a durable `data_deletion_request` naming the real userId so the backend can scrub its
records (server-side deletion is the host backend's responsibility). The signal is write-through:
identity capture, purge, enqueue, and checkpoint persistence complete before dispatch is notified,
so with the default durable store and a successful save it survives an immediate hard kill after the
call returns. A custom/no-op/failing store cannot provide that restart guarantee; persistence failure
is logged and live delivery continues. Call it while tracking is still enabled; disable tracking
afterwards if desired.

---

## Shutdown

| Property | Type | Default | Description |
|---|---|---|---|
| `ShutdownDrainTimeout` | `TimeSpan` | 2 seconds | Bound for the real final eligible-tail drain and worker wait during `Dispose` |

Queue insertion is the fire-and-forget acceptance point. If `Dispose` wins before insertion,
`SendEvent` returns `false`; if insertion wins but dispatcher notification races teardown, it remains
`true` because the final checkpoint owns the event. The corresponding `SendEventAsync` resolves
`false` for the ending session, while the persisted event may deliver after restart.

Concurrent `Dispose` callers wait for one teardown owner, so a return means final persistence, bounded
drain, resource disposal, and any purge deferred by the race are complete. The static facade detaches
the global instance and lifecycle hook under its lock, then disposes the exact detached tracker outside
that lock.

The normal worker token is cancelled first, but the final drain deliberately ignores that ordinary
shutdown cancellation so an online queued tail below normal batch/time thresholds still gets an
attempt. It remains linked to the separate privacy-purge token, so runtime consent withdrawal stops the
drain immediately.

---

## Project auth/token

| Property | Type | Default | Description |
|---|---|---|---|
| `ApiKey` | `string` | `""` | Per-app project/tenant credential (like Mixpanel's project token / Segment's write key), sent as the `X-Project-Token` header on every batch POST; empty disables the header (opt-in only) |

```csharp
TrackingConfig config = new TrackingConfig
{
    UserId  = "user-123",
    ApiKey  = "YOUR_PROJECT_TOKEN",
};
```

This is a static, long-lived identifier, not an OAuth bearer token — there is no rotation/refresh/expiry,
and it's sent unchanged on every request purely so a receiver can attribute traffic to a project/tenant.
`TrackingConfig.API_KEY_HEADER_NAME` is the constant for the header name (`"X-Project-Token"`). Threaded
through every `Tracker.Init`/`InitAsync`/`InitWhenOnline` overload as a trailing `apiKey` parameter (see
[api-reference.md](api-reference.md)).

---

## Bundled live receiver and live-test environment

These variables configure the bundled PHP developer receiver and the three opt-in live tests; they are
not `TrackingConfig` properties.

| Scope | Variable | Purpose |
|---|---|---|
| Receiver | `TRACKING_LOG_DIR` | Private diagnostic directory. Default: a mode-`0700` SDK directory under the OS temp path, outside the web document root; symlink paths and insecure mode/owner are rejected |
| Receiver | `TRACKING_LOG_RAW_EVENTS` | Opt in (`1`, `true`, `yes`, or `on`) to full raw event envelopes; default logs compact `id` / `type` / `name` identity only |
| Receiver | `TRACKING_LOG_INCLUDE_IP` | Independently opt in to request-IP logging; omitted by default |
| Receiver | `TRACKING_ALLOWED_ORIGIN` | Restrict WebGL CORS to one exact origin; unset keeps the developer-stub `*` default |
| Receiver | `TRACKING_PROJECT_TOKEN` | If set, require the matching `X-Project-Token` value on POST requests |
| Receiver | `TRACKING_CHAOS_CONTROL_TOKEN` | If set, protect deterministic `failFirst` requests with the matching `X-Tracking-Control-Token` value |
| Live client | `TRACKING_LIVE_ENDPOINT` | Endpoint used by the delivery and mixed-batch acknowledgement tests |
| Live client | `TRACKING_LIVE_CHAOS_ENDPOINT` | Random-chaos retry fallback, typically `...?fail=20` |
| Live client | `TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE` | Preferred deterministic retry URL; must contain `{runId}`, for example `...?failFirst=1&runId={runId}` |
| Live client | `TRACKING_LIVE_PROJECT_TOKEN` | Passed as the SDK API key / `X-Project-Token` header in all live tests |
| Live client | `TRACKING_LIVE_CHAOS_CONTROL_TOKEN` | Sent as `X-Tracking-Control-Token` for deterministic fail-first retry runs |

`?failFirst=1&runId=<id>` returns exactly one transient `503` for a new valid run id, then permits later
attempts. The locked state expires after one hour and is capped at 256 entries. If the fail-first
template is absent, the retry test uses `TRACKING_LIVE_CHAOS_ENDPOINT` and sends 80 events so random
chaos still has a practical chance to exercise retries; a provided template selects the deterministic
8-event path and must produce exactly one retry.

The receiver rejects symlink directory/file/state paths, applies and verifies exact mode `0700` on the
directory and `0600` on `track.log`, `track-invalid.log`, and chaos state, and checks PHP-process
ownership where the platform exposes it. Its versioned acknowledgement includes `quarantineStored`:
`false` truthfully reports that at least one invalid-event diagnostic append failed, while the complete
`rejectedIndices` list still determines per-event results. The SDK surfaces a trustworthy explicit
failure once per report (`QuarantineIncompleteBatches`, Warning, and all rejected candidates through
`OnRejectedEventsQuarantineIncomplete`); it does not retry or dead-letter known-invalid payloads.
Failure to append accepted events returns retryable `503` instead of acknowledging lost data.

**Migration from older receiver copies:** no automatic move is attempted for legacy
`Documentation~/track.log` or `Documentation~/track-invalid.log` files that were written beside the
script. The current receiver ignores them. Move them into a private archive or delete them explicitly,
especially if `Documentation~/` is reachable from the web.

---

## Encryption at rest

| Property | Type | Default | Description |
|---|---|---|---|
| `EncryptionKey` | `string` | `null` | AES key encrypting the persisted event backlog; `null`/empty disables encryption (opt-in only) |

When set, and the configured event store supports raw byte access (`IRawEventStore` — true for the
built-in `FileEventStore`), the persisted backlog is transparently wrapped in an `EncryptingEventStore`
(AES-256-CBC + HMAC-SHA256, PBKDF2 key derivation). If the store doesn't support raw access, the SDK
logs a warning and leaves it unencrypted rather than failing. Set it via `TrackingConfig.EncryptionKey`,
the trailing `encryptionKey` parameter on every `Tracker.Init*` overload, or the
`TrackingSdkSettings` asset (`Tracker.InitFromSettings` applies it).

**Enabling it on an existing install is safe:** a plaintext backlog persisted before the key was set is
migrated on the next load (loaded, then re-persisted encrypted) — not discarded.

**Honest caveat:** this is a compliance checkbox, not real protection. The key ships in the same app
binary as the encrypted file sits next to, so a determined attacker who extracts the binary can extract
the key. It raises the bar against casual inspection of the on-disk file; it does not stop reverse
engineering. There is also no key-rotation support — changing the key to a *different* key between
launches (or clearing it over an encrypted backlog) makes the old backlog unreadable: it is treated
like a corrupt file, logged as a warning, and dropped.

---

## Logging

| Property | Type | Default | Description |
|---|---|---|---|
| `MinLogLevel` | `TrackingLogLevel` | `Warning` | Minimum severity that reaches the logger |

Set to `Debug` for verbose tracing: every pipeline step and event payload is logged. Set to `Error`
for near-silent operation (errors only).

| Level | What it shows |
|---|---|
| `Debug` | Per-step traces, event payloads, JSON bodies, queue/dispatch decisions |
| `Info` | High-level milestones (init, batch sent, circuit state changes) |
| `Warning` | Unusual but recoverable situations (double init, call before init, retry) |
| `Error` | Failures (transport errors, persistence errors, probe failures) |

---

## Constants

| Constant | Value | Description |
|---|---|---|
| `DEFAULT_ENDPOINT` | `"https://fakeserver.com"` | Placeholder for simulated transport |
| `HTTP_TEST_ENDPOINT` | `"https://udovychenko.xyz/test/track.php"` | Developer live test receiver |
| `HTTP_TEST_CHAOS_ENDPOINT` | `"https://udovychenko.xyz/test/track.php?fail=20"` | Chaos variant |
| `CHAOS_FAIL_PERCENT` | `20` | Transient failure rate in chaos mode |
| `CHAOS_QUERY` | `"?fail=20"` | Query suffix for server-side chaos |
| `DEFAULT_CONNECTIVITY_PROBE_TIMEOUT` | 5 seconds | HEAD ping timeout for reachability checks |

---

## Static helpers

```csharp
// Map a ServerEnvironment to its endpoint URL
string endpoint = TrackingConfig.EndpointFor(ServerEnvironment.HttpTestServer);

// Get the simulated failure rate for a server
int failPercent = TrackingConfig.SimulatedFailPercentFor(ServerEnvironment.FakeServerChaos); // 20

// Collect every configuration problem in one pass (TrackingSystem logs these as warnings at Init)
IReadOnlyList<string> issues = config.Validate();
```

---

## Validation

`TrackingConfig.Validate()` returns every problem it finds (**empty `UserId`**, empty endpoint,
non-positive capacities, negative or inverted retry delays, out-of-range percentages…) as a list of
messages —
it never throws. `TrackingSystem` calls it at construction and logs each issue as a
`config: …` warning, so a typo'd value is called out at Init instead of silently clamping
somewhere deep in the pipeline.
