using System;

namespace Magicweave
{
    /// <summary>How sure a Keystore failure is that the stored session can never be read again.</summary>
    internal enum KeystoreFailureKind
    {
        /// <summary>The key or the ciphertext is gone for good (key invalidated, wrong tag): the entry and the key are deleted.</summary>
        Permanent,

        /// <summary>
        /// A catch-all the AndroidKeyStore provider uses for "the operation failed" (<c>InvalidKeyException</c> from <c>Cipher.init</c>,
        /// <c>IllegalBlockSizeException</c> from <c>doFinal</c>): it can mean a dead key or a busy Keystore. Treated as transient unless it repeats on 3 launches in a row.
        /// </summary>
        Generic,

        /// <summary>The Keystore could not answer right now (busy, locked, a vendor bug): reported, nothing deleted, the next call may work.</summary>
        Transient,
    }

    /// <summary>
    /// The Keystore has no usable key under the alias although the alias exists (<c>getKey</c> returned null). On a save that means the key is
    /// replaced; on a load it is a catch-all (some vendors answer null while busy), so the entry is deleted only after 3 launches in a row.
    /// </summary>
    internal sealed class KeystoreKeyMissingException : Exception
    {
        public KeystoreKeyMissingException(string message) : base(message) { }
    }

    /// <summary>Maps the Java exception a Keystore call threw to a <see cref="KeystoreFailureKind"/>. Pure: it reads the class name at the start of the message.</summary>
    internal static class KeystoreFailure
    {
        // Simple class names that mean "this ciphertext will never decrypt with this key".
        private static readonly string[] PermanentNames =
        {
            "AEADBadTagException", "BadPaddingException", "KeyPermanentlyInvalidatedException", "InvalidAlgorithmParameterException",
        };

        // The provider's catch-alls: not proof of anything on their own. UnrecoverableKeyException is getKey's catch-all
        // ("Failed to obtain information about key" for any Keystore error on key load), so it counts only when it repeats.
        private static readonly string[] GenericNames = { "InvalidKeyException", "IllegalBlockSizeException", "UnrecoverableKeyException" };

        public static KeystoreFailureKind Classify(Exception e)
        {
            var worst = KeystoreFailureKind.Transient;
            for (var x = e; x != null; x = x.InnerException)
            {
                var kind = x is KeystoreKeyMissingException ? KeystoreFailureKind.Permanent : Classify(x.Message);
                if (kind == KeystoreFailureKind.Permanent) return kind;
                if (kind == KeystoreFailureKind.Generic) worst = kind;
            }
            return worst;
        }

        /// <summary>
        /// A Unity <c>AndroidJavaException</c> message starts with the Java exception's <c>toString()</c>, e.g. <c>javax.crypto.AEADBadTagException: ...</c>.
        /// Only that leading class token counts (up to the first ':'); a class name that appears later in the text does not.
        /// </summary>
        public static KeystoreFailureKind Classify(string javaMessage)
        {
            var name = ClassName(javaMessage);
            if (name.Length == 0) return KeystoreFailureKind.Transient;
            foreach (var permanent in PermanentNames)
                if (string.Equals(name, permanent, StringComparison.Ordinal)) return KeystoreFailureKind.Permanent;
            foreach (var generic in GenericNames)
                if (string.Equals(name, generic, StringComparison.Ordinal)) return KeystoreFailureKind.Generic;
            return KeystoreFailureKind.Transient;
        }

        /// <summary>
        /// The verdict after a decrypt was tried twice. <see cref="KeystoreFailureKind.Permanent"/>: the second failure is definite
        /// (bad tag, invalidated key). <see cref="KeystoreFailureKind.Generic"/>: a catch-all that may or may not heal (the same
        /// catch-all twice, or a key the Keystore lists but cannot give): the caller deletes only after it repeats across launches.
        /// <see cref="KeystoreFailureKind.Transient"/>: anything else, nothing is deleted.
        /// </summary>
        public static KeystoreFailureKind AfterRetry(Exception first, Exception second)
        {
            if (IsKeyMissing(second)) return KeystoreFailureKind.Generic;
            var b = Classify(second);
            if (b == KeystoreFailureKind.Permanent) return b;
            if (b == KeystoreFailureKind.Generic && (Classify(first) == KeystoreFailureKind.Generic || IsKeyMissing(first))) return KeystoreFailureKind.Generic;
            return KeystoreFailureKind.Transient;
        }

        private static bool IsKeyMissing(Exception e)
        {
            for (var x = e; x != null; x = x.InnerException)
                if (x is KeystoreKeyMissingException) return true;
            return false;
        }

        /// <summary>The simple class name from "pkg.Outer$Inner: text" or "pkg.Name": text before the first ':', after the last '.'; empty when there is none.</summary>
        private static string ClassName(string message)
        {
            if (string.IsNullOrEmpty(message)) return "";
            var colon = message.IndexOf(':');
            var token = (colon < 0 ? message : message.Substring(0, colon)).Trim();
            var dot = token.LastIndexOf('.');
            return dot < 0 ? token : token.Substring(dot + 1);
        }
    }
}
