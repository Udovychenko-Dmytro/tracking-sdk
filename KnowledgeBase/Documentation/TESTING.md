# Testing & Verification (headless Unity EditMode)

Canonical reference for how this project's "compile check" works — the single source of truth for the test-run procedure, linked from wherever it's needed instead of being repeated.

## What "verification" means here

**There is no CI — verification is local, and deliberately so.** Unity in CI needs licence activation
plus a runner with the Editor installed, which was judged not worth it for this project, so the
repository deliberately ships no test workflow rather than a red badge no one intends to fix. Any new
automated check belongs in the local release gate described below, not in a hosted workflow.

There is no separate CLI build script. The project's compile check **is** the headless Unity **EditMode** test run. Unity version is read dynamically from `ProjectSettings/ProjectVersion.txt` (`m_EditorVersion`) — never hardcode it. **The Unity Editor must be closed** first: the project is single-instance-locked, and batchmode fails on the project lock otherwise.

## Current suite

> ⚠️ **This section is the single source of truth for the test count.** No other doc restates it — that
> duplication used to rot on every test added. When the count changes, update it **here only**.

438 tests total: **435 deterministic** + **3 `[Explicit]` live tests** (`LiveTransportTests`,
`LiveRetryTests`, all `[Category("Live")]`) that POST to a configured `track.php` receiver. The default
headless run executes the 435 deterministic tests without network — expect `passed="435" skipped="3"`.
Run the live tests separately in the Editor or with `-testCategory Live`.

