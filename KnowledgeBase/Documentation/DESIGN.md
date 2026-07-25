# Design notes

Deeper rationale behind the non-obvious decisions. The high-level picture and the
implicit-requirements scorecard live in [`README.md`](../../README.md).

## 1. Why a queue + delivery loop (not "just send")

The API is a hot path inside a game. Network I/O on that path would stall frames. So the
public methods do the minimum on the caller's thread — validate, enrich, enqueue — and a single
`EventDispatcher` delivery loop owns I/O. It runs on a background worker on threaded platforms and
as a cooperative frame pump on WebGL, whose only HTTP API is main-thread-bound. This is the source
of requirements 1–4 (non-blocking caller path, thread-safety, isolated delivery, batching).

## 2. Making `SendEventAsync`'s result mean something

A `Task<bool>` that just says "validated OK" would be theatre. Instead each `SendEventAsync` event
carries a `TaskCompletionSource<bool>` that the pipeline resolves **when the batch containing it is
actually delivered *and* the server acknowledges this event as accepted** (or `false` after retries
are exhausted / on eviction / on purge / when the server rejects this specific event). This correlates
an async result to real batched delivery — the most interesting part of the design.
`RunContinuationsAsynchronously` keeps awaiter continuations off the dispatcher thread. Per-event
acknowledgement is covered in §16.

## 3. Determinism: the testing strategy is the design

Every external dependency is an interface: `ITransport`, `IEventStore`, `IClock`, `IDelayer`,
`IConnectivity`, `IRuntimeInfo`, `ITrackingLogger`, `IDeadLetterSink`. The two ideas that make the
concurrent core deterministic:

- **The worker is opt-in.** Most logic tests construct `TrackingSystem` with `startWorker: false` and
  drive `FlushAsync()` / `PumpOnceAsync` / `DrainAsync`, making the test the scheduler. Targeted
  shutdown/concurrency tests deliberately run the real worker behind explicit gates and bounded guards.
- **Time is injected.** Batching-by-interval uses `IClock`; retry backoff uses `IDelayer`; the circuit
  breaker uses `IClock`. Tests advance a `FakeClock` and record a `RecordingDelayer` instead of
  sleeping for behavioral time. A "5-second flush interval" test runs in microseconds; only targeted
  OS-thread/timeout integration paths use bounded real-time synchronization.

`[InternalsVisibleTo]` exposes the internal `EventQueue` / `EventDispatcher` so the concurrency core
can be white-box tested directly, not only through the public surface.

## 4. Drop policy: two correct answers, both shipped

When the buffer is full while offline, something has to give. One natural contract has `SendEvent`
return `false` when "queue full" — that's `RejectNew`. But telemetry usually prefers the newest data
and a never-blocking producer — that's `DropOldest`. Rather than pick one, `OverflowPolicy` offers
both, default `DropOldest` (producer never rejected; an old event is evicted and counted; its awaiter,
if any, resolves `false`). Both paths are tested.

## 5. Persistence model: at-least-once, idempotent

`FileEventStore` writes the undelivered backlog as JSON (temp-file + atomic `File.Replace`, so a crash
never leaves the destination absent; on load, an orphaned-but-complete temp snapshot is recovered) and
reloads it on construction. Persistence is a **snapshot of the live pipeline** — the queue **plus any
batch dequeued into a send/retry** (otherwise a kill mid-backoff would silently lose exactly the events
having delivery trouble). Queue-to-active handoff and `SnapshotUndelivered` share one gate, so a snapshot
cannot observe the transient state where a batch has left the queue but is not yet registered as active.
Snapshots are taken on lifecycle events (pause/focus-loss/quit), inside `Dispose`, and on a
periodic checkpoint (`TrackingConfig.PersistInterval`, default 30 s, dirty-checked), not a write-ahead
log on every enqueue — lighter I/O, and a hard crash between snapshots loses at most the checkpoint
window. The deletion control event is the deliberate exception: `RequestDataDeletionAsync` attempts
its store write before notifying dispatch. With the default durable store and a successful save, an
immediate hard kill cannot erase the request; a custom/no-op/failing store cannot make that guarantee.
The cost of snapshot persistence is at-least-once delivery (a snapshot may include events that then
deliver, and re-send after a crash). That's why every event has a stable `Id`: the **idempotency key**
the server uses to de-duplicate. The queue/active capture is atomic **inside the in-memory dispatcher**;
the main backlog and durable DLQ are separate files, not one cross-file transaction. A checkpoint saves
the DLQ destination first and the main source second, but attempts the two stores independently: a
throwing custom DLQ store cannot prevent a newly accepted main-queue tail from becoming durable. When
the DLQ snapshot is known but its destination save fails, the main checkpoint becomes the stable-ID
union of the live tail and that DLQ snapshot. When a custom DLQ cannot even be snapshotted, the SDK
instead preserves the prior main snapshot alongside new work **without writing the unknown DLQ
destination**, so its older durable contents are not accidentally erased. If the destination succeeds
and the main save fails, the same stable id may temporarily exist in both files. Every partial outcome
remains retry-dirty, preferring a de-duplicable replay over loss.

A `Persist` racing `Purge` is serialized on a dedicated gate (a snapshot taken before a "delete my data"
can never be written back after it) owned by the `DurabilityCheckpoint` collaborator, which also owns both
`IEventStore`s and the dead-letter sink reference. `Checkpoint` rechecks `m_disposed` **inside** that gate
— read live from the tracker, which keeps lifecycle state single-sourced; ordinary
late checkpoints become no-ops, and only the owning `Dispose` call may request the final snapshot. This
closes the Persist-vs-Dispose check/write window. The first `Dispose` caller owns teardown, while
concurrent callers wait for its completion (same-thread re-entry returns to avoid self-deadlock), so a
returned `Dispose` means the final checkpoint and resource cleanup have finished. Low-level durable
stores log and rethrow failed `Save`/`Clear` operations; public tracker boundaries catch and log them so
storage faults remain observable without escaping into game code.

The final drain is distinct from ordinary worker cancellation. `Dispose` takes its durable snapshot,
cancels the normal worker loop, and then lets eligible online work drain for at most
`ShutdownDrainTimeout`; that drain deliberately ignores the already-cancelled shutdown token. A
separate privacy-purge token remains linked, so a concurrent opt-out still stops delivery immediately.
If an observer callback or the Dispose owner re-enters `SetEnabled(false)`, it cannot wait for the
teardown it is currently helping execute: it establishes the privacy pause immediately and marks the
destructive purge for the owner to finish after the final checkpoint.

