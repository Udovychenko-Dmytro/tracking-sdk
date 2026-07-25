# Changelog

All notable changes to this package are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.0.0] - 2026-07-25

Initial public release of the **Dmytro Udovychenko Tracking SDK**
(`com.dmytroudovychenko.tracking`) — an in-process event-tracking SDK for Unity. The
public surface is a four-overload `SendEvent` / `SendEventAsync` family with a first-class event
**name**; the value is the non-blocking delivery pipeline behind it, enqueue-time payload coercion,
a versioned per-event server-acknowledgement protocol, and the dependency-injection seams that make it
deterministically testable. Ships with a hermetic EditMode test suite (DI fakes + virtualized
behavioral time; no real network, with bounded real-time guards in targeted concurrency/shutdown
coverage) plus opt-in `[Category("Live")]` + `[Explicit]` tests that POST to the deployed receiver.

### Added — public API & core pipeline
- **Public API.** `ITracker` with four overloads — `SendEvent(name)` / `SendEvent(name, parameters)`
  (non-blocking; returns whether the event was accepted) and `SendEventAsync(name)` /
  `SendEventAsync(name, parameters)` (a `Task<bool>` that resolves `true` when the batch is delivered
  **and the server accepted this event**; `false` after retries are exhausted / on eviction / on purge /
  on server rejection). Every event carries a first-class, validated **name** (trimmed, non-empty,
  ≤128 UTF-8 bytes — `EventNamePolicy`).
- **Enqueue-time payload coercion.** Parameter values are coerced to a primitive whitelist
  (`PayloadCoercion`): scalars stay native, small integrals widen, `decimal`/`DateTime`/enum become
  invariant strings, a materialized nested map/list becomes a JSON string, and a lazy `IEnumerable` /
  null / empty-key / over-cap value is dropped (per-event caps on `TrackingConfig`). A name-only event
  is valid; `TrackingEvent` enforces a cast-proof read-only payload copy on every construction path.
- **Per-event acknowledgement.** `ITransport.SendAsync` returns a `TransportSendOutcome`
  (classification + optional parsed `ServerAcknowledgement`); `BatchSender` validates the receiver's
  versioned report (`ServerAcknowledgementValidator`) and completes each event truthfully — accepted →
  `true`, rejected → `false` (`RejectedByServer` metric, not dead-lettered); an inconsistent report
  completes the whole batch `false` (`AckProtocolErrors`). New observer callback `OnEventsRejectedByServer`.
- **Static `Tracker` facade + DI'd `TrackingSystem`.** `Tracker.Init(userId)` holds one configured
  tracker so game code keeps no instance; calls before `Init` no-op safely (never throw, never hang)
  and warn once. Construct `new TrackingSystem(…)` directly for advanced DI, multiple trackers, or
  deterministic tests. Teardown via `Tracker.Dispose()`. The init lifecycle is a queryable
  `Tracker.State` enum (`TrackerState.Uninitialized/Buffering/Live`).
- **Initialization.** `Init(userId)` (default endpoint, simulated), `Init(userId, ServerEnvironment)`
  (named target → URL), and `Init(userId, endpoint)` (custom endpoint, real HTTP). `Init` wires durable
  persistence (`FileEventStore`) and connectivity-awareness (`UnityConnectivity`) by default, so a
  one-line `Tracker.Init("user")` already gets the full pipeline. `InitAsync(…)` adds an async server-reachability
  probe (`IConnectivityProbe` / `HttpConnectivityProbe`): it checks the device, HEAD-pings the target,
  and only initializes if the server answers. `Tracker.InitWhenOnline(…)` is a fire-and-forget,
  offline-first variant — the tracker comes up immediately and buffers events behind a deferred
  connectivity gate while probing in the background; once reachable the gate opens and the buffer
  flushes, and if the server never answers within the deadline the buffer is persisted for a future
  session and the tracker torn down atomically. A later `Init`/`InitWhenOnline` **supersedes** a
  still-pending wait (its buffer carries over via the persisted store).
- **Non-blocking pipeline.** Thread-safe bounded `EventQueue` with a configurable `OverflowPolicy`
  (`DropOldest` default / `RejectNew`) and dropped-count tracking; an `EventDispatcher` delivery loop
  that runs on a background worker on threaded platforms and as a cooperative frame pump on WebGL.
  It batches by size **or** elapsed time while keeping I/O off the caller's hot path. The per-batch
  retry/backoff/dead-letter state machine lives in a dedicated `BatchSender`; the dispatcher sequences
  the queue, wake signal, send gate, and active-batch registry.