**Live status (2026-07-25, default deployed endpoint):** green `3/3` after the receiver was redeployed
from this branch. Accepted batch and mixed batch both check out (`received=1`, `invalid=1`,
`rejectedIndices=[1]`, `quarantineStored=true`), and retry recovery ran `enqueued=80 sent=80 retried=25
givenUp=0` in random-chaos mode. **Re-verified the same day before publication** — again `3/3` in 21 s,
`[live-retry] mode=random enqueued=80 sent=80 dropped=0 retried=19 givenUp=0 deadLettered=0
rejectedByServer=0 ackProtocolErrors=0 quarantineIncompleteBatches=0` (the retry count varies with the
receiver's random chaos; the invariant is `sent == enqueued` with `givenUp=0`). An earlier run the same day was `2/3`: the then-deployed script predated
the `quarantineStored` field, so its 200 response ended at `errors` and only that assertion failed —
resolved by the redeploy, not by a code change. Against a local `php -S` serving the same script the three
tests are likewise green, with a deterministic fail-first `retried=1`.

For a no-egress local run, point the same tests at a temporary `php -S` receiver with
`TRACKING_LIVE_ENDPOINT=http://127.0.0.1:<port>/track.php`. Prefer deterministic retry coverage by also
setting
`TRACKING_LIVE_FAIL_FIRST_ENDPOINT_TEMPLATE=http://127.0.0.1:<port>/track.php?failFirst=1&runId={runId}`;
the literal `{runId}` placeholder is required. If that variable is absent, `LiveRetryTests` falls back to
`TRACKING_LIVE_CHAOS_ENDPOINT=http://127.0.0.1:<port>/track.php?fail=20` (80 events, with the test requiring
at least one retry). Without overrides, the explicit tests retain the deployed diagnostic endpoints.

Optional live-client credentials are `TRACKING_LIVE_PROJECT_TOKEN` and
`TRACKING_LIVE_CHAOS_CONTROL_TOKEN`; their receiver-side counterparts are
`TRACKING_PROJECT_TOKEN` (`X-Project-Token`) and `TRACKING_CHAOS_CONTROL_TOKEN`
(`X-Tracking-Control-Token`). The control token is needed only for deterministic chaos when the receiver
is configured to require it.

The invalid-event live test proves diagnostic persistence from the response's
`"quarantineStored":true`; it does **not** fetch or read a public log. Receiver logs default to a
private, per-script directory under the system temp directory (directory mode `0700`, files `0600`),
contain compact `{id,type,name}` identity only, and omit request IPs. Directory/log/state symlinks are
rejected; exact modes and PHP-process ownership (where exposed) are verified. For predictable local
inspection, set `TRACKING_LOG_DIR` to a writable path **outside the document root**. Full event
envelopes and request IPs are separate opt-ins: `TRACKING_LOG_RAW_EVENTS=1` and
`TRACKING_LOG_INCLUDE_IP=1`.
`TRACKING_ALLOWED_ORIGIN` can restrict CORS to one origin. Use test-only data; this diagnostic receiver
is not a production backend.

An upgrade does not migrate older `Documentation~/track.log` / `Documentation~/track-invalid.log`
files written beside the script. Move or delete them explicitly before serving the upgraded receiver.
That local verification observed the private directory at `0700` and the accepted, invalid, and chaos
files at `0600`, each as a regular single-link file.

The deterministic gate also pins the high-risk concurrency contracts: the final shutdown drain sends
an eligible online tail despite ordinary worker cancellation but stops for privacy; observer/owner
opt-out re-entry pauses immediately without waiting on itself; dual-store checkpoints attempt the main
store after a DLQ failure and retain the known DLQ in the ID-deduplicated fallback; partial outcomes
stay retry-dirty; null/throwing custom DLQ snapshots preserve main durability and the prior durable DLQ;
failed main/durable-DLQ/in-memory-DLQ privacy clears retry without retention fallback resurrecting old
data; custom transports/observers/DLQ sinks cannot cast batch views back to mutable lists; and a
trustworthy `quarantineStored=false` report emits one Warning/metric/callback with all rejected
candidates and no retry or dead-letter.

## When to run

Run after **any** compile-affecting change (`.cs` / `.asmdef` / `.asmref`). Skip for docs/PHP/asset-only diffs — most commands gate on this by checking the diff for those extensions before paying for a multi-minute batchmode run.

## Canonical default run

```bash
ROOT="$(git rev-parse --show-toplevel)"; PROJ="$ROOT/tracking-sdk"
VER=$(awk '/^m_EditorVersion:/{print $2}' "$PROJ/ProjectSettings/ProjectVersion.txt")
UNITY="/Applications/Unity/Hub/Editor/$VER/Unity.app/Contents/MacOS/Unity"
# Bail if the Editor is open (else batchmode fails on the project lock):
if [ -f "$PROJ/Library/EditorInstance.json" ]; then
  PID=$(grep -o '"process_id" : [0-9]*' "$PROJ/Library/EditorInstance.json" | grep -o '[0-9]*')
  [ -n "$PID" ] && ps -p "$PID" >/dev/null 2>&1 && { echo "Unity Editor open (PID $PID) — close it first"; exit 1; }
fi
mkdir -p "$ROOT/Temp"
rm -f "$ROOT/Temp/editmode.xml" "$ROOT/Temp/editmode.log"
"$UNITY" -runTests -batchmode -nographics -projectPath "$PROJ" -testPlatform EditMode \
  -testResults "$ROOT/Temp/editmode.xml" -logFile "$ROOT/Temp/editmode.log"
echo "exit=$?"
grep -m1 -o '<test-run[^>]*>' "$ROOT/Temp/editmode.xml" 2>/dev/null \
  || { echo "no results — compile errors? tail:"; grep -iE 'error CS[0-9]+|Compilation failed' "$ROOT/Temp/editmode.log" | head; }
```

Swap `$ROOT/Temp/editmode.xml` / `.log` for a separate artifact path when isolated output is needed so parallel runs don't clobber each other.

## Opt-in live run

`[Explicit]` tests are skipped by the default invocation. To execute the three live tests, run a
**second** Unity process with the category filter and separate artifacts (reusing `ROOT`, `PROJ`, and
`UNITY` from above):

```bash
rm -f "$ROOT/Temp/editmode-live.xml" "$ROOT/Temp/editmode-live.log"
"$UNITY" -runTests -batchmode -nographics -projectPath "$PROJ" -testPlatform EditMode \
  -testCategory Live \
  -testResults "$ROOT/Temp/editmode-live.xml" -logFile "$ROOT/Temp/editmode-live.log"
echo "live exit=$?"
grep -m1 -o '<test-run[^>]*>' "$ROOT/Temp/editmode-live.xml" 2>/dev/null \
  || { echo "no live results — compile/startup error?"; tail -n 80 "$ROOT/Temp/editmode-live.log"; }
```

Do not replace the default run with this one: `-testCategory Live` selects only the live category.
A full release gate therefore means **default run + live run**, with both XML files green.

**Timeout/backgrounding:** batchmode startup + the suite takes a few minutes — use a large timeout (up to `600000` ms); the Bash tool usually auto-backgrounds it, so wait for the completion notification rather than polling. Inside the Editor you can instead use **Window → General → Test Runner → EditMode → Run All**.

## Interpreting the result

- **No `editmode.xml`** → compile failure; the suite never ran. Grep the log for `error CS####` lines (each carries `file(line,col)`).
- **`<test-run …>` present** → read `total` / `passed` / `failed` / `skipped`. `failed="0"` with non-zero `passed` = **green**.
- Any failure or compile error → fix to green before moving on; report honestly — never claim green when it isn't, never silently fix.

## Scoped runs (diff-gated)

Automated tooling that reviews or iterates on a diff only pays for the run when the diff actually touches compile-affecting files:

```bash
CHANGED=$( { git --no-pager diff --name-only "$BASE"...HEAD; git --no-pager diff --name-only HEAD; git ls-files --others --exclude-standard; } | sort -u )
if printf '%s\n' "$CHANGED" | grep -qiE '\.(cs|asmdef|asmref)$'; then
  # ... run the canonical script above, writing to this command's own artifact dir ...
else
  echo "SKIP: no .cs/.asmdef/.asmref in the diff — tests not needed (docs/php/asset-only)."
fi
```

`$BASE` is whatever base ref was resolved earlier (branch fork point, `origin/main`, etc.); a run scoped to uncommitted-only changes drops the `"$BASE"...HEAD` term and diffs `HEAD` plus untracked files only.

## Forced full run (release gate)

The release gate never skips. It runs the canonical default invocation **and then** the separate live
category invocation, and aborts the release if the Editor is open, either XML is missing, or either
run has `failed != "0"`.

## Beyond the gate — what the EditMode run cannot cover

Three things the headless suite structurally cannot verify. Run them before a release, not per change.

1. **The package sample.** `Samples~/` is hidden from Unity, so
   `Samples~/BasicUsage/TrackingSdkDemo.cs` **never compiles** in a plain gate run and can break silently
   while the suite stays green. Stage it before a release: copy into
   `tracking-sdk/Assets/__SampleCompileCheck/`, run the gate, then delete that folder **and the `.meta`
   Unity generates for it** — forgetting the `.meta` leaves the working tree dirty. Its namespace
   `…Tracking.Samples` is distinct from the demo's `…Tracking.HostDemo`, so the two coexist.
2. **AOT / player builds.** The gate compiles against Mono in the Editor; IL2CPP is a different compiler
   and the only way to prove the runtime AOT-compiles (this is what pins `ITrackingObserver`'s default
   interface method). Build headlessly with a temporary `Editor/` script calling `BuildPipeline.BuildPlayer`
   for `StandaloneOSX` (Mono + IL2CPP) and `Android` (IL2CPP/ARM64) — the SDK/NDK/OpenJDK bundled with the
   Android module are enough, no Android device needed. `PlayerSettings.SetScriptingBackend` writes to
   `ProjectSettings/ProjectSettings.asset`: **restore it afterwards** (`git checkout --`) and delete the
   temp build script. **WebGL** builds too since the module was installed (2026-07-25) — it is always
   IL2CPP, needs no scripting-backend switch, and only `PlayerSettings.WebGL.compressionFormat` has to be
   set to `Disabled` so a plain static server can serve it without `Content-Encoding` negotiation (that
   also writes `ProjectSettings.asset` — restore it).
   Take the scenes **from `EditorBuildSettings.scenes`** (enabled entries), assert each path still exists,
   then pass them as `BuildPlayerOptions.scenes` — that is what catches a dangling/empty list, which is
   exactly how a stale `EditorBuildSettings` entry survived here. Do **not** leave `scenes` null hoping
   Unity falls back to the list: it builds the currently-open scene instead and fails with
   `Cannot build untitled scene` in batchmode (verified 2026-07-25).
   **Last run (2026-07-25, after the Tier 3 extraction):** `StandaloneOSX/Mono2x` ✅ 91 MB · 0 errors,
   `StandaloneOSX/IL2CPP` ✅ 0 errors in 2 m 48 s, `Android/IL2CPP` ARM64 ✅ 17 MB APK in 2 m 14 s,
   `WebGL` ✅ 33.7 MB · 0 errors in 4 m 51 s (2026-07-25, first WebGL build of this project).
   Afterwards `ProjectSettings/` was restored and the temp script deleted, with a re-run of the EditMode
   gate confirming the project came back unchanged. To exercise the pipeline *inside* the player (the demo waits for a button, so a plain
   launch proves only that the scene and UI load), drop in a temporary `RuntimeInitializeOnLoadMethod`
   probe that inits, sends, flushes and `Debug.Log`s the metrics, then run the player with
   `-batchmode -logFile <path>` and read the log. Delete the probe afterwards.
   **WebGL runtime run (2026-07-25)** — the only way to exercise the `#if UNITY_WEBGL` wiring end to end
   (see [WARNINGS.md](WARNINGS.md) #7). Serve the uncompressed build **and** a copy of
   `Documentation~/track.php` from one `php -S` document root so the player's POST is same-origin and CORS
   never enters the picture (`TRACKING_LOG_DIR` points at a private directory outside that root;
   `PHP_CLI_SERVER_WORKERS=4` keeps the single-threaded server from stalling). Point the probe at
   `http://127.0.0.1:<port>/track.php`, open the player in a browser, and read `Debug.Log` output from the
   **browser console** (WebGL has no player log file). Result: `platform=WebGLPlayer`, `state=Live`,
   invalid name rejected at enqueue, both valid events delivered **in one batch** within ~1 s
   (`enqueued=2 sent=2 retried=0 dropped=0 givenUp=0 deadLettered=0 rejected=0 ackErrors=0`),
   `SendEventAsync` resolved `true` off the server acknowledgement, and `Dispose` detached the cooperative
   ticker cleanly — the receiver log confirmed `received=2 invalid=0`.
3. **The receiver (`track.php`).** The 3 `[Explicit]` C# live tests reach the configured PHP endpoint:
   `LiveTransportTests` covers a real `HttpTransport` 2xx round-trip plus a raw mixed batch that verifies
   `invalid=1`, `rejectedIndices=[1]`, and `quarantineStored=true`; `LiveRetryTests` covers the full
   tracker plus deterministic fail-first recovery when its endpoint template is configured (otherwise
   random chaos). They do not exhaustively cover the receiver's validation and failure matrix.
   Verify that against a local `php -S` on a **temp document root**, with a separate private
   `TRACKING_LOG_DIR` outside that root, using `php -l` plus a curl matrix: structural gating
   (`405`/`400`, batch `version`), optional project-token auth, per-event integrity (name byte-cap on the
   **trimmed** name, type, `ts`, duplicate id → the *first* occurrence stays valid), payload `t`/`v`
   parsing, mixed-batch index correlation, complete `rejectedIndices` vs the capped `errors`, NBSP trim
   parity with C#'s `Trim()`, CORS `OPTIONS` preflight/restriction, request/event caps, accepted-log write
   failure → retryable `503`, and invalid-log write failure → HTTP `200` with
   `quarantineStored=false`. Verify compact/redacted logs by default and the explicit raw-event/IP
   opt-ins. Verify that a symlink log directory/file/state file is rejected, exact `0700`/`0600` modes
   are restored and checked, and an owner mismatch is rejected on hosts exposing process ownership.
   Prefer the deterministic `?failFirst=1&runId=<unique>` sequence (`503`, then `200`), including optional
   chaos-control auth; `?fail=100` remains useful for the random-chaos precedence check. Check chaos
   diagnostics (JSON-escaped bounced ids). Also confirm that legacy
   `Documentation~/track.log` / `track-invalid.log` files are ignored and handled by the deployment's
   explicit migration/removal step. The 2026-07-24 release pass ran 53 checks before the review
   additions; the review pass separately rechecked lint, CORS, success acknowledgement, and
   write-failure behavior (`php` 8.5 via Homebrew; Docker `php:cli-alpine` works too).

## Failure analysis (triaging a red run)

Extract just the failed cases instead of reading the whole XML:

```bash
xmllint --xpath '//test-case[@result="Failed" or @result="Error"]' "$ROOT/Temp/editmode.xml" \
  > "$ROOT/Temp/editmode-failures.xml" 2>/dev/null \
  || grep -nE 'test-case .*result="(Failed|Error)"' "$ROOT/Temp/editmode.xml"
```

For each failed case, pull the full test name (`fullname` / class + method), the `<failure><message>` (the assertion or exception), and the top **app** stack frame (the first `DmytroUdovychenko.Tracking…` frame, not NUnit internals). Give a one-line root-cause read and the likely fix location (`ClassName.Method` or `file:line`) — cross-check the symbol against the source before asserting a cause.

**Live vs deterministic:** a failure in `LiveTransportTests` / `LiveRetryTests` / anything `Category("Live")` is most likely a network/connectivity/receiver issue, not an SDK regression — report it under a separate **"Live (network)"** heading rather than mixing it with genuine code breaks.
