using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Durable <see cref="IRawEventStore"/> backed by a JSON file (default: under
    /// <see cref="Application.persistentDataPath"/>). Writes are atomic (temp file + move) and reads are
    /// resilient: a missing or corrupt file is treated as "no backlog" rather than throwing.
    /// </summary>
    /// <remarks>Failed writes and clears are logged and rethrown so the owning tracker can retry without
    /// falsely treating stale durable data as removed.</remarks>
    public sealed class FileEventStore : IRawEventStore
    {
        public const string DEFAULT_FILE_NAME = "tracking-events.json";
        public const string DEAD_LETTER_FILE_NAME = "tracking-deadletter.json";

        /// <summary>Default path of the durable dead-letter file (sibling of the main backlog file).</summary>
        public static string DefaultDeadLetterPath => Path.Combine(Application.persistentDataPath, DEAD_LETTER_FILE_NAME);

        private readonly string m_path;
        private readonly object m_gate = new object();
        private readonly ITrackingLogger m_logger;

        /// <param name="filePath">Full file path; defaults to persistentDataPath/<see cref="DEFAULT_FILE_NAME"/>.</param>
        /// <param name="logger">Diagnostics sink for I/O failures; defaults to <see cref="UnityTrackingLogger"/>.</param>
        public FileEventStore(string filePath = null, ITrackingLogger logger = null)
        {
            m_path = string.IsNullOrEmpty(filePath)
                ? Path.Combine(Application.persistentDataPath, DEFAULT_FILE_NAME)
                : filePath;
            m_logger = logger ?? UnityTrackingLogger.Instance;
        }

        public string FilePath => m_path;

        public void Save(IReadOnlyList<TrackingEvent> events) => SaveRaw(EventSerializer.ToJson(events));

        public IReadOnlyList<TrackingEvent> Load()
        {
            if (!TryLoadRaw(out string raw) || string.IsNullOrEmpty(raw))
            {
                return new List<TrackingEvent>();
            }
            EventSerializer.ReadResult result = EventSerializer.Read(raw);
            if (result.Parsed)
            {
                if (result.SkippedInvalidCount > 0)
                {
                    m_logger.Log(TrackingLogLevel.Warning,
                        $"FileEventStore.Load: skipped {result.SkippedInvalidCount} malformed persisted event(s).");
                }
                return result.Events;
            }
            // Never silent: an unreadable backlog is discarded, but the owner should know events were lost.
            if (result.RejectedVersion.HasValue)
            {
                m_logger.Log(TrackingLogLevel.Warning,
                    $"FileEventStore.Load: backlog envelope version {result.RejectedVersion.Value} is not the expected {EventSerializer.FORMAT_VERSION} — ignoring it; those events are lost.");
            }
            else
            {
                m_logger.Log(TrackingLogLevel.Warning,
                    "FileEventStore.Load: backlog file is unreadable (corrupt, or persisted encrypted while EncryptionKey is now unset) — ignoring it; those events are lost.");
            }
            return result.Events;
        }

        public void SaveRaw(string serializedPayload)
        {
            try
            {
                lock (m_gate)
                {
                    string dir = Path.GetDirectoryName(m_path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    string tempPath = m_path + ".tmp";
                    File.WriteAllText(tempPath, serializedPayload);
                    if (File.Exists(m_path))
                    {
                        // File.Replace is atomic and never leaves the destination absent — unlike
                        // delete-then-move, a crash here cannot lose the existing backlog.
                        File.Replace(tempPath, m_path, null);
                    }
                    else
                    {
                        File.Move(tempPath, m_path);
                    }
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "FileEventStore.Save failed", e);
                throw;
            }
        }

        public bool TryLoadRaw(out string serializedPayload)
        {
            try
            {
                lock (m_gate)
                {
                    serializedPayload = File.Exists(m_path) ? File.ReadAllText(m_path) : null;
                    if (!string.IsNullOrEmpty(serializedPayload))
                    {
                        return true;
                    }
                    // Crash recovery: a missing/empty destination with a complete temp snapshot beside it
                    // means the crash hit between the temp write and the rename — recover, don't lose it.
                    string tempPath = m_path + ".tmp";
                    if (File.Exists(tempPath))
                    {
                        string tempPayload = File.ReadAllText(tempPath);
                        if (!string.IsNullOrEmpty(tempPayload))
                        {
                            m_logger.Log(TrackingLogLevel.Warning,
                                "FileEventStore.Load: recovered the backlog from an interrupted save (temp snapshot).");
                            serializedPayload = tempPayload;
                            return true;
                        }
                    }
                    return serializedPayload != null; // an existing-but-empty file still counts as "present"
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "FileEventStore.Load failed", e);
                serializedPayload = null;
                return false;
            }
        }

        public void Clear()
        {
            try
            {
                lock (m_gate)
                {
                    File.Delete(m_path);
                    // The temp snapshot must go too: Load's crash-recovery would otherwise resurrect
                    // purged ("delete my data") events from a stale .tmp left by an interrupted save.
                    string tempPath = m_path + ".tmp";
                    File.Delete(tempPath);
                }
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "FileEventStore.Clear failed", e);
                throw;
            }
        }
    }
}
