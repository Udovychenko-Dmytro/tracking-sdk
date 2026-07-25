<?php
/**
 * track.php — live receiver example for the Dmytro Udovychenko Tracking SDK.
 *
 * Expects an HTTP POST with a JSON body of the shape:
 *   { "version": 2, "events": [ {
 *       "id": "...", "type": "event|data_deletion_request", "name": "...", "ts": <unix-ms>,
 *       "sessionId": "...", "userId": "..." (or "anonymous" in privacy mode),
 *       ...envelope fields...,
 *       "payload": [ { "k": "...", "t": "s|b|i|l|f|d", "v": "..." } ]
 *   } ] }
 *
 * It validates the batch envelope and every event's integrity, quarantines invalid events (never mixing
 * them into good data), and replies HTTP 200 with a versioned acknowledgement that drives the SDK's
 * truthful per-event delivery result:
 *   { "reportVersion": 1, "ok": true, "received": <n>, "invalid": <m>,
 *     "rejectedIndices": [ ...batch indices... ], "errors": [ { index, id, reason } ],
 *     "quarantineStored": true|false }
 *
 * Disposition logs default to a private temp directory; set TRACKING_LOG_DIR to choose another location.
 * Symlink paths are rejected; exact private modes and the process owner (when available) are verified.
 * They contain compact event identity only unless TRACKING_LOG_RAW_EVENTS is enabled; request IPs are
 * omitted unless TRACKING_LOG_INCLUDE_IP is enabled. Invalid-event persistence is reported truthfully.
 * Legacy track*.log files beside older script copies are not migrated; relocate/delete them explicitly.
 * "rejectedIndices" is ALWAYS complete (it drives per-event completion); "errors" is capped as human
 * diagnostics only. A structural failure (missing/foreign body, wrong batch version) returns HTTP 400.
 *
 * Chaos knob: append ?fail=<0-100> to return a transient 503 with that probability (takes
 * precedence over everything below), so the SDK's retry / back-off path can be exercised end-to-end.
 * For deterministic recovery, use ?failFirst=1&runId=<unique-id>; the first request for that bounded,
 * TTL-scoped run returns 503 and later requests pass. TRACKING_CHAOS_CONTROL_TOKEN optionally protects
 * this mode through X-Tracking-Control-Token.
 *
 * Name validation uses the same Unicode-aware trim as C# Trim(); keys are not normalized on either side,
 * but both sides reject keys that become empty after the same whitespace check. Byte lengths are measured
 * in UTF-8 bytes (strlen), matching the client cap.
 *
 * Set TRACKING_PROJECT_TOKEN to require the matching X-Project-Token header on POSTs. A production
 * backend would additionally de-duplicate across batches, rate-limit, and persist to a real datastore.
 *
 * WebGL/CORS: the example allows every origin by default. Set TRACKING_ALLOWED_ORIGIN to one exact origin
 * (for example https://game.example) before production-like testing to restrict browser callers.
 */

configure_cors();
header('Content-Type: application/json');

const FORMAT_VERSION       = 2;
const REPORT_VERSION       = 1;
const MAX_NAME_UTF8_BYTES  = 128;   // EventNamePolicy.MAX_UTF8_BYTE_COUNT
const MAX_REPORTED_ERRORS  = 10;    // human diagnostics cap; rejectedIndices is never capped
const MAX_LOGGED_CHAOS_IDS = 10;    // ids listed on an injected 503 line
const MAX_REQUEST_BYTES    = 8388608;
const MAX_EVENTS_PER_BATCH = 1000;
const CHAOS_STATE_TTL_SECONDS = 3600;
const MAX_CHAOS_STATE_ENTRIES = 256;
const VALID_TYPES          = ['event', 'data_deletion_request'];
const VALID_PAYLOAD_TYPES  = ['s', 'b', 'i', 'l', 'f', 'd'];

$requestMethod = $_SERVER['REQUEST_METHOD'] ?? 'GET';
if ($requestMethod === 'OPTIONS') {
    http_response_code(204);
    exit;
}
if ($requestMethod !== 'POST') {
    http_response_code(405);
    echo json_encode(['ok' => false, 'error' => 'method not allowed']);
    exit;
}
if (!optional_secret_authorized('TRACKING_PROJECT_TOKEN', 'HTTP_X_PROJECT_TOKEN')) {
    http_response_code(401);
    echo json_encode(['ok' => false, 'error' => 'unauthorized']);
    exit;
}