- **Transports.** `SimulatedHttpTransport` (default; no network), `HttpTransport` (real `HttpClient`
  POST on threaded platforms), and `WebGlHttpTransport` (`UnityWebRequest` on WebGL), selected by
  `TrackingConfig.TransportMode` plus the build platform. `ITransport.SendAsync` returns a `TransportSendOutcome` whose
  `TransportSendResult` classification (`Delivered` / `TransientFailure` / `PermanentFailure`) drives
  retry/circuit exactly as before: a deterministic 4xx rejection
  (misconfigured key → 401, oversize → 413; 408/429 excluded) skips the remaining retry budget and
  dead-letters after one attempt (`HttpStatusClassifier` maps the status), instead of burning the full
  budget like a transient 500. 429 is classified transient (no `Retry-After` parsing — the circuit
  breaker provides the natural hold).
- **Reliability.** `RetryPolicy` (capped exponential backoff with equal jitter; gives up after
  `MaxRetryAttempts`), a circuit breaker (open after consecutive failures, single half-open probe after
  cooldown; a batch racing an opening breaker gets a single trial attempt, not the full budget),
  connectivity-awareness (hold while offline → flush when back online), and a dead-letter queue
  (`IDeadLetterSink` / `InMemoryDeadLetterQueue`; give-up events preserved, not silently dropped, with a
  warning on capacity eviction).
- **Cancellation / Dispose.** A `CancellationToken` flows through the worker; shutdown drains within
  `TrackingConfig.ShutdownDrainTimeout`, then fails any unresolved awaiters as a backstop and releases
  its sync primitives only once the worker has stopped — a `SendEventAsync` `Task` can never hang on
  shutdown. Each transport attempt is raced against cancellation, so a custom `ITransport` that ignores
  its token cannot hold the send slot (or a `FlushAsync` caller) past `Dispose`. `Dispose` is
  idempotent and persists the undelivered backlog before tearing the pipeline down.

### Added — durable persistence & lifecycle
- **Durable persistence + lifecycle flush.** `FileEventStore` (atomic temp-file writes under
  `persistentDataPath`; missing/corrupt files treated as "no backlog", never throw), reload-on-start,
  and `TrackingLifecycle` which persists on `OnApplicationPause`/`Quit`/focus-loss. At-least-once
  delivery; a stable event `Id` reused on retries lets the server de-duplicate (idempotency).
  `EventSerializer` encodes `object` payloads as type-tagged JSON via Unity's dependency-free
  `JsonUtility`, inside a **strictly versioned batch envelope** (`{"version":2, …}`) — a wrong-version
  payload is rejected wholesale on load (not half-parsed), and within a v2 batch an event record with an
  invalid name is skipped. `FileEventStore` recovers an orphaned temp snapshot left by a crash between
  write and the first rename.
- **In-flight durability.** Lifecycle persistence snapshots the in-flight batch (dequeued into a
  send/retry), not just the queue, so backgrounding the app mid-retry and getting killed no longer
  loses exactly the events having delivery trouble. `Persist`/`Purge` serialize on one gate, and a late
  `Persist` after `Dispose` is a no-op, so a snapshot can never be written back after a GDPR delete
  (resurrecting deleted events) or overwrite the just-persisted backlog with an empty one.
- **Periodic durability checkpoint — `TrackingConfig.PersistInterval` (default 30 s).** The lifecycle
  frame pump persists the backlog on an interval (dirty-checked; skipped while both the pipeline and the
  previous snapshot are empty), bounding hard-kill loss (crash / OOM / power loss — where no pause/quit
  callback fires) to at most that window instead of the whole session. Zero/negative disables it.
- **Durable dead-letter backlog.** Dead-lettered events also persist to a sibling
  `tracking-deadletter.json` (encrypted too when `EncryptionKey` is set) via an optional
  `deadLetterStore` seam; on the next launch they reload **into the DLQ** — still terminal/diagnostic
  (inspect/replay via `Tracker.DeadLetter`), never auto-retried, preserving the give-up semantics.
  `Purge()` clears the durable dead-letter file too.
- **Offline backlog TTL — `TrackingConfig.EventTtl`** (default off). On reload, persisted events older
  than the TTL are discarded (logged + counted as dropped) — delivery becomes "at-least-once within TTL"
  instead of uploading stale analytics days later.
- **`NaN`/`Infinity` payload values round-trip as numbers** (`double.TryParse` cannot read the
  `"R"`-format specials on Mono); non-finite floats degrade to strings only when nesting.

