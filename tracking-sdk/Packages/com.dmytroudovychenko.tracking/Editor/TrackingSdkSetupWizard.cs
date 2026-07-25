using System;
using UnityEditor;
using UnityEngine;

namespace DmytroUdovychenko.Tracking.Editor
{
    /// <summary>Convenience window for finding/creating the <see cref="TrackingSdkSettings"/> asset — a
    /// setup aid only, no critical-path logic (no test coverage; see <c>DESIGN.md</c> §13).</summary>
    internal sealed class TrackingSdkSetupWizard : EditorWindow
    {
        // Composed from TrackingSdkSettings.RESOURCES_ASSET_NAME so the wizard can never drift from the
        // name Tracker.InitFromSettings actually loads via Resources.Load.
        private const string RESOURCES_FOLDER_PATH = "Assets/Resources";
        private const string SETTINGS_ASSET_PATH = RESOURCES_FOLDER_PATH + "/" + TrackingSdkSettings.RESOURCES_ASSET_NAME + ".asset";
        private const string RUNTIME_LOADABLE_ASSET_SUFFIX = "/Resources/" + TrackingSdkSettings.RESOURCES_ASSET_NAME + ".asset";

        private TrackingSdkSettings m_foundSettings;

        [MenuItem("Window/Tracking SDK/Setup Wizard")]
        private static void Open()
        {
            TrackingSdkSetupWizard window = GetWindow<TrackingSdkSetupWizard>(utility: true, title: "Tracking SDK Setup");
            window.minSize = new Vector2(360, 240);
        }

        private void OnEnable()
        {
            m_foundSettings = FindExistingSettings();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Tracking SDK Setup Wizard", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            EditorGUILayout.LabelField(m_foundSettings != null
                ? "Settings asset found."
                : "No TrackingSdkSettings asset found in this project.");

            EditorGUILayout.Space();
            if (GUILayout.Button("Find or Create Settings Asset"))
            {
                m_foundSettings = FindExistingSettings() ?? CreateSettingsAsset();
            }

            using (new EditorGUI.DisabledScope(m_foundSettings == null))
            {
                if (GUILayout.Button("Select Settings Asset"))
                {
                    Selection.activeObject = m_foundSettings;
                    EditorGUIUtility.PingObject(m_foundSettings);
                }
            }

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Getting Started", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "Configure the asset above, then call Tracker.InitFromSettings(); at startup " +
                "(or Tracker.Init(\"your-user-id\"); to skip the settings asset entirely).",
                MessageType.None);
        }

        private static TrackingSdkSettings FindExistingSettings()
        {
            // Only match an asset Tracker.InitFromSettings can actually load at runtime (Resources.Load reads
            // Resources/TrackingSdkSettings), not any asset of this type sitting outside a Resources folder.
            string[] guids = AssetDatabase.FindAssets("t:TrackingSdkSettings");
            foreach (string guid in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (path.EndsWith(RUNTIME_LOADABLE_ASSET_SUFFIX, StringComparison.Ordinal))
                {
                    return AssetDatabase.LoadAssetAtPath<TrackingSdkSettings>(path);
                }
            }
            return null;
        }

        private static TrackingSdkSettings CreateSettingsAsset()
        {
            if (!AssetDatabase.IsValidFolder(RESOURCES_FOLDER_PATH))
            {
                AssetDatabase.CreateFolder("Assets", "Resources");
            }
            TrackingSdkSettings settings = CreateInstance<TrackingSdkSettings>();
            AssetDatabase.CreateAsset(settings, SETTINGS_ASSET_PATH);
            AssetDatabase.SaveAssets();
            return settings;
        }
    }
}
