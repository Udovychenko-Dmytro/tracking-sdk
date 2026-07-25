# Dmytro Udovychenko Tracking SDK

An in-process **event tracking SDK** for Unity.

A four-overload `SendEvent` / `SendEventAsync` surface — every caller-submitted event has a first-class
**name** and an optional coerced parameter map — sits over a non-blocking delivery pipeline:
thread-safe bounded queue, a delivery loop (background worker, or cooperative WebGL frame pump),
and a pluggable transport — with retries,
exponential backoff, circuit breaker, connectivity-awareness, durable persistence, lifecycle flush,
dead-letter queue, metrics, logging hook, per-event server acknowledgement, and privacy opt-out. All of
it deterministically testable through dependency-injection seams.

## Quick start

```csharp
using DmytroUdovychenko.Tracking;

// 1. Initialize once at startup
Tracker.Init("user-123");

// 2. Send events — name-only, fire-and-forget
bool accepted = Tracker.SendEvent("level_completed");

// ...or with parameters, awaiting the per-event delivery result
bool delivered = await Tracker.SendEventAsync("purchase", new Dictionary<string, object>
{
    ["sku"]   = "coins_500",
    ["price"] = 4.99,
});

// Fire-and-forget with parameters (no delivery result needed):
Tracker.SendEvent("purchase", new Dictionary<string, object> { ["sku"] = "coins_500" });

// 3. Dispose on shutdown (auto-wired to Application.quitting by default)
Tracker.Dispose();
```

## Install

**Package Manager > Add package from git URL:**

```
https://github.com/Udovychenko-Dmytro/tracking-sdk.git?path=tracking-sdk/Packages/com.dmytroudovychenko.tracking
```

Or develop as an **embedded package** at `Packages/com.dmytroudovychenko.tracking` inside your Unity
project. A `.tgz` tarball for **Add package from tarball** is produced on each release.

**Requirements:** Unity 2022.3+

## Initialization

### Sync (immediate)

```csharp
// Default — simulated transport, no network needed
Tracker.Init("user-123");

// Named server target
Tracker.Init("user-123", ServerEnvironment.HttpTestServer);

// Custom endpoint (real HTTP)
Tracker.Init("user-123", "https://your.host/track");
```

### Async (server reachability probe first)

```csharp
bool ok = await Tracker.InitAsync("user-123", ServerEnvironment.HttpTestServer);
if (!ok) Debug.Log("Server unreachable — tracker not initialized");

// Or with a custom endpoint
bool ok = await Tracker.InitAsync("user-123", "https://your.host/track");
```

### DI / multiple trackers

```csharp
var system = new TrackingSystem(config, transport, clock, runtime, ...);
Tracker.Init(system, attachLifecycle: false);   // adopt pre-built instance

// Or use TrackingSystem directly without the static facade
var tracker = TrackingSystem.Init("user-123", ServerEnvironment.FakeServer);
tracker.SendEvent("hello");
```

## Server environments

| Value | Transport | Network | Chaos |
|---|---|---|---|
| `FakeServer` | Simulated | No | No |
| `FakeServerChaos` | Simulated | No | ~20% transient failures |
| `HttpTestServer` | Real HTTP | Yes | No |
| `HttpTestServerChaos` | Real HTTP | Yes | ~20% transient 503s |

`FakeServer` / `FakeServerChaos` stay fully offline — no real network is hit.
`HttpTestServer` / `HttpTestServerChaos` target a bundled developer **live test receiver**
(per-event validation, quarantine, versioned acknowledgement; random chaos = `?fail=20`), not a
production backend.

Pass your own endpoint via `Tracker.Init(userId, "https://...")` for real HTTP delivery.

## Public API