$failFirstValue = $_GET['failFirst'] ?? null;
$failFirstRequested = is_string($failFirstValue) && $failFirstValue === '1';
$runId = isset($_GET['runId']) && is_string($_GET['runId']) ? $_GET['runId'] : '';
if ($failFirstRequested && preg_match('/\A[A-Za-z0-9_-]{1,64}\z/D', $runId) !== 1) {
    http_response_code(400);
    echo json_encode(['ok' => false, 'error' => 'failFirst requires a valid runId']);
    exit;
}
if ($failFirstRequested &&
    !optional_secret_authorized('TRACKING_CHAOS_CONTROL_TOKEN', 'HTTP_X_TRACKING_CONTROL_TOKEN')) {
    http_response_code(403);
    echo json_encode(['ok' => false, 'error' => 'chaos control unauthorized']);
    exit;
}

$logDir = resolve_log_dir();
$trackLogPath = $logDir === null ? '' : $logDir . DIRECTORY_SEPARATOR . 'track.log';
$invalidLogPath = $logDir === null ? '' : $logDir . DIRECTORY_SEPARATOR . 'track-invalid.log';
$logRawEvents = environment_flag('TRACKING_LOG_RAW_EVENTS');
$logRequestIp = environment_flag('TRACKING_LOG_INCLUDE_IP');

$declaredLength = isset($_SERVER['CONTENT_LENGTH']) ? (int) $_SERVER['CONTENT_LENGTH'] : 0;
if ($declaredLength > MAX_REQUEST_BYTES) {
    http_response_code(413);
    echo json_encode(['ok' => false, 'error' => 'request body too large']);
    exit;
}
$raw = file_get_contents('php://input', false, null, 0, MAX_REQUEST_BYTES + 1);
if ($raw === false || strlen($raw) > MAX_REQUEST_BYTES) {
    http_response_code(413);
    echo json_encode(['ok' => false, 'error' => 'request body too large']);
    exit;
}

// Chaos injection takes precedence over validation; deterministic mode suppresses random failure.
if ($failFirstRequested) {
    $stateReady = false;
    $shouldFail = $logDir !== null && should_fail_first($logDir, $runId, $stateReady);
    if (!$stateReady) {
        http_response_code(503);
        echo json_encode(['ok' => false, 'error' => 'chaos state unavailable']);
        exit;
    }
    if ($shouldFail) {
        http_response_code(503);
        $runKey = substr(hash('sha256', $runId), 0, 12);
        log_chaos($raw, 'fail-first run=' . $runKey, $trackLogPath, $logRequestIp);
        echo json_encode(['ok' => false, 'error' => 'chaos: deterministic first failure']);
        exit;
    }
} else {
    $failValue = $_GET['fail'] ?? 0;
    $failRate = is_scalar($failValue) ? max(0, min(100, (int) $failValue)) : 0;
    if ($failRate > 0 && mt_rand(1, 100) <= $failRate) {
        http_response_code(503);
        log_chaos($raw, 'fail=' . $failRate . '%', $trackLogPath, $logRequestIp);
        echo json_encode(['ok' => false, 'error' => 'chaos: simulated transient failure']);
        exit;
    }
}

$data = json_decode($raw, true);

// Structural failures -> 400 (the SDK dead-letters the whole batch, never a false "delivered").
if (!is_array($data) || !isset($data['events']) || !is_array($data['events']) || !is_list_array($data['events'])) {
    http_response_code(400);
    echo json_encode(['ok' => false, 'error' => 'invalid payload: missing events array']);
    exit;
}
if (($data['version'] ?? 0) !== FORMAT_VERSION) {
    http_response_code(400);
    echo json_encode(['ok' => false, 'error' => 'unsupported batch version']);
    exit;
}
if (count($data['events']) > MAX_EVENTS_PER_BATCH) {
    http_response_code(413);
    echo json_encode(['ok' => false, 'error' => 'too many events in batch']);
    exit;
}

$events   = $data['events'];
$rejected = [];   // batch indices — always complete
$errors   = [];   // capped human diagnostics
$seenIds  = [];   // first occurrence of each id stays valid; later duplicates are rejected
$acceptedLines = [];
$quarantineStored = true;

