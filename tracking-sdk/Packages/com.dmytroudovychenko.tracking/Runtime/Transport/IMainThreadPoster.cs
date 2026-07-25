using System;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Seam for scheduling work on Unity's main thread, where <c>UnityWebRequest</c> must be driven.
    /// Production WebGL is already cooperative; the seam also keeps transport tests engine-independent.
    /// </summary>
    public interface IMainThreadPoster
    {
        void Post(Action action);
    }
}
