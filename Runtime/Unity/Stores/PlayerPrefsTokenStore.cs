using System.Threading.Tasks;
using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// The session in <c>UnityEngine.PlayerPrefs</c>, under <c>magicweave:&lt;key&gt;</c>, as the JSON <see cref="StoredSession"/> has.
    /// <para><b>This is not a vault.</b> PlayerPrefs is plain, unencrypted storage (the registry on Windows, a plist on macOS, a file on Linux,
    /// <c>SharedPreferences</c> on Android): the access and refresh tokens sit in it as readable text, and anyone with the device can
    /// copy them. There is no obfuscation either; do not rely on it for anything but keeping a casual player signed in. On Android use
    /// <see cref="AndroidKeystoreTokenStore"/> (<see cref="TokenStores.Platform"/> does).</para>
    /// <para>Each <c>Save</c> and <c>Clear</c> calls <c>PlayerPrefs.Save()</c>, so a session saved before the app is killed survives it.
    /// A stored value that does not decode fails <c>Load</c> marked corrupt (reported, treated as empty) and is replaced by the next <c>Save</c>.</para>
    /// </summary>
    public sealed class PlayerPrefsTokenStore : ITokenStore
    {
        private sealed class Prefs : IKeyValueStore
        {
            public string Get(string key)
            {
                return UnityEngine.PlayerPrefs.HasKey(key) ? UnityEngine.PlayerPrefs.GetString(key, null) : null;
            }

            public void Set(string key, string value)
            {
                UnityEngine.PlayerPrefs.SetString(key, value);
                UnityEngine.PlayerPrefs.Save();
            }

            public void Remove(string key)
            {
                UnityEngine.PlayerPrefs.DeleteKey(key);
                UnityEngine.PlayerPrefs.Save();
            }
        }

        private readonly TextTokenStore _store;

        /// <exception cref="MagicweaveException"><c>invalid_configuration</c>: the key is null or empty.</exception>
        public PlayerPrefsTokenStore(string key)
        {
            _store = new TextTokenStore(new Prefs(), StoreKeys.For(key));
        }

        /// <summary>The PlayerPrefs key the session is kept under (tests and tools; never the session itself).</summary>
        internal string PrefsKey { get { return _store.Key; } }

        public Task<StoredSession> Load() { return _store.Load(); }

        public Task Save(StoredSession session) { return _store.Save(session); }

        public Task Clear() { return _store.Clear(); }
    }
}