| Method | Description |
|---|---|
| `Tracker.Init(userId)` | Initialize with default (simulated) transport |
| `Tracker.Init(userId, server)` | Initialize with a named `ServerEnvironment` |
| `Tracker.Init(userId, endpoint)` | Initialize with a custom URL (real HTTP) |
| `Tracker.InitAsync(userId, ...)` | Async init with server reachability probe |
| `Tracker.SendEvent(name)` / `SendEvent(name, parameters)` | Record a named event fire-and-forget (non-blocking, returns `bool`) |
| `Tracker.SendEventAsync(name)` / `SendEventAsync(name, parameters)` | Record a named event; the `Task<bool>` resolves on per-event delivery/acceptance |
| `Tracker.SetUserId(userId)` | Switch the user new events attribute to (login/logout, no re-init) |
| `Tracker.SetContextProperty(key, value)` | Context stamped into subsequent ordinary named events; `null` removes |
| `Tracker.ClearContextProperties()` | Remove all context properties |
| `Tracker.FlushAsync()` | Attempt all currently eligible buffered work now; held offline/open-circuit work remains queued |
| `Tracker.Persist()` | Snapshot buffered events to durable storage |
| `Tracker.SetEnabled(bool)` | Enable/disable tracking (disabling purges data + context properties) |
| `Tracker.SetPrivacyMode(bool)` | Anonymous mode for ordinary named events (the GDPR deletion control retains the real userId) |
| `Tracker.Purge()` | Discard all buffered, dead-lettered, and persisted events |
| `Tracker.RequestDataDeletionAsync()` | GDPR: purge locally + send a durable deletion signal to the backend |
| `Tracker.Dispose()` | Dispose tracker and clear global state |
| `Tracker.IsInitialized` | Whether a tracker is live |
| `Tracker.State` | Explicit lifecycle state (`Uninitialized`/`Buffering`/`Live`) |
| `Tracker.IsEnabled` | Whether tracking is accepting events |
| `Tracker.IsPrivacyMode` | Whether anonymous mode is on |
| `Tracker.Metrics` | Live diagnostic counters |
| `Tracker.DeadLetter` | Events that exhausted retries |
| `Tracker.SessionId` | Stable session identifier |
| `Tracker.UserId` | Current user identifier (reflects `SetUserId`) |

The static `Tracker` is a thin facade over the DI'd `TrackingSystem`. Construct
`new TrackingSystem(...)` directly for advanced DI, multiple trackers, or deterministic tests.
Queue insertion is the fire-and-forget acceptance point: if it wins a race with `Dispose`,
`SendEvent` remains `true` and the final checkpoint owns the event. Purge, opt-out, and data deletion
advance a lifecycle generation, so work that started before one of those privacy boundaries cannot
slip into the queue after a later re-enable.

`Dispose` performs a real final drain for at most `ShutdownDrainTimeout`: ordinary worker shutdown
cancellation does not suppress an online queued tail, while a separate privacy cancellation still
stops it immediately. Observer/Dispose-owner re-entry into `SetEnabled(false)` pauses delivery at once
and defers the destructive clear to the teardown owner, avoiding a wait-on-self cycle.

See [Documentation~/api-reference.md](Documentation~/api-reference.md) for the full API reference.

## Configuration

All tunables live on `TrackingConfig` with sensible defaults:

```csharp
var config = new TrackingConfig
{
    UserId           = "user-123",
    BatchSize        = 20,           // events per batch
    FlushInterval    = TimeSpan.FromSeconds(5),
    MaxQueueCapacity = 10_000,
    OverflowPolicy   = OverflowPolicy.DropOldest,
    MaxRetryAttempts = 5,
    MinLogLevel      = TrackingLogLevel.Debug,  // verbose tracing
};
```

See [Documentation~/configuration.md](Documentation~/configuration.md) for the complete reference.

## Architecture

```
   Public API (ITracker)
   SendEvent(name[, parameters])  /  SendEventAsync(name[, parameters])
            |  validate name -> coerce params -> enrich -> TrackingEvent
            v
   EventQueue (bounded, thread-safe)
            |  batch triggers: size / time / explicit flush
            v
   EventDispatcher / BatchSender
   |  background worker; cooperative frame pump on WebGL
   |  eligibility + atomic dequeue/active registration
   |  retry + backoff + jitter + circuit breaker
   |  dead-letter on give-up
            v
   ITransport (SimulatedHttp / Http / WebGlHttp / custom)

   TrackingSystem + lifecycle -> atomic queue+active checkpoint -> IEventStore
```

Checkpointing attempts the dead-letter and main stores independently. If a known DLQ snapshot cannot
reach its destination, the main store receives an ID-deduplicated union of the live tail and those DLQ
events. A null/throwing custom DLQ snapshot does not block main durability or overwrite the prior
durable DLQ. Any partial failure keeps the checkpoint dirty for retry. Failed privacy clears have
separate main/durable-DLQ/in-memory-DLQ retry flags that suppress retention fallback, so a later retry
cannot merge erased PII back into storage. Batch lists passed to transports, observers, and dead-letter
sinks are cast-proof read-only views over an SDK-private copy.

See [Documentation~/architecture.md](Documentation~/architecture.md) for details.

## Documentation

The package includes full documentation in `Documentation~/` (shipped with the UPM tarball):

| Document | Description |
|---|---|
| [index.md](Documentation~/index.md) | Overview, quick start, package layout |
| [api-reference.md](Documentation~/api-reference.md) | All public types, methods, properties, enums |
| [configuration.md](Documentation~/configuration.md) | Every tunable with defaults and usage notes |
| [architecture.md](Documentation~/architecture.md) | Pipeline internals, components, DI seams, delivery semantics |
| [track.php](Documentation~/track.php) | Live test receiver (PHP) — validation + acknowledgement, see below |

