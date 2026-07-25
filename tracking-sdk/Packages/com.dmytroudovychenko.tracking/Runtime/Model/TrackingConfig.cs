using System;
using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Tunable configuration for the tracking pipeline. Sensible production defaults are baked in;
    /// every value is overridable via object-initializer syntax.
    /// </summary>
    /// <remarks>
    /// Fields are introduced up-front (rather than grown phase-by-phase) so the configuration surface
    /// is stable. The comment on each value notes the phase from which it becomes active.
    /// </remarks>
    public sealed class TrackingConfig
    {
        /// <summary>Documented default placeholder endpoint.</summary>
        public const string DEFAULT_ENDPOINT = "https://fakeserver.com";

        /// <summary>Live test receiver (stub) endpoint — developer diagnostic, not a production backend.
        /// (Selected by <see cref="ServerEnvironment.HttpTestServer"/>.)</summary>
        public const string HTTP_TEST_ENDPOINT = "https://udovychenko.xyz/test/track.php";

        /// <summary>Chaos failure rate (percent): the share of sends that fail transiently in chaos mode —
        /// both the HTTP receiver (<see cref="CHAOS_QUERY"/>) and the simulated transport
        /// (<see cref="ServerEnvironment.FakeServerChaos"/>) honour it.</summary>
        public const int CHAOS_FAIL_PERCENT = 20;

        /// <summary>Query suffix that switches the receiver into chaos mode (~20% transient 503s).
        /// Keep the number in sync with <see cref="CHAOS_FAIL_PERCENT"/>.</summary>
        public const string CHAOS_QUERY = "?fail=20";

        /// <summary>Receiver in chaos mode. (Selected by <see cref="ServerEnvironment.HttpTestServerChaos"/>.)</summary>
        public const string HTTP_TEST_CHAOS_ENDPOINT = HTTP_TEST_ENDPOINT + CHAOS_QUERY;

        /// <summary>Per-request timeout for the server-reachability probe — kept short so Init never hangs.</summary>
        public static readonly TimeSpan DEFAULT_CONNECTIVITY_PROBE_TIMEOUT = TimeSpan.FromSeconds(5);

        /// <summary>Default full-response HTTP budget for the real transport (used when none is supplied).</summary>
        public static readonly TimeSpan DEFAULT_HTTP_TIMEOUT = TimeSpan.FromSeconds(10);

        /// <summary>Default capacity of the in-memory dead-letter queue.</summary>
        public const int DEFAULT_DEAD_LETTER_CAPACITY = 1000;

        /// <summary>Default (and protocol-max) event-name cap, in UTF-8 bytes. See <see cref="EventNamePolicy"/>.</summary>
        public const int DEFAULT_MAX_EVENT_NAME_UTF8_BYTES = 128;

        /// <summary>Default cap on the number of parameters on one event.</summary>
        public const int DEFAULT_MAX_PARAMETERS_PER_EVENT = 64;

        /// <summary>Default cap on nodes (dict entries + list items) traversed when serializing one nested value.</summary>
        public const int DEFAULT_MAX_NESTED_ITEMS_PER_VALUE = 256;

        /// <summary>Default cap on a single coerced value's UTF-8 byte size.</summary>
        public const int DEFAULT_MAX_SERIALIZED_VALUE_UTF8_BYTES = 8_192;

        /// <summary>Default approximate hot-path budget for the whole logical payload, in UTF-8 bytes.</summary>
        public const int DEFAULT_MAX_LOGICAL_PAYLOAD_UTF8_BYTES = 32_768;

        /// <summary>Default wait between reachability probes for <c>Tracker.InitWhenOnline</c>.</summary>
        public static readonly TimeSpan DEFAULT_INIT_RETRY_INTERVAL = TimeSpan.FromSeconds(10);

        /// <summary>Default give-up budget for <c>Tracker.InitWhenOnline</c>
        /// (pass <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> to wait indefinitely).</summary>
        public static readonly TimeSpan DEFAULT_INIT_WHEN_ONLINE_TIMEOUT = TimeSpan.FromSeconds(60);

        /// <summary>Identity for ordinary named events; deletion control events retain the real user. (Active: Phase 1.)</summary>
        public string UserId { get; set; } = string.Empty;

        /// <summary>Destination the transport posts batches to. (Active: Phase 6 real transport.)</summary>
        public string Endpoint { get; set; } = DEFAULT_ENDPOINT;

        /// <summary>Which default transport to build when none is injected. (Active: Phase 6.)</summary>
        public TransportMode TransportMode { get; set; } = TransportMode.Simulated;

        /// <summary>Full-response HTTP budget, including the acknowledgement body. (Active: Phase 6.)</summary>
        public TimeSpan HttpTimeout { get; set; } = DEFAULT_HTTP_TIMEOUT;

        /// <summary>Percent of sends the <em>simulated</em> transport fails transiently (0 = never).
        /// Set to <see cref="CHAOS_FAIL_PERCENT"/> by <see cref="ServerEnvironment.FakeServerChaos"/> to drive the
        /// retry / circuit-breaker / dead-letter pipeline offline; ignored by the real HTTP transport.</summary>
        public int SimulatedFailPercent { get; set; } = 0;

        /// <summary>Master on/off switch. When <c>false</c>, the API accepts nothing. (Active: Phase 1.)</summary>
        public bool Enabled { get; set; } = true;

        /// <summary>Anonymous mode: ordinary named events use userId <c>"anonymous"</c>; deletion controls retain
        /// the real user. Flip via <see cref="TrackingSystem.SetPrivacyMode"/>. (Active: BLI-006.)</summary>
        public bool PrivacyMode { get; set; } = false;

        /// <summary>Maximum number of events delivered in a single batch. (Active: Phase 2.)</summary>
        public int BatchSize { get; set; } = 20;

        /// <summary>Maximum time a partial batch waits before being flushed. (Active: Phase 2.)</summary>
        public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(5);

        /// <summary>Upper bound on buffered events; beyond it the drop policy applies. (Active: Phase 2.)</summary>
        public int MaxQueueCapacity { get; set; } = 10_000;

        /// <summary>What happens when an event arrives and the buffer is full. (Active: Phase 2.)</summary>
        public OverflowPolicy OverflowPolicy { get; set; } = OverflowPolicy.DropOldest;

        /// <summary>Maximum delivery attempts before an event is given up / dead-lettered. (Active: Phase 3.)</summary>
        public int MaxRetryAttempts { get; set; } = 5;

        /// <summary>Base delay for the first retry; grows exponentially with jitter. (Active: Phase 3.)</summary>
        public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

        /// <summary>Ceiling for exponential backoff between retries. (Active: Phase 3.)</summary>
        public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Consecutive batch failures before the circuit breaker opens. (Active: Phase 5.)</summary>
        public int CircuitBreakerThreshold { get; set; } = 5;

        /// <summary>How long the circuit breaker stays open before a trial request. (Active: Phase 5.)</summary>
        public TimeSpan CircuitBreakerCooldown { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Capacity of the in-memory dead-letter queue for give-up events. (Active: Phase 5.)</summary>
        public int DeadLetterCapacity { get; set; } = DEFAULT_DEAD_LETTER_CAPACITY;

        /// <summary>Bound for shutdown's real eligible-tail drain and worker wait; privacy cancellation still stops the drain.</summary>
        public TimeSpan ShutdownDrainTimeout { get; set; } = TimeSpan.FromSeconds(2);

        /// <summary>Interval of the periodic durability checkpoint pumped by <see cref="TrackingLifecycle"/> —
        /// bounds hard-kill loss to this window; zero/negative disables it. (Active: reliability pass.)</summary>
        public TimeSpan PersistInterval { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Maximum age of a persisted event: on reload, backlog events older than this are discarded
        /// (delivery becomes "at-least-once within TTL"). Zero/negative (default) keeps everything.</summary>
        public TimeSpan EventTtl { get; set; } = TimeSpan.Zero;

        /// <summary>Gzip-compresses batch POST bodies (<c>Content-Encoding: gzip</c>). Opt-in: the server must
        /// accept compressed bodies. Applies to the <see cref="HttpTransport"/> path; WebGL sends uncompressed.</summary>
        public bool UseGzipCompression { get; set; } = false;

        /// <summary>Minimum severity that reaches the logger: <c>Debug</c> (most verbose — adds per-step traces + event payload/JSON) … <c>Error</c> (least). Default <c>Warning</c> (quiet). (Active: Phase 2.)</summary>
        public TrackingLogLevel MinLogLevel { get; set; } = TrackingLogLevel.Warning;

        /// <summary>Optional AES key for encrypting the persisted event backlog at rest (compliance checkbox,
        /// not protection against a determined attacker with app-binary access — the key ships in the same
        /// binary). Null/empty (default) disables encryption entirely — opt-in only, never on by accident.</summary>
        public string EncryptionKey { get; set; } = null;

        /// <summary>Header name carrying <see cref="ApiKey"/> on every batch POST.</summary>
        public const string API_KEY_HEADER_NAME = "X-Project-Token";

        /// <summary>Optional per-app project/tenant credential (like Mixpanel's project token / Segment's
        /// write key), sent as the <see cref="API_KEY_HEADER_NAME"/> header on every batch POST. Empty by
        /// default — no header is added when unset, so existing flows are fully backward compatible.</summary>
        public string ApiKey { get; set; } = string.Empty;

        /// <summary>Client cap on the event name, in UTF-8 bytes. Clamped to 1..<see cref="EventNamePolicy.MAX_UTF8_BYTE_COUNT"/>
        /// at use (<see cref="EffectiveMaxEventNameUtf8Bytes"/>): a host can tighten, never exceed, the protocol cap.</summary>
        public int MaxEventNameUtf8Bytes { get; set; } = DEFAULT_MAX_EVENT_NAME_UTF8_BYTES;

        /// <summary>Cap on the number of parameters on the final (post-enricher) event; over it → the whole
        /// event is rejected. A value &lt; 1 falls back to the default at use (see <see cref="EffectiveMaxParametersPerEvent"/>).</summary>
        public int MaxParametersPerEvent { get; set; } = DEFAULT_MAX_PARAMETERS_PER_EVENT;

        /// <summary>Cap on nodes (dict entries + list items) traversed when serializing one nested value;
        /// over it → that entry drops. A value &lt; 1 falls back to the default at use.</summary>
        public int MaxNestedItemsPerValue { get; set; } = DEFAULT_MAX_NESTED_ITEMS_PER_VALUE;

        /// <summary>Cap on a single coerced value's UTF-8 byte size; over it → that entry drops.
        /// A value &lt; 1 falls back to the default at use.</summary>
        public int MaxSerializedValueUtf8Bytes { get; set; } = DEFAULT_MAX_SERIALIZED_VALUE_UTF8_BYTES;

        /// <summary>Approximate hot-path budget for the whole logical payload (name + Σ(key + coerced value),
        /// UTF-8 bytes) checked before enqueue; over it → the event is rejected. Deliberately not the wire
        /// size. A value &lt; 1 falls back to the default at use.</summary>
        public int MaxLogicalPayloadUtf8Bytes { get; set; } = DEFAULT_MAX_LOGICAL_PAYLOAD_UTF8_BYTES;

        // A misconfigured cap (0 / negative) must not silently turn the SDK into a black hole that drops
        // every event. Validate() warns at construction, then these fall back to the shipped default.
        /// <summary>Effective value of <see cref="MaxParametersPerEvent"/>: the default when misconfigured.</summary>
        public int EffectiveMaxParametersPerEvent
            => MaxParametersPerEvent < 1 ? DEFAULT_MAX_PARAMETERS_PER_EVENT : MaxParametersPerEvent;

        /// <summary>Effective value of <see cref="MaxNestedItemsPerValue"/>: the default when misconfigured.</summary>
        public int EffectiveMaxNestedItemsPerValue
            => MaxNestedItemsPerValue < 1 ? DEFAULT_MAX_NESTED_ITEMS_PER_VALUE : MaxNestedItemsPerValue;

        /// <summary>Effective value of <see cref="MaxSerializedValueUtf8Bytes"/>: the default when misconfigured.</summary>
        public int EffectiveMaxSerializedValueUtf8Bytes
            => MaxSerializedValueUtf8Bytes < 1
                ? DEFAULT_MAX_SERIALIZED_VALUE_UTF8_BYTES
                : MaxSerializedValueUtf8Bytes;

        /// <summary>Effective value of <see cref="MaxLogicalPayloadUtf8Bytes"/>: the default when misconfigured.</summary>
        public int EffectiveMaxLogicalPayloadUtf8Bytes
            => MaxLogicalPayloadUtf8Bytes < 1
                ? DEFAULT_MAX_LOGICAL_PAYLOAD_UTF8_BYTES
                : MaxLogicalPayloadUtf8Bytes;

        /// <summary>The effective event-name cap: <see cref="MaxEventNameUtf8Bytes"/> clamped to
        /// 1..<see cref="EventNamePolicy.MAX_UTF8_BYTE_COUNT"/>.</summary>
        public int EffectiveMaxEventNameUtf8Bytes
        {
            get
            {
                int value = MaxEventNameUtf8Bytes;
                if (value < 1)
                {
                    return 1;
                }
                if (value > EventNamePolicy.MAX_UTF8_BYTE_COUNT)
                {
                    return EventNamePolicy.MAX_UTF8_BYTE_COUNT;
                }
                return value;
            }
        }

        /// <summary>Maps a named <see cref="ServerEnvironment"/> to its endpoint URL.</summary>
        public static string EndpointFor(ServerEnvironment server)
        {
            switch (server)
            {
                case ServerEnvironment.HttpTestServer: return HTTP_TEST_ENDPOINT;
                case ServerEnvironment.HttpTestServerChaos: return HTTP_TEST_CHAOS_ENDPOINT;
                case ServerEnvironment.FakeServer: return DEFAULT_ENDPOINT;
                case ServerEnvironment.FakeServerChaos: return DEFAULT_ENDPOINT;
                default: return DEFAULT_ENDPOINT;
            }
        }

        /// <summary>Fault rate the simulated transport applies for a named server: only
        /// <see cref="ServerEnvironment.FakeServerChaos"/> injects failures; every other value is 0 (clean).</summary>
        public static int SimulatedFailPercentFor(ServerEnvironment server)
            => server == ServerEnvironment.FakeServerChaos ? CHAOS_FAIL_PERCENT : 0;

        /// <summary>Collects every configuration problem (empty endpoint, non-positive capacities, negative
        /// delays…) in one pass without throwing. <see cref="TrackingSystem"/> logs each issue as a warning
        /// at construction; behavior is otherwise unchanged (components clamp defensively).</summary>
        public IReadOnlyList<string> Validate()
        {
            List<string> issues = new List<string>();
            // The static Init entry points reject an empty userId outright; the DI constructor cannot
            // (tests legitimately run without one), so it surfaces here instead of shipping unattributed events.
            if (string.IsNullOrWhiteSpace(UserId))
            {
                issues.Add("UserId is empty — ordinary events will ship with no user attribution (the static Tracker.Init entry points require one)");
            }
            if (string.IsNullOrWhiteSpace(Endpoint))
            {
                issues.Add("Endpoint is empty — the default transport has no destination");
            }
            if (HttpTimeout <= TimeSpan.Zero || HttpTimeout.TotalMilliseconds > int.MaxValue)
            {
                issues.Add($"HttpTimeout must be positive and finite (was {HttpTimeout}); the default {DEFAULT_HTTP_TIMEOUT.TotalSeconds:0}s is used instead");
            }
            if (BatchSize < 1)
            {
                issues.Add($"BatchSize must be >= 1 (was {BatchSize})");
            }
            if (FlushInterval < TimeSpan.Zero)
            {
                issues.Add($"FlushInterval must not be negative (was {FlushInterval})");
            }
            if (MaxQueueCapacity < 1)
            {
                issues.Add($"MaxQueueCapacity must be >= 1 (was {MaxQueueCapacity})");
            }
            if (MaxRetryAttempts < 1)
            {
                issues.Add($"MaxRetryAttempts must be >= 1 (was {MaxRetryAttempts})");
            }
            if (InitialRetryDelay < TimeSpan.Zero)
            {
                issues.Add($"InitialRetryDelay must not be negative (was {InitialRetryDelay})");
            }
            if (MaxRetryDelay < InitialRetryDelay)
            {
                issues.Add($"MaxRetryDelay ({MaxRetryDelay}) must not be below InitialRetryDelay ({InitialRetryDelay})");
            }
            if (CircuitBreakerThreshold < 1)
            {
                issues.Add($"CircuitBreakerThreshold must be >= 1 (was {CircuitBreakerThreshold})");
            }
            if (CircuitBreakerCooldown < TimeSpan.Zero)
            {
                issues.Add($"CircuitBreakerCooldown must not be negative (was {CircuitBreakerCooldown})");
            }
            if (DeadLetterCapacity < 1)
            {
                issues.Add($"DeadLetterCapacity must be >= 1 (was {DeadLetterCapacity})");
            }
            if (SimulatedFailPercent < 0 || SimulatedFailPercent > 100)
            {
                issues.Add($"SimulatedFailPercent must be within 0..100 (was {SimulatedFailPercent})");
            }
            if (ShutdownDrainTimeout < TimeSpan.Zero)
            {
                issues.Add($"ShutdownDrainTimeout must not be negative (was {ShutdownDrainTimeout})");
            }
            if (MaxEventNameUtf8Bytes < 1 || MaxEventNameUtf8Bytes > EventNamePolicy.MAX_UTF8_BYTE_COUNT)
            {
                issues.Add($"MaxEventNameUtf8Bytes must be within 1..{EventNamePolicy.MAX_UTF8_BYTE_COUNT} (was {MaxEventNameUtf8Bytes}); it is clamped to that range");
            }
            if (MaxParametersPerEvent < 1)
            {
                issues.Add($"MaxParametersPerEvent must be >= 1 (was {MaxParametersPerEvent})");
            }
            if (MaxNestedItemsPerValue < 1)
            {
                issues.Add($"MaxNestedItemsPerValue must be >= 1 (was {MaxNestedItemsPerValue})");
            }
            if (MaxSerializedValueUtf8Bytes < 1)
            {
                issues.Add($"MaxSerializedValueUtf8Bytes must be >= 1 (was {MaxSerializedValueUtf8Bytes})");
            }
            if (MaxLogicalPayloadUtf8Bytes < 1)
            {
                issues.Add($"MaxLogicalPayloadUtf8Bytes must be >= 1 (was {MaxLogicalPayloadUtf8Bytes})");
            }
            return issues;
        }
    }
}
