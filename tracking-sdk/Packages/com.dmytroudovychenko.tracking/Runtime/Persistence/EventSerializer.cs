using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Serializes events to/from JSON using Unity's dependency-free <see cref="JsonUtility"/>, with
    /// strict envelope versioning in both directions.
    /// </summary>
    /// <remarks>
    /// <see cref="JsonUtility"/> cannot serialize a <c>Dictionary&lt;string, object&gt;</c>, so each payload
    /// entry is flattened to a type-tagged key/value triple (<c>k</c>, <c>t</c>, <c>v</c>). Payload values
    /// are coerced to a primitive whitelist before an event is built (see <see cref="PayloadCoercion"/>),
    /// so the wire types are string / bool / int / long / float / double — nested data rides as a JSON
    /// <em>string</em> (type <c>s</c>); there is no longer a nested <c>j</c> wire type.
    /// </remarks>
    internal static class EventSerializer
    {
        /// <summary>Version stamped into the batch envelope. The reader is strict: a payload whose
        /// <c>version</c> is not this value is rejected wholesale (treated as no backlog), never half-parsed.</summary>
        public const int FORMAT_VERSION = 2;

        /// <summary>Diagnostic outcome of a read: whether the JSON parsed, the events, how many event
        /// records were skipped as invalid, and the rejected batch version (when the envelope was rejected).</summary>
        public readonly struct ReadResult
        {
            public ReadResult(bool parsed, List<TrackingEvent> events, int skippedInvalidCount, int? rejectedVersion)
            {
                Parsed = parsed;
                Events = events ?? new List<TrackingEvent>();
                SkippedInvalidCount = skippedInvalidCount;
                RejectedVersion = rejectedVersion;
            }

            /// <summary>Whether the JSON parsed into a usable batch envelope (a corrupt/foreign/wrong-version body is <c>false</c>).</summary>
            public bool Parsed { get; }
            public List<TrackingEvent> Events { get; }

            /// <summary>Count of event records skipped for malformed identity, name, timestamp, or payload.</summary>
            public int SkippedInvalidCount { get; }

            /// <summary>The rejected envelope version when <c>version != FORMAT_VERSION</c>, else <c>null</c>.</summary>
            public int? RejectedVersion { get; }
        }

        [Serializable]
        private sealed class PayloadEntry
        {
            public string k;
            public string t;
            public string v;
        }

        [Serializable]
        private sealed class SerializedEvent
        {
            public string id;
            public string type;
            public string name;
            public long ts;
            public string sessionId;
            public string userId;
            public string sdkVersion;
            public string platform;
            public string appVersion;
            public string deviceModel;
            public string osVersion;
            public string networkType;
            public string timezone;
            public string locale;
            public string bundleId;
            public List<PayloadEntry> payload;
        }

        [Serializable]
        private sealed class Batch
        {
            public int version;
            public List<SerializedEvent> events;
        }

        public static string ToJson(IReadOnlyList<TrackingEvent> events)
        {
            Batch batch = new Batch { version = FORMAT_VERSION, events = new List<SerializedEvent>(events?.Count ?? 0) };

            if (events != null)
            {
                foreach (TrackingEvent e in events)
                {
                    SerializedEvent serializedEvent = new SerializedEvent
                    {
                        id = e.Id,
                        type = e.Type,
                        name = e.Name,
                        ts = e.TimestampUtc.ToUnixTimeMilliseconds(),
                        sessionId = e.SessionId,
                        userId = e.UserId,
                        sdkVersion = e.SdkVersion,
                        platform = e.Platform,
                        appVersion = e.AppVersion,
                        deviceModel = e.DeviceModel,
                        osVersion = e.OsVersion,
                        networkType = e.NetworkType,
                        timezone = e.Timezone,
                        locale = e.Locale,
                        bundleId = e.BundleId,
                        payload = new List<PayloadEntry>(e.Payload.Count),
                    };
                    foreach (KeyValuePair<string, object> entry in e.Payload)
                    {
                        serializedEvent.payload.Add(Encode(entry.Key, entry.Value));
                    }
                    batch.events.Add(serializedEvent);
                }
            }

            return JsonUtility.ToJson(batch);
        }

        public static List<TrackingEvent> FromJson(string json) => Read(json).Events;

        /// <summary>Like <see cref="FromJson"/>, but reports whether the payload parsed at all — lets stores
        /// distinguish a legitimately empty backlog from a corrupt/foreign/wrong-version one.</summary>
        public static bool TryFromJson(string json, out List<TrackingEvent> events)
        {
            ReadResult result = Read(json);
            events = result.Events;
            return result.Parsed;
        }

        /// <summary>Full diagnostic read: the serializer has no logger, so the callers
        /// (<see cref="FileEventStore"/> / <see cref="EncryptingEventStore"/>) log the skip/reject counts.</summary>
        public static ReadResult Read(string json)
        {
            if (string.IsNullOrEmpty(json))
            {
                return new ReadResult(true, new List<TrackingEvent>(), 0, null);
            }

            Batch batch;
            try
            {
                batch = JsonUtility.FromJson<Batch>(json);
            }
            catch
            {
                return new ReadResult(false, null, 0, null); // corrupt / unparseable — caller treats as "no backlog"
            }

            if (batch == null)
            {
                return new ReadResult(false, null, 0, null);
            }

            if (batch.version != FORMAT_VERSION)
            {
                // Strict: a v0/v1 dev file (or a synthetic future version) is rejected whole, never half-parsed.
                return new ReadResult(false, null, 0, batch.version);
            }

            if (batch.events == null)
            {
                return new ReadResult(false, null, 0, null);
            }

            List<TrackingEvent> result = new List<TrackingEvent>(batch.events.Count);
            int skipped = 0;
            foreach (SerializedEvent e in batch.events)
            {
                if (e == null
                    || string.IsNullOrEmpty(e.id)
                    || (e.type != TrackingEventType.EVENT && e.type != TrackingEventType.DATA_DELETION_REQUEST))
                {
                    skipped++;
                    continue;
                }

                // An "event" record must carry a valid name (the protocol cap 128, never the configured cap —
                // tightening the config later must not destroy previously-persisted valid events). Control
                // events may have an empty name.
                string name;
                if (e.type == TrackingEventType.EVENT)
                {
                    if (!EventNamePolicy.TryNormalize(e.name, EventNamePolicy.MAX_UTF8_BYTE_COUNT, out name))
                    {
                        skipped++;
                        continue;
                    }
                }
                else
                {
                    name = e.name == null ? string.Empty : e.name.Trim();
                }

                if (e.ts <= 0)
                {
                    skipped++;
                    continue;
                }

                DateTimeOffset timestamp;
                try
                {
                    timestamp = DateTimeOffset.FromUnixTimeMilliseconds(e.ts);
                }
                catch (ArgumentOutOfRangeException)
                {
                    skipped++;
                    continue; // corrupt ts on one event must not discard the rest of the backlog
                }

                if (e.payload == null)
                {
                    skipped++;
                    continue;
                }

                Dictionary<string, object> payload = new Dictionary<string, object>(e.payload.Count);
                bool payloadValid = true;
                foreach (PayloadEntry entry in e.payload)
                {
                    if (!TryDecode(entry, out object decoded) || payload.ContainsKey(entry.k))
                    {
                        payloadValid = false;
                        break;
                    }
                    payload.Add(entry.k, decoded);
                }
                if (!payloadValid)
                {
                    skipped++;
                    continue;
                }

                result.Add(new TrackingEvent(
                    e.id,
                    e.type,
                    name,
                    timestamp,
                    e.sessionId,
                    e.userId,
                    e.sdkVersion,
                    e.platform,
                    e.appVersion,
                    e.deviceModel,
                    e.osVersion,
                    e.networkType,
                    e.timezone,
                    e.locale,
                    e.bundleId,
                    payload));
            }

            return new ReadResult(true, result, skipped, null);
        }

        private static PayloadEntry Encode(string key, object value)
        {
            switch (value)
            {
                // Poison marker, NOT a stub: no reader accepts "n", so a null value fails the whole event
                // loudly instead of reaching the database. Do not "clean up" — DESIGN.md §17.
                case null: return new PayloadEntry { k = key, t = "n", v = string.Empty };
                case string s: return new PayloadEntry { k = key, t = "s", v = s };
                case bool b: return new PayloadEntry { k = key, t = "b", v = b ? "1" : "0" };
                case int i: return new PayloadEntry { k = key, t = "i", v = i.ToString(CultureInfo.InvariantCulture) };
                case long l: return new PayloadEntry { k = key, t = "l", v = l.ToString(CultureInfo.InvariantCulture) };
                case float f: return new PayloadEntry { k = key, t = "f", v = f.ToString("R", CultureInfo.InvariantCulture) };
                case double d: return new PayloadEntry { k = key, t = "d", v = d.ToString("R", CultureInfo.InvariantCulture) };
                // Coercion guarantees primitives before an event is built; this is a defensive fallback only.
                default: return new PayloadEntry { k = key, t = "s", v = Convert.ToString(value, CultureInfo.InvariantCulture) };
            }
        }

        private static bool TryDecode(PayloadEntry entry, out object decoded)
        {
            decoded = null;
            if (entry == null || string.IsNullOrWhiteSpace(entry.k) || entry.v == null)
            {
                return false;
            }

            switch (entry.t)
            {
                case "s":
                    decoded = entry.v;
                    return true;
                case "b":
                    if (entry.v != "0" && entry.v != "1")
                    {
                        return false;
                    }
                    decoded = entry.v == "1";
                    return true;
                case "i":
                    if (!HasIntegerSyntax(entry.v)
                        || !int.TryParse(entry.v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int i))
                    {
                        return false;
                    }
                    decoded = i;
                    return true;
                case "l":
                    if (!HasIntegerSyntax(entry.v)
                        || !long.TryParse(entry.v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long l))
                    {
                        return false;
                    }
                    decoded = l;
                    return true;
                case "f":
                    if (TryParseSpecialDouble(entry.v, out double specialFloat))
                    {
                        decoded = (float)specialFloat;
                        return true;
                    }
                    if (!HasFloatingPointSyntax(entry.v)
                        || !float.TryParse(entry.v, NumberStyles.Float, CultureInfo.InvariantCulture, out float f)
                        || float.IsNaN(f)
                        || float.IsInfinity(f))
                    {
                        return false;
                    }
                    decoded = f;
                    return true;
                case "d":
                    if (TryParseSpecialDouble(entry.v, out double specialDouble))
                    {
                        decoded = specialDouble;
                        return true;
                    }
                    if (!HasFloatingPointSyntax(entry.v)
                        || !double.TryParse(entry.v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                        || double.IsNaN(d)
                        || double.IsInfinity(d))
                    {
                        return false;
                    }
                    decoded = d;
                    return true;
                default:
                    return false;
            }
        }

        private static bool HasIntegerSyntax(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return false;
            }
            int firstDigit = value[0] == '-' ? 1 : 0;
            if (firstDigit == value.Length)
            {
                return false;
            }
            for (int i = firstDigit; i < value.Length; i++)
            {
                if (value[i] < '0' || value[i] > '9')
                {
                    return false;
                }
            }
            return true;
        }

        private static bool HasFloatingPointSyntax(string value)
        {
            if (string.IsNullOrEmpty(value) || value[0] == '+')
            {
                return false;
            }
            return !char.IsWhiteSpace(value[0]) && !char.IsWhiteSpace(value[value.Length - 1]);
        }

        // TryParse can't read the "R"-format specials ("NaN"/"Infinity") on Mono — map them explicitly so
        // a persisted NaN/Infinity round-trips as a number, not silently degrades to a string.
        private static bool TryParseSpecialDouble(string value, out double result)
        {
            switch (value)
            {
                case "NaN": result = double.NaN; return true;
                case "Infinity": result = double.PositiveInfinity; return true;
                case "-Infinity": result = double.NegativeInfinity; return true;
                default: result = 0d; return false;
            }
        }
    }
}
