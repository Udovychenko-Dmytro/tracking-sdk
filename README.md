# Dmytro Udovychenko Tracking SDK

An **event-tracking SDK for Unity**. It exposes a tiny public API and tracks the
usage of its own APIs through an internal event mechanism that "sends" events to a server.

The *business* logic of the API is intentionally minimal — the value is in the **implicit technical
requirements of an event pipeline** being identified and implemented, with automated
test coverage. This SDK does exactly that: a non-blocking API on top
of a thread-safe queue → batching dispatcher (background worker, or a cooperative WebGL frame pump) →
pluggable transport, with retries, durable
persistence, lifecycle flush, connectivity-awareness, a circuit breaker, dead-lettering, metrics, a
logging hook, and privacy controls — all behind dependency-injection seams that make the whole thing
deterministically testable.

- **Unity:** `2022.3.62f3` (requires `2022.3+`) · **Package:** `com.dmytroudovychenko.tracking` · namespace `DmytroUdovychenko.Tracking`
- **Tests:** an EditMode suite — deterministic in the hermetic default gate (no real
  network; behavioral time is normally virtualized, with bounded real-time guards only in targeted
  concurrency/shutdown tests) + 3 opt-in `[Explicit]` live tests that POST to a configured receiver
  (deployed by default, locally overridable; excluded from the default run). Exact counts:
  [TESTING.md](KnowledgeBase/Documentation/TESTING.md)
- **License:** MIT
- **Contributing:** see [CONTRIBUTING.md](CONTRIBUTING.md) — verification is the local headless EditMode run ([TESTING.md](KnowledgeBase/Documentation/TESTING.md)); there is no hosted CI

---

## Install

Via the **Unity Package Manager** — *Window → Package Manager → + → Add package from git URL*:

```
https://github.com/Udovychenko-Dmytro/tracking-sdk.git?path=tracking-sdk/Packages/com.dmytroudovychenko.tracking
```

…or add the dependency to `Packages/manifest.json` directly:

```json
"dependencies": {
  "com.dmytroudovychenko.tracking": "https://github.com/Udovychenko-Dmytro/tracking-sdk.git?path=tracking-sdk/Packages/com.dmytroudovychenko.tracking"
}
```

…or install offline from a UPM tarball — build one with `npm pack` inside
`tracking-sdk/Packages/com.dmytroudovychenko.tracking`, then *+ → Add package from tarball*.
Then import the **Basic Usage** sample via *Package Manager → this package → Samples → Import*.

---

## The public API

Four overloads — `SendEvent` / `SendEventAsync`, each name-only or name-plus-parameters. Every event
has a first-class, validated **name**; parameter values are coerced to a primitive whitelist at enqueue.

```csharp
using DmytroUdovychenko.Tracking;

// Initialize once for a user — durable persistence + connectivity-awareness are wired in.
// The static Tracker facade holds the configured tracker; there's no instance to keep or pass.
// userId is required; pick a server (enum) or pass a custom endpoint.
Tracker.Init("user-123");                                          // fake server, simulated, no network
//   = Tracker.Init("user-123", ServerEnvironment.HttpTestServer);    // named target → live test receiver (stub), real HTTP
//   = Tracker.Init("user-123", "https://your.host/track.php");       // custom endpoint, real HTTP
//   = Tracker.Init("user-123", minLogLevel: TrackingLogLevel.Info);  // trace the pipeline via ITrackingLogger (Warning→Info→Debug)
//   = await Tracker.InitAsync("user-123", ServerEnvironment.HttpTestServer); // gate init on the server actually answering (HEAD probe)

// Non-blocking. Returns true only if the event passed validation/filtering and entered the queue.
bool accepted = Tracker.SendEvent("level_completed");

// Returns true when the BATCH is delivered AND the server accepted this event. False covers immediate
// rejection, overflow/purge/disposal, exhausted delivery, server rejection, or an invalid acknowledgement.
bool delivered = await Tracker.SendEventAsync("purchase", new Dictionary<string, object>
{
    ["sku"]   = "coins_500",
    ["price"] = 4.99,
});

// Same pipeline, no delivery result: the bool still reports whether the pipeline accepted the event.
bool queued = Tracker.SendEvent("purchase", new Dictionary<string, object>
{
    ["sku"]   = "coins_500",
    ["price"] = 4.99,
});
```

> Need to manage the instance yourself — DI, multiple trackers, deterministic tests? Construct
> `new TrackingSystem(…)` directly; the static `Tracker` is a thin facade over it.

`SendEvent` never blocks the game frame. `SendEventAsync`'s `Task<bool>` is made *meaningful*: it is
backed by a per-event `TaskCompletionSource` that resolves when the batch carrying the event is
delivered **and the server acknowledges the event as accepted** — a partial-rejection report completes
only the rejected events `false`.

---

