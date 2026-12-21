using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Magicweave.Editor
{
    /// <summary>The inspector of <see cref="MagicweaveSettings"/>: the fields, the client secret masked, and a plain warning
    /// when the PostHog field holds a personal API key or the proxy field carries credentials (the same check
    /// <c>MagicweaveOptions.FromSettings</c> refuses on).</summary>
    [CustomEditor(typeof(MagicweaveSettings))]
    public sealed class MagicweaveSettingsEditor : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();
            Field("baseUrl", "Base URL");
            Field("clientId", "Client Id");
            var secret = serializedObject.FindProperty("clientSecret");
            secret.stringValue = EditorGUILayout.PasswordField(
                new GUIContent("Client Secret", secret.tooltip), secret.stringValue);
            Field("realtimeUrl", "Realtime URL");
            Field("proxyUrl", "Realtime Proxy URL");
            EditorGUILayout.Space();
            Field("postHogKey", "PostHog Key");
            Field("postHogHost", "PostHog Host");
            serializedObject.ApplyModifiedProperties();

            var settings = (MagicweaveSettings)target;
            var bad = settings.UnshippableKeyFields();
            bool postHog = bad.Contains(MagicweaveSettingsCheck.PostHogKeyField);
            bool proxy = bad.Contains(MagicweaveSettingsCheck.ProxyUrlField);
            if (postHog)
                EditorGUILayout.HelpBox(
                    MagicweaveSettingsCheck.PostHogKeyField + " holds a PostHog personal API key (phx_). It must not ship inside a game: anyone can read "
                    + "it out of the build. Use the project's public key (phc_). Connecting with these settings will fail with "
                    + "invalid_configuration.", MessageType.Error);
            if (proxy)
                EditorGUILayout.HelpBox(
                    MagicweaveSettingsCheck.ProxyUrlField + " carries credentials (user:pass@). This asset ships inside the game, so anyone can read "
                    + "them out of the build. Keep only http://host:port here and set the credentials in code at runtime "
                    + "(MagicweaveSocketOptions.ProxyUrl). ApplyProxy() and Connecting with these settings will fail with invalid_configuration.",
                    MessageType.Error);
            if (!postHog && !proxy)
                EditorGUILayout.HelpBox(
                    "The client secret is the environment's client key and ships inside the game. Never paste a server key here: "
                    + "client and server keys look alike, so the SDK only catches a server key on the first Report "
                    + "(server_credential_in_game_build).",
                    MessageType.Info);
            if (string.IsNullOrWhiteSpace(settings.BaseUrl) || string.IsNullOrWhiteSpace(settings.ClientId))
                EditorGUILayout.HelpBox("Base URL and Client Id are required to connect.", MessageType.Warning);
        }

        private void Field(string name, string label)
        {
            var p = serializedObject.FindProperty(name);
            EditorGUILayout.PropertyField(p, new GUIContent(label, p.tooltip));
        }
    }
}
