using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// The token stores. <see cref="MagicweaveOptions.TokenStore"/> defaults to <see cref="Memory"/>: the session lives as long as
    /// the process. A game that wants players to stay signed in across runs passes <see cref="Platform"/>:
    /// <code>TokenStore = TokenStores.Platform("my-game")</code>
    /// <para>None of these is a vault. PlayerPrefs and the browser store keep the session as plain text, readable by anyone who can read
    /// the device's PlayerPrefs file or the page's scripts; the Android store encrypts it with a key that never leaves the Keystore.
    /// Treat a stored session like a saved password.</para>
    /// <para>A store that cannot read, write or decode the session never fails a call: the SDK reports the error to
    /// <see cref="MagicweaveOptions.OnStoreError"/> (or its log) and carries on. A stored session that is corrupt or cannot be
    /// decrypted counts as no session: a guest signs in again. A read that fails for a reason that may pass (storage busy, an I/O
    /// error) is not corruption: the SDK then signs in but writes nothing to the store for that client's life, so the saved player is
    /// still there next launch. Call every member from the main thread.</para>
    /// </summary>
    public static class TokenStores
    {
        /// <summary>The default: nothing survives the process.</summary>
        public static ITokenStore Memory()
        {
            return new MemoryTokenStore();
        }

        /// <summary><see cref="PlayerPrefsTokenStore"/>: the Editor and desktop (and what any platform without a better store uses).</summary>
        public static ITokenStore PlayerPrefs(string key)
        {
            return new PlayerPrefsTokenStore(key);
        }

        /// <summary><see cref="BrowserTokenStore"/>: <c>localStorage</c> in a WebGL player. Outside a WebGL player every call reports an error.</summary>
        public static ITokenStore Browser(string key)
        {
            return new BrowserTokenStore(key);
        }

        /// <summary><see cref="AndroidKeystoreTokenStore"/>: Android API 23 and up. Throws <c>invalid_configuration</c> anywhere else; use <see cref="Platform"/> to pick by platform.</summary>
        public static ITokenStore AndroidKeystore(string key)
        {
            return new AndroidKeystoreTokenStore(key);
        }

        /// <summary>
        /// The right durable store for the running platform: the Android Keystore on Android (API 23+), <c>localStorage</c> on WebGL, PlayerPrefs
        /// everywhere else, the Editor included. On Android below API 23 (a 2022.3 build that targets 22) it is PlayerPrefs (plain text),
        /// and a <c>Debug.LogWarning</c> says so once when the store is made.
        /// </summary>
        public static ITokenStore Platform(string key)
        {
            StoreKeys.For(key); // an empty key is a configuration error here, not later
            bool android = Application.platform == RuntimePlatform.Android;
            bool webgl = Application.platform == RuntimePlatform.WebGLPlayer;
            bool report;
            var kind = PlatformChoice.Choose(android, webgl, android ? AndroidKeystoreTokenStore.ApiLevel() : 0, out report);
            switch (kind)
            {
                case StoreKind.AndroidKeystore: return new AndroidKeystoreTokenStore(key);
                case StoreKind.Browser: return new BrowserTokenStore(key);
            }
            var prefs = new PlayerPrefsTokenStore(key);
            if (report) Debug.LogWarning("Magicweave: This Android version (below API 23) has no Keystore key: the session is kept in PlayerPrefs, as plain text.");
            return prefs;
        }
    }
}
