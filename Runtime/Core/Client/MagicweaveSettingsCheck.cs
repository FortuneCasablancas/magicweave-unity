using System;
using System.Collections.Generic;
using System.Linq;

namespace Magicweave
{
    /// <summary>
    /// What a game's settings asset holds (<c>MagicweaveSettings</c> in the Unity adapter implements it). Kept in Core so
    /// <see cref="MagicweaveOptions.FromSettings"/> and the server-key check are plain C#, tested without the editor.
    /// </summary>
    public interface IMagicweaveSettings
    {
        string BaseUrl { get; }
        string ClientId { get; }

        /// <summary>The environment's <b>client</b> key. It ships inside the game; a server key must never go here.</summary>
        string ClientSecret { get; }

        string RealtimeUrl { get; }
        string PostHogKey { get; }
        string PostHogHost { get; }
    }

    /// <summary>
    /// A settings asset that also holds the realtime proxy address (the Unity <c>MagicweaveSettings</c> does). The address in an asset
    /// is shipped with the game, so it must not carry credentials: <c>user:pass@</c> is refused by the settings check, and the
    /// credentials are set in code at runtime only (<c>MagicweaveSocketOptions.ProxyUrl</c>).
    /// </summary>
    public interface IMagicweaveProxySettings
    {
        string ProxyUrl { get; }
    }

    /// <summary>
    /// The settings-time check for keys that must never ship in a game. Magicweave's client and server keys share one
    /// shape, so no check by shape can tell them apart: the tripwire for a Magicweave server key is the
    /// check in <c>Report</c>, which refuses an answer whose <c>trust</c> is not <c>reported</c>
    /// (<c>server_credential_in_game_build</c>), as in the TypeScript SDK. The one key a shape does identify is PostHog's: a project key (<c>phc_</c>) belongs in a game, a
    /// personal API key (<c>phx_</c>) never does. It names the field, never the value.
    /// </summary>
    public static class MagicweaveSettingsCheck
    {
        private const string PostHogPersonalKeyPrefix = "phx_";

        /// <summary>The field names <see cref="UnshippableKeyFields"/> returns (what the inspector shows).</summary>
        public const string PostHogKeyField = "PostHog Key";
        public const string ProxyUrlField = "Realtime Proxy URL";

        /// <summary>True when a proxy address carries credentials in its userinfo (<c>http://user:pass@host:port</c>): an <c>@</c>
        /// in the authority, which ends at the first <c>/</c>, <c>?</c> or <c>#</c>. Never throws and never echoes the value.</summary>
        public static bool ProxyUrlHasCredentials(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var v = value.Trim();
            int scheme = v.IndexOf("://", StringComparison.Ordinal);
            var rest = scheme < 0 ? v : v.Substring(scheme + 3);
            int end = rest.IndexOfAny(new[] { '/', '?', '#' });
            if (end >= 0) rest = rest.Substring(0, end);
            return rest.IndexOf('@') >= 0;
        }

        /// <summary>True when <paramref name="value"/> is a PostHog personal API key (<c>phx_</c>), which must not ship.</summary>
        public static bool LooksLikePostHogPersonalKey(string value)
        {
            return !string.IsNullOrWhiteSpace(value)
                && value.Trim().StartsWith(PostHogPersonalKeyPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The names of the fields that hold a key that must not ship, never their values. Empty means none.</summary>
        public static IReadOnlyList<string> UnshippableKeyFields(IMagicweaveSettings s)
        {
            var bad = new List<string>();
            if (s == null) return bad;
            if (LooksLikePostHogPersonalKey(s.PostHogKey)) bad.Add(PostHogKeyField);
            var proxy = s as IMagicweaveProxySettings;
            if (proxy != null && ProxyUrlHasCredentials(proxy.ProxyUrl)) bad.Add(ProxyUrlField);
            return bad;
        }

        internal const string Hint = "A PostHog personal API key must not ship inside a game: anyone can read it out of the binary. "
            + "Use the project's public key (it starts with phc_) and rotate the personal key you pasted.";

        internal const string ProxyHint = "The realtime proxy address in the settings asset ships with the game, so it takes no credentials. "
            + "Keep only http://host:port there and set the credentials in code at runtime: MagicweaveSocketOptions.ProxyUrl = \"http://user:pass@host:port\".";

        /// <summary>Throws <c>invalid_configuration</c> (never echoing a value) when a field holds a key that must not ship (a PostHog personal
        /// API key) or credentials that must not be stored in the asset (a proxy address with <c>user:pass@</c>).</summary>
        public static void Require(IMagicweaveSettings s)
        {
            var bad = UnshippableKeyFields(s);
            if (bad.Count == 0) return;
            var hint = (bad.Contains(PostHogKeyField) ? Hint : "")
                + (bad.Contains(ProxyUrlField) ? (bad.Contains(PostHogKeyField) ? " " : "") + ProxyHint : "");
            throw new MagicweaveException(0, ErrorCodes.InvalidConfiguration,
                "The Magicweave settings hold a key or credentials that must not ship in a game, in: " + string.Join(", ", bad) + ".", hint);
        }

        /// <summary>Throws <c>invalid_configuration</c> (naming the field, never the value) when a proxy address carries credentials.</summary>
        public static void RequireProxyUrl(string value)
        {
            if (!ProxyUrlHasCredentials(value)) return;
            throw new MagicweaveException(0, ErrorCodes.InvalidConfiguration,
                "The Magicweave settings hold credentials that must not ship in a game, in: " + ProxyUrlField + ".", ProxyHint);
        }
    }
}
