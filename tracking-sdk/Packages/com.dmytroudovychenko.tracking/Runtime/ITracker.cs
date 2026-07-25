using System.Collections.Generic;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Public tracking API. These four overloads are the entire surface a consumer needs; everything
    /// else (queueing, batching, retries, persistence, lifecycle flush) lives behind this seam.
    /// </summary>
    /// <remarks>
    /// The event <c>name</c> is a first-class, validated wire field (trimmed, non-empty, ≤128 UTF-8 bytes).
    /// Parameter values are coerced to a primitive whitelist at enqueue; a name-only event is valid.
    /// </remarks>
    public interface ITracker
    {
        /// <summary>Records a named event, fire-and-forget. Non-blocking; never waits on the network.</summary>
        /// <param name="name">Trimmed, non-empty, ≤128-UTF-8-byte event name.</param>
        /// <returns><c>true</c> if accepted into the queue; <c>false</c> when disabled,
        /// invalid/filtered, rejected by overflow policy, or racing disposal.</returns>
        bool SendEvent(string name);

        /// <summary>Records a named event with parameters, fire-and-forget.</summary>
        /// <param name="parameters">May be null/empty. Values are coerced to primitives; invalid entries drop.</param>
        /// <returns>The same acceptance result as <see cref="SendEvent(string)"/>.</returns>
        bool SendEvent(string name, Dictionary<string, object> parameters);

        /// <summary>Records a named event and reports delivery.</summary>
        /// <returns>A task resolving <c>true</c> when the batch is delivered and this event was accepted
        /// by the server; <c>false</c> on immediate rejection, exhaustion, eviction, purge, cancellation
        /// or disposal, server rejection, or an inconsistent acknowledgement.</returns>
        Task<bool> SendEventAsync(string name);

        /// <summary>Records a named event with parameters and reports delivery.</summary>
        /// <returns>The same delivery result as <see cref="SendEventAsync(string)"/>.</returns>
        Task<bool> SendEventAsync(string name, Dictionary<string, object> parameters);
    }
}
