namespace DmytroUdovychenko.Tracking
{
    /// <summary>Outcome of a single <see cref="ITransport.SendAsync"/> attempt, so the dispatcher can
    /// distinguish "retry later" from "retrying cannot help" (e.g. a 401/413 rejection).</summary>
    public enum TransportSendResult
    {
        // 0 reserved as the unset/None sentinel.

        /// <summary>The batch was accepted by the server.</summary>
        Delivered = 1,

        /// <summary>Delivery failed but may succeed later (network error, timeout, 5xx, 408/429) — retry.</summary>
        TransientFailure = 2,

        /// <summary>The server deterministically rejects this request (other 4xx) — skip the retry budget.</summary>
        PermanentFailure = 3
    }
}