## Architecture

Data flows **producer → bounded queue → delivery loop → transport**, with an interface on every
seam so network, disk, and time can be faked in tests. The loop is a background worker except on
threadless WebGL, where it is cooperatively pumped once per frame.

```
   Public API (ITracker)
   SendEvent(name[, parameters])  /  SendEventAsync(name[, parameters])
            │  validate name → coerce params → enrich into TrackingEvent (id, ts, session, user, sdk, platform, appVersion, device context)
            ▼
   ┌──────────────────────────────┐
   │  EventQueue                  │  thread-safe, bounded, FIFO, drop policy
   └──────────────┬───────────────┘
                  │  flush triggers: batch size / flush interval / explicit flush
                  ▼
   ┌──────────────────────────────┐
   │  EventDispatcher/BatchSender │  worker; cooperative on WebGL
   │  eligibility · batch         │
   │  retry/backoff · circuit     │
   │  dead-letter · metrics       │
   └──────────────┬───────────────┘
                  ▼
        ┌────────────────────┐
        │   ITransport       │  Simulated (default) / Http / WebGL Http
        └────────────────────┘

   TrackingSystem + lifecycle ── atomic queue+active snapshot ──▶ IEventStore
                                      pause / focus / quit / 30s checkpoint
```

**Key seams (the basis of every test):** `ITransport`, `IEventStore`, `IClock`, `IDelayer`,
`IConnectivity`, `IConnectivityProbe`, `IRuntimeInfo`, `ITrackingLogger`, `IDeadLetterSink`. Injecting
fakes makes behavioral time, network, and persistence controllable; most logic tests run worker-free,
while targeted concurrency/shutdown tests use real workers with synchronization gates and bounded
hang guards.

Every batch exposed to a custom transport, observer, or dead-letter sink is a cast-proof read-only
view over an SDK-owned private copy. A host implementation cannot cast the `IReadOnlyList` back to
`List<T>` and mutate retry, acknowledgement, or terminal bookkeeping.

---

## Implicit requirements — the scorecard

These were anticipated unprompted and implemented (with the reasoning that justifies each):

| # | Requirement | How it's handled |
|---|---|---|
| 1 | Non-blocking hot path | API enriches + enqueues, never waits on I/O |
| 2 | Thread-safety | `EventQueue` is lock-guarded; callable from any thread |
| 3 | I/O away from gameplay hot path | Background worker on threaded platforms; WebGL uses the required main-thread `UnityWebRequest` frame pump |
| 4 | Batching | One request per N events **or** per flush interval |
| 5 | Bounded buffer + drop policy | `OverflowPolicy.DropOldest` (default) / `RejectNew` |
| 6 | Retries: exp backoff + jitter, max attempts | `RetryPolicy` (equal jitter), give-up → `false`; a permanent 4xx rejection skips the budget (`TransportSendResult`) |
| 7 | Durable persistence | `FileEventStore` (atomic writes); reload on start |
| 8 | Lifecycle persistence | `TrackingLifecycle` checkpoints on pause/focus-loss/quit + periodically; queue→active handoff is atomic, DLQ and main saves are attempted independently, a failed DLQ destination is retained in the ID-deduplicated main fallback, partial failure stays retry-dirty, and stale callbacks cannot overwrite Dispose's final checkpoint |
| 9 | Idempotency | Stable event `Id`; reused on retries for server dedupe |
| 10 | Metadata enrichment | timestamp, sessionId, userId, sdkVersion, platform, appVersion + device context (model, OS, network, timezone, locale, bundle); host-set context ("super") properties (`SetContextProperty`) + `IEventEnricher`/`IEventFilter` hook seams (incl. per-name sampling) |
| 11 | Error isolation | Public tracker event/lifecycle paths catch + log; durable store `Save`/`Clear` throw on failed commits so the owner can retain retry state. Host hooks are isolated too; invalid required `Init` arguments fail fast |
| 12 | Configurability | userId (switchable via `SetUserId`), endpoint (enum or custom), batch size, intervals, capacity, retries, log level, event TTL, gzip, … — validated at Init (`Validate()`) |
| 13 | Privacy / opt-out | One lifecycle boundary invalidates stale builds, pauses/cancels delivery, detaches active batches, purges local event data, and clears context before re-enable can proceed; anonymous mode and a durable backend-deletion signal are also available |
| 14 | Testability via DI | 12 injectable seams (incl. enricher/filter/observer; plus nested seams inside the WebGL transport and encrypting store); a full deterministic suite + 3 opt-in live tests |
| 15 | Cancellation / Dispose | `CancellationToken` through normal delivery; shutdown gets a real bounded final drain that ignores ordinary worker-stop cancellation but still obeys privacy opt-out; concurrent callers wait for the same completed teardown |
| 16 | Connectivity-awareness | hold while offline, flush when back online |
| 17 | Circuit breaker | stop hammering a down server; half-open trial after cooldown |
| 18 | Dead-letter queue | give-up events preserved for inspection/replay — durable across restarts |
| 19 | Diagnostics + logging hook | live metrics (incl. `Filtered` and `QuarantineIncompleteBatches`) + pluggable `ITrackingLogger` with leveled trace logging and an optional structured-context overload + `ITrackingObserver` batch-lifecycle/quarantine hooks |

