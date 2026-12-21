using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// The settings asset a studio creates (Assets &gt; Create &gt; Magicweave &gt; Settings): where the environment is and which
    /// client it signs in as. The studio's own asset, in its own project; the package ships none. Hand it to
    /// <c>MagicweaveOptions.FromSettings(asset, signIn)</c>.
    /// <para>The client secret is the environment's <b>client</b> key and ships inside the game. A server key must never go
    /// here. The settings check can only recognise one shape: a PostHog personal API key (<c>phx_</c>) in the PostHog key
    /// field, which <c>FromSettings</c> refuses and the inspector flags. A Magicweave server key looks like a client key and
    /// is caught by the SDK on the first Report, not here.</para>
    /// </summary>
    [CreateAssetMenu(fileName = "MagicweaveSettings", menuName = "Magicweave/Settings")]
    public sealed class MagicweaveSettings : ScriptableObject, IMagicweaveSettings, IMagicweaveProxySettings
    {
        [Tooltip("The environment's API address, e.g. https://api.example.com. Trailing slashes are removed.")]
        [SerializeField] private string baseUrl = "";

        [Tooltip("The client id from the Connect & SDKs screen.")]
        [SerializeField] private string clientId = "";

        [Tooltip("The CLIENT key from the Connect & SDKs screen. It ships in the game: never a server key.")]
        [SerializeField] private string clientSecret = "";

        [Tooltip("Optional. The realtime address when it is not derived from the base URL.")]
        [SerializeField] private string realtimeUrl = "";

        [Tooltip("Optional. The PostHog project key (phc_...). Empty means no analytics mirror. Never a personal API key (phx_...).")]
        [SerializeField] private string postHogKey = "";

        [Tooltip("Optional. Default https://us.i.posthog.com.")]
        [SerializeField] private string postHogHost = "";

        [Tooltip("Optional. An HTTP proxy for the realtime socket, http://host:port (the port is required). Empty means a direct connection. NO credentials here: this asset ships with the game, so user:pass@ is refused. Set credentials in code at runtime (MagicweaveSocketOptions.ProxyUrl). Call ApplyProxy() before Connect. Native players only.")]
        [SerializeField] private string proxyUrl = "";

        // Not serialized: assets this run has loaded, and whether ApplyProxy ran on this one (the first-dial warning reads both).
        private static readonly List<MagicweaveSettings> Loaded = new List<MagicweaveSettings>();
        [System.NonSerialized] private bool _proxyApplied;

        public string BaseUrl { get { return baseUrl; } set { baseUrl = value; } }
        public string ClientId { get { return clientId; } set { clientId = value; } }
        public string ClientSecret { get { return clientSecret; } set { clientSecret = value; } }
        public string RealtimeUrl { get { return realtimeUrl; } set { realtimeUrl = value; } }
        public string PostHogKey { get { return postHogKey; } set { postHogKey = value; } }
        public string PostHogHost { get { return postHogHost; } set { postHogHost = value; } }
        public string ProxyUrl { get { return proxyUrl; } set { proxyUrl = value; } }

        /// <summary>Hands <see cref="ProxyUrl"/> to the native realtime socket (<see cref="MagicweaveSocketOptions.ProxyUrl"/>).
        /// Call it once before <c>MagicweaveClient.Connect</c>; an empty field means a direct connection. It is not part of
        /// <c>MagicweaveOptions.FromSettings</c>: the proxy belongs to the platform socket, not to the portable options.
        /// Throws <c>invalid_configuration</c> if the field carries credentials (<c>user:pass@</c>): the asset ships with the game,
        /// so credentials are set in code (<see cref="MagicweaveSocketOptions.ProxyUrl"/>), never here.</summary>
        public void ApplyProxy()
        {
            MagicweaveSettingsCheck.RequireProxyUrl(proxyUrl); // refuses credentials in the field, naming it and never its value
            MagicweaveSocketOptions.ProxyUrl = proxyUrl;
            _proxyApplied = true;
        }

        /// <summary>The fields that hold a key or credentials that must not ship: a PostHog personal API key, a proxy address with
        /// <c>user:pass@</c>. Names only.</summary>
        public IReadOnlyList<string> UnshippableKeyFields()
        {
            return MagicweaveSettingsCheck.UnshippableKeyFields(this);
        }

        private void OnEnable()
        {
            if (!Loaded.Contains(this)) Loaded.Add(this);
        }

        private void OnDisable()
        {
            Loaded.Remove(this);
        }

        /// <summary>The warning for the first socket dial when a loaded settings asset has a proxy in its field and
        /// <see cref="ApplyProxy"/> was never called on it (so the dial goes direct), or null. Names no value.</summary>
        internal static string ProxyNotAppliedWarning()
        {
            Loaded.RemoveAll(a => a == null); // destroyed assets
            foreach (var a in Loaded)
                if (!a._proxyApplied && !string.IsNullOrWhiteSpace(a.proxyUrl) && !MagicweaveSettingsCheck.ProxyUrlHasCredentials(a.proxyUrl))
                    return "A Magicweave settings asset has a Realtime Proxy URL, but ApplyProxy() was not called before the realtime socket dialled: "
                        + "this connection goes direct. Call settings.ApplyProxy() before MagicweaveClient.Connect.";
            return null;
        }

        private void OnValidate()
        {
            var bad = UnshippableKeyFields();
            if (bad.Contains(MagicweaveSettingsCheck.PostHogKeyField))
                Debug.LogWarning("Magicweave settings: " + MagicweaveSettingsCheck.PostHogKeyField + " holds a PostHog personal API key (phx_), "
                    + "which must not ship inside a game; use the project's public key (phc_).", this);
            if (bad.Contains(MagicweaveSettingsCheck.ProxyUrlField))
                Debug.LogWarning("Magicweave settings: " + MagicweaveSettingsCheck.ProxyUrlField + " carries credentials (user:pass@). "
                    + "The asset ships with the game: keep only http://host:port here and set the credentials in code at runtime "
                    + "(MagicweaveSocketOptions.ProxyUrl).", this);
        }
    }
}
