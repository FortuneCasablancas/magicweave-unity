namespace Magicweave
{
    /// <summary>
    /// The AES-GCM key in the Android Keystore and the cipher over it. The Unity side implements it with <c>AndroidJavaObject</c>
    /// (no Java of ours); <see cref="KeystoreTokenStore"/> holds all the logic and is tested against a fake.
    /// Every member may throw (a Java exception becomes a managed one whose message starts with the Java class name).
    /// Main thread only.
    /// </summary>
    internal interface IKeystoreCipher
    {
        bool HasKey();

        /// <summary>Creates the AES-256 GCM key (encrypt and decrypt, no padding). Called on the first <c>Save</c>, not at <c>Connect</c>.</summary>
        void CreateKey();

        void DeleteKey();

        /// <summary>Encrypts with a fresh IV that the Keystore chose; the IV comes back with the ciphertext (which ends in the 16-byte GCM tag).</summary>
        byte[] Encrypt(byte[] plain, out byte[] iv);

        byte[] Decrypt(byte[] iv, byte[] cipherText);
    }
}
