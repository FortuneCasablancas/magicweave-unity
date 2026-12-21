using System;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// The session encrypted with an AES-256 GCM key in the Android Keystore (<c>AndroidKeyStore</c>), the ciphertext and its IV (base64) in
    /// <c>SharedPreferences("magicweave")</c> under <c>magicweave:&lt;key&gt;</c>. Android API 23 and up. No Java of ours: the framework classes are
    /// called through <c>AndroidJavaObject</c>, so a studio's R8 minification has nothing of ours to strip and there is no Proguard rule to
    /// forget (the Java classes are the platform's, which R8 never renames).
    /// <list type="bullet">
    /// <item>The key is created on the first <c>Save</c>, not at <c>Connect</c> (key creation is the slow call); a <c>Load</c> with nothing stored never
    /// touches the Keystore.</item>
    /// <item>A decrypt failure that cannot heal (key invalidated by a lock-screen change, a backup restored on another device, a bad tag, a missing
    /// key) deletes the entry and the key, and throws: the SDK reports it and the player signs in again, a new guest if the game
    /// gave no identifier; that throw is marked <see cref="TokenStoreException.IsCorrupt"/>, so the new session is saved over it. One
    /// that may pass (Keystore busy, a vendor bug) throws unmarked and deletes nothing, and the SDK then writes nothing to the store for
    /// that client's life, so the intact entry is there next launch.</item>
    /// <item>Every Java call runs on the calling thread, which must be Unity's main thread; every Java object is disposed.</item>
    /// <item>Android's Auto Backup can restore the encrypted preferences on a new device, where the key does not exist: that is the decrypt
    /// failure above, handled. A game can also exclude the <c>magicweave</c> preferences file from backup.</item>
    /// </list>
    /// </summary>
    public sealed class AndroidKeystoreTokenStore : ITokenStore
    {
        private readonly ITokenStore _inner;
        private readonly int _threadId = Environment.CurrentManagedThreadId; // the thread that made the store: Unity's main thread

        /// <exception cref="MagicweaveException"><c>invalid_configuration</c>: the key is null or empty, this is not an Android player, or the device is below API 23.</exception>
        public AndroidKeystoreTokenStore(string key)
        {
            _inner = Create(key);
        }

        private static ITokenStore Create(string key)
        {
            var name = StoreKeys.For(key);
#if UNITY_ANDROID && !UNITY_EDITOR
            if (ApiLevel() < PlatformChoice.KeystoreMinApi)
                throw new MagicweaveException(0, ErrorCodes.InvalidConfiguration,
                    "The Android Keystore store needs Android API 23 or later.",
                    "Use TokenStores.Platform(key): below API 23 it keeps the session in PlayerPrefs and logs a warning once.");
            return new KeystoreTokenStore(new AndroidKeystoreCipher(name), new AndroidPreferences(), name);
#else
            throw new MagicweaveException(0, ErrorCodes.InvalidConfiguration,
                "The Android Keystore store runs only in an Android player (this is not one, or it is the Editor).",
                "Use TokenStores.Platform(key), which picks the store for the platform.");
#endif
        }

        /// <summary><c>Build.VERSION.SDK_INT</c> on Android; 0 elsewhere.</summary>
        internal static int ApiLevel()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            using (var version = new UnityEngine.AndroidJavaClass("android.os.Build$VERSION"))
                return version.GetStatic<int>("SDK_INT");
#else
            return 0;
#endif
        }

        public Task<StoredSession> Load() { OnCreatingThread(); return _inner.Load(); }

        public Task Save(StoredSession session) { OnCreatingThread(); return _inner.Save(session); }

        public Task Clear() { OnCreatingThread(); return _inner.Clear(); }

        /// <summary>The JNI calls belong to the thread Unity attached to the JVM. From another thread they fail in ways that are hard to read, so say so plainly.</summary>
        private void OnCreatingThread()
        {
            if (Environment.CurrentManagedThreadId != _threadId)
                throw new TokenStoreException("The Android token store was called from a thread other than the one that created it (create it on, and call it from, Unity's main thread).");
        }
    }
}
