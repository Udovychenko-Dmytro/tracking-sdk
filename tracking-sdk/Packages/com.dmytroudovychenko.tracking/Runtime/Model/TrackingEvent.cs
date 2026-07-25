using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// A structurally immutable, enriched tracking event: the unit that flows through the queue, the dispatcher,
    /// and out to the transport. Carries a stable <see cref="Id"/> (used as the idempotency key so
    /// retries never double-count server-side), a first-class <see cref="Name"/>, plus a metadata envelope.
    /// </summary>
    /// <remarks>
    /// The constructor defensively copies the incoming dictionary into a
    /// <see cref="ReadOnlyDictionary{TKey,TValue}"/>, so its key/value associations cannot be changed
    /// through a retained dictionary reference. The tracking pipeline coerces values to immutable primitives
    /// before construction; direct callers remain responsible for not supplying mutable reference values.
    /// </remarks>
    public sealed class TrackingEvent
    {
        /// <summary>Globally-unique id; doubles as the server-side idempotency key.</summary>
        public string Id { get; }

        /// <summary>Logical kind of event — see <see cref="TrackingEventType"/>.</summary>
        public string Type { get; }

        /// <summary>First-class event name (never null; empty only for control events like data-deletion).</summary>
        public string Name { get; }

        /// <summary>UTC creation time, captured from the injected <see cref="IClock"/>.</summary>
        public DateTimeOffset TimestampUtc { get; }

        /// <summary>Identifier of the tracker session that produced this event.</summary>
        public string SessionId { get; }

        /// <summary>Identifier of the user this event belongs to.</summary>
        public string UserId { get; }

        /// <summary>Version of the SDK that produced this event.</summary>
        public string SdkVersion { get; }

        /// <summary>Runtime platform (e.g. Android, IPhonePlayer, OSXEditor).</summary>
        public string Platform { get; }

        /// <summary>Host application version.</summary>
        public string AppVersion { get; }

        /// <summary>Coarse device model (e.g. "iPhone14,5") — non-identifying device context.</summary>
        public string DeviceModel { get; }

        /// <summary>Operating-system name + version (e.g. "iOS 17.1").</summary>
        public string OsVersion { get; }

        /// <summary>Network type at Init (snapshotted once, not refreshed per event): <c>wifi</c> | <c>cellular</c> | <c>none</c>.</summary>
        public string NetworkType { get; }

        /// <summary>Local UTC offset (e.g. "UTC+02:00") — coarse region hint.</summary>
        public string Timezone { get; }

        /// <summary>Coarse locale / system language (e.g. "English").</summary>
        public string Locale { get; }

        /// <summary>Application bundle / package identifier.</summary>
        public string BundleId { get; }

        /// <summary>Event-specific key/value payload (a cast-proof read-only snapshot owned by this event).</summary>
        public IReadOnlyDictionary<string, object> Payload { get; }

        public TrackingEvent(
            string id,
            string type,
            string name,
            DateTimeOffset timestampUtc,
            string sessionId,
            string userId,
            string sdkVersion,
            string platform,
            string appVersion,
            string deviceModel,
            string osVersion,
            string networkType,
            string timezone,
            string locale,
            string bundleId,
            IReadOnlyDictionary<string, object> payload)
        {
            Id = id ?? throw new ArgumentNullException(nameof(id));
            Type = type ?? throw new ArgumentNullException(nameof(type));
            Name = name ?? string.Empty;
            TimestampUtc = timestampUtc;
            SessionId = sessionId ?? string.Empty;
            UserId = userId ?? string.Empty;
            SdkVersion = sdkVersion ?? string.Empty;
            Platform = platform ?? string.Empty;
            AppVersion = appVersion ?? string.Empty;
            DeviceModel = deviceModel ?? string.Empty;
            OsVersion = osVersion ?? string.Empty;
            NetworkType = networkType ?? string.Empty;
            Timezone = timezone ?? string.Empty;
            Locale = locale ?? string.Empty;
            BundleId = bundleId ?? string.Empty;
            Payload = CopyReadOnly(payload);
        }

        // Cast-proof snapshot: copy into a fresh dictionary and wrap read-only, so neither the caller's
        // dictionary nor a cast of the exposed IReadOnlyDictionary can mutate this event's payload.
        private static IReadOnlyDictionary<string, object> CopyReadOnly(IReadOnlyDictionary<string, object> payload)
        {
            if (payload == null || payload.Count == 0)
            {
                return s_emptyPayload;
            }
            Dictionary<string, object> copy = new Dictionary<string, object>(payload.Count);
            foreach (KeyValuePair<string, object> entry in payload)
            {
                copy[entry.Key] = entry.Value;
            }
            return new ReadOnlyDictionary<string, object>(copy);
        }

        private static readonly IReadOnlyDictionary<string, object> s_emptyPayload =
            new ReadOnlyDictionary<string, object>(new Dictionary<string, object>(0));

        public override string ToString()
            => string.IsNullOrEmpty(Name)
                ? $"TrackingEvent({Type} #{Id} @ {TimestampUtc:O})"
                : $"TrackingEvent({Type}:{Name} #{Id} @ {TimestampUtc:O})";
    }

    /// <summary>Well-known values for <see cref="TrackingEvent.Type"/>.</summary>
    public static class TrackingEventType
    {
        /// <summary>Type used for ordinary named events built by <c>SendEvent</c> /
        /// <c>SendEventAsync</c>; calls rejected before construction produce no event.</summary>
        public const string EVENT = "event";

        /// <summary>Produced by <see cref="TrackingSystem.RequestDataDeletionAsync"/> — tells the backend
        /// to scrub the user's server-side records (GDPR "right to be forgotten" signal).</summary>
        public const string DATA_DELETION_REQUEST = "data_deletion_request";
    }
}
