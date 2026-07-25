using UnityEditor;
using UnityEngine;

namespace DmytroUdovychenko.Tracking.Editor
{
    /// <summary>Custom Inspector for <see cref="TrackingSdkSettings"/>, grouped by concern for a non-technical setup flow.</summary>
    [CustomEditor(typeof(TrackingSdkSettings))]
    internal sealed class TrackingSdkSettingsEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            EditorGUILayout.LabelField("Identity", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_defaultUserId"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Server", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_defaultServer"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_customEndpoint"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Diagnostics", EditorStyles.boldLabel);
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_minLogLevel"));

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Security", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "A client-side key ships in the same app binary as the game — this deters casual inspection, not a determined reverse engineer.",
                MessageType.Info);
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_apiKey"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("m_encryptionKey"));

            serializedObject.ApplyModifiedProperties();
        }
    }
}
