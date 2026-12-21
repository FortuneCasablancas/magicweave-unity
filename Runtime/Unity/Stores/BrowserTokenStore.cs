using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// The session in the page's <c>localStorage</c>, under <c>magicweave:&lt;key&gt;</c>, through <c>MagicweaveStorage.jslib</c>. localStorage writes
    /// synchronously, so a tab closed right after a refresh keeps the rotated pair.
    /// <para><b>Not secret.</b> Any script on the page (a third-party widget, a browser extension) can read it; it is plain text. Keep the
    /// game's page free of scripts you do not trust, and treat the session like a saved password.</para>
    /// <para>Every access is guarded: <c>localStorage</c> missing, its getter throwing (cookies blocked, a third-party iframe, Safari private
    /// mode), its methods throwing (quota) or silently not keeping a write is reported to <c>OnStoreError</c> and the call goes on, with the session in
    /// memory. The error text holds the browser's error name and message, never the stored value. Outside a WebGL player every call
    /// reports an error (there is no browser), so a game that always passes <see cref="TokenStores.Browser"/> still runs in the Editor.</para>
    /// </summary>
    public sealed class BrowserTokenStore : ITokenStore
    {
        private sealed class LocalStorage : IKeyValueStore
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            // MwStoreGet answers a malloc'd UTF-8 string ("v<value>", "n" or "e<message>"); MwStoreSet and MwStoreRemove answer 0 or one with the
            // message. Each answer is copied and then freed here (MwStoreFree), so nothing leaks per call.
            [DllImport("__Internal")] private static extern IntPtr MwStoreGet(string key);
            [DllImport("__Internal")] private static extern IntPtr MwStoreSet(string key, string value);
            [DllImport("__Internal")] private static extern IntPtr MwStoreRemove(string key);
            [DllImport("__Internal")] private static extern void MwStoreFree(IntPtr text);

            private static string Take(IntPtr answer)
            {
                if (answer == IntPtr.Zero) return null;
                try { return Marshal.PtrToStringUTF8(answer); }
                finally { MwStoreFree(answer); }
            }

            public string Get(string key) { return BrowserReply.ReadGet(Take(MwStoreGet(key))); }

            public void Set(string key, string value) { BrowserReply.ReadWrite(Take(MwStoreSet(key, value))); }

            public void Remove(string key) { BrowserReply.ReadWrite(Take(MwStoreRemove(key))); }
#else
            private static TokenStoreException NoBrowser()
            {
                return new TokenStoreException("Browser storage exists only in a WebGL player; use TokenStores.Platform to pick the store by platform.");
            }

            public string Get(string key) { throw NoBrowser(); }

            public void Set(string key, string value) { throw NoBrowser(); }

            public void Remove(string key) { throw NoBrowser(); }
#endif
        }

        private readonly TextTokenStore _store;

        /// <exception cref="MagicweaveException"><c>invalid_configuration</c>: the key is null or empty.</exception>
        public BrowserTokenStore(string key)
        {
            _store = new TextTokenStore(new LocalStorage(), StoreKeys.For(key));
        }

        /// <summary>The localStorage key (tests and tools).</summary>
        internal string StorageKey { get { return _store.Key; } }

        public Task<StoredSession> Load() { return _store.Load(); }

        public Task Save(StoredSession session) { return _store.Save(session); }

        public Task Clear() { return _store.Clear(); }
    }
}