foreach ($events as $index => $event) {
    $reason = validate_event($event, $seenIds);
    if ($reason === null) {
        $id = is_array($event) && isset($event['id']) ? (string) $event['id'] : '';
        if ($id !== '') {
            $seenIds[$id] = true;
        }
        $acceptedLines[] = accepted_line($event, $index, $logRawEvents);
        continue;
    }
    $rejected[] = $index;
    if (count($errors) < MAX_REPORTED_ERRORS) {
        $errors[] = [
            'index'  => $index,
            'id'     => is_array($event) && isset($event['id']) && is_string($event['id'])
                ? $event['id']
                : '',
            'reason' => $reason,
        ];
    }
    $stored = quarantine($event, $index, $reason, $invalidLogPath, $logRawEvents);
    if (!$stored) {
        $quarantineStored = false;
    }
}

// Persistence is part of acceptance. Never tell SendEventAsync "true" when the accepted events could not
// be appended (read-only directory, full disk, permissions). A retryable 503 keeps the batch client-side.
if (!append_lines($trackLogPath, $acceptedLines)) {
    http_response_code(503);
    echo json_encode(['ok' => false, 'error' => 'accepted events could not be persisted']);
    exit;
}

$received = count($events) - count($rejected);
log_line(count($events), $received, count($rejected), $trackLogPath, $logRequestIp);

http_response_code(200);
echo json_encode([
    'reportVersion'    => REPORT_VERSION,
    'ok'               => true,
    'received'         => $received,
    'invalid'          => count($rejected),
    'rejectedIndices'  => $rejected,
    'errors'           => $errors,
    'quarantineStored' => $quarantineStored,
]);

/** Emits browser headers required by Unity WebGL and the opt-in test-control credential. */
function configure_cors(): void
{
    $configuredOrigin = getenv('TRACKING_ALLOWED_ORIGIN');
    $requestOrigin = $_SERVER['HTTP_ORIGIN'] ?? '';
    if ($configuredOrigin === false || $configuredOrigin === '') {
        header('Access-Control-Allow-Origin: *');
    } elseif ($requestOrigin === $configuredOrigin) {
        header('Access-Control-Allow-Origin: ' . $configuredOrigin);
        header('Vary: Origin');
    }
    header('Access-Control-Allow-Methods: POST, OPTIONS');
    header('Access-Control-Allow-Headers: Content-Type, X-Project-Token, X-Tracking-Control-Token');
    header('Access-Control-Max-Age: 600');
}

/** An unset secret leaves the diagnostic endpoint open; a configured one must match exactly. */
function optional_secret_authorized(string $environmentName, string $serverHeaderName): bool
{
    $expected = getenv($environmentName);
    if ($expected === false || $expected === '') {
        return true;
    }
    $provided = $_SERVER[$serverHeaderName] ?? '';
    return is_string($provided) && hash_equals($expected, $provided);
}

/** Parses conventional opt-in environment flag values; unset and unknown values stay disabled. */
function environment_flag(string $name): bool
{
    $value = getenv($name);
    if ($value === false) {
        return false;
    }
    return in_array(strtolower(trim($value)), ['1', 'true', 'yes', 'on'], true);
}

/** Creates the private diagnostic directory, defaulting outside the web document root. */
function resolve_log_dir(): ?string
{
    $configured = getenv('TRACKING_LOG_DIR');
    $path = $configured === false || trim($configured) === ''
        ? sys_get_temp_dir() . DIRECTORY_SEPARATOR . 'tracking-sdk-' . substr(hash('sha256', __DIR__), 0, 12)
        : trim($configured);
    $path = rtrim($path, '/\\');
    if ($path === '') {
        return null;
    }

    clearstatcache(true, $path);
    $pathStatistics = @lstat($path);
    if ($pathStatistics === false) {
        $previousMask = umask(0077);
        @mkdir($path, 0700, true);
        umask($previousMask);
    }

    clearstatcache(true, $path);
    $pathStatistics = @lstat($path);
    if (!private_node_is_secure($pathStatistics, 0700, true)) {
        return null;
    }

    $realPath = @realpath($path);
    if ($realPath === false) {
        return null;
    }
    clearstatcache(true, $realPath);
    $realStatistics = @lstat($realPath);
    if (!private_node_is_secure($realStatistics, 0700, true) ||
        !statistics_refer_to_same_node($pathStatistics, $realStatistics)) {
        return null;
    }
    return $realPath;
}