`JsonUtility` can't serialize `Dictionary<string, object>`, so
`EventSerializer` flattens each payload entry to a type-tagged `{k,t,v}` triple and restores the
original primitive type on load — no third-party JSON dependency.

## 6. Reliability layering (retry vs circuit breaker vs connectivity)

These operate at different scopes and compose:

- **Retry** (`RetryPolicy`) is *per batch*: capped exponential backoff with **equal jitter**
  (delay ∈ [base/2, base]) so retries grow and spread, up to `MaxRetryAttempts`, then give up.
- **Circuit breaker** is *across batches*: after N consecutive batch give-ups it opens and the
  dispatcher stops attempting further batches until a cooldown, then a half-open trial probes recovery.
  This prevents every queued batch from independently retrying against a known-down server. A **failed
  half-open probe batch is dead-lettered after that single attempt** (not re-queued): the probe counts as a
  give-up, so `MaxRetryAttempts` is intentionally not spent on a server that is only being probed for recovery.
- **Connectivity-awareness** short-circuits before any of that: if the device is offline, don't even
  attempt — hold events and flush when back online. The bare DI constructor defaults to `AlwaysOnline`
  so `new TrackingSystem()` and tests never depend on real reachability; the static `Tracker.Init`
  factories wire `UnityConnectivity` for normal production use.

- **Final send eligibility is serialized with dequeue.** Connectivity/circuit eligibility is rechecked
  inside the send gate immediately before dequeue + active registration + send. Concurrent `FlushAsync`
  calls therefore cannot pre-dequeue extra batches while one half-open probe owns the only trial.

- **Failure classification** short-circuits the retry layer: `ITransport.SendAsync` returns a
  `TransportSendResult` tri-state, and a **permanent** rejection (4xx except 408/429 — the server
  deterministically refuses this payload) is given up after a single attempt instead of burning the
  full retry budget the way a transient 5xx/timeout does. 429 is deliberately left transient — no
  `Retry-After` parsing (client-side rate-limit politeness stays out of scope, §10); the breaker
  provides the natural hold. A permanent give-up still calls `RecordFailure()` — deliberate: the
  common permanent case is global (bad key/endpoint → every batch 4xxes), where opening the breaker
  beats draining the whole backlog into the DLQ; the cost is that a rare per-payload 413 also counts
  toward the threshold (bounded by the cooldown, and the batch itself is preserved durably either way).

Give-up events are not dropped: they go to an `IDeadLetterSink` for inspection/replay, and the
`TrackingMetrics` counters (enqueued/sent/dropped/retried/givenUp/deadLettered) make the whole
pipeline observable. The DLQ is **durable but terminal**: persistence snapshots write it to a
sibling file (`tracking-deadletter.json`) reloaded into the DLQ next launch — a restart no longer
silently discards give-up events, yet they are never auto-retried (re-queuing them would quietly
change "give up" into "retry forever across sessions"; replay stays an explicit host decision).
Custom `IDeadLetterSink` implementations must be thread-safe, synchronous, and non-reentrant into
tracker lifecycle/persistence APIs because their mutation participates in the opt-out commit boundary.
The batch delivered to `ITransport`, `ITrackingObserver`, and `IDeadLetterSink` is a
`ReadOnlyCollection` over a private SDK copy, not the mutable retry list typed as `IReadOnlyList`.
This closes the cast-back escape hatch: a custom seam cannot clear or reorder the batch between retry,
acknowledgement, and terminal bookkeeping.

## 7. Privacy

Runtime `SetEnabled(false)` is one serialized lifecycle transition: it closes admission, increments a
lifecycle generation, pauses delivery **before** cancellation, detaches the registered active batch,
resolves queued/active awaiters `false`, and independently clears the live queue, in-memory dead-letter
queue, main store, and durable dead-letter store. Dequeue/register observes the pause under the same
active-batch gate, so no new batch crosses the erase boundary. Event builds capture the generation and
must present the same value at enqueue; work that started before the transition cannot reappear after
the purge. The terminal DLQ mutation shares a separate gate with `CancelInFlight`: opt-out either waits
for an already-started DLQ write and then clears it, or cancellation wins and the write observes the
token and is skipped. Host observer callbacks stay outside internal gates so a callback can safely
re-enter lifecycle or persistence APIs without lock-order deadlock. Re-enable uses the same lifecycle
gate and resumes delivery only after erasure is complete. Opt-out also clears host context properties
that may contain PII. During an already-running Dispose, observer/owner re-entry takes the non-waiting
path: privacy cancellation and delivery pause happen immediately, while the teardown owner performs the
deferred storage/context purge after its final checkpoint.

A throwing storage seam is logged but cannot prevent the remaining stores from being attempted. A failed
main-store, durable-DLQ, or in-memory-DLQ clear sets its own authoritative retry flag. A later checkpoint
retries the in-memory clear, writes an empty durable DLQ even if the custom sink still cannot be
snapshotted, and suppresses loading/merging a prior main snapshot while the main clear is pending.
Privacy erasure therefore outranks the normal retention fallback: stale PII cannot be resurrected by
the very checkpoint meant to retry the wipe. Direct `Purge()` uses the same generation and delivery
fence but preserves the tracker's enabled state and host context; it resumes delivery after the erase
when appropriate.

Startup `TrackingConfig.Enabled = false` is deliberately different from a runtime opt-out: construction
pauses delivery before persisted data is reloaded, then **holds** that backlog without sending or
deleting it. `SetEnabled(true)` releases the hold. This lets a host start dormant while it resolves
consent without interpreting startup configuration as a fresh deletion request.

## 8. Initialization: one command, a required `userId`, three destinations

