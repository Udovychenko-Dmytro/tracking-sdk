using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Lazily-created, hidden singleton that drains queued <see cref="Action"/>s and runs registered
    /// per-frame tickers on <see cref="Update"/> — the main-thread seam behind <see cref="WebGlHttpTransport"/>
    /// and the cooperative (threadless) delivery pump on WebGL.
    /// </summary>
    /// <remarks><see cref="GetOrCreate"/> must be called from the main thread — it creates a
    /// <see cref="GameObject"/>, which is only legal there.</remarks>
    internal sealed class MainThreadDispatcher : MonoBehaviour, IMainThreadPoster
    {
        private const string HOST_GAME_OBJECT_NAME = "DmytroUdovychenko.Tracking.MainThreadDispatcher";

        private static MainThreadDispatcher s_instance;

        private readonly ConcurrentQueue<Action> m_queue = new ConcurrentQueue<Action>();
        private readonly object m_tickersGate = new object();
        private readonly List<Action> m_tickers = new List<Action>();
        private Action[] m_tickersSnapshot = Array.Empty<Action>();

        /// <summary>Returns the singleton, creating its hidden host <see cref="GameObject"/> on first call.</summary>
        public static MainThreadDispatcher GetOrCreate()
        {
            if (s_instance != null)
            {
                return s_instance;
            }

            GameObject host = new GameObject(HOST_GAME_OBJECT_NAME);
            host.hideFlags = HideFlags.HideInHierarchy;
            if (Application.isPlaying)
            {
                // DontDestroyOnLoad is play-mode-only; calling it in edit mode logs an engine error.
                DontDestroyOnLoad(host);
            }
            s_instance = host.AddComponent<MainThreadDispatcher>();
            return s_instance;
        }

        public void Post(Action action)
        {
            if (this == null) throw new ObjectDisposedException(nameof(MainThreadDispatcher));
            if (action != null)
            {
                m_queue.Enqueue(action);
            }
        }

        /// <summary>Registers a callback invoked once per frame (the cooperative delivery pump's heartbeat).</summary>
        public void AddTicker(Action ticker)
        {
            if (ticker == null) return;
            lock (m_tickersGate)
            {
                m_tickers.Add(ticker);
                m_tickersSnapshot = m_tickers.ToArray();
            }
        }

        /// <summary>Unregisters a per-frame callback added by <see cref="AddTicker"/>.</summary>
        public void RemoveTicker(Action ticker)
        {
            if (ticker == null) return;
            lock (m_tickersGate)
            {
                m_tickers.Remove(ticker);
                m_tickersSnapshot = m_tickers.ToArray();
            }
        }

        private void Update()
        {
            while (m_queue.TryDequeue(out Action action))
            {
                try
                {
                    action();
                }
                catch (Exception)
                {
                    // Isolate one bad posted action from poisoning the rest of this frame's queue —
                    // callers (WebGlHttpTransport.Work) already self-guard; this is a backstop for reuse.
                }
            }

            Action[] tickers = m_tickersSnapshot; // snapshot: a ticker may add/remove during iteration
            for (int i = 0; i < tickers.Length; i++)
            {
                try
                {
                    tickers[i]();
                }
                catch (Exception)
                {
                    // Same isolation as above: one throwing ticker must not starve the others.
                }
            }
        }
    }
}
