using System;
using System.Text;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// The Android store's logic over an <see cref="IKeystoreCipher"/> and an <see cref="IKeyValueStore"/> (SharedPreferences):
    /// the session JSON is encrypted with an AES-GCM key that never leaves the Keystore, and the envelope is kept under the key.
    /// <list type="bullet">
    /// <item><c>Load</c> with nothing stored does not touch the Keystore. The key is created on the first <c>Save</c> (key
    /// creation is the slow call; <c>Connect</c> never pays for it).</item>
    /// <item>There is no "is the key there" check before decrypting (<c>containsAlias</c> answers false when the Keystore errors, so a
    /// busy Keystore would look like a lost key). A decrypt that fails is tried once more, and decryption decides. A failure that cannot
    /// heal (key invalidated, a bad tag) deletes the entry and the key and throws, marked <see cref="TokenStoreException.IsCorrupt"/>:
    /// the entry can never be read, so the SDK saves the new session over it. The catch-alls (<c>InvalidKeyException</c>,
    /// <c>IllegalBlockSizeException</c>, <c>UnrecoverableKeyException</c>, and a key the Keystore lists but cannot give) can mean a dead
    /// key or a busy Keystore: they are permanent only when the same load has failed that way on 3 launches in a row (a counter under
    /// a second preferences key, reset by any load that does not fail that way). Before that, and for any other failure (Keystore busy,
    /// a vendor bug, a failing read of the preferences), the throw is <b>unmarked</b> and deletes nothing, and the SDK then writes
    /// nothing to this store for the life of the client, so the intact entry is still there next launch. A corrupt or
    /// unknown-version envelope deletes the entry only (marked corrupt): the key may be fine, and a newer SDK's envelope must not
    /// cost the key.</item>
    /// <item><c>Save</c> on a key that has become unusable (invalidated since it was created) replaces the key once and retries.</item>
    /// </list>
    /// No message holds the session or any part of it.
    /// </summary>
    internal sealed class KeystoreTokenStore : ITokenStore
    {
        private readonly IKeystoreCipher _cipher;
        private readonly IKeyValueStore _prefs;
        private readonly string _key;

        public KeystoreTokenStore(IKeystoreCipher cipher, IKeyValueStore prefs, string key)
        {
            if (cipher == null) throw new ArgumentNullException("cipher");
            if (prefs == null) throw new ArgumentNullException("prefs");
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A token store needs a key.", "key");
            _cipher = cipher;
            _prefs = prefs;
            _key = key;
        }

        public Task<StoredSession> Load()
        {
            var stored = Guard("read the stored session", () => _prefs.Get(_key));
            if (string.IsNullOrEmpty(stored)) return Task.FromResult<StoredSession>(null);

            byte[] iv, cipherText;
            try { KeystoreEnvelope.Unpack(stored, out iv, out cipherText); }
            catch (TokenStoreException)
            {
                WipeEntry();
                throw TokenStoreException.Corrupt("The stored session could not be read (corrupt or unknown envelope); it was deleted and the player signs in again.");
            }

            // No HasKey gate: containsAlias swallows Keystore errors and answers false, so a busy Keystore looks like "key gone".
            // Decryption decides: a null getKey surfaces as KeystoreKeyMissingException, a catch-all that counts only by the launch rule.
            byte[] plain;
            try { plain = _cipher.Decrypt(iv, cipherText); }
            catch (Exception first)
            {
                // One more try before judging: a busy Keystore often answers the second time, and a dead key fails the same way again.
                try { plain = _cipher.Decrypt(iv, cipherText); }
                catch (Exception second)
                {
                    switch (KeystoreFailure.AfterRetry(first, second))
                    {
                        case KeystoreFailureKind.Permanent:
                            Wipe();
                            throw TokenStoreException.Corrupt("The stored session could not be decrypted (the Keystore key no longer matches it); it was deleted and the player signs in again.", second);
                        case KeystoreFailureKind.Generic:
                            // A catch-all (it can be a busy Keystore, a vendor bug): permanent only when this load has failed this way on
                            // StrikesToWipe launches in a row. Until then nothing is deleted and nothing is marked corrupt.
                            if (CountStrike() >= StrikesToWipe)
                            {
                                Wipe();
                                throw TokenStoreException.Corrupt("The stored session could not be decrypted on " + StrikesToWipe + " launches in a row (the Keystore key does not work for it); it was deleted and the player signs in again.", second);
                            }
                            throw new TokenStoreException("The Keystore could not decrypt the stored session just now; nothing was deleted, but no session is restored this time.", second);
                        default:
                            ResetStrikes();
                            throw new TokenStoreException("The Keystore could not decrypt the stored session just now; nothing was deleted, but no session is restored this time.", second);
                    }
                }
            }

            ResetStrikes();
            try { return Task.FromResult(SessionCodec.Decode(Encoding.UTF8.GetString(plain))); }
            catch (TokenStoreException)
            {
                WipeEntry();
                throw TokenStoreException.Corrupt("The decrypted session is corrupt; it was deleted and the player signs in again.");
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        public Task Save(StoredSession session)
        {
            var plain = Encoding.UTF8.GetBytes(SessionCodec.Encode(session));
            try
            {
                if (!Guard("look for the Keystore key", () => _cipher.HasKey()))
                    Guard("create the Keystore key", () => _cipher.CreateKey());
                byte[] iv;
                byte[] cipherText;
                try { cipherText = _cipher.Encrypt(plain, out iv); }
                catch (Exception e)
                {
                    // A key that has become unusable since it was made (invalidated by a lock-screen change): replace it once.
                    if (KeystoreFailure.Classify(e) != KeystoreFailureKind.Permanent)
                        throw new TokenStoreException("The Keystore could not encrypt the session; it was not saved.", e);
                    Guard("replace the Keystore key", () => { _cipher.DeleteKey(); _cipher.CreateKey(); });
                    try { cipherText = _cipher.Encrypt(plain, out iv); }
                    catch (Exception again) { throw new TokenStoreException("The Keystore could not encrypt the session with a new key; it was not saved.", again); }
                }
                var envelope = KeystoreEnvelope.Pack(iv, cipherText);
                Guard("write the stored session", () => _prefs.Set(_key, envelope));
                ResetStrikes(); // a new entry starts a new count
            }
            finally { Array.Clear(plain, 0, plain.Length); }
            return Task.FromResult(true);
        }

        public Task Clear()
        {
            // The key stays: the next Save reuses it (key creation is the slow call).
            Guard("remove the stored session", () => _prefs.Remove(_key));
            ResetStrikes();
            return Task.FromResult(true);
        }

        // A catch-all decrypt failure is permanent only when the launch-start load has failed that way on this many launches in a row.
        private const int StrikesToWipe = 3;
        private bool _struckThisLaunch;

        private string StrikeKey { get { return _key + ":strikes"; } }

        /// <summary>
        /// Counts this launch's catch-all failure (once per store instance, i.e. per launch: a second <c>Load</c> in the same launch,
        /// from calling connect again, does not count again) and returns the count. Best effort: when the counter cannot be read or
        /// written the count stays below the threshold, so a failing preferences store never leads to a wipe.
        /// </summary>
        private int CountStrike()
        {
            int n;
            try { var raw = _prefs.Get(StrikeKey); n = string.IsNullOrEmpty(raw) || !int.TryParse(raw, out n) || n < 0 ? 0 : n; }
            catch (Exception) { return 1; }
            if (_struckThisLaunch) return n;
            n++;
            try { _prefs.Set(StrikeKey, n.ToString()); _struckThisLaunch = true; }
            catch (Exception) { return 1; }
            return n;
        }

        /// <summary>A load that succeeded, or failed some other way, ends any run of catch-all failures. Best effort.</summary>
        private void ResetStrikes()
        {
            _struckThisLaunch = false;
            try { if (!string.IsNullOrEmpty(_prefs.Get(StrikeKey))) _prefs.Remove(StrikeKey); } catch (Exception) { /* a stale counter only delays a wipe */ }
        }

        /// <summary>Deletes the entry only (the key is fine). Best effort, like <see cref="Wipe"/>.</summary>
        private void WipeEntry()
        {
            try { _prefs.Remove(_key); } catch (Exception) { /* the failure that brought us here is the one reported */ }
        }

        /// <summary>Deletes the entry and the key after a failure that cannot heal. Each step is best effort: a failing delete must not hide the failure that caused it.</summary>
        private void Wipe()
        {
            try { _prefs.Remove(_key); } catch (Exception) { /* the failure that brought us here is the one reported */ }
            try { _prefs.Remove(StrikeKey); } catch (Exception) { /* same */ }
            try { _cipher.DeleteKey(); } catch (Exception) { /* same */ }
        }

        private static T Guard<T>(string what, Func<T> action)
        {
            try { return action(); }
            catch (TokenStoreException) { throw; }
            catch (Exception e) { throw new TokenStoreException("The Android store could not " + what + ".", e); }
        }

        private static void Guard(string what, Action action)
        {
            Guard<bool>(what, () => { action(); return true; });
        }
    }
}
