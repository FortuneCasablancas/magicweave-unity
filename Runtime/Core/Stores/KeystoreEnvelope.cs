using System;

namespace Magicweave
{
    /// <summary>
    /// What the Android store keeps in SharedPreferences: base64 of <c>[version 1][iv length][iv][ciphertext + 16-byte GCM tag]</c>.
    /// The IV travels with the ciphertext (a fresh one per save). Pure; the Keystore calls are elsewhere.
    /// </summary>
    internal static class KeystoreEnvelope
    {
        public const byte Version = 1;
        public const int TagBytes = 16;
        /// <summary>AndroidKeyStore's AES-GCM takes and gives a 12-byte IV and nothing else.</summary>
        public const int IvBytes = 12;

        public static string Pack(byte[] iv, byte[] cipherText)
        {
            if (iv == null || iv.Length != IvBytes)
                throw new TokenStoreException("The Keystore cipher gave an initialisation vector of an unexpected size.");
            if (cipherText == null || cipherText.Length < TagBytes)
                throw new TokenStoreException("The Keystore cipher gave a ciphertext too short to hold its authentication tag.");
            var all = new byte[2 + iv.Length + cipherText.Length];
            all[0] = Version;
            all[1] = (byte)iv.Length;
            Buffer.BlockCopy(iv, 0, all, 2, iv.Length);
            Buffer.BlockCopy(cipherText, 0, all, 2 + iv.Length, cipherText.Length);
            return Convert.ToBase64String(all);
        }

        /// <exception cref="TokenStoreException">Not an envelope this SDK wrote (wrong base64, version, or sizes). No content in the message.</exception>
        public static void Unpack(string text, out byte[] iv, out byte[] cipherText)
        {
            byte[] all;
            try { all = Convert.FromBase64String(text); }
            catch (FormatException) { throw Corrupt(); }
            if (all.Length < 2 || all[0] != Version) throw Corrupt();
            int ivLength = all[1];
            if (ivLength != IvBytes) throw Corrupt();
            int cipherLength = all.Length - 2 - ivLength;
            if (cipherLength < TagBytes) throw Corrupt();
            iv = new byte[ivLength];
            cipherText = new byte[cipherLength];
            Buffer.BlockCopy(all, 2, iv, 0, ivLength);
            Buffer.BlockCopy(all, 2 + ivLength, cipherText, 0, cipherLength);
        }

        private static TokenStoreException Corrupt()
        {
            return new TokenStoreException("The stored Keystore envelope is corrupt.");
        }
    }
}
