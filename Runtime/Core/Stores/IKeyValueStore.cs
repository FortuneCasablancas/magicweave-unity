namespace Magicweave
{
    /// <summary>
    /// One string value per key, the backend of <see cref="TextTokenStore"/> and of the Keystore store's ciphertext. Every member
    /// throws (a <see cref="TokenStoreException"/>, or whatever the platform threw) when the storage is unavailable, blocked,
    /// full or failing: the SDK reports that to <c>OnStoreError</c> and carries on.
    /// Main thread only.
    /// </summary>
    internal interface IKeyValueStore
    {
        /// <summary>The value, or null when the key is absent.</summary>
        string Get(string key);

        void Set(string key, string value);

        void Remove(string key);
    }
}