### Added — platform, security & tooling
- **WebGL transport + cooperative (threadless) delivery.** On WebGL builds
  (`#if UNITY_WEBGL && !UNITY_EDITOR`) `TransportMode.Http` selects a `WebGlHttpTransport` that POSTs via
  `UnityWebRequest` (honoring `TrackingConfig.HttpTimeout`), marshaled onto the main thread through an
  `IMainThreadPoster` seam (`MainThreadDispatcher`). Because WebGL has no threads or timers, the whole
  dispatcher runs in a **cooperative mode** there: no worker task — the frame pump ticks
  `EventDispatcher.TickFromMainThread()`, retry backoff waits on a frame-driven `FrameDelayer`, and every
  await preserves the Unity main-thread context. The POST is behind an `IWebRequestSender` seam
  (`UnityWebRequestSender`) so the path is unit-testable without a real request. Selection is automatic
  and transparent.
- **Encryption at rest for the persisted backlog.** An `IRawEventStore : IEventStore` seam exposes the
  raw serialized payload below `EventSerializer`; `EncryptingEventStore` decorates any `IRawEventStore`
  with AES-256-CBC + HMAC-SHA256 (encrypt-then-MAC; PBKDF2 master key, HKDF-style subkey split), keyed
  via `TrackingConfig.EncryptionKey` (opt-in). Enabling the key over a plaintext backlog migrates it
  instead of discarding it; every undecryptable/unreadable-backlog drop is logged, never silent.
  **Honest caveat:** the key ships in the same app binary as the file it encrypts — a compliance
  checkbox, not protection against an attacker with binary access.
- **Project auth/token — `TrackingConfig.ApiKey`.** An optional static per-app credential (the shape of a
  Mixpanel project token / Segment write key, not an OAuth bearer), sent as the `X-Project-Token` header
  on every batch POST; empty by default (no header). Attached per request on `HttpRequestMessage.Headers`
  (never `DefaultRequestHeaders`, so an injected caller-owned `HttpClient` is never mutated); a malformed
  key is caught, logged (without the value), and the transport still works minus the header.
- **Editor tooling: settings asset + setup wizard.** A `TrackingSdkSettings` `ScriptableObject` exposes
  the handful of fields a non-technical setup wants (default user id, server target, custom endpoint, min
  log level, API key, encryption key), loadable via `TrackingSdkSettings.LoadDefault()` and applied by
  `Tracker.InitFromSettings(userIdOverride = null)`. An Editor-only assembly adds a custom Inspector and a
  **Window > Tracking SDK > Setup Wizard**. Convenience only — `TrackingConfig` stays the source of truth.
- **Opt-in gzip batch compression — `TrackingConfig.UseGzipCompression`.** `HttpTransport` POST bodies
  ship gzip-compressed with `Content-Encoding: gzip` (repetitive batch JSON shrinks several-fold, which
  matters when flushing a large offline backlog on mobile data); failed compression degrades to a plain
  body for that send, never a lost batch. WebGL keeps sending uncompressed (the `IWebRequestSender` seam
  is unchanged). The server must accept compressed bodies.

### Added — extended API surface
- **Context ("super") properties.** `Tracker.SetContextProperty(key, value)` / `ClearContextProperties()`
  stamp semi-static data (player tier, cohort, A/B group) into subsequent ordinary named events instead of
  repeating it per call. Event-specific keys win on collision; a `null` value removes the property; values
  are deep-copied at set time; opt-out clears them.
- **Runtime user switch — `Tracker.SetUserId(userId)`.** Login/logout no longer needs `Dispose` +
  re-`Init`: new events carry the new userId, already-buffered events keep the one they were stamped with.
  Privacy mode still outranks the switch.
- **Nested payload values.** Event `parameters` may contain nested `Dictionary<string, object>` maps and
  lists — no manual flattening to `"user.name"` keys. A **materialized** nested value is coerced to one
  JSON string at enqueue (dependency-free codec `PayloadJson`, depth-capped); a lazy `IEnumerable` is
  rejected. The coercion snapshot means later caller mutation can't corrupt a queued event.
- **Event enrichment/filter seams + sampling.** `IEventEnricher.Enrich(name, payload)` (mutates the
  payload before queueing) and `IEventFilter` (drops events before the queue) constructor seams, both
  throw-isolated (a broken enricher is skipped; filters fail open). A filtered event resolves its
  `SendEventAsync` task `false` and counts under the `Filtered` metric. Ships with `SamplingEventFilter` —
  per-event-**name** probabilistic sampling.
