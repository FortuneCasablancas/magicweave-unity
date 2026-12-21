using System;

namespace Magicweave
{
    /// <summary>What a timer is for. A test host's virtual clock may treat the kinds differently:
    /// it fires <c>Sleep</c> and <c>Heartbeat</c> by itself in auto mode, never <c>Timeout</c>,
    /// and records only the <c>Sleep</c> lengths. The SDK labels every timer; the host never guesses.</summary>
    internal enum TimerKind
    {
        /// <summary>A wait the SDK chose: retry jitter, Retry-After, reconnect backoff.</summary>
        Sleep,
        /// <summary>A limit: the 15 s send limit, the 15 s handshake limit, the analytics flush interval.</summary>
        Timeout,
        /// <summary>A presence lease renewal.</summary>
        Heartbeat,
    }

    /// <summary>
    /// The clock and random seam. No SDK code reads the wall clock, sleeps or draws a random number
    /// except through this interface; <c>UnityRuntime</c> implements it for the game and a manual clock for tests.
    /// </summary>
    internal interface IMwRuntime
    {
        /// <summary>Wall-clock time, epoch milliseconds (token expiry, Retry-After dates, analytics timestamps).</summary>
        long Now();

        /// <summary>Runs <paramref name="fn"/> once, on the main thread, after <paramref name="ms"/> milliseconds.
        /// Returns a cancel action that is safe to call before, during and after firing.</summary>
        Action SetTimeout(Action fn, long ms, TimerKind kind);

        /// <summary>Uniform in [0, 1). The only source of jitter.</summary>
        double Random();

        /// <summary>The SDK's log: a fault the game did not ask to hear about, such as a token store that
        /// threw with no <c>OnStoreError</c> set, or an <c>OnSessionEnded</c> handler that threw. The Unity adapter
        /// maps it to <c>Debug.LogWarning</c>. Never called with a secret, bearer or refresh token in
        /// <paramref name="message"/>; <paramref name="error"/> is the exception the game's own code threw.
        /// Must not throw.</summary>
        void Log(string message, Exception error);
    }
}