The DI constructor (`new TrackingSystem(config, …)`) stays the testing seam, but the *intended* entry point is
`Tracker.Init`, which makes the two things a caller always decides explicit: **who** the events belong to
and **where** they go. `userId` is a required first argument — blank/null throws `ArgumentException` (a
setup-time error, distinct from the hot-path error-isolation rule). The destination is chosen one of three
ways, distinguished by overload: nothing (default endpoint, simulated), a `ServerEnvironment` enum value
(named server → URL via `TrackingConfig.EndpointFor`), or a custom endpoint string. `FakeServer`/`FakeServerChaos`
map to the offline fake (simulated, no network — the `*Chaos` twin injects ~20% transient failures to exercise
the reliability paths); `HttpTestServer`/`HttpTestServerChaos` and custom endpoints use the
real HTTP transport — so "pick a real server" actually talks to it, while the default path stays network-free.
`userId` is stamped on ordinary named events (alongside `sessionId`) and round-trips through the serializer, so
it reaches both the durable store and the wire.

Picking a **real** server implies a network, so `Init` enforces it: when the device is offline,
`TrackingSystem.Init(...)` against any live server (or custom endpoint) returns `null` and the `Tracker`
facade stays uninitialized rather than spinning up a worker that can't deliver — the caller retries once
connectivity returns. This is deliberately *not* applied to the simulated `FakeServer*` path: there, offline
is the normal case the queue + durable store + hold-while-offline machinery exists to handle, so it always
proceeds. The gate keys on the resolved `TransportMode` (`IsBlockedOffline`), not on the enum, so the custom
`Init(userId, endpoint)` overload is covered too. Reachability is `Application.internetReachability`, which
reports interface state, not a true-internet probe — see `KnowledgeBase/Documentation/WARNINGS.md`.

For callers who need a **real** check (not just interface state), `Tracker.InitAsync(...)` confirms the
**target tracking server** is reachable before bringing the pipeline up — because internet can be up while
the destination is down, in which case events would never arrive. The check (`IConnectivityProbe` /
`HttpConnectivityProbe`) is two-stage: (1) interface fast-fail via `internetReachability` ("no internet"),
then (2) a HEAD ping to the resolved endpoint. Reachability means **the server returned any HTTP response** —
notably a 405, which is exactly what `track.php` replies to a non-POST; that still proves DNS + TCP + host
are alive. Only a transport error/timeout is "server not responding". (A transient 5xx counts as reachable
on purpose: the delivery retry / circuit-breaker is the right place to absorb those, not the init gate.) It's
built on `HttpClient` rather than `UnityWebRequest` (consistent with the transport, thread-agnostic), and the
probe is `Task`-based rather than a coroutine — with one deliberate twist: the post-probe init does **not**
`ConfigureAwait(false)`, so it resumes on the Unity main thread to build the `UnityConnectivity` snapshot and
the lifecycle `GameObject` (both main-thread-only). A throwing/misbehaving probe resolves `false` (error
isolation) rather than escaping into caller code.

`Tracker.InitWhenOnline(...)` builds on that probe for an **offline-first cold start to a real HTTP server**:
instead of refusing (sync `Init`) or probing once (`InitAsync`), it brings the tracker up **immediately** behind
a `DeferredConnectivity` gate — events buffer in the normal queue while the gate reports offline — and probes
the server in the background. On reachability the gate is **released** (handing off to the real
`UnityConnectivity` for future outages) and the buffer is flushed; if the server never answers within the
timeout, the buffer is **persisted** to the durable store (at-least-once — a future online session reloads and
delivers it; awaiters still resolve `false` for "not delivered in this session") and the tracker is torn down
atomically (the facade detaches exactly the tracker it validated, under the gate, so a racing `Init`/`Dispose`
can never have its fresh tracker destroyed by a stale give-up). This reuses the whole hold-while-offline
machinery rather than adding a parallel path — the gate is just an `IConnectivity` that starts offline. It is
fire-and-forget (`void`) so a one-line startup call needs no `await`, and it bounds the wait by a **wall-clock
deadline** on the injected `IClock` (tests advance a `FakeClock` through a `ClockAdvancingDelayer`), so slow
probes count against the budget instead of stretching it. `Timeout.InfiniteTimeSpan` buffers forever; a
zero/negative timeout means "one probe, then give up" (never an accidental wait-forever); cancellation flows
through a `CancellationToken` (and `Dispose`), and the flush resumes on the Unity main thread. A later
`Init`/`InitWhenOnline` **supersedes** a still-pending wait: the pending tracker's buffer is persisted, it is
torn down, and the new call proceeds — only a tracker whose probe already succeeded warns "called twice".

`Init` is also the **production entry point**, so it wires the real Unity-backed seams — durable
persistence (`FileEventStore`) and connectivity-awareness (`UnityConnectivity`) — on by default; the DI
constructor deliberately defaults those to the bare Null/always-online seams so tests stay deterministic.
A one-line `Tracker.Init("user-123")` therefore gets the full pipeline, not a stripped one.

## 8a. The static `Tracker` facade over `TrackingSystem`

Game code wants `Tracker.SendEvent(...)`, not an instance to hold and thread through every caller — so
the public entry point is a **static facade**. But a global mustn't cost the thing this SDK is built on:
the DI seams. So `Tracker` is a *thin wrapper*, never a replacement. The concrete pipeline is
`TrackingSystem` (the old `Tracker`, renamed): still public, still constructed with every seam injected,
still the testing surface and the way to run multiple trackers. `Tracker` just holds one configured
`TrackingSystem` behind `Init(...)` and forwards.

The global pulls in the usual static-state hazards; each is closed deliberately:
- **Call before `Init`** no-ops safely (returns `false` / a completed `Task`, never throws, never hangs) and warns once.
- **Double `Init`** is ignored (the first tracker is kept) — except a still-buffering `InitWhenOnline` wait, which a later `Init` supersedes (§8); reconfiguring a live tracker is an explicit `Dispose()` then `Init()`.
- **Lifecycle** is auto-wired by the production `Init` overloads (persist on background/quit, dispose on quit), so game code drops the manual `TrackingLifecycle.Attach` + `OnDestroy`.
- **Domain-reload-off** play sessions reset the statics via `[RuntimeInitializeOnLoadMethod]`, disposing any leftover so the previous run's worker/`HttpClient` don't leak — the same `Dispose()` keeps EditMode tests isolated.

Full reference: [`KnowledgeBase/Documentation/STATIC_FACADE.md`](STATIC_FACADE.md).

## 9. Why `HttpClient` for the real transport

