using System;

namespace Magicweave
{
    /// <summary>
    /// A token store could not read, write or decode the stored session. The SDK reports it to
    /// <see cref="MagicweaveOptions.OnStoreError"/> and carries on: a store that failed to <c>Load</c> is an empty one, so
    /// a guest signs in again; a store that failed to <c>Save</c> leaves the session in memory.
    /// <para><b>Transient or corrupt.</b> A <c>Load</c> failure is protecting by default: the SDK signs in, but never calls
    /// <c>Save</c> or <c>Clear</c> on that store again for the life of the client, so the entry it could not read survives for
    /// the next launch. A store sets <see cref="IsCorrupt"/> only when the entry exists and can never be read (bad bytes, a
    /// key that is gone for good); then the new session is saved over it. Do not set it for an I/O error, a busy Keystore, a
    /// permission or quota problem or anything unknown: a store that cannot tell the difference leaves it false.</para>
    /// <para>The message never holds a token or any part of the stored session.</para>
    /// </summary>
    public sealed class TokenStoreException : Exception
    {
        public TokenStoreException(string message) : base(message) { }

        public TokenStoreException(string message, Exception inner) : base(message, inner) { }

        public TokenStoreException(string message, Exception inner, bool corrupt) : base(message, inner)
        {
            IsCorrupt = corrupt;
        }

        /// <summary>True only for a <c>Load</c> failure where the entry exists and can never be read. False (the
        /// default) means the failure may be transient, and the SDK then leaves the store untouched.</summary>
        public bool IsCorrupt { get; }

        /// <summary>A failure that marks the stored entry corrupt: it exists and can never be read.</summary>
        public static TokenStoreException Corrupt(string message, Exception inner = null)
        {
            return new TokenStoreException(message, inner, true);
        }
    }
}
