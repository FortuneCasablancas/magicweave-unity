using System;

namespace Magicweave
{
    /// <summary>What the three calls that run before a session need: the environment's address and its
    /// client credentials. The secret goes in the body of exactly those calls and nowhere else.</summary>
    public sealed class Credentials
    {
        public string BaseUrl { get; set; }
        public string ClientId { get; set; }
        public string ClientSecret { get; set; }

        /// <summary>The transport and clock; set by tests, filled in by the Unity adapter in the game.</summary>
        internal IHttpTransport Transport { get; set; }
        internal IMwRuntime Runtime { get; set; }
    }

    /// <summary>How the player signs in. <see cref="Provider"/> is a free string: <c>guest</c>, <c>google</c>,
    /// <c>apple</c>, <c>email</c>, or whatever <c>SignInProviders</c> returns.</summary>
    public sealed class SignIn
    {
        public string Provider { get; set; }

        /// <summary>Google: the id_token. Apple: the identityToken. Email: the six-digit code.</summary>
        public string Credential { get; set; }

        /// <summary>Guest: a stable per-install id. Email: the address.</summary>
        public string Identifier { get; set; }
    }

    /// <summary>The PostHog mirror. Off unless <c>PostHog</c> is set; a set <c>PostHog</c> needs a <see cref="Key"/>.</summary>
    public sealed class PostHogOptions
    {
        /// <summary>The project's public key, <c>phc_...</c>. A personal API key must never go in a build.</summary>
        public string Key { get; set; }

        /// <summary>Default <c>https://us.i.posthog.com</c>; must be https (loopback http is allowed for tests).</summary>
        public string Host { get; set; }

        /// <summary>The game already holds the player's consent (its own dialog). Default false.</summary>
        public bool Consent { get; set; }

        /// <summary>Store and restore the decision through <c>/v1/me/consent/analytics</c>. Default false.</summary>
        public bool Persist { get; set; }
    }

    public sealed class MagicweaveOptions
    {
        public string BaseUrl { get; set; }
        public string ClientId { get; set; }
        public string ClientSecret { get; set; }
        public SignIn SignIn { get; set; }

        /// <summary>Null means <see cref="MemoryTokenStore"/>.</summary>
        public ITokenStore TokenStore { get; set; }

        public string RealtimeUrl { get; set; }

        /// <summary>Called once, after the stored session was cleared, inline on the caller's context: the main
        /// thread, which <see cref="MagicweaveClient.Connect"/> requires. Not called for <c>SignOut</c>, not even
        /// when the game signs out while the store is still clearing. A handler that throws is reported to the SDK's log.</summary>
        public Action<MagicweaveException> OnSessionEnded { get; set; }

        /// <summary>Told about a token store that threw, inline on the caller's context (the main thread). The SDK
        /// carries on with the session in memory. With none set the fault goes to the SDK's log instead.</summary>
        public Action<Exception> OnStoreError { get; set; }

        /// <summary>The PostHog mirror; null means no analytics at all.</summary>
        public PostHogOptions PostHog { get; set; }

        /// <summary>The options a game's <c>MagicweaveSettings</c> asset describes (Assets &gt; Create &gt; Magicweave &gt; Settings),
        /// with the sign-in the game chooses. Empty fields become null (the SDK's defaults). A PostHog personal API key (phx_)
        /// throws <c>invalid_configuration</c> naming the field, never the value (<see cref="MagicweaveSettingsCheck"/>).</summary>
        public static MagicweaveOptions FromSettings(IMagicweaveSettings settings, SignIn signIn)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            MagicweaveSettingsCheck.Require(settings);
            var options = new MagicweaveOptions
            {
                BaseUrl = Blank(settings.BaseUrl),
                ClientId = Blank(settings.ClientId),
                ClientSecret = Blank(settings.ClientSecret),
                RealtimeUrl = Blank(settings.RealtimeUrl),
                SignIn = signIn,
            };
            if (Blank(settings.PostHogKey) != null)
                options.PostHog = new PostHogOptions { Key = settings.PostHogKey.Trim(), Host = Blank(settings.PostHogHost) };
            return options;
        }

        private static string Blank(string s)
        {
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        internal IHttpTransport Transport { get; set; }
        internal IMwRuntime Runtime { get; set; }

        /// <summary>Where listener and socket callbacks are posted; set by tests, supplied by the host in the game.</summary>
        internal MainThreadQueue Queue { get; set; }

        /// <summary>Makes one socket per realtime dial; set by tests, supplied by the Unity adapter in the game.</summary>
        internal Func<IWebSocket> SocketFactory { get; set; }
    }
}
