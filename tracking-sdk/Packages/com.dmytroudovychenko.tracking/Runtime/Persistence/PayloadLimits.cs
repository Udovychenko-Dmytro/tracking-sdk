namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Immutable snapshot of the payload size caps, built once from a <see cref="TrackingConfig"/> and
    /// passed down so coercion carries no static/global limit state (multiple trackers with different
    /// configs coexist, and <see cref="PayloadCoercion.TryCoerce"/> stays thread-safe by construction).
    /// </summary>
    internal readonly struct PayloadLimits
    {
        /// <summary>Max nodes (dict entries + list items) traversed when serializing one nested value.</summary>
        public int MaxNestedItemsPerValue { get; }

        /// <summary>Max UTF-8 byte size of a single coerced value (over it → the entry drops).</summary>
        public int MaxSerializedValueUtf8Bytes { get; }

        /// <summary>Max number of parameters on the final (post-enricher) event payload.</summary>
        public int MaxParametersPerEvent { get; }

        /// <summary>Approximate hot-path budget for the whole logical payload, in UTF-8 bytes.</summary>
        public int MaxLogicalPayloadUtf8Bytes { get; }

        public PayloadLimits(
            int maxNestedItemsPerValue,
            int maxSerializedValueUtf8Bytes,
            int maxParametersPerEvent,
            int maxLogicalPayloadUtf8Bytes)
        {
            MaxNestedItemsPerValue = maxNestedItemsPerValue;
            MaxSerializedValueUtf8Bytes = maxSerializedValueUtf8Bytes;
            MaxParametersPerEvent = maxParametersPerEvent;
            MaxLogicalPayloadUtf8Bytes = maxLogicalPayloadUtf8Bytes;
        }

        /// <summary>Builds the caps once from the tracker's configuration, using the <c>Effective*</c>
        /// values so a misconfigured (0 / negative) cap falls back to its default instead of dropping everything.</summary>
        public static PayloadLimits FromConfig(TrackingConfig config)
            => new PayloadLimits(
                config.EffectiveMaxNestedItemsPerValue,
                config.EffectiveMaxSerializedValueUtf8Bytes,
                config.EffectiveMaxParametersPerEvent,
                config.EffectiveMaxLogicalPayloadUtf8Bytes);
    }
}
