using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// Where a session survives a restart. Every member may be asynchronous and may throw or return a
    /// faulted task: the SDK treats a failing store as an empty or unwritable one and reports the error to
    /// <see cref="MagicweaveOptions.OnStoreError"/> (or the SDK's log when none is set), never failing the call that
    /// caused it.
    /// <para><b>A failing <c>Load</c> protects the saved player.</b> The SDK signs in as if the store were empty, but from then on,
    /// for the life of that client, it calls neither <c>Save</c> nor <c>Clear</c> on this store: the new session lives in memory only, and
    /// the entry the store could not read stays for the next launch. The one exception is a <c>Load</c> that throws a
    /// <see cref="TokenStoreException"/> with <see cref="TokenStoreException.IsCorrupt"/> set (the entry exists and can never be read);
    /// then the new session is saved over it. A store that cannot tell the difference should not set the flag. A <c>Load</c> that returns
    /// null is an empty store, not a failure.</para>
    /// <para>Not thread-safe; call from the main thread. Members are called on the main thread, one at a time per
    /// client, and the host must provide a single-threaded <see cref="System.Threading.SynchronizationContext"/> that
    /// resumes the SDK there: Unity's main thread does; a non-Unity host installs one before
    /// <see cref="MagicweaveClient.Connect"/>.</para>
    /// <para>The SDK awaits every task a store returns, so each one must complete (or fault). The SDK sets no
    /// timer on a store call: a task that never completes stalls the call that is waiting on it, and
    /// <c>Clear</c> holds up <see cref="MagicweaveOptions.OnSessionEnded"/> and the waiting calls with it.</para>
    /// <para><see cref="MagicweaveClient.SignOut"/> during an in-flight <c>Save</c> or <c>Clear</c> does not wait for it, so two
    /// store calls can overlap (a <c>Clear</c> started while a <c>Save</c> has not finished). A store that writes late must
    /// make the later call win, or serialise its own calls.</para>
    /// </summary>
    public interface ITokenStore
    {
        /// <summary>The saved session, or null when there is none.</summary>
        Task<StoredSession> Load();

        Task Save(StoredSession session);

        /// <summary>Forgets the session. The SDK waits for this to finish before it tells the game the session ended.</summary>
        Task Clear();
    }

    /// <summary>The default store: the session lives as long as the process. Holds copies, so a caller that
    /// keeps mutating the object it saved cannot change what is stored.</summary>
    public sealed class MemoryTokenStore : ITokenStore
    {
        private StoredSession _held;

        public Task<StoredSession> Load()
        {
            return Task.FromResult(_held == null ? null : _held.Clone());
        }

        public Task Save(StoredSession session)
        {
            _held = session == null ? null : session.Clone();
            return Task.FromResult(true);
        }

        public Task Clear()
        {
            _held = null;
            return Task.FromResult(true);
        }
    }
}
