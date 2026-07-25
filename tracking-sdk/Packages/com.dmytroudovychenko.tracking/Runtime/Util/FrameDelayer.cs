using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// <see cref="IDelayer"/> for threadless platforms (WebGL): waits complete from a main-thread
    /// <see cref="Tick"/> instead of <c>Task.Delay</c>'s timer thread, which never fires there.
    /// </summary>
    internal sealed class FrameDelayer : IDelayer
    {
        private sealed class PendingDelay
        {
            public DateTimeOffset Deadline;
            public TaskCompletionSource<bool> Completion;
        }

        private readonly IClock m_clock;
        private readonly object m_gate = new object();
        private readonly List<PendingDelay> m_pending = new List<PendingDelay>();

        public FrameDelayer(IClock clock) => m_clock = clock ?? SystemClock.Instance;

        public Task DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested) return Task.FromCanceled(cancellationToken);
            if (duration <= TimeSpan.Zero) return Task.CompletedTask;

            // Inline completion (no RunContinuationsAsynchronously): the awaiter's continuation must run on
            // the completing main thread — this platform has no ThreadPool to run it anywhere else.
            PendingDelay pending = new PendingDelay
            {
                Deadline = m_clock.UtcNow + duration,
                Completion = new TaskCompletionSource<bool>(),
            };
            lock (m_gate)
            {
                m_pending.Add(pending);
            }
            if (cancellationToken.CanBeCanceled)
            {
                CancellationTokenRegistration registration =
                    cancellationToken.Register(() => pending.Completion.TrySetCanceled(cancellationToken));
                // Release the registration once the wait resolves either way — the dispatcher's token source
                // lives for the tracker's lifetime, so one leaked registration per retry backoff would accumulate.
                pending.Completion.Task.ContinueWith(
                    _ => registration.Dispose(),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            return pending.Completion.Task;
        }

        /// <summary>Completes every due (or already-cancelled) wait. Call once per frame on the main thread.</summary>
        public void Tick()
        {
            List<PendingDelay> due = null;
            DateTimeOffset now = m_clock.UtcNow;
            lock (m_gate)
            {
                for (int i = m_pending.Count - 1; i >= 0; i--)
                {
                    PendingDelay pending = m_pending[i];
                    if (now < pending.Deadline && !pending.Completion.Task.IsCompleted) continue;
                    m_pending.RemoveAt(i);
                    (due ?? (due = new List<PendingDelay>())).Add(pending);
                }
            }
            if (due == null) return;
            for (int i = 0; i < due.Count; i++)
            {
                due[i].Completion.TrySetResult(true); // no-op when the wait was already cancelled
            }
        }
    }
}
