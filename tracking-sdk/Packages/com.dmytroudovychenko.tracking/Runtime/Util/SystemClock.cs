using System;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>Production <see cref="IClock"/> backed by the system wall clock.</summary>
    public sealed class SystemClock : IClock
    {
        public static readonly SystemClock Instance = new SystemClock();

        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;

        public long MonotonicTicks
        {
            get
            {
                // Convert high-resolution stopwatch timestamp to 100ns ticks (TimeSpan ticks)
                return (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (10_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
            }
        }
    }
}