- **GDPR deletion signal — `Tracker.RequestDataDeletionAsync()`.** Purges local event data and context
  properties, then sends a durable `data_deletion_request` event carrying the **real**
  userId (even in privacy mode — the server can't scrub "anonymous"), bypassing filters/enrichers.
  Server-side deletion remains the host backend's responsibility.
- **Privacy controls.** `SetEnabled(false)` (opt-out) + `Purge()` (GDPR delete — clears queue, dead-letter,
  and persisted store; fails pending awaiters), and `SetPrivacyMode(bool)` (anonymous mode — ordinary
  named events use userId `"anonymous"`; deletion controls retain the real userId; forward-only).
- **Config validation — `TrackingConfig.Validate()`.** Collects every misconfiguration (empty `UserId`,
  negative capacities, inverted retry delays, empty endpoint…) in one pass; `TrackingSystem` logs each as
  a `config:` warning at construction instead of silently clamping deep inside. The `UserId` check matters
  on the DI path specifically: the static `Tracker.Init` entry points reject an empty userId outright,
  while the constructor cannot — without the warning, events ship with no user attribution. Misconfigured timeouts are
  clamped, not thrown or left unbounded.

### Added — observability
- **Metadata enrichment.** Every event carries timestamp, sessionId, userId, sdkVersion, platform,
  appVersion, plus coarse, non-identifying device context (`deviceModel`, `osVersion`, `networkType`,
  `timezone`, `locale`, `bundleId`). No stable device id, advertising id, IP, location, or carrier is ever
  collected (locked in by a regression test).
- **Diagnostics + logging hook.** `TrackingMetrics` / `TrackingMetricsSnapshot`
  (enqueued/sent/dropped/retried/given-up/dead-lettered/**filtered**) and a pluggable `ITrackingLogger`
  (`UnityTrackingLogger` / `NullTrackingLogger`) — the SDK never calls `UnityEngine.Debug` directly.
  `MinLogLevel` governs step-trace logging uniformly (`Warning` → `Info` → `Debug`) via a
  `LevelFilteringTrackingLogger` choke point that also swallows a throwing host logger. A structured
  `Log(level, message, context, exception)` overload (default-forwarding, so existing loggers keep
  compiling) lets Sentry/Datadog backends receive machine-readable key/values.
- **Batch-lifecycle observer — `ITrackingObserver`** constructor seam (delivered / attempt-failed /
  given-up / dead-lettered callbacks with attempt counts), throw-isolated via an internal safe wrapper —
  APM integrations no longer have to parse log text. HTTP timeouts and simulated-transport traps (a custom
  `Endpoint` configured while the transport resolves to the simulator) now warn instead of failing silently.
- **Dependency-injection seams.** `ITransport`, `IEventStore`, `IClock`, `IDelayer`, `IConnectivity`,
  `IConnectivityProbe`, `IRuntimeInfo`, `ITrackingLogger`, `IDeadLetterSink`, `IEventEnricher`,
  `IEventFilter`, `ITrackingObserver` — injecting fakes makes network, disk, and behavioral time
  controllable; most logic tests are worker-free, while targeted concurrency/shutdown tests use
  explicit synchronization gates and bounded hang guards.

### Added — demo, sample & test receiver
- **Runnable demo + sample.** A Canvas/uGUI `TrackingSdkDemo` (host copy under `Assets/TrackingDemo`,
  auto-spawns on Play) with initialization targets, valid/error sends, runtime controls, and live status +
  metrics panels — shipped as the `Samples~/BasicUsage` UPM sample (hidden in the Project window; import via
  *Package Manager → this package → Samples → Import*).
- **Optional live test receiver.** `Documentation~/track.php` — a developer diagnostic **test stub**
  (validate → log → `200`, with an optional `?fail=` chaos knob) for exercising real HTTP traffic, payload
  shape, status handling, and retries. It is **not** a backend service required by the SDK; the
  `HttpTestServer*` targets resolve to this one stub.
- **OSS governance.** The standard repo governance set — root `LICENSE`, `CONTRIBUTING.md`,
  `CODE_OF_CONDUCT.md`, issue/PR templates, and an Asset Store submission checklist.

### Added — hardening, security & correctness
- **Concurrency.** Final circuit-breaker eligibility, dequeue, and send are serialized; queue-to-active
  persistence snapshots are atomic; active async send waiters resolve promptly on cancellation.
- **Lifecycle races.** Event construction/enqueue is linearized against purge, opt-out, and
  data-deletion generations; a reloaded backlog is held when starting disabled until an explicit enable;
  queue-accepted events survive a dispatcher notification racing disposal; concurrent dispose callers
  wait for completed teardown; the facade/lifecycle hook detaches before the exact tracker is disposed
  outside the global lock.
- **Privacy.** Purge clears every backing store independently and retains its checkpoint after partial
  failure, tracking failed main / durable-DLQ / in-memory-DLQ erasures separately so a later retention
  fallback cannot resurrect privacy-cleared data. Data-deletion signals attempt a synchronous
  configured-store write inside one identity/purge/enqueue transition, keep live delivery on a logged
  persistence failure, and clear context properties at that deletion boundary. Terminal dead-letter
  mutation is serialized with opt-out without holding internal locks across observer callbacks, and
  destructive privacy cancellation is distinguished from ordinary shutdown cancellation.
- **Durable checkpoints.** Dead-letter state is saved before the main backlog; late lifecycle callbacks
  cannot overwrite the final snapshot; both stores are attempted independently; a known failed DLQ
  destination is retained in the ID-deduplicated main fallback; the old durable DLQ is preserved when a
  custom snapshot is null or throws; every partial checkpoint stays eligible for later retry.
- **Shutdown drain.** The bounded drain ignores ordinary worker-stop cancellation so an online queued
  tail can really deliver, with a separate privacy marker that stops it immediately; observer or
  Dispose-owner opt-out re-entry establishes that pause before the final destructive clear.
- **Custom seams.** Every batch exposed to a transport, observer, or dead-letter sink is a cast-proof
  read-only view over a private copy, so a custom seam cannot mutate retry or terminal bookkeeping. The
  custom `IDeadLetterSink` contract is documented as synchronous, thread-safe, and non-reentrant into
  tracker lifecycle/persistence APIs, and a same-thread late write after opt-out is defensively cleared.
- **Quarantine observability.** `ServerAcknowledgement.HasQuarantineStatus` / `QuarantineStored`, one
  `QuarantineIncompleteBatches` increment and Warning per trustworthy incomplete report, and
  `OnRejectedEventsQuarantineIncomplete` carrying all rejected candidates (the failed subset is
  unknowable). These known-invalid events are never retried and never dead-lettered.
- **Input & protocol bounds.** Nested payload coercion is exception-isolated and enforces its UTF-8 byte
  budget incrementally; HTTP/WebGL acknowledgement bodies are bounded to 64 KiB and malformed non-empty
  reports rejected; oversized WebGL timeouts are clamped; the HTTP timeout covers the complete response,
  including acknowledgement stream acquisition and reads, and streams arriving after timeout are
  disposed. Malformed persisted events are strictly skipped and diagnosed rather than repaired.
- **Test-receiver privacy & robustness.** `Documentation~/track.php` writes its disposition log to a
  private OS-temp directory by default, records compact event identity only, and treats raw envelopes
  and request IPs as separate opt-ins. It rejects symlink-backed log/state paths and requires exact
  private modes plus PHP-process ownership where the platform exposes it, and adds CORS preflight,
  request/event caps, strict list validation, JSON-safe diagnostics, a truthful `quarantineStored`,
  write-checked acceptance with a retryable `503` on accepted-event persistence failure, optional
  project authentication, and lock-protected deterministic fail-first chaos with bounded/expiring state
  behind an optional control token.
- **Live-test overrides.** Environment overrides run the opt-in live tests against a no-egress local
  receiver, including deterministic fail-first recovery and optional project/control tokens.

### Notes
- **`ServerEnvironment` is a transport × chaos matrix.** `HttpTestServer`/`HttpTestServerChaos` (real-HTTP
  targets) and `FakeServer`/`FakeServerChaos` (offline, simulated) name every combination of transport
  (simulated/real) × chaos (clean/~20% transient failures). `SimulatedHttpTransport` injects client-side
  chaos (via `TrackingConfig.SimulatedFailPercent`) so the retry / circuit-breaker / dead-letter pipeline
  can be exercised fully offline.
- **Enum numbering convention.** `OverflowPolicy`, `TransportMode`, `CircuitState`, and `TrackingLogLevel`
  start at **1**, with **0 reserved** as the unset/`None` sentinel, so a default-initialized value is
  detectably "not set". `ServerEnvironment` is the deliberate exception: `FakeServer = 0` is the intended
  safe default (offline, simulated). Enum values are never serialized (by-name only).

[Unreleased]: https://github.com/Udovychenko-Dmytro/tracking-sdk/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/Udovychenko-Dmytro/tracking-sdk/releases/tag/v1.0.0
