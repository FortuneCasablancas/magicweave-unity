using System;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// A token store that keeps <see cref="SessionCodec"/>'s JSON as it is in an <see cref="IKeyValueStore"/>: the base of the
    /// PlayerPrefs and browser stores. Plain text, not a vault. A value that does not decode fails <c>Load</c> marked
    /// corrupt (reported, the store is empty, the new session is saved over it). A key-value store that fails to <c>Get</c> fails
    /// <c>Load</c> unmarked, so the SDK leaves the entry alone.
    /// </summary>
    internal sealed class TextTokenStore : ITokenStore
    {
        private readonly IKeyValueStore _kv;
        private readonly string _key;

        public TextTokenStore(IKeyValueStore kv, string key)
        {
            if (kv == null) throw new ArgumentNullException("kv");
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A token store needs a key.", "key");
            _kv = kv;
            _key = key;
        }

        public string Key { get { return _key; } }

        public Task<StoredSession> Load()
        {
            var text = _kv.Get(_key);
            if (string.IsNullOrEmpty(text)) return Task.FromResult<StoredSession>(null);
            return Task.FromResult(SessionCodec.Decode(text));
        }

        public Task Save(StoredSession session)
        {
            _kv.Set(_key, SessionCodec.Encode(session));
            return Task.FromResult(true);
        }

        public Task Clear()
        {
            _kv.Remove(_key);
            return Task.FromResult(true);
        }
    }
}
