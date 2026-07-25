using System;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Test <see cref="IMainThreadPoster"/> that runs the posted action inline — deterministic for tests,
    /// no real frame tick or <see cref="MainThreadDispatcher"/> <c>GameObject</c> needed.
    /// </summary>
    public sealed class SynchronousMainThreadPoster : IMainThreadPoster
    {
        public int PostCount { get; private set; }

        public void Post(Action action)
        {
            PostCount++;
            action();
        }
    }
}