The dispatcher runs on a background thread; `UnityWebRequest` is main-thread-only, so it can't be
driven from there without marshalling. `HttpClient` is thread-safe and thread-agnostic, so the real
`HttpTransport` works directly from the worker — and it's unit-testable by injecting a fake
`HttpMessageHandler` (no live network). The one platform where this doesn't hold is **WebGL** (no
socket stack): see §11 for the `UnityWebRequest`-based transport that platform requires.
`TrackingConfig.HttpTimeout` is enforced with one linked cancellation budget across both the
header request and the bounded acknowledgement-body read; a server cannot evade it by sending `2xx`
headers and then stalling the body.

## 10. Deliberately out of scope

Full request-level cryptographic signing/auth (HMAC request signing, OAuth token rotation — see §14
for the narrow static-header case that **is** now in scope), server-side rate limiting, and a real
backend datastore. Each is a known production concern; none is core to the pipeline this SDK sets
out to demonstrate. Two former entries have since been narrowed: gzip compression shipped as the
opt-in `UseGzipCompression` (§15), and built-in PII scrubbing remains out of scope while the
`IEventEnricher` seam (§15) now lets the host implement its own.

## 11. WebGL transport

Section 9 already anticipated the gap: WebGL has no socket stack for `HttpClient`; its only HTTP path
is main-thread/engine-affinity-restricted `UnityWebRequest`. Production therefore runs the **whole**
dispatcher cooperatively from `MainThreadDispatcher.Update()` rather than starting a worker that could
never execute in WebGL's threadless runtime. `WebGlHttpTransport` keeps two test seams:
`IWebRequestSender` wraps the actual POST and forwards `TrackingConfig.HttpTimeout` to
`UnityWebRequest.timeout`; `IMainThreadPoster` schedules the send on the Unity frame loop and lets tests
execute it synchronously without an engine frame. The production `MainThreadDispatcher` is a hidden
singleton (`DontDestroyOnLoad` in play mode) that owns both the posted-action queue and the per-frame
dispatcher ticker. It is resolved eagerly during `Init`, never lazily from a send continuation.