`track.php` is a PHP endpoint for verifying HTTP delivery end-to-end. It accepts
`POST {"version": 2, "events": [...]}`, validates every event, separates invalid dispositions into
`track-invalid.log`, and returns a versioned per-event acknowledgement
(`reportVersion` / `received` / `invalid` / `rejectedIndices` / `quarantineStored`) that makes each
`SendEventAsync` result truthful. `quarantineStored=false` means at least one invalid-event diagnostic
could not be appended; the complete rejection indices still make the `200` response truthful. The SDK
emits one Warning and increments `QuarantineIncompleteBatches` once for that trustworthy report, then
passes all rejected candidates to `OnRejectedEventsQuarantineIncomplete` because the failed subset is
unknown. Known-invalid events are neither retried nor dead-lettered. A failed accepted-event append
instead returns retryable `503`.

Logs default to a private, mode-`0700` directory under the OS temp location, outside the PHP document
root; set `TRACKING_LOG_DIR` to choose it. The receiver rejects symlink paths and verifies exact
directory/file modes (`0700` / `0600`) plus PHP-process ownership where the host exposes it. Files
contain compact event identity only. Full raw envelopes and request IPs require the separate
`TRACKING_LOG_RAW_EVENTS=1` and `TRACKING_LOG_INCLUDE_IP=1` opt-ins. WebGL CORS preflight is supported
(default `*`; restrict it with `TRACKING_ALLOWED_ORIGIN`). Set `TRACKING_PROJECT_TOKEN` on the receiver
to require the matching `X-Project-Token` header.

**Upgrade note:** current receivers do not read or migrate the legacy
`Documentation~/track.log` / `Documentation~/track-invalid.log` files written beside older copies of
the script. Move or delete those files explicitly after upgrading, especially when that directory is
web-served.

Append `?fail=20` for random chaos, or use
`?failFirst=1&runId=<unique-id>` for a deterministic first `503` followed by success. The latter uses
a locked, one-hour, 256-entry state file and can be protected with
`TRACKING_CHAOS_CONTROL_TOKEN` / `X-Tracking-Control-Token`. `ServerEnvironment.HttpTestServer` /
`HttpTestServerChaos` point to a deployed copy at `udovychenko.xyz/test/track.php`. Deploy your own
on any PHP hosting and pass the URL to `Tracker.Init`. **Not a production backend** — the optional
tokens are test controls, not a complete security, datastore, rate-limiting, or deduplication layer.

## Editor Tooling

**Window > Tracking SDK > Setup Wizard** opens a convenience window that finds or creates a
`TrackingSdkSettings` asset (`Assets/Resources/TrackingSdkSettings.asset`) and pings it in the Project
window. The asset itself has a custom Inspector grouping its fields (Identity / Server / Diagnostics /
Security: user id, server target, custom endpoint, min log level, API key, encryption key). Call
`Tracker.InitFromSettings()` at startup to initialize from it instead of hard-coding `Tracker.Init(...)`
arguments — this is a convenience layer only; `TrackingConfig` remains the source of truth for advanced
tuning, and direct `Tracker.Init` / DI construction keep working unchanged. (Screenshot not included —
open the window locally to see it.)

## Samples

The package ships a **Basic Usage** sample — a Canvas demo wiring init targets, valid/error sends,
and live metric counters. Import from **Window > Package Manager > select this package > Samples >
Import**. Unity copies it into `Assets/Samples/Dmytro Udovychenko Tracking SDK/<version>/Basic Usage/`.

## Tests

An EditMode suite: deterministic tests plus 3 opt-in `[Explicit]` live tests against a configured
receiver (the default run is hermetic). The live tests use the deployed diagnostic endpoints by default; set
`TRACKING_LIVE_ENDPOINT` for delivery, and preferably set
`TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE` to a URL containing `{runId}` for deterministic retry
coverage. Without that template, retry coverage falls back to `TRACKING_LIVE_CHAOS_ENDPOINT` and
random chaos. Authenticated local receivers use `TRACKING_LIVE_PROJECT_TOKEN`; protected fail-first
mode also uses `TRACKING_LIVE_CHAOS_CONTROL_TOKEN`.
Run via **Window > General > Test Runner > EditMode > Run All**, or headless:

```bash
Unity -runTests -batchmode -nographics -projectPath <project> \
  -testPlatform EditMode -testResults results.xml
```

## License

MIT — see [LICENSE.md](LICENSE.md).
