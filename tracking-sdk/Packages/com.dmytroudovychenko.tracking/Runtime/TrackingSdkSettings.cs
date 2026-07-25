using UnityEngine;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Optional convenience layer: an Inspector-editable settings asset that
    /// <see cref="Tracker.InitFromSettings"/> reads at startup. Never a required dependency —
    /// <see cref="TrackingConfig"/> stays the actual source of truth for advanced tuning.
    /// </summary>
    [CreateAssetMenu(fileName = RESOURCES_ASSET_NAME, menuName = "Tracking SDK/Settings")]
    public sealed class TrackingSdkSettings : ScriptableObject
    {
        /// <summary>Asset name <see cref="LoadDefault"/> loads from <c>Resources/</c> — the single source for
        /// every tool (wizard, menu) that creates or locates the asset.</summary>
        public const string RESOURCES_ASSET_NAME = "TrackingSdkSettings";

        [SerializeField] private string m_defaultUserId = string.Empty;
        [SerializeField] private ServerEnvironment m_defaultServer = ServerEnvironment.FakeServer;
        [SerializeField] private string m_customEndpoint = string.Empty;
        [SerializeField] private TrackingLogLevel m_minLogLevel = TrackingLogLevel.Warning;
        [SerializeField] private string m_apiKey = string.Empty;
        [SerializeField] private string m_encryptionKey = string.Empty;

        /// <summary>Default user id used when <see cref="Tracker.InitFromSettings"/> is called without an override.</summary>
        public string DefaultUserId => m_defaultUserId;

        /// <summary>Named server target used by <see cref="Tracker.InitFromSettings"/>.</summary>
        public ServerEnvironment DefaultServer => m_defaultServer;

        /// <summary>Custom endpoint used by <see cref="Tracker.InitFromSettings"/> when non-empty, overriding
        /// <see cref="DefaultServer"/>.</summary>
        public string CustomEndpoint => m_customEndpoint;

        /// <summary>Minimum log severity used by <see cref="Tracker.InitFromSettings"/>.</summary>
        public TrackingLogLevel MinLogLevel => m_minLogLevel;

        /// <summary>Project auth token used by <see cref="Tracker.InitFromSettings"/> (sent as the
        /// <see cref="TrackingConfig.API_KEY_HEADER_NAME"/> header when non-empty).</summary>
        public string ApiKey => m_apiKey;

        /// <summary>Key for encrypting the persisted backlog at rest, applied by <see cref="Tracker.InitFromSettings"/>
        /// (empty = no encryption). See <see cref="TrackingConfig.EncryptionKey"/> for the honest threat model.</summary>
        public string EncryptionKey => m_encryptionKey;

        /// <summary>Loads the project's settings asset from <c>Resources/TrackingSdkSettings</c>, or <c>null</c> if none exists.</summary>
        public static TrackingSdkSettings LoadDefault() => Resources.Load<TrackingSdkSettings>(RESOURCES_ASSET_NAME);
    }
}