WebGL also has **no threads and no timers**: `Task.Run` work items never execute and `Task.Delay` never
fires, so the standard worker loop cannot run there at all. On WebGL the dispatcher therefore runs in
**cooperative mode** (`EventDispatcher(cooperative: true)`): `Start()` arms no worker task; instead
`MainThreadDispatcher` ticks `EventDispatcher.TickFromMainThread()` once per frame, which pumps due
batches, and retry backoff waits on a `FrameDelayer` (an `IDelayer` completed from the same frame tick
against the injected `IClock`) instead of `Task.Delay`. Every await on the cooperative path is
**context-preserving** (`ConfigureAwait(m_cooperative)` in the shared dispatcher code; no
`ConfigureAwait(false)` in `WebGlHttpTransport.WorkAsync`): on WebGL, the `UnitySynchronizationContext` that
Unity itself pumps each frame is the only scheduler that ever runs a continuation — a
`ConfigureAwait(false)` continuation would queue to the nonexistent ThreadPool and never resume. The
completion `TaskCompletionSource`s along this path deliberately omit `RunContinuationsAsynchronously`
for the same reason. `CooperativeDispatchTests`/`FrameDelayerTests` pin the mode's behavior with the
DI seams; a real WebGL player build verified the same path end to end on 2026-07-25 — manually, not in the
automated gate (`WARNINGS.md` #7).

Platform selection lives as a compile-time `#if UNITY_WEBGL && !UNITY_EDITOR` split inside
`TrackingSystem.CreateDefaultTransport`, not a new `TransportMode` value: `TransportMode.Http`
describes *intent* ("real HTTP delivery"), and which concrete class satisfies that intent on a given
platform is a build detail resolved at that one call site — the same way the rest of the SDK prefers a
DI seam over `#if`, except here the decision is "which default to construct," which a constructor
parameter can't express before the object exists. Advanced users are unaffected either way: passing an
explicit `transport:` to the `TrackingSystem` constructor always wins over the platform default,
regardless of target.

## 12. Encryption at rest (decorator over `IRawEventStore`)

`IEventStore` operates on typed `TrackingEvent`s, not bytes, so there was no seam to wrap for
encryption — a decorator needs the exact serialized bytes about to hit disk, not the events. `IRawEventStore
: IEventStore` adds that seam with two members, `SaveRaw(string)` / `TryLoadRaw(out string)` (the
`TryGet`+`out` house shape — no null sentinel), sitting *below* `EventSerializer` rather than replacing
it: `FileEventStore.Save` is now a thin `SaveRaw(EventSerializer.ToJson(events))`, and `Load` parses via
`EventSerializer.TryFromJson` — which also reports *whether the payload parsed at all*, so an unreadable
backlog (corrupt, or written encrypted while the key is now unset) is logged instead of silently treated
as empty. The atomic-write machinery (temp file + `File.Replace`/`Move`, the `m_gate` lock) moved into
`SaveRaw` unchanged — a behavior-preserving refactor, not a rewrite.

`EncryptingEventStore : IEventStore` wraps an `IRawEventStore` the same way `LevelFilteringTrackingLogger`
wraps an `ITrackingLogger`: a decorator constructed with
`(inner, ...)`, forwarding every call after transforming the payload. `Save` serializes then encrypts
before calling `m_inner.SaveRaw`; `Load` calls `m_inner.TryLoadRaw`, decrypts, then deserializes. When the
payload does **not** decrypt, `Load` first tries it as plaintext JSON: a backlog persisted *before*
encryption was enabled (an app update turning the key on) is **migrated** — loaded, then re-persisted
encrypted on the next save — instead of being discarded as corrupt; only a genuinely undecryptable
payload (wrong key / tampered) is dropped, and that drop is always logged (never silent data loss).
`TrackingSystem`'s constructor wires it automatically via the internal `WrapWithEncryptionIfConfigured`
helper (next to `CreateDefaultTransport`): if `TrackingConfig.EncryptionKey` is set and the resolved
store implements `IRawEventStore`, it gets wrapped; if the key is set but the store doesn't support raw
access (a custom `IEventStore` that isn't also `IRawEventStore`), the SDK logs a warning and leaves the
store unwrapped rather than silently dropping durability or throwing.

**Crypto scheme:** AES-256-CBC encrypt, then HMAC-SHA256 over `IV || ciphertext` (encrypt-then-MAC).
`AesGcm` was deliberately avoided — its availability under IL2CPP is inconsistent across Unity versions
and platforms, while CBC + HMAC is universally available via plain `System.Security.Cryptography`.
Key derivation runs PBKDF2 (`Rfc2898DeriveBytes`, SHA-256, 10,000 iterations) **once**, over a single
**fixed** salt (`MASTER_KEY_SALT`), producing a 32-byte master key; the AES and HMAC subkeys are then
HKDF-expand-style HMACs of that master over two label constants — halving the fixed startup cost a
second full PBKDF2 run would add (PBKDF2's price scales with every derived block). A random salt would
need its own persisted storage to be reproducible across app launches, which is real added complexity
for no real security gain: the key itself already ships inside the same binary the salt would sit next
to, so a fixed salt costs nothing an attacker with binary access didn't already have.
The raw payload format is `Base64(IV[16] || ciphertext || HMAC[32])` — one clear, documented binary
layout (see the class's XML doc) so `Load` can parse it back deterministically. On `Load`, the HMAC is
verified **before** any AES decryption is attempted, using a constant-time comparison
(`CryptographicOperations.FixedTimeEquals`) — this rejects a wrong key or tampered/corrupted ciphertext
fast, without needing to catch a padding-oracle-style AES exception, and (matching the existing
corrupt-file contract) never throws: it logs at `TrackingLogLevel.Error` and returns
`Array.Empty<TrackingEvent>()`, exactly like a corrupt `FileEventStore` file today. This preserves the
"corrupt/missing backlog = empty, never a hang or a crash" contract `TrackingSystem`'s reload-on-init
depends on.

**Honest caveat, restated:** this is a compliance-checkbox feature, not real protection. The key ships
in the same app binary as the backlog file it protects, so a determined attacker who can extract the
binary can extract the key and decrypt the backlog offline. It raises the bar against casual on-disk
inspection (a support engineer poking through a device backup, an anti-cheat tool grepping save data)
but does nothing against reverse engineering. `TrackingConfig.EncryptionKey` defaults to `null`
(disabled) so this is opt-in only — it is never on by accident.

## 13. Editor tooling (optional settings-asset convenience layer)

`TrackingSdkSettings` is a **convenience layer only, never a required dependency** — the DI/static-facade
architecture from §8/§8a is unchanged. `TrackingConfig` stays the actual source of truth for advanced
tuning (batch size, retry counts, timeouts, circuit-breaker thresholds, …); the settings asset exists so a
non-technical integrator can configure the handful of knobs they actually care about from the Inspector
instead of writing code, then call `Tracker.InitFromSettings()`. `Tracker.Init(userId, ...)` and direct
`TrackingConfig`/`TrackingSystem` construction remain fully supported and untouched.

The field set is deliberately narrow — `DefaultUserId` / `DefaultServer` / `CustomEndpoint` /
`MinLogLevel` / `ApiKey` / `EncryptionKey` — because those are the fields a setup-wizard user would
plausibly want to set once per project. Everything else on `TrackingConfig` (queue capacity, batch size,
flush interval, retry/backoff bounds, circuit-breaker tuning, dead-letter capacity) stays code-only: those
are tuning decisions made by whoever wires up `TrackingSystem`, not a one-time project setting.

`TrackingSdkSettings` itself lives in `Runtime/` (not `Editor/`) because `ScriptableObject` +
`Resources.Load` are runtime-safe Unity APIs that must also work in a real build, not just the Editor —
only the Inspector/wizard tooling around it is Editor-only. That tooling lives in a new
`Editor/DmytroUdovychenko.Tracking.Editor.asmdef` assembly (siblings: `Runtime/`, `Tests/Editor/`),
referencing the main `DmytroUdovychenko.Tracking` assembly and restricted to `includePlatforms: ["Editor"]`
so none of it ships in a player build. Unlike the Tests asmdef, it carries no `defineConstraints` — Editor
tooling should always be available in-editor, not gated behind a test-runner define. It holds
`TrackingSdkSettingsEditor` (a `CustomEditor` grouping the fields into Identity/Server/Diagnostics/Security
sections) and `TrackingSdkSetupWizard` (a `Window > Tracking SDK > Setup Wizard` `EditorWindow` that
finds-or-creates the asset under `Assets/Resources/`). Neither has unit tests: both are GUI-only field
layout and `AssetDatabase` calls with no complex logic, and there is no low-effort deterministic way to
drive `OnInspectorGUI`/`OnGUI` from an EditMode NUnit test — a deliberate scope choice, not a gap.

## 14. Project auth/token (partial reversal of "request auth/signing" from deliberately out of scope)

§10 lists "request auth/signing" as deliberately out of scope — and it still is, in the sense that
matters: there is no per-request cryptographic signing, no HMAC over the request body, no OAuth-style
bearer token with rotation/refresh/expiry. This section adds something much narrower: a **static,
long-lived, per-app credential**, the same shape as Mixpanel's project token or Segment's write key —
a value the app ships with (or is configured with once) and sends unchanged on every request, purely so
a receiver can attribute traffic to a project/tenant. It is an identifier, not an authentication proof.

`TrackingConfig.ApiKey` (default `string.Empty`) is sent as the `X-Project-Token` header
(`TrackingConfig.API_KEY_HEADER_NAME`) on every batch POST — chosen over `Authorization: Bearer` because
`Bearer` connotes a short-lived OAuth-style token, which this deliberately is not; a custom header name
avoids that implication and matches how Mixpanel/Segment-shaped SDKs typically pass a project token.
Empty (the default) adds no header at all, so every existing flow — every current test, every documented
example — is unaffected; this is additive, not a breaking change to the wire format.

**Where it's wired:** `HttpTransport` takes an optional trailing `apiKey` constructor parameter,
validates it **once** in the constructor (against a throwaway `HttpRequestMessage`, so a malformed key
logs a single warning instead of failing every send), and attaches it **per request** on
`HttpRequestMessage.Headers` — never on `DefaultRequestHeaders`, and not on `StringContent.Headers`
(that collection is for content-metadata headers like `Content-Type`). Per-request matters because the
injectable `HttpClient` is caller-owned shared state: mutating its `DefaultRequestHeaders` would leak
the credential onto the caller's unrelated requests and stack duplicate values when two transports share
one client. `WebGlHttpTransport` already had a `headers` dictionary
parameter from the WebGL pass (§11); `TrackingSystem.CreateDefaultTransport` now builds that dictionary
via a small `BuildAuthHeaders(TrackingConfig)` helper (`null` when `ApiKey` is unset, so
`IWebRequestSender` implementations see "no headers" rather than an empty dictionary) and passes it
through. Both transports' existing ownership/testability seams (the injectable `HttpClient` for
`HttpTransport`, the injectable `IWebRequestSender` for `WebGlHttpTransport`) are untouched.

**Threading it through `Init`:** every `Tracker`/`TrackingSystem` `Init`/`InitAsync`/`InitWhenOnline`
overload — public and the internal probe-injecting cores, plus `StartBufferingInit`'s inline
`TrackingConfig` construction — gained a trailing `apiKey = null` parameter, placed after the existing
trailing `minLogLevel` parameter to match this SDK's established convention of growing the parameter
list from the end rather than inserting in the middle (source-compatible with existing call sites).
`TrackingSystem.CreateConfigured` accepts and threads the same parameter into the `TrackingConfig` it
builds, normalizing `null` to `string.Empty` at that single point (matching `TrackingConfig.ApiKey`'s own
default) so downstream code never has to null-check it. `Tracker.InitFromSettings` now also passes
`settings.ApiKey` through — closing the gap `WARNINGS.md` had tracked since the editor-tooling pass
(the settings asset already exposed the field; no `Init` parameter existed yet to receive it).

**`EncryptionKey` follows the same route:** every `Tracker`/`TrackingSystem` `Init`/`InitAsync`/
`InitWhenOnline` overload carries a trailing `encryptionKey = null` parameter (after `apiKey`), threaded
into the `TrackingConfig` by the shared factory; `Tracker.InitFromSettings` passes
`settings.EncryptionKey` through, so the settings-asset field actually encrypts the backlog instead of
being inert. The plaintext-migration path in §12 makes enabling it on an existing install safe.

## 15. Feature pass: API-gap closure (context properties, nested payloads, TTL, hooks, GDPR, gzip)

A competitive review against Amplitude/Mixpanel/GameAnalytics surfaced a set of public-API gaps; each
was closed with a deliberately narrow design. The non-obvious calls:

**Context ("super") properties — event wins, values are normalized once.** `SetContextProperty`
coerces the input synchronously to an immutable primitive/string, so later mutation of a caller-owned
nested value cannot change the registered property. Stamping copies dictionary structure; the final
post-enricher coercion and `TrackingEvent` read-only wrapper prevent cross-event mutation. Collisions
resolve to the event-specific key — context is a default, never an override. `SetEnabled(false)` clears
context properties along with the purge: opt-out means "delete my data", and tier/cohort values are
user data. Coercion may run outside the lifecycle lock, so `SetContextProperty` captures the current
generation first and commits only if it is still current; a concurrent purge therefore cannot be
followed by a late pre-purge context write.

**`SetUserId` is a lifecycle-serialized identity swap, not a pipeline restart.** It runs under the same
gate as deletion identity capture, so a login/logout cannot change the identity halfway through
`RequestDataDeletionAsync`. Events are still stamped at creation: buffered events keep the old id and
new events get the new one; at-least-once and idempotency are untouched. Privacy mode is checked *after*
the swap, so anonymous stays anonymous across a login. A call after disposal returns `false`.

**Nested payloads are coerced to one JSON *string* at enqueue — the old `"j"` wire type is retired.**
Since the API rework, payload values are coerced to a primitive whitelist *before* the event is built
(see §16), so a materialized nested map/list becomes a JSON string (type `s`) on the caller's thread via
the depth-capped, zero-dependency `PayloadJson` codec; the serializer no longer carries a distinct nested
type. Deliberate tradeoffs: the nested JSON is escaped a second time inside the batch JSON (CPU + wire
size), and nested data loses server-side queryability (an opaque string column). A **lazy `IEnumerable`**
is rejected outright — its first traversal could block and cannot be safely interrupted on the caller's
thread; only Count-bearing, already-materialized collections are traversed.

**Strictly versioned envelope.** Batches carry `{"version":2, ...}` (`EventSerializer.FORMAT_VERSION`)
on the wire and on disk, and the reader is now **strict in both directions**: a payload whose version
isn't the expected one is rejected wholesale (treated as no backlog, logged) rather than half-parsed, so
a v0/v1 dev-era file is discarded cleanly instead of loading with a phantom empty name. Within a v2 batch,
each malformed event is skipped and counted — invalid identity/type/timestamp/name, missing payload,
duplicate/empty keys, unknown wire tags, or values that do not parse according to their declared tag.
Name validation uses the protocol cap 128, never the tightened config value, so tightening configuration
later does not destroy previously persisted valid events.

**`EventTtl` filters at reload only.** The TTL is enforced where staleness accumulates — the
persisted backlog surviving across sessions. An event that ages past the TTL *mid-session* (long
offline stretch without a restart) still delivers; enforcing TTL at send time would put a clock
comparison on every dispatch for a case the reload filter already bounds at the next launch.
Discards are logged and counted as `Dropped`.

**Enricher/filter seams: enrichers fail closed (skipped), filters fail open (event kept).** A broken
enricher only loses its own annotation; a broken filter silently *dropping* data would be the worst
failure mode for a telemetry SDK, so a throwing filter keeps the event. Filters run *after* event
construction (they see the final enriched event) and *before* the queue (a filtered event never
counts as enqueued; its `SendEventAsync` task resolves `false`, and it lands in the `Filtered`
metric, not `Dropped` — sampling is intent, overflow is failure). Sampling is keyed by event **name**.

**`RequestDataDeletionAsync` purges first, then enqueues the signal.** The reverse order would
upload the very data being erased. The signal is built directly (not via `CreateEvent`): it must
carry the **real** userId even in privacy mode (a server can't scrub `anonymous`), and it bypasses
context merge, enrichers, and filters — a consent filter must not be able to eat the deletion
signal. Capturing the identity, purging event stores, clearing context properties, constructing,
enqueueing, and persisting the signal are one `m_lifecycleGate` transition, so an ordinary
`SendEvent*` call cannot race into the deletion checkpoint or inherit context from before the erase.
The transition increments the lifecycle generation, and any ordinary event whose build started earlier
is rejected at its final enqueue check.
The main-store save attempt completes before the dispatcher is signalled. With the default durable
store and a successful save, the request survives restart and even an immediate hard kill after the API
returns; save failures are logged and live-session delivery still proceeds. `SetEnabled(false)` first
would purge the queued signal itself, which is why the docs say "call while enabled, disable after the
task completes".

**Gzip is `HttpTransport`-only.** Compressing the WebGL path would require adding a byte-body
overload to the public `IWebRequestSender` seam — a breaking change to a shipped interface for the
platform where payloads are smallest. Opt-in (`UseGzipCompression`), `Content-Encoding: gzip`,
compression failure degrades to a plain body for that send (never a lost batch).

**Structured logging via a default interface method.** `ITrackingLogger` gained a
context-carrying overload with a DIM body forwarding to the plain overload (Unity 2021.2+ supports
DIM) — the only way to extend a shipped public interface without breaking every host implementation.
`LevelFilteringTrackingLogger` forwards the context through; `UnityTrackingLogger` renders it as
`(key=value, …)`.

**`BatchSender` extraction is behavior-preserving by construction.** The per-batch retry state
machine (attempt loop, backoff, breaker bookkeeping, dead-letter, awaiter completion) moved
verbatim from `EventDispatcher` into `BatchSender`; the dispatcher keeps everything sequencing-
related (queue, wake signal, send gate, active-batch registry, cooperative tick). The cut line is
exactly the old `SendBatchCoreAsync` boundary, so the existing dispatcher test suite pins the
behavior. The new `ITrackingObserver` callbacks live in `BatchSender` — that's where every outcome
is decided.

**`TrackerState` instead of a full `InitializationOrchestrator`.** The facade's init orchestration
(supersede, buffering probe loop, give-up teardown) is fused to its static state (`s_gate`,
`s_instance`, `s_bufferingInstance`) on purpose — the atomicity fixes of earlier passes live in that
fusion. Extracting an orchestrator class would mean exposing those statics through internal hooks:
more coupling surface, no semantic gain. The actual pain — "transitions recoverable only by reading
the code" — is solved by the explicit `TrackerState` enum, the derived `Tracker.State` property, and
`PrepareForInitLocked` dispatching on it.

## 16. UGS-inspired API rework: name-first surface, payload coercion, per-event acknowledgement

The public surface is exactly four `SendEvent` / `SendEventAsync` overloads (name-only and
name-plus-parameters). Three decisions drive the design:

**Event name is a first-class, validated wire field.** `EventNamePolicy` is the single protocol contract
(mirrored by the receiver): trim (the trimmed form is canonical), non-empty, and at most 128 UTF-8 bytes.
A violation **rejects** the event with an Error — never a silent truncation, which would mint phantom
event names. The config cap `MaxEventNameUtf8Bytes` is clamped `1..128`: a host can tighten, never exceed,
the protocol cap.

**Payload values are coerced to a primitive whitelist at enqueue, never garbage on the wire.**
`PayloadCoercion.TryCoerce` runs on the caller's thread at three choke points (raw parameters,
`SetContextProperty`, and a final post-enricher pass) and produces only `string`/`bool`/`int`/`long`/
`float`/`double` — with widenings, invariant-string conversions (`decimal`/`DateTime`/enum), and
materialized-nested→JSON-string. A lazy `IEnumerable`, a null value, an empty key, a throwing `ToString`,
or an over-cap value is **dropped** with a Warning; the event still sends (a name-only event is valid).
An event over `MaxParametersPerEvent` or the approximate `MaxLogicalPayloadUtf8Bytes` budget is
**rejected** — a partial "first N" payload would depend on nondeterministic dictionary order, which is
worse than rejection. The limits are an immutable `PayloadLimits` struct built once from the config (no
static limit state), so multiple trackers with different configs coexist and coercion is thread-safe by
construction. `TrackingEvent`'s constructor copies and read-only-wraps the payload dictionary on
**every** path; the send pipeline's coercion makes its values immutable before construction, so a
reference retained by an enricher cannot mutate a queued event.

**Per-event acknowledgement makes `SendEventAsync` truthful about acceptance, not just HTTP delivery.**
`ITransport.SendAsync` returns a `TransportSendOutcome` (classification + optional parsed
`ServerAcknowledgement`); `HttpTransport`/`WebGlHttpTransport` parse the receiver's versioned report.
`BatchSender` applies one exhaustive consistency predicate (`ServerAcknowledgementValidator`) and drives
per-event completion: accepted → `true`, `rejectedIndices` → `false` (counted under `RejectedByServer`,
**not** dead-lettered — unchanged replay of a semantically invalid event is pointless). The diagnostic
receiver separately reports `quarantineStored`: `false` means at least one invalid-event diagnostic
write failed; `ServerAcknowledgement.HasQuarantineStatus` distinguishes an explicit receiver status
from legacy/custom reports, while `QuarantineStored` stays legacy-safe (`true` when the field is absent).
For a trustworthy explicit `false`, `BatchSender` increments `QuarantineIncompleteBatches` once for
the report, emits one Warning, and calls `OnRejectedEventsQuarantineIncomplete` with **all** rejected
candidates because the response does not identify the failed subset. It does not make those invalid
events accepted, retryable, or dead-letter eligible. A missing/legacy report (`reportVersion 0`) is
plain success; an **inconsistent** report cannot be trusted,
so the whole batch completes `false` and
increments `AckProtocolErrors` — "true only when certainly accepted." A malformed, unreadable, or
oversized non-empty acknowledgement is treated as the same protocol violation, never silently reduced
to legacy success. An ack violation stays `Delivered`
at the HTTP level (no retry — re-sending would duplicate the events the server *did* accept — no
circuit-breaker impact, no dead-letter). Correlation is by **batch index**, not id, so a broken/duplicate
id still correlates; `rejectedIndices` is always complete (it drives completion), while the `errors` array
is capped as human diagnostics only. `OnEventsRejectedByServer` is a C# default-interface method so
existing observers keep compiling; `SafeTrackingObserver` explicitly forwards it (with error isolation),
or the call would bind to the empty default and never reach the host.

**Receiver storage is private by construction.** `track.php` defaults outside the document root,
rejects symlink directory/file/state paths, applies and verifies exact `0700` directory / `0600` file
modes, and checks PHP-process ownership where the platform exposes an effective owner id. A configured
`TRACKING_LOG_DIR` must satisfy the same checks. This is intentionally not an in-place migration:
legacy `Documentation~/track.log` and `Documentation~/track-invalid.log` files from older receiver
copies are ignored and must be moved or deleted explicitly so they are not left web-accessible.

Ships as **1.0.0** — nothing was released before, so there is no deprecation or legacy-compat surface.

---

## 17. A null payload value is a poisoned event, not a missing field

**Decision:** a `null` payload value means *this event is broken*. It is failed **loudly** and never
reaches the backend. It is deliberately **not** repaired by dropping the offending key.

The rationale is server-side data integrity: a partially-null event would corrupt the dataset, so the
protocol makes such an event undeliverable rather than letting a half-event through. The mechanism is
three coordinated omissions:

1. `EventSerializer.Encode` marks a null value with wire type `t = "n"`.
2. `EventSerializer.TryDecode` has **no** `case "n"`, so `Read` discards the **whole event** and counts it
   in `SkippedInvalidCount`; `FileEventStore.Load` / `EncryptingEventStore.Load` log a Warning, so the
   loss is reported rather than silent.
3. `track.php`'s `VALID_PAYLOAD_TYPES` (`s`/`b`/`i`/`l`/`f`/`d`) **excludes** `n`, so the receiver puts the
   event in `rejectedIndices`, quarantines it, and `SendEventAsync` resolves `false`.

**All three omissions are load-bearing.** Do not "clean up" the `case null:` branch, do not add
`case "n"` to `TryDecode`, and do not add `n` to the receiver whitelist — each of those would convert a
loud rejection into either a silent data change or a corrupted row. Pinned by
`PersistedFormatTests.NullPoisonMarker_FailsTheWholeEvent_WhileBatchMatesLoad` and
`NullPayloadValue_EncodesAsThePoisonMarker`, plus
`ProtocolContractTests.PayloadTypeWhitelist_DeliberatelyExcludesTheNullPoisonMarker`.

**Reachability.** Unreachable through `SendEvent` / `SendEventAsync`: all three coercion choke points
(`PayloadCoercion.TryCoerce`, `case null: return false`) drop null entries before an event is built. The
only entry point that can produce one is the **public `TrackingEvent` constructor**, which a host may call
directly (see also the mutable-value boundary in WARNINGS #23).

**Open question — the two entry points disagree.** Through `SendEvent` a null value **drops just that
key** and the event still ships; through the public constructor the **whole event** is treated as broken.
If "null = broken event" is the primary rule, `PayloadCoercion` arguably ought to reject the event too
rather than the entry. That would be a public behaviour change (today's per-key drop is documented and
tested), so it is recorded here as a deliberate open question rather than changed in passing.

---

## 18. Accepted residual behaviours at the lifecycle boundaries

These four are **not defects** — each is the deliberate, bounded residue of a boundary that cannot be made
perfectly atomic. They previously lived as multi-paragraph rows in
[WARNINGS.md](WARNINGS.md), which made that list unreadable; the rationale belongs here, and WARNINGS now
carries a one-line pointer for each.

### 18.1 Privacy opt-out vs. an in-flight batch (`SetEnabled(false)` / `Purge()`)

Opt-out pauses delivery **before** cancellation/dequeue, detaches the active registration, advances the
lifecycle generation, rejects stale pre-opt-out builds, and resolves queued and active awaiters `false`.
Direct `Purge()` uses the same fence, so detached active work cannot reappear in a later checkpoint. The
terminal DLQ mutation shares a gate with cancellation: either opt-out waits and clears an already-started
write, or cancellation wins and the write is skipped.

Host observer callbacks deliberately run **outside** internal locks so they may re-enter the tracker;
observer/`Dispose`-owner re-entry establishes the independent privacy pause immediately and defers the
clear rather than waiting on itself.

**Residual:** a callback racing the boundary may still start or finish after opt-out returns; a request the
server already accepted cannot be recalled; and a custom transport that ignores cancellation may finish
physically after the SDK abandoned it. Failed main / durable-DLQ / in-memory-DLQ clears set authoritative
retry flags that suppress retention fallback, but a hard kill before the retry can still leave stale data
in the failing custom store.

### 18.2 A custom transport that ignores its cancellation token (`Dispose`)

Every transport attempt is raced against cancellation (`BatchSender.SendAttemptAsync`), so a custom
`ITransport` that ignores its token can no longer wedge the worker, the send slot, or a `FlushAsync` caller
past `Dispose` — the send is abandoned (its fault observed) and the worker exits cleanly. An **owned**
`HttpClient` is additionally disposed so the hung request itself aborts.

**Residual:** a fully custom transport's abandoned request keeps running in the background until it
completes on its own. Inherent to cooperative cancellation; no `Task` hangs and nothing leaks.

### 18.3 WebGL cooperative mode disposed mid-request

On WebGL, `Dispose` mid-session can dispose the send gate/CTS while a cooperative pump is suspended
awaiting a `UnityWebRequest`. The resumed continuation absorbs the `ObjectDisposedException`s (send-catch
and gate-release catch), and the awaiters were already failed by `FailRemainingAwaiters`, so nothing hangs.

**Residual:** the in-flight request is stopped only by its own `UnityWebRequest.timeout`. Bounded, logged,
no stranded `Task`s — and at browser-tab close nothing can run anyway.

### 18.4 The two durable stores are not one transaction (`DurabilityCheckpoint.Checkpoint`)

Within a single checkpoint that already observes a main→DLQ transition, `Checkpoint` attempts the DLQ
destination before the independent main source. A failed known destination is merged into the main
fallback; a null/throwing custom snapshot leaves the old durable DLQ untouched and preserves the prior main
plus the new tail; a later main-save failure may leave a de-duplicable copy in both stores. Privacy-clear
retry flags override these retention fallbacks.

**Residual:** a crash *between* a checkpoint that snapshotted a still-in-flight batch (into the **main**
store) and that batch's later dead-lettering makes the next launch reload those events into the **queue**
with a fresh retry budget, not into the DLQ — a narrow, cross-checkpoint exception to the "give-up events
are never auto-retried" rule in §6. The two files are still not a transaction.
