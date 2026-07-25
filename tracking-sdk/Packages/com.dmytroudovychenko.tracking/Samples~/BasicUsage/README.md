# Basic Usage — sample

Importable via **Package Manager → Dmytro Udovychenko Tracking SDK → Samples → Basic Usage → Import**.

After importing, just press **Play**: the sample auto-spawns a Canvas UI — no scene wiring required.
It exercises the whole public API:

- **Initialization buttons** — local simulated delivery, plus a developer live test receiver in clean and chaos modes, plus **Init when online** (`InitWhenOnline`) — comes up immediately and **buffers** events while probing the receiver; flushes the buffer once it connects, or persists it for a future session (and uninitializes) on give-up.
- **SendEvent** — valid non-blocking fire-and-forget named event, plus an invalid-name case.
- **SendEventAsync** — event-with-params, mixed-params, name-only, and invalid-name cases whose
  `Task<bool>` resolves when the batch is actually delivered or the server rejects the event.
- **Flush now** — immediately attempts all currently eligible buffered work (offline/open-circuit work stays queued).
- **Disable tracking / Purge** — privacy opt-out (GDPR-style consent withdrawal + data delete).
- **Privacy mode** — anonymous mode (`userId` → `"anonymous"`, context kept).
- **Live metrics** — enqueued / sent (server-accepted) / rejected-by-server / ack-protocol-errors /
  dropped / retried / given-up / dead-lettered counters.

The sample calls `Tracker.Init("demo-user-001")` in `Awake` (default endpoint, simulated transport — no
live server needed). Use the two HTTP buttons (clean / chaos) to reinitialize against a built-in
developer **live test receiver** — it validates every event, quarantines invalid ones, and answers with a
versioned per-event acknowledgement, so `SendEventAsync` resolves `true` only for events the server
actually accepted. A diagnostic receiver, not a real backend.
