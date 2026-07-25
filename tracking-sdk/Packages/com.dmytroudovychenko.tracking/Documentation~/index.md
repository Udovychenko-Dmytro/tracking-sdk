# Dmytro Udovychenko Tracking SDK — Documentation

In-process event tracking for Unity. Four `SendEvent` / `SendEventAsync` overloads over a
non-blocking delivery pipeline with retries, persistence, and full testability.

## Contents

| Document | Description |
|---|---|
| [API Reference](api-reference.md) | All public types, methods, properties, and enums |
| [Configuration](configuration.md) | Every tunable with defaults and usage notes |
| [Architecture](architecture.md) | Pipeline internals, components, DI seams, delivery semantics |
| [track.php](track.php) | Live test receiver (PHP stub) — see [below](#live-test-receiver) |

## Quick start

```csharp
using DmytroUdovychenko.Tracking;

Tracker.Init("user-123");
Tracker.SendEvent("level_completed");
```

`Tracker` is a static facade — call `Init` once, then `SendEvent` / `SendEventAsync` from anywhere.
Lifecycle (persist-on-pause, dispose-on-quit) is auto-wired.

For advanced DI, multiple trackers, or deterministic tests, construct `TrackingSystem` directly:

```csharp
var config = new TrackingConfig { UserId = "user-123" };
var system = new TrackingSystem(config, transport: myTransport);
system.SendEvent("hello");
```

## Namespace

All public types are in `DmytroUdovychenko.Tracking`.

## Minimum Unity version

Unity **2022.3** or newer.

## Package layout

```
com.dmytroudovychenko.tracking/
  Runtime/                   Production code
    Connectivity/            Reachability checking
    DeadLetter/              Give-up event preservation
    Diagnostics/             Logging + metrics
    Dispatch/                Background worker, retries, circuit breaker
    Model/                   Data types (TrackingEvent, TrackingConfig, ServerEnvironment)
    Persistence/             Durable event storage
    Queue/                   Bounded thread-safe buffer
    Transport/               Pluggable delivery (Simulated / Http)
    Util/                    Clock, delayer, runtime info, lifecycle
    TrackingSdkSettings.cs   Optional Inspector-editable settings ScriptableObject
  Editor/                    Editor-only tooling (settings Inspector, setup wizard)
  Tests/Editor/              EditMode test suite (deterministic + 3 opt-in live)
  Samples~/BasicUsage/       Canvas demo (import via Package Manager)
  Documentation~/            This documentation + live test receiver
```

## Editor Tooling

**Window > Tracking SDK > Setup Wizard** finds or creates a `TrackingSdkSettings` asset under
`Assets/Resources/` and pings it in the Project window. The asset has a custom Inspector (Identity /
Server / Diagnostics / Security groups) for the handful of fields a non-technical setup would want:
default user id, server target, custom endpoint, min log level, API key, encryption key. Call
`Tracker.InitFromSettings()` at startup to read from it. This is a convenience layer only —
`TrackingConfig` remains the source of truth for advanced tuning, and it never replaces `Tracker.Init` /
direct DI construction. (Text description only — no screenshot included.)

## Live test receiver

The package includes [`track.php`](track.php) — a minimal PHP endpoint that acts as a developer
**test stub** for verifying end-to-end HTTP delivery. It is **not** a production backend.

**What it does:**

1. Accepts `POST` with JSON body `{"version": 2, "events": [...]}`
2. Validates the batch envelope and every event's integrity
3. Appends accepted dispositions to `track.log` and invalid dispositions to `track-invalid.log` in a
   private log directory
4. Returns `200 {"reportVersion": 1, "ok": true, "received": <n>, "invalid": <m>, "rejectedIndices": [...], "errors": [...], "quarantineStored": <bool>}`
   — the per-event acknowledgement that drives each `SendEventAsync` result

Accepted-event persistence is part of success: if `track.log` cannot be appended, the receiver returns
retryable `503` instead of falsely acknowledging data it lost. Requests are capped at 8 MiB / 1,000
events. Unity WebGL CORS preflight is supported; all origins are allowed for this developer stub by
default, or set `TRACKING_ALLOWED_ORIGIN` to one exact browser origin.

By default, logs live in a mode-`0700` directory under the OS temp location, outside the web document
root, and mode-`0600` files contain only compact event identity. The receiver rejects symlink-backed
directory/file/state paths, verifies those exact modes, and checks PHP-process ownership where the host
exposes it. Set `TRACKING_LOG_DIR` to choose a directory; the same security checks still apply. Full raw
envelopes require `TRACKING_LOG_RAW_EVENTS=1`, and request IPs require the separate
`TRACKING_LOG_INCLUDE_IP=1` opt-in. For invalid events, `quarantineStored` reports whether every
diagnostic line was appended. A false value does not change the complete `rejectedIndices` disposition,
so the receiver still returns `200` without pretending that the quarantine log was stored. The SDK
records one `QuarantineIncompleteBatches` increment, emits a Warning, and gives observers all rejected
candidates; it does not retry or dead-letter those known-invalid events.

> **Upgrade note:** older receiver copies wrote `Documentation~/track.log` and
> `Documentation~/track-invalid.log` beside the script. The current receiver does not migrate or read
> them; move or remove them explicitly so legacy diagnostics are not left under a served document root.

Set receiver-side `TRACKING_PROJECT_TOKEN` to require the same value in `X-Project-Token`. The live
tests obtain that client value from `TRACKING_LIVE_PROJECT_TOKEN`.

**Chaos mode:** append `?fail=<0-100>` to the URL — that percentage of requests will get a
transient `503` instead of `200`. This exercises the SDK's retry/backoff/circuit-breaker pipeline
against a real server. `ServerEnvironment.HttpTestServerChaos` uses `?fail=20` (~20% failures).
Each injected `503` is logged with the bounced event ids, so a retry can be matched to the later
successful delivery of the same id.

For deterministic retry testing, use `?failFirst=1&runId=<unique-id>`: the first request for that run
returns `503`, and later requests pass. Run ids are 1–64 characters from `A-Z`, `a-z`, `0-9`, `_`, or
`-`; state is lock-protected, expires after one hour, and is capped at 256 entries. Set receiver-side
`TRACKING_CHAOS_CONTROL_TOKEN` to require the matching `X-Tracking-Control-Token` header for this mode.

**Deployed instance:** `ServerEnvironment.HttpTestServer` and `HttpTestServerChaos` both point to a
copy deployed at `https://udovychenko.xyz/test/track.php`. To run your own, upload `track.php` to
any PHP-capable hosting and point the SDK at it:

```csharp
Tracker.Init("user-123", "https://yourdomain.com/test/track.php");
```

The three `[Explicit]` live tests use the deployed URLs by default. For a no-egress local run, set:

```text
TRACKING_LIVE_ENDPOINT=http://127.0.0.1:<port>/track.php
TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE=http://127.0.0.1:<port>/track.php?failFirst=1&runId={runId}
TRACKING_LIVE_PROJECT_TOKEN=<optional receiver project token>
TRACKING_LIVE_CHAOS_CONTROL_TOKEN=<optional fail-first control token>
```

The fail-first template must contain `{runId}`. If it is absent, the retry test falls back to
`TRACKING_LIVE_CHAOS_ENDPOINT=http://127.0.0.1:<port>/track.php?fail=20` and random chaos.