**Delivery semantics:** at-least-once for events captured by the latest durable checkpoint (and within
`EventTtl`, when configured). A hard kill can lose ordinary events newer than that checkpoint; persisted
events may be re-sent, and the idempotency `Id` lets the server de-duplicate. The deletion control event
is write-through rather than checkpoint-delayed. Main backlog and dead-letter persistence are separate
overwrite stores, not a cross-file transaction: checkpoints attempt the DLQ destination first and the
main source second even if either custom store fails. If a known DLQ snapshot cannot reach its
destination, the main checkpoint saves the stable-id-deduplicated union of that DLQ and the live tail;
if a custom DLQ snapshot is null/throws, the prior main source and new tail are retained while the old
durable DLQ is left untouched. The partial failure stays dirty for a later retry. This can replay a
terminal event after a crash, but prefers a de-duplicable duplicate over losing the only durable copy.

**Privacy concurrency:** `SendEvent*` and context updates capture a lifecycle generation before
coercion/enrichment and must present the same generation when committing. Opt-out, purge, and deletion
invalidate older work. `TrackingConfig.Enabled=false` is a non-destructive startup hold: a prior
backlog may be loaded, but delivery stays paused until `SetEnabled(true)`; calling
`SetEnabled(false)` at runtime is the destructive opt-out.

Failed privacy clears are tracked separately for the main store, durable DLQ, and in-memory DLQ.
Subsequent checkpoints retry erasure authoritatively: retention fallbacks are suppressed for a store
whose clear is pending, so an old snapshot cannot be merged back and resurrect personal data.

**Shutdown vs privacy:** `Dispose` first checkpoints, cancels the normal worker loop, then gives an
online queued tail up to `ShutdownDrainTimeout` to deliver. That final drain deliberately ignores the
ordinary shutdown token; a separate privacy token still stops it immediately. If an observer callback
or the Dispose owner re-enters `SetEnabled(false)`, it cannot wait on itself: delivery is paused at once
and the destructive clear is completed by the teardown owner after the final checkpoint.

**Deliberately out of scope** (seen, but intentionally not over-built): cryptographic request signing and
server-side rate limiting (the lighter `X-Project-Token` credential is implemented); built-in PII
scrubbing stays out of scope, though the `IEventEnricher`
seam lets a host implement its own (noted in
[DESIGN.md](KnowledgeBase/Documentation/DESIGN.md); gzip shipped as opt-in `UseGzipCompression`).

---

## Running the tests

The whole suite is **EditMode**. The default run executes every deterministic test and skips the three
explicit live tests. From the Unity Editor: *Window → General → Test Runner → EditMode → Run All*.
Headless (CI-style), with the Editor closed:

```bash
VER=$(awk '/^m_EditorVersion:/{print $2}' tracking-sdk/ProjectSettings/ProjectVersion.txt)
"/Applications/Unity/Hub/Editor/$VER/Unity.app/Contents/MacOS/Unity" \
  -runTests -batchmode -nographics \
  -projectPath tracking-sdk \
  -testPlatform EditMode \
  -testResults results.xml -logFile test.log
# => test-run result="Passed" ... failed="0" skipped="3"  (the 3 skipped are [Explicit] live tests — excluded from the default run; launch on demand)
```

---

## Transports & the optional live receiver example

`ITransport` has three implementations, selected by `TrackingConfig.TransportMode` (and, for
`Http`, by build platform):

- **`SimulatedHttpTransport`** (default) — the SDK's default runtime transport simulates the POST, so
  the **SDK itself** needs no live server (honouring "real backend out of scope"). It can also inject
  transient failures offline (`TrackingConfig.SimulatedFailPercent`) to exercise retries / circuit
  breaker / dead-letter without any network — that's what `ServerEnvironment.FakeServerChaos` selects.