/** Returns the effective process owner, using a securely-created temporary handle as a portable fallback. */
function process_owner_id(): ?int
{
    static $resolved = false;
    static $ownerId = null;
    if ($resolved) {
        return $ownerId;
    }
    $resolved = true;

    if (function_exists('posix_geteuid')) {
        $owner = @posix_geteuid();
        if (is_int($owner)) {
            $ownerId = $owner;
            return $ownerId;
        }
    }

    $probe = @tmpfile();
    if ($probe === false) {
        return null;
    }
    $probeStatistics = @fstat($probe);
    fclose($probe);
    if (is_array($probeStatistics) && isset($probeStatistics['uid'])) {
        $ownerId = (int) $probeStatistics['uid'];
    }
    return $ownerId;
}

/** Verifies an lstat/fstat snapshot without following a path again. */
function private_node_is_secure($statistics, int $requiredMode, bool $directory): bool
{
    $expectedOwner = process_owner_id();
    if (!is_array($statistics) || $expectedOwner === null ||
        !isset($statistics['mode'], $statistics['uid'])) {
        return false;
    }

    $mode = (int) $statistics['mode'];
    $expectedType = $directory ? 0040000 : 0100000;
    if (($mode & 0170000) !== $expectedType ||
        ($mode & 07777) !== $requiredMode ||
        (int) $statistics['uid'] !== $expectedOwner) {
        return false;
    }

    return $directory ||
        (isset($statistics['nlink']) && (int) $statistics['nlink'] === 1);
}

/** Compares the stable filesystem identity fields exposed by lstat/fstat. */
function statistics_refer_to_same_node($first, $second): bool
{
    if (!is_array($first) || !is_array($second) ||
        !isset($first['dev'], $first['ino'], $second['dev'], $second['ino'])) {
        return false;
    }

    return (int) $first['dev'] === (int) $second['dev'] &&
        (int) $first['ino'] === (int) $second['ino'];
}

/** Opens one private regular file and proves that the handle still names the checked path. */
function open_private_file(string $path)
{
    if ($path === '') {
        return false;
    }

    $directoryPath = dirname($path);
    clearstatcache(true, $directoryPath);
    $directoryBefore = @lstat($directoryPath);
    if (!private_node_is_secure($directoryBefore, 0700, true)) {
        return false;
    }

    clearstatcache(true, $path);
    $pathBefore = @lstat($path);
    $created = false;
    $handle = false;
    if ($pathBefore === false) {
        $previousMask = umask(0077);
        $handle = @fopen($path, 'x+b');
        umask($previousMask);
        if ($handle !== false) {
            $created = true;
        } else {
            clearstatcache(true, $path);
            $pathBefore = @lstat($path);
        }
    }

    if (!$created) {
        if (!private_node_is_secure($pathBefore, 0600, false)) {
            return false;
        }
        $handle = @fopen($path, 'r+b');
        if ($handle === false) {
            return false;
        }
    }

    $handleStatistics = @fstat($handle);
    clearstatcache(true, $path);
    clearstatcache(true, $directoryPath);
    $pathAfter = @lstat($path);
    $directoryAfter = @lstat($directoryPath);
    $secure = private_node_is_secure($handleStatistics, 0600, false) &&
        private_node_is_secure($pathAfter, 0600, false) &&
        private_node_is_secure($directoryAfter, 0700, true) &&
        statistics_refer_to_same_node($handleStatistics, $pathAfter) &&
        statistics_refer_to_same_node($directoryBefore, $directoryAfter);
    if (!$created) {
        $secure = $secure && statistics_refer_to_same_node($pathBefore, $handleStatistics);
    }
    if (!$secure) {
        fclose($handle);
        return false;
    }

    return $handle;
}

/** First-run decision backed by a locked, TTL-pruned, bounded map.
 * stateReady distinguishes "already passed" from unavailable state storage. */
