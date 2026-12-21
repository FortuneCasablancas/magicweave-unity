#if UNITY_ANDROID && !UNITY_EDITOR
using System;
using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// <see cref="IKeystoreCipher"/> over the platform's <c>java.security.KeyStore</c> ("AndroidKeyStore"), <c>KeyGenerator</c> and
    /// <c>javax.crypto.Cipher</c> ("AES/GCM/NoPadding"), through <c>AndroidJavaObject</c>. Runs on the main thread, which Unity has attached to the JVM.
    /// Every <c>AndroidJavaObject</c> is disposed. A Java exception reaches the caller as an <c>AndroidJavaException</c> whose message starts
    /// with the Java class name, which <see cref="KeystoreFailure"/> reads.
    /// <para>Three things are written the way they are on purpose. A <c>string[]</c> argument (the varargs of <c>setBlockModes</c>) goes inside an explicit
    /// <c>object[]</c>, because C# would otherwise take it for the whole <c>params</c> array; an <c>sbyte[]</c> is not an <c>object[]</c>, so byte arrays are
    /// passed bare. Byte arrays are <c>sbyte[]</c> (Java's <c>byte</c> is signed), which Unity's JNI helpers map to <c>[B</c> without a conversion warning.
    /// The three calls whose parameter is an interface or a supertype (<c>Cipher.init</c> twice, <c>KeyGenerator.init</c>) and <c>KeyStore.load(null)</c>
    /// go through <c>AndroidJNI</c> with an explicit method signature: <c>AndroidJavaObject.Call</c> would otherwise resolve them by reflecting over the
    /// argument's runtime class, a hidden framework class.</para>
    /// </summary>
    internal sealed class AndroidKeystoreCipher : IKeystoreCipher
    {
        private const string Provider = "AndroidKeyStore";
        private const string Transformation = "AES/GCM/NoPadding";
        private const int EncryptMode = 1; // javax.crypto.Cipher.ENCRYPT_MODE
        private const int DecryptMode = 2; // javax.crypto.Cipher.DECRYPT_MODE
        private const int TagBits = 128;
        private const int KeyBits = 256;

        private readonly string _alias;

        public AndroidKeystoreCipher(string alias)
        {
            _alias = alias;
        }

        public bool HasKey()
        {
            using (var ks = OpenKeyStore())
                return ks.Call<bool>("containsAlias", _alias);
        }

        public void CreateKey()
        {
            using (var properties = new AndroidJavaClass("android.security.keystore.KeyProperties"))
            {
                int purposes = properties.GetStatic<int>("PURPOSE_ENCRYPT") | properties.GetStatic<int>("PURPOSE_DECRYPT");
                string gcm = properties.GetStatic<string>("BLOCK_MODE_GCM");
                string noPadding = properties.GetStatic<string>("ENCRYPTION_PADDING_NONE");
                using (var builder = new AndroidJavaObject("android.security.keystore.KeyGenParameterSpec$Builder", _alias, purposes))
                {
                    // Each builder method returns the same builder as a new local reference; dispose it.
                    Drop(builder.Call<AndroidJavaObject>("setBlockModes", new object[] { new[] { gcm } }));
                    Drop(builder.Call<AndroidJavaObject>("setEncryptionPaddings", new object[] { new[] { noPadding } }));
                    Drop(builder.Call<AndroidJavaObject>("setKeySize", KeyBits));
                    using (var spec = builder.Call<AndroidJavaObject>("build"))
                    using (var generatorClass = new AndroidJavaClass("javax.crypto.KeyGenerator"))
                    using (var generator = generatorClass.CallStatic<AndroidJavaObject>("getInstance", "AES", Provider))
                    {
                        CallVoid(generator, "javax/crypto/KeyGenerator", "init", "(Ljava/security/spec/AlgorithmParameterSpec;)V", Obj(spec));
                        Drop(generator.Call<AndroidJavaObject>("generateKey"));
                    }
                }
            }
        }

        public void DeleteKey()
        {
            using (var ks = OpenKeyStore())
                ks.Call("deleteEntry", _alias);
        }

        public byte[] Encrypt(byte[] plain, out byte[] iv)
        {
            using (var ks = OpenKeyStore())
            using (var key = GetKey(ks))
            using (var cipher = NewCipher())
            {
                CallVoid(cipher, "javax/crypto/Cipher", "init", "(ILjava/security/Key;)V", Int(EncryptMode), Obj(key)); // the Keystore picks a fresh random IV
                iv = Unsigned(cipher.Call<sbyte[]>("getIV"));
                return Unsigned(cipher.Call<sbyte[]>("doFinal", Signed(plain)));
            }
        }

        public byte[] Decrypt(byte[] iv, byte[] cipherText)
        {
            using (var ks = OpenKeyStore())
            using (var key = GetKey(ks))
            using (var spec = new AndroidJavaObject("javax.crypto.spec.GCMParameterSpec", TagBits, Signed(iv)))
            using (var cipher = NewCipher())
            {
                CallVoid(cipher, "javax/crypto/Cipher", "init", "(ILjava/security/Key;Ljava/security/spec/AlgorithmParameterSpec;)V",
                    Int(DecryptMode), Obj(key), Obj(spec));
                return Unsigned(cipher.Call<sbyte[]>("doFinal", Signed(cipherText)));
            }
        }

        private static AndroidJavaObject NewCipher()
        {
            using (var cipherClass = new AndroidJavaClass("javax.crypto.Cipher"))
                return cipherClass.CallStatic<AndroidJavaObject>("getInstance", Transformation);
        }

        private static AndroidJavaObject OpenKeyStore()
        {
            AndroidJavaObject ks;
            using (var ksClass = new AndroidJavaClass("java.security.KeyStore"))
                ks = ksClass.CallStatic<AndroidJavaObject>("getInstance", Provider);
            try { LoadKeyStore(ks); }
            catch (Exception) { ks.Dispose(); throw; }
            return ks;
        }

        private AndroidJavaObject GetKey(AndroidJavaObject ks)
        {
            // getKey(String, char[]): AndroidKeyStore ignores the password, and an empty array avoids a null argument.
            var key = ks.Call<AndroidJavaObject>("getKey", _alias, new char[0]);
            // The alias exists but yields no key: that does not heal, so it is classified permanent (the entry and the key are replaced).
            if (key == null) throw new KeystoreKeyMissingException("The Keystore has no key under this alias.");
            return key;
        }

        /// <summary><c>KeyStore.load(null)</c>, which AndroidKeystore needs before first use. A null argument for a known parameter type cannot be expressed through <c>AndroidJavaObject.Call</c>.</summary>
        private static void LoadKeyStore(AndroidJavaObject ks)
        {
            CallVoid(ks, "java/security/KeyStore", "load", "(Ljava/security/KeyStore$LoadStoreParameter;)V", new jvalue()); // a zeroed jvalue is a null object
        }

        private static jvalue Int(int value)
        {
            var v = new jvalue();
            v.i = value;
            return v;
        }

        private static jvalue Obj(AndroidJavaObject value)
        {
            var v = new jvalue();
            v.l = value.GetRawObject();
            return v;
        }

        /// <summary>
        /// Calls a <c>void</c> instance method through JNI with the signature written out, so no overload is guessed from runtime types. A pending Java
        /// exception is turned into a managed one whose message starts with the Java exception's <c>toString()</c>.
        /// </summary>
        private static void CallVoid(AndroidJavaObject target, string javaClass, string method, string signature, params jvalue[] args)
        {
            IntPtr cls = AndroidJNI.FindClass(javaClass);
            try
            {
                ThrowIfPending();
                IntPtr id = AndroidJNI.GetMethodID(cls, method, signature);
                ThrowIfPending();
                AndroidJNI.CallVoidMethod(target.GetRawObject(), id, args);
                ThrowIfPending();
            }
            finally
            {
                if (cls != IntPtr.Zero) AndroidJNI.DeleteLocalRef(cls);
            }
        }

        private static void ThrowIfPending()
        {
            IntPtr exception = AndroidJNI.ExceptionOccurred();
            if (exception == IntPtr.Zero) return;
            AndroidJNI.ExceptionClear();
            string text = "java.lang.Exception";
            IntPtr cls = IntPtr.Zero;
            try
            {
                cls = AndroidJNI.GetObjectClass(exception);
                IntPtr toString = AndroidJNI.GetMethodID(cls, "toString", "()Ljava/lang/String;");
                if (AndroidJNI.ExceptionOccurred() != IntPtr.Zero) AndroidJNI.ExceptionClear();
                else text = AndroidJNI.CallStringMethod(exception, toString, new jvalue[0]) ?? text;
                if (AndroidJNI.ExceptionOccurred() != IntPtr.Zero) AndroidJNI.ExceptionClear();
            }
            finally
            {
                if (cls != IntPtr.Zero) AndroidJNI.DeleteLocalRef(cls);
                AndroidJNI.DeleteLocalRef(exception);
            }
            throw new Exception(text);
        }

        private static void Drop(AndroidJavaObject o)
        {
            if (o != null) o.Dispose();
        }

        private static sbyte[] Signed(byte[] bytes)
        {
            var result = new sbyte[bytes.Length];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }

        private static byte[] Unsigned(sbyte[] bytes)
        {
            if (bytes == null) throw new TokenStoreException("The Keystore cipher gave no bytes.");
            var result = new byte[bytes.Length];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
            return result;
        }
    }
}
#endif
