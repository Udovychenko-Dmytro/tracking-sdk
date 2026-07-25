using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>Deterministic <see cref="IConnectivityProbe"/> for InitAsync/IsServerReachableAsync tests — returns
    /// a settable result, records the pinged endpoint, and counts calls (to assert it was or wasn't consulted).</summary>
    internal sealed class FakeConnectivityProbe : IConnectivityProbe
    {
        public bool Reachable { get; set; } = true;
        public int CallCount { get; private set; }
        public string LastEndpoint { get; private set; }

        // When > 0, returns false until this many calls have been made, then true (models a server that
        // comes online after a few retries). When 0 (default), returns <see cref="Reachable"/>.
        public int BecomesReachableAtCall { get; set; }

        public Task<bool> IsReachableAsync(string endpoint, CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastEndpoint = endpoint;
            bool result = BecomesReachableAtCall > 0 ? CallCount >= BecomesReachableAtCall : Reachable;
            return Task.FromResult(result);
        }
    }
}