function should_fail_first(string $logDir, string $runId, bool &$stateReady): bool
{
    $stateReady = false;
    $path = $logDir . DIRECTORY_SEPARATOR . 'chaos-state.json';
    $handle = open_private_file($path);
    if ($handle === false) {
        return false;
    }
    if (!@flock($handle, LOCK_EX)) {
        fclose($handle);
        return false;
    }

    rewind($handle);
    $contents = stream_get_contents($handle);
    $decoded = $contents === false || $contents === '' ? [] : json_decode($contents, true);
    $states = is_array($decoded) ? $decoded : [];
    $now = time();
    foreach ($states as $key => $createdAt) {
        if (!is_int($createdAt) || $createdAt < $now - CHAOS_STATE_TTL_SECONDS) {
            unset($states[$key]);
        }
    }

    $stateKey = hash('sha256', $runId);
    $shouldFail = !isset($states[$stateKey]);
    if ($shouldFail) {
        asort($states, SORT_NUMERIC);
        while (count($states) >= MAX_CHAOS_STATE_ENTRIES) {
            foreach ($states as $oldestKey => $_) {
                unset($states[$oldestKey]);
                break;
            }
        }
        $states[$stateKey] = $now;
    }

    $encoded = json_encode($states);
    rewind($handle);
    $truncated = $encoded !== false && @ftruncate($handle, 0);
    $written = $truncated ? @fwrite($handle, $encoded) : false;
    $stored = $written !== false && $written === strlen($encoded) && @fflush($handle);
    @flock($handle, LOCK_UN);
    fclose($handle);
    if (!$stored) {
        return false;
    }

    $stateReady = true;
    return $shouldFail;
}

/** PHP 7-compatible equivalent of array_is_list (JSON objects must not masquerade as wire arrays). */
function is_list_array(array $value): bool
{
    $expected = 0;
    foreach ($value as $key => $_) {
        if ($key !== $expected) {
            return false;
        }
        $expected++;
    }
    return true;
}

/** Returns null when the event is valid, else a short reason string. */
function validate_event($event, array $seenIds): ?string
{
    if (!is_array($event)) {
        return 'event is not an object';
    }
    if (!isset($event['id']) || !is_string($event['id']) || $event['id'] === '') {
        return 'missing or empty id';
    }
    if (isset($seenIds[$event['id']])) {
        return 'duplicate id within batch';
    }
    if (!isset($event['type']) || !in_array($event['type'], VALID_TYPES, true)) {
        return 'invalid event type';
    }
    if (!isset($event['ts']) || !is_int($event['ts']) || $event['ts'] <= 0) {
        return 'invalid timestamp';
    }

    // Name: required (non-empty, <= cap) for an "event"; may be empty for a control event.
    $name = isset($event['name']) && is_string($event['name']) ? unicode_trim($event['name']) : '';
    if ($event['type'] === 'event') {
        if ($name === '') {
            return 'invalid event name';
        }
        if (strlen($name) > MAX_NAME_UTF8_BYTES) {
            return 'invalid event name';
        }
    }

    if (isset($event['payload'])) {
        if (!is_array($event['payload']) || !is_list_array($event['payload'])) {
            return 'payload is not an array';
        }
        foreach ($event['payload'] as $entry) {
            $entryReason = validate_payload_entry($entry);
            if ($entryReason !== null) {
                return $entryReason;
            }
        }
    }

    return null;
}

/** Returns null when a { k, t, v } payload entry is valid, else a short reason. */
function validate_payload_entry($entry): ?string
{
    if (!is_array($entry)) {
        return 'payload entry is not an object';
    }
    if (!isset($entry['k']) || !is_string($entry['k']) || unicode_trim($entry['k']) === '') {
        return 'invalid payload key';
    }
    if (!isset($entry['t']) || !in_array($entry['t'], VALID_PAYLOAD_TYPES, true)) {
        return 'invalid payload type';
    }
    if (!isset($entry['v']) || !is_string($entry['v'])) {
        return 'invalid payload value';
    }
    $value = $entry['v'];
    switch ($entry['t']) {
        case 's':
            return null;
        case 'b':
            return ($value === '1' || $value === '0') ? null : 'invalid payload value';
        case 'i':
        case 'l':
            return preg_match('/^-?\d+$/', $value) === 1 ? null : 'invalid payload value';
        case 'f':
        case 'd':
            if (in_array($value, ['NaN', 'Infinity', '-Infinity'], true)) {
                return null;
            }
            return is_numeric($value) ? null : 'invalid payload value';
        default:
            return 'invalid payload type';
    }
}