- **`HttpTransport`** — real `HttpClient` POST of the JSON batch. `HttpClient` (not `UnityWebRequest`)
  because delivery runs on a background thread. `HttpTimeout` covers the complete exchange,
  including bounded acknowledgement-body reading after headers. A matching live test receiver
  ([`Documentation~/track.php`](tracking-sdk/Packages/com.dmytroudovychenko.tracking/Documentation~/track.php))
  ships with the package — a PHP endpoint that accepts `POST {"version": 2, "events": [...]}`, validates
  every event, separates invalid diagnostics, and returns a versioned per-event acknowledgement.
  `quarantineStored` reports whether every invalid diagnostic line was written; replaying an unchanged
  invalid payload is pointless, so a quarantine-write failure is reported without turning the mixed
  batch into a retry loop or DLQ entry. The SDK increments `QuarantineIncompleteBatches` once per
  trustworthy incomplete report, logs a Warning, and passes all rejected candidates to
  `OnRejectedEventsQuarantineIncomplete` because the report cannot identify the individual failed
  append. Accepted-event log failure still returns retryable `503`.
  Logs default to a private directory under the system temp path (not beside/publicly served with the
  script), reject symlink paths, verify exact `0700`/`0600` modes and the PHP process owner where the
  platform exposes it, and contain only `{id,type,name}` unless
  `TRACKING_LOG_RAW_EVENTS=1`; IP logging is separately opt-in via `TRACKING_LOG_INCLUDE_IP=1`.
  Set `TRACKING_LOG_DIR` to a private path outside the document root for predictable inspection.
  Upgrades from an older receiver do not migrate legacy
  `Documentation~/track.log` / `Documentation~/track-invalid.log` files: remove or relocate them
  manually so they are not left under a served document root.
  Requests are bounded, optional `TRACKING_PROJECT_TOKEN` auth matches the SDK's `X-Project-Token`,
  and WebGL CORS preflight is supported (`TRACKING_ALLOWED_ORIGIN` restricts the default `*`). Append
  `?fail=20` for random chaos, or use `?failFirst=1&runId=<unique>` for a deterministic first `503`;
  `TRACKING_CHAOS_CONTROL_TOKEN` can protect that control. This is a developer diagnostic
  receiver, not a backend service required by the SDK. Three live tests (`LiveTransportTests`,
  `LiveRetryTests`) exercise a successful round-trip, chaos-503 recovery, and a mixed valid/invalid
  batch with quarantine acknowledgement against a configured receiver (the deployed diagnostic
  instance by default, or local endpoint overrides). `TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE`
  containing `{runId}` selects deterministic retry verification; project/control token variables
  mirror the receiver settings. The tests are `[Explicit]` (opt-in), so the default headless run is
  hermetic and needs no network — see
  [TESTING.md](KnowledgeBase/Documentation/TESTING.md).
- **`WebGlHttpTransport`** — real HTTP delivery for WebGL builds, which have no socket stack for
  `HttpClient`. Posts via `UnityWebRequest`, marshaled onto the main thread (see
  [DESIGN.md §11](KnowledgeBase/Documentation/DESIGN.md)). Selected automatically for
  `TransportMode.Http` on WebGL — no consumer API change.

`ServerEnvironment` is a small **transport × chaos matrix**, not a set of real environments:

| Value | Transport | Network | Chaos |
|-------|-----------|---------|-------|
| `FakeServer` (default) | simulated | none | — |
| `FakeServerChaos` | simulated | none | ~20% transient failures (`SimulatedFailPercent`) |
| `HttpTestServer` | real HTTP | yes | — |
| `HttpTestServerChaos` | real HTTP | yes | ~20% transient 503s (`?fail=20` preset) |

Both HTTP values resolve to the **one test stub** (`Documentation~/track.php`); the chaos variant
just adds the `?fail=20` query. The bundled demo exposes all four as init buttons — *Fake (clean)*,
*Fake (chaos)*, *Test stub (clean)*, *Test stub (chaos)*. For your own delivery, skip the enum and pass
your endpoint: `Tracker.Init(userId, "https://your.host/track.php")`.

---

## Repository layout

```
tracking-sdk/                                 ← repo root (working name)
  README.md                                    ← project overview (this file, stays at root)
  dist/                                        ← built UPM tarball (npm pack output — on demand, not committed)
  KnowledgeBase/
    Documentation/                             ← authored docs:
      DESIGN.md                                ← design rationale
      BUSINESS_LOGIC.md                        ← high-level overview + Mermaid flowcharts (§13)
      STATIC_FACADE.md  WARNINGS.md            ← subsystem detail + open issues
  tracking-sdk/                                ← the Unity project (open & run tests)
    Assets/TrackingDemo/                       ← runnable on Play (auto-spawns the demo)
    Packages/com.dmytroudovychenko.tracking/   ← the package → npm pack → .tgz
      Runtime/  Tests/  Samples~/BasicUsage/
      package.json  CHANGELOG.md  README.md  LICENSE.md
      Documentation~/                          ← shipped with the package (in tarball):
        index.md                               ←   overview, quick start, package layout
        api-reference.md                       ←   full public API reference
        configuration.md                       ←   every tunable with defaults
        architecture.md                        ←   pipeline internals, DI seams, delivery semantics
        track.php                              ←   live test receiver (PHP stub) — deploy on any PHP hosting
```
