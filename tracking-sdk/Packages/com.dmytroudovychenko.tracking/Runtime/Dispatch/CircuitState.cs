namespace DmytroUdovychenko.Tracking
{
    /// <summary>Circuit-breaker state gating delivery attempts when the transport keeps failing.</summary>
    public enum CircuitState
    {
        // 0 reserved as the unset/None sentinel.

        /// <summary>Healthy — requests flow.</summary>
        Closed = 1,

        /// <summary>Tripped — requests are blocked until the cooldown elapses.</summary>
        Open = 2,

        /// <summary>Cooldown elapsed — a recovery trial is eligible; the dispatcher serializes one.</summary>
        HalfOpen = 3
    }
}