/** Unicode-aware trim mirroring C#'s Trim() (strips Unicode separators incl. NBSP, plus ASCII whitespace). */
function unicode_trim(string $value): string
{
    return preg_replace('/^[\pZ\s]+|[\pZ\s]+$/u', '', $value);
}

/** Records an injected 503 with event ids, never the full request body. */
function log_chaos(string $raw, string $mode, string $path, bool $includeIp): void
{
    $decoded = json_decode($raw, true);
    $events  = is_array($decoded) && isset($decoded['events']) && is_array($decoded['events'])
        ? $decoded['events']
        : [];
    $ids = [];
    foreach ($events as $event) {
        if (count($ids) >= MAX_LOGGED_CHAOS_IDS) {
            break;
        }
        $ids[] = is_array($event) && isset($event['id']) && is_string($event['id'])
            ? $event['id']
            : '?';
    }
    $line = sprintf(
        "[%s]%s chaos 503 (%s) -> %d event(s) bounced, client will retry: %s\n",
        gmdate('c'),
        request_ip_suffix($includeIp),
        $mode,
        count($events),
        json_encode($ids)
    );
    append_lines($path, [$line]);
}

/** Formats an accepted disposition; full event envelopes require an explicit opt-in. */
function accepted_line($event, int $index, bool $includeRawEvent): string
{
    return sprintf(
        "[%s] index=%d %s\n",
        gmdate('c'),
        $index,
        event_log_json($event, $includeRawEvent)
    );
}

/** Atomically appends all accepted-event lines and reports short/failed writes. */
function append_lines(string $path, array $lines): bool
{
    if (count($lines) === 0) {
        return true;
    }

    $contents = implode('', $lines);
    $handle = open_private_file($path);
    if ($handle === false) {
        return false;
    }

    $stored = false;
    if (@flock($handle, LOCK_EX)) {
        $stored = @fseek($handle, 0, SEEK_END) === 0;
        $length = strlen($contents);
        $offset = 0;
        while ($stored && $offset < $length) {
            $written = @fwrite($handle, substr($contents, $offset));
            if ($written === false || $written === 0) {
                $stored = false;
            } else {
                $offset += $written;
            }
        }
        if ($stored) {
            $stored = @fflush($handle);
        }
        @flock($handle, LOCK_UN);
    }
    fclose($handle);
    return $stored;
}

/** Persists one invalid disposition and reports whether the complete line reached storage. */
function quarantine(
    $event,
    int $index,
    string $reason,
    string $path,
    bool $includeRawEvent
): bool
{
    $line = sprintf(
        "[%s] index=%d reason=%s %s\n",
        gmdate('c'),
        $index,
        $reason,
        event_log_json($event, $includeRawEvent)
    );
    return append_lines($path, [$line]);
}

/** Encodes compact identity by default; TRACKING_LOG_RAW_EVENTS opts into the complete envelope. */
function event_log_json($event, bool $includeRawEvent): string
{
    $value = $event;
    if (!$includeRawEvent) {
        $value = [
            'id'   => is_array($event) && isset($event['id']) && is_string($event['id'])
                ? $event['id']
                : '',
            'type' => is_array($event) && isset($event['type']) && is_string($event['type'])
                ? $event['type']
                : '',
            'name' => is_array($event) && isset($event['name']) && is_string($event['name'])
                ? $event['name']
                : '',
        ];
    }
    $encoded = json_encode($value);
    return $encoded === false ? '{"logEncodingFailed":true}' : $encoded;
}

/** Returns a leading request-IP field only when explicitly enabled. */
function request_ip_suffix(bool $includeIp): string
{
    if (!$includeIp) {
        return '';
    }
    $ip = $_SERVER['REMOTE_ADDR'] ?? 'unknown';
    return ' ' . $ip;
}

function log_line(
    int $total,
    int $received,
    int $invalid,
    string $path,
    bool $includeIp
): void
{
    $line = sprintf(
        "[%s]%s %d event(s) -> received=%d invalid=%d\n",
        gmdate('c'),
        request_ip_suffix($includeIp),
        $total,
        $received,
        $invalid
    );
    append_lines($path, [$line]);
}
