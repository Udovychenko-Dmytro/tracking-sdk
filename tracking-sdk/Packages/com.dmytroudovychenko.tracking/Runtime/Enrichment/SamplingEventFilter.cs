using System;
using System.Collections.Generic;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Probabilistic per-event-name sampling filter: keeps roughly <c>rate × 100%</c> of events of each
    /// configured name (1 = keep all, 0 = drop all); unconfigured names use <paramref name="defaultRate"/>.
    /// </summary>
    /// <remarks>Sampling is client-side load shedding for high-frequency events (heartbeats, frame
    /// ticks); sampled-out events count under the <c>Filtered</c> metric, not <c>Dropped</c>.</remarks>
    public sealed class SamplingEventFilter : IEventFilter
    {
        private readonly Dictionary<string, double> m_ratesByName;
        private readonly double m_defaultRate;
        private readonly Func<double> m_randomSource;
        private readonly object m_randomGate = new object();
        private readonly Random m_random;

        /// <param name="ratesByName">Sample rate per <see cref="TrackingEvent.Name"/>, each clamped to 0..1
        /// (copied — later caller mutation has no effect).</param>
        /// <param name="defaultRate">Rate applied to names absent from <paramref name="ratesByName"/> (default: keep all).</param>
        /// <param name="randomSource">Deterministic seam for tests — returns the next value in [0, 1).</param>
        public SamplingEventFilter(
            IReadOnlyDictionary<string, double> ratesByName = null,
            double defaultRate = 1.0,
            Func<double> randomSource = null)
        {
            // Defensive copy + one-time clamp: the send path reads this from any thread, so a caller
            // mutating its dictionary later must not race sampling decisions.
            if (ratesByName != null)
            {
                m_ratesByName = new Dictionary<string, double>(ratesByName.Count);
                foreach (KeyValuePair<string, double> entry in ratesByName)
                {
                    m_ratesByName[entry.Key] = Clamp01(entry.Value);
                }
            }
            m_defaultRate = Clamp01(defaultRate);
            m_randomSource = randomSource;
            m_random = randomSource == null ? new Random() : null;
        }

        /// <inheritdoc />
        public bool ShouldTrack(TrackingEvent trackingEvent)
        {
            double rate = m_defaultRate;
            if (m_ratesByName != null && trackingEvent != null
                && m_ratesByName.TryGetValue(trackingEvent.Name, out double configured))
            {
                rate = configured;
            }
            if (rate >= 1d) return true;
            if (rate <= 0d) return false;
            return NextRandom() < rate;
        }

        private double NextRandom()
        {
            if (m_randomSource != null) return m_randomSource();
            // Random is not thread-safe; sends can arrive from any thread.
            lock (m_randomGate)
            {
                return m_random.NextDouble();
            }
        }

        // NaN fails every comparison, so it would silently drop everything — normalize it to
        // "keep all" instead (fail-open, same rule as a throwing filter).
        private static double Clamp01(double value)
        {
            if (double.IsNaN(value)) return 1d;
            return value < 0d ? 0d : (value > 1d ? 1d : value);
        }
    }
}
