# Dmytro Udovychenko Tracking SDK — Business Logic Overview

> **What this is:** a high-level, conceptual description of *what* the SDK does and *why* — initialization,
> connectivity, the data it sends, configuration, and guarantees. It deliberately avoids code and
> implementation detail (those live in [DESIGN.md](DESIGN.md), [README.md](../../README.md), and the
> `KnowledgeBase/`). Audience: anyone who needs to understand the product behavior, not the internals.
>
> **Prefer diagrams?** The same logic as block-diagram flowcharts: [§13 Flowcharts](#13-flowcharts) (below).

---

## 1. Purpose

The SDK lets a Unity game record **events** ("the player did X") and reliably deliver them to a tracking
server — **without blocking gameplay**, while retries and periodic durable checkpoints minimize loss when
the network is flaky or the app is killed. A hard kill can lose ordinary events accepted since the last
checkpoint (30 seconds by default); the GDPR deletion signal is write-through. The value is not the tiny
API; it's the **pipeline and guarantees behind it**: buffering, batching, retries, offline tolerance,
durability, and privacy controls.

The calling code does two things: **initialize once**, then **send events**. Everything else (when to send,
how to batch, what to retry, what to persist) is handled internally.

---

## 2. Key concepts

| Concept | Meaning |
| ------- | ------- |
| **Event** | One validated **name** plus optional key/value parameters. A name-only event is valid. |
| **User** | Who ordinary named events belong to. Deletion controls retain the real identity even in privacy mode. |
| **Session** | One continuous run of the app. A session id is generated at initialization and stamped on every event, so events from the same launch can be grouped. |
| **Destination (server)** | Where events are delivered. Chosen at initialization (a named environment or a custom address). |
| **Tracker** | The single front door the game talks to. Initialized once, then used for the whole session. |

---

## 3. The big picture (lifecycle)

```
initialize  →  (running: accept events → buffer → deliver)  →  shut down
```

1. **Initialize** — say who the user is and where events go. Optionally confirm the destination is reachable.
2. **Running** — the game submits events; the SDK buffers and delivers them in the background.
3. **Shut down** — on quit (or on demand) the SDK persists (snapshots) what's pending and releases resources.

---

## 4. Initialization

The game initializes the tracker with **two decisions**: *who* the events belong to (a required user id) and
*where* they go (the destination).

**Destinations:**

| Destination | Behavior |
| ----------- | -------- |
| **Fake server** | Offline simulation — no real network. Used for local dev and tests; always "succeeds". |
| **Fake server (chaos)** | Offline simulation that injects ~20% transient failures — exercises the reliability paths (retries / circuit breaker / dead-letter) without a real server. |
| **HTTP test server** | The real, live test receiver (stub) over HTTP. |
| **HTTP test server (chaos)** | The same receiver in a fault-injecting mode (`?fail=20` → ~20% transient 503s). |
| **Custom address** | Any explicit server address. |

**Two ways to initialize:**

- **Immediate** — initializes right away. A cheap, local network-interface check decides whether to proceed.
- **Verified (recommended for live servers)** — first **confirms the destination server actually answers**,
  then initializes only if it does (see §5). The fake server skips this check entirely.

If initialization is refused (no connectivity / server unreachable), the tracker simply does **not** come up
and reports that outcome; the game can retry later — this connectivity-refusal path never throws. (A
blank/empty `userId` is a setup-time programmer error and *does* throw `ArgumentException`; that is distinct
from the runtime hot path, which never throws into game code.)

---

## 5. Connectivity checks

Because a tracker pointed at an unreachable server would buffer events that can never be delivered, the
verified initialization checks connectivity in two escalating stages:

1. **Is the device online?** — a fast, local check of the network interface (Wi-Fi / cellular). If the
   device is clearly offline, fail fast with a "no internet" outcome — no network call is made.
2. **Does the server answer?** — a lightweight ping to the destination. **Any reply from the server counts
   as reachable** (even a "method not allowed" reply) — that proves the server is alive and reachable. Only
   a timeout or a connection failure counts as "server not responding".

Outcomes are distinct so the cause is clear: **no internet** vs **server not responding**. The **fake
server** skips both stages (it represents an intentional offline mode).

> Note: this is an *availability* check at startup. Transient server hiccups during normal operation are
> handled separately by the delivery reliability rules (§8), not by blocking initialization.

---

## 6. What data is sent

**Event kinds the game submits:**

- **Named event** — a required name plus optional key/value parameters. Supported scalar values retain
  their primitive type; a materialized nested map/list is converted at enqueue to an opaque JSON
  **string** (not a nested wire object). Invalid or over-cap entries are dropped; event-level caps reject
  the whole event rather than choosing an order-dependent subset.
- **Data-deletion request** — a special control signal produced by the erase-and-notify flow (§10).

**Host-set context ("super") properties** — semi-static fields the game registers once (player tier,
cohort, A/B group) that are stamped into subsequent ordinary named-event payloads automatically.
Event-specific fields win on collision; properties can be replaced, removed, or cleared at runtime,
and the privacy opt-out wipes them (§10).

**Automatic context** added to every ordinary named event (the game doesn't supply these):

- **Who** — the user id (or the constant `anonymous` in privacy mode, §10).
- **When** — a timestamp.
- **Which session** — the session id.
- **Where** — coarse, non-identifying runtime context: platform, app version, device model, OS version,
  network type (wifi/cellular/none), timezone (UTC offset), locale, and bundle id. **Never** a stable device
  id, advertising id, IP, location, or carrier.
- **A stable event identity** — used to recognize the same event across retries (see §7).

**How it travels:** events are not sent one-by-one. They are **collected into batches** and delivered
together, which is far more efficient. A batch is sent when it fills up or after a short waiting period,
whichever comes first. The server receives a batch as a structured payload and may return a versioned
per-event acknowledgement: accepted events resolve `true`; rejected indices resolve `false` without
entering the dead-letter queue.

---

## 7. Delivery guarantees

- **Non-blocking** — submitting an event returns immediately; delivery happens in the background. Gameplay
  is never stalled by the network.
- **At-least-once** — an event is retried until it is delivered or definitively given up. It may, in rare
  failure windows, be delivered more than once. With an optional **event TTL** configured, the guarantee
  narrows to "at-least-once within TTL": events that outlive it while offline are discarded on the next
  launch (with a log) instead of being uploaded stale.
- **Idempotency** — because each event carries a stable identity, a server can recognize and de-duplicate a
  repeat of the same event. (At-least-once + idempotency together approximate exactly-once.)
- **Batched** — events are grouped for efficient delivery.

---

## 8. Reliability behaviors

The pipeline is built to survive bad networks and abrupt shutdowns:

- **Buffering with a bound** — events wait in a bounded in-memory buffer. If the game produces events faster
  than they can be sent and the buffer fills, an **overflow policy** decides what gives way (drop the oldest,
  or reject the newest) — memory is never allowed to grow without limit.
- **Offline hold** — while the device is offline, events are held (not thrown away) and delivered once
  connectivity returns.
- **Retries with backoff** — failed deliveries are retried with increasing, jittered delays, up to a limit,
  so a struggling server isn't hammered.
- **Circuit breaker** — after repeated failures the SDK briefly stops trying, then probes again — avoiding a
  storm of doomed requests during an outage.
- **Dead-letter** — events that exhaust retries, or whose whole HTTP request is permanently refused
  (most 4xx statuses), are set aside for inspection/replay and survive an app restart. A per-event
  rejection inside a successful acknowledgement is different: it resolves `false`, increments
  `RejectedByServer`, and is not dead-lettered because replaying the same semantically invalid payload
  cannot repair it. The diagnostic receiver reports separately whether its best-effort quarantine write
  succeeded (`quarantineStored`).
- **Durability** — pending events are persisted to durable storage, so they survive an app restart or crash.
- **Lifecycle persistence** — when the app is backgrounded, loses focus, quits, or shuts the tracker down —
  and on a periodic checkpoint in between — the SDK atomically snapshots the queue plus any active batch.
  A hard kill restores the latest successful snapshot; ordinary events accepted afterwards can be lost
  within the configured checkpoint window.
- **Two-store checkpoint ordering** — the in-memory queue/active capture is atomic, but the main backlog
  and durable dead-letter files are not one transaction. The SDK attempts the DLQ destination before the
  main source and still attempts the main save if the DLQ side fails. When the DLQ snapshot is known but
  its destination fails, the main checkpoint retains an ID-deduplicated union of that terminal set and
  the live tail. If the custom DLQ cannot even be snapshotted, the safest available prior main snapshot
  is merged with new work while the old durable DLQ remains untouched. Any partial failure stays
  retry-dirty, preferring de-duplicable replay over losing the only recoverable copy.
- **Observable storage failures** — concrete durable stores log and throw when a save/clear did not commit.
  The tracker catches and logs at its public boundary so game code stays safe. If a durable erase fails,
  the next checkpoint is forced to retry removing stale data. Main-store, durable-DLQ, and in-memory-DLQ
  clear failures are tracked independently; while a clear is pending, retention fallback for that store
  is disabled so erased personal data cannot be merged back into a later checkpoint.
- **Serialized shutdown** — only the first `Dispose` caller performs the final checkpoint and teardown;
  concurrent callers wait for it. Regular checkpoints recheck disposal while holding the persistence
  gate, so a stale `Persist` cannot overwrite the final snapshot. The normal worker is cancelled, then
  an online queued tail receives a real bounded drain that ignores ordinary shutdown cancellation.
  Privacy opt-out remains a separate cancellation boundary and can still stop that drain immediately.

---

## 9. Configuration

Behavior is tunable through a single configuration surface, with sensible production defaults. Conceptually,
the knobs cover:

- **Identity & destination** — user id, destination server / address.
- **Batching** — batch size, how long a partial batch waits before being sent.
- **Buffering** — buffer capacity, overflow policy (drop oldest vs reject newest).
- **Retries** — maximum attempts, initial delay, maximum backoff delay.
- **Circuit breaker** — failure threshold, cooldown duration.
- **Dead-letter** — capacity.
- **Timeouts** — full delivery-exchange budget (headers + acknowledgement body), connectivity-check timeout.
- **Event TTL** — optional maximum age for offline-persisted events (§7); off by default.
- **Compression** — optional gzip of delivery payloads (opt-in; the server must accept it).
- **Master switch** — tracking enabled / disabled (privacy, §10).
- **Anonymous mode** — start anonymized or not; flippable at runtime (privacy, §10).

Defaults are fully wired out of the box, so a one-line initialization is enough for most cases. Misconfigured
values (negative capacities, inverted delays…) are collected and reported as warnings at
initialization — never a crash, never a silent clamp.

Starting with `Enabled = false` is a **dormant hold**, not a deletion request: persisted backlog is
reloaded but delivery stays paused until `SetEnabled(true)`. Runtime `SetEnabled(false)`, by contrast,
is an explicit opt-out that erases pending data (§10).

Beyond the knobs, two **hook seams** let the host shape the stream without touching SDK code:
**enrichers** (add/override ordinary named-event payloads — A/B labels, scrubbing) and **filters**
(drop events before they buffer — sampling, consent rules; a built-in sampler supports
per-event-name rates for high-frequency events). Hooks are failure-isolated: a broken enricher is
skipped, a broken filter keeps the event.

---

## 10. Privacy & data control

- **Opt-out** — tracking can be turned off at any time. Runtime `SetEnabled(false)` closes admission,
  advances a lifecycle generation, pauses delivery before cancellation/dequeue, detaches active work,
  resolves pending awaiters `false`, and **purges** buffer, dead-letter, and persisted data. Event builds
  that began under the old generation cannot enqueue afterwards. Re-enable is serialized behind the
  completed erase, so it cannot overtake the purge. The terminal dead-letter mutation is serialized
  with cancellation: opt-out either waits for a write already in progress and then clears it, or wins
  first and causes that write to be skipped. Host observer callbacks stay outside internal locks so
  re-entering lifecycle/persistence APIs cannot deadlock. If an observer or the Dispose owner withdraws
  consent during teardown, it cannot wait for itself: the separate privacy pause is established
  immediately and the teardown owner performs the deferred clear after its final checkpoint. Host-set
  context is cleared as possible personal data.
- **Dormant startup** — `Enabled = false` at construction holds a reloaded backlog without sending or
  deleting it; enabling later resumes it. This is intentionally different from runtime opt-out.
- **Anonymous mode** — a separate switch that keeps collecting but **drops the user identity**:
  ordinary named events leave with the user id replaced by the constant `anonymous`, while the session
  id, device context, and payload still flow. The GDPR deletion control retains the real user id so the
  backend can erase it. Flippable at runtime to react to consent changes. **Forward-only** — events already
  buffered under the real identity still deliver as collected (use opt-out + erase to remove pending data).
- **User switch** — the user to whom new events are attributed can be changed at runtime (login/logout)
  without restarting the pipeline; already-buffered events keep the identity they were recorded under.
  The swap is serialized with deletion identity capture, so a concurrent login cannot retarget a
  data-deletion request halfway through.
- **Erase** — buffered, dead-lettered, and persisted data can be purged on demand (supports "delete my
  data" requirements). Each backing store is cleared independently, so one failing custom storage seam
  cannot prevent the others from being attempted. Durable clear failures are logged and schedule an
  authoritative empty-snapshot retry; a failed in-memory DLQ clear is retried too. These privacy retry
  flags outrank normal retention fallback, so an old persisted snapshot cannot resurrect PII. Direct
  erase retains the current enabled state and host context; opt-out and the deletion flow additionally
  clear host-set context properties (§6) because they may carry personal data.
- **Erase-and-notify (GDPR)** — a one-call flow purges queued/active, dead-lettered, and persisted
  event data plus host context properties, **and** sends a durable data-deletion signal naming the real
  user (even in anonymous mode — a server can't scrub `anonymous`)
  so the backend can erase its records. Identity capture, purge, enqueue, and checkpoint persistence are
  one serialized transition, with a new lifecycle generation fencing out pre-erase event builds; the
  store write is attempted before dispatch is notified. With the default durable store and a successful
  save, the signal survives an immediate hard kill; a custom/no-op/failing store loses that restart
  guarantee but not live-session delivery. Server-side deletion is the host backend's responsibility.
- **No surprise collection** — only what the game explicitly submits, plus the documented automatic context
  (§6), is ever sent. No stable device id, advertising id, IP, or location is collected.

---

## 11. Observability

- **Metrics** — live counters expose how the pipeline is doing: events accepted, delivered, dropped,
  retried, given up, dead-lettered, filtered, rejected by the receiver, and acknowledgement-protocol
  errors. `QuarantineIncompleteBatches` counts trustworthy receiver reports whose invalid-event
  diagnostics were not all stored — once per report, not once per rejected event.
- **Logging hook** — all SDK diagnostics flow through a single hook the host app can route into its own
  logging (or silence). The SDK never writes to the console directly. Structured backends can opt into a
  context-carrying overload (machine-readable key/values) instead of parsing message text.
- **Batch observer** — an optional hook reports each batch's lifecycle (delivered / attempt failed /
  given up / dead-lettered, with attempt counts) plus the exact events rejected by a valid receiver
  acknowledgement. `OnRejectedEventsQuarantineIncomplete` receives every rejected candidate when that
  report says quarantine was incomplete, because the protocol cannot identify which individual append
  failed. The SDK also emits a Warning; the known-invalid payloads are neither retried nor dead-lettered.
- **Read-only hook data** — transport, observer, and dead-letter callbacks receive cast-proof read-only
  views over an SDK-private batch copy, so custom integrations cannot mutate retry or outcome state.
- **Dead-letter inspection** — give-up events are inspectable rather than lost.

---

## 12. Behavior at a glance (failure modes)

| Situation | What the SDK does |
| --------- | ----------------- |
| Send before initialization | No-op; reports "not delivered". Never throws, never hangs. |
| No internet at verified init | Initialization is refused with a "no internet" outcome; game can retry later. |
| Server unreachable at verified init | Initialization is refused with a "server not responding" outcome. |
| Device goes offline while running | Events are held and delivered when connectivity returns. |
| Server returns transient errors | Retries with backoff; circuit breaker if it persists. |
| Retries exhausted for an event | Moved to the dead-letter set (not silently dropped). |
| Successful batch acknowledgement rejects one event | That event resolves `false`, increments `RejectedByServer`, and is not replayed; `quarantineStored` separately reports whether the diagnostic receiver stored its invalid-event log. |
| Valid acknowledgement says quarantine was incomplete | One Warning and one `QuarantineIncompleteBatches` increment; the observer receives all rejected candidates; no retry and no dead-letter. |
| Buffer full | Overflow policy applies (drop oldest / reject newest); memory stays bounded. |
| App backgrounded or quit | Queue + active batch are atomically snapshotted; the latest successful snapshot survives restart. |
| App killed hard (crash / OOM / power loss) | The periodic checkpoint bounds the loss to at most the checkpoint window (default 30 s). |
| Starts with `Enabled = false` | Persisted backlog is reloaded and held; nothing sends or gets erased until explicitly enabled. |
| Tracking disabled at runtime (opt-out) | Delivery pauses, stale builders are fenced out, new events are rejected, and pending data/context are purged before re-enable can proceed. |
| Concurrent `Dispose` calls | One caller owns final checkpoint/teardown; the others return only after it completes. |
| Online tail is below normal flush thresholds at `Dispose` | The bounded final drain still attempts it; ordinary shutdown cancellation does not suppress the send. A concurrent privacy opt-out does. |
| Anonymous mode on | New ordinary named events leave with user id `anonymous`; the GDPR deletion control retains the real id; session id, device context, and payload still flow; already-buffered identified events still deliver. |

---

## 13. Flowcharts

The same business logic as block-diagram flowcharts (Mermaid — renders on GitHub and most Markdown viewers).
High-level only, no implementation.

> **Shapes:** `(stadium)` = start/end · `[rectangle]` = operation · `{diamond}` = decision ·
> `[(cylinder)]` = durable storage · `[[box]]` = ready/terminal-good · `[/parallelogram/]` = refused/output.

### Big picture

```mermaid
flowchart LR
    I(["Initialize"]) --> R(["Run: submit, buffer, batch, deliver"]) --> S(["Shut down: persist (snapshot)"])
```

### Initialization and connectivity

Two init modes: **Immediate** (a cheap local network-interface check only) or **Verified** (also pings the
server first — recommended for live servers). The fake server skips every check in both modes. A refused init
never throws — the game can retry later. **Destinations:** *fake server* (clean / chaos) — simulated, no
network, always comes up · *HTTP test server* (clean / chaos) — real network, needs connectivity · *custom
address* — real network. The **chaos** variants inject ~20% transient failures to exercise the delivery
reliability paths (see the pipeline below).

```mermaid
flowchart TD
    A(["Initialize: user id + destination"]) --> M{"Init mode"}
    M -->|Immediate| B1{"Fake server?"}
    M -->|Verified| B2{"Fake server?"}

    B1 -->|yes| READY[["Tracker ready"]]
    B1 -->|live / custom| C1{"Device online? (interface)"}
    C1 -->|no| F1[/"Refused: no internet"/]
    C1 -->|yes| READY

    B2 -->|yes| READY
    B2 -->|live / custom| C2{"Device online? (interface)"}
    C2 -->|no| F1
    C2 -->|yes| D{"Server replies to ping?"}
    D -->|no reply| F2[/"Refused: server not responding"/]
    D -->|any reply| READY

    F1 --> RT(["Game may retry later"])
    F2 --> RT
    READY --> RUN(["Accept and deliver events"])
```

*Immediate init does only the interface check (no ping) — transient hiccups are handled later during delivery,
not by blocking init. Verified init adds the ping: any reply (even "method not allowed") proves the server is
reachable; only silence (timeout / no route) means "server not responding".*

### Event delivery pipeline

Submitting an event is **instant and never blocks** the game (caller path). The delivery loop drains the
buffer, batches events, and delivers them with retries, offline-hold, a circuit breaker, and a dead-letter
safety net. It runs on a background worker on threaded platforms and as a cooperative main-thread frame
pump on WebGL.

```mermaid
flowchart TD
    subgraph Foreground
        direction TB
        S(["Game submits an event"]) --> IN{"Initialized?"}
        IN -->|no| X0[/"No-op: not delivered"/]
        IN -->|yes| EN{"Tracking enabled?"}
        EN -->|no| X1[/"Rejected (no-op)"/]
        EN -->|yes| ENR["Stamp context: user, session, time, identity"]
        ENR --> CAP{"Buffer full?"}
        CAP -->|no| BUF["Hold in bounded buffer"]
        CAP -->|yes| OV["Overflow policy: drop oldest or reject newest"]
        OV --> BUF
        BUF --> RET(["Return to caller immediately"])
    end

    subgraph Delivery_loop["Delivery loop (worker; cooperative frame pump on WebGL)"]
        direction TB
        READY{"Online and circuit eligible?"}
        READY -->|no| HOLD["Keep events in queue; wait for connectivity / cooldown"]
        HOLD --> READY
        READY -->|yes| BATCH["Under one send gate: dequeue + register active batch"]
        BATCH --> DEL{"Transport outcome / per-event acknowledgement"}
        DEL -->|yes| OK[["Delivered"]]
        DEL -->|transient failure| RP{"Retries left and circuit closed?"}
        DEL -->|permanent HTTP failure| DLQ
        DEL -->|event rejected in valid ack| REJ[["That event false; RejectedByServer; no DLQ"]]
        RP -->|yes| BO["Backoff delay: increasing + jitter"]
        BO --> DEL
        RP -->|no| DLQ[("Dead-letter: kept, not lost")]
    end

    BUF -.->|"delivery loop wakes"| READY
```

**What tunes each step:** batch size and flush timer (batching) · buffer capacity and overflow policy
(buffering) · max attempts and delays (retries) · failure threshold and cooldown (circuit breaker) ·
request timeout (delivery). Eligibility is rechecked inside the send gate before dequeue, so concurrent
flushes cannot consume more than the single permitted half-open probe.

### Durability, lifecycle and privacy

Events captured by the latest checkpoint survive crashes and restarts; the player can opt out, go
anonymous, or erase their data.

```mermaid
flowchart TD
    P(["App backgrounded or quitting"]) --> FL["Persist (snapshot) what is pending"]
    FL --> ST[("Durable store: survives crash and restart")]
    L(["Next launch / initialize"]) --> LD["Reload persisted events"]
    ST -.-> LD
    LD --> PIPE(["Back into the delivery pipeline"])

    H(["Start with Enabled = false"]) --> HD["Reload backlog, hold delivery"]
    HD -->|SetEnabled true| PIPE
    O(["Disable tracking (opt-out)"]) --> SN["Pause + detach delivery; invalidate stale builds"]
    SN --> ER
    AN(["Enable anonymous mode"]) --> AM["New events: userId = anonymous (session + context kept; forward-only)"]
    PG(["Purge / delete my data"]) --> ER["Erase buffered + dead-letter + persisted"]
    GN(["Request server-side deletion"]) --> WT["Serialized identity capture + purge + write-through signal"]
    WT --> PIPE
    SD(["Shut down (Dispose)"]) --> CL["One owner: final checkpoint + teardown"]
    CC(["Concurrent Dispose caller"]) -->|waits for owner| CL
```

### Guarantees the picture encodes

- **Non-blocking** — submit returns immediately; everything after the buffer is background work.
- **No silent loss inside the declared durability window** — events are buffered, held while offline,
  retried, checkpointed, and (if they truly fail) dead-lettered; overflow/filter/invalid-input decisions
  are logged or counted. A hard kill can still lose events newer than the latest checkpoint.
- **At-least-once + idempotency** — retried events carry a stable identity, so the server can de-duplicate.
- **Bounded** — the buffer has a hard cap; the overflow policy keeps memory in check.
- **Honest init** — Verified init only comes up against a server that actually replies; Immediate init at least
  requires the device to be online (HTTP targets are refused while offline).

---

*High-level only. For design rationale see [DESIGN.md](DESIGN.md); for the public API and architecture see
[README.md](../../README.md).*
