using System;
using System.Collections.Generic;

namespace Magicweave
{
    /// <summary>A client mints and handshakes one connection at a time, because minting deletes the player's
    /// previous unredeemed ticket. The holder keeps the gate from before its mint until its socket has opened or
    /// failed. Waiters are served in order. Main thread only.</summary>
    internal sealed class DialGate
    {
        private readonly Queue<Action> _waiting = new Queue<Action>();
        private bool _busy;

        /// <summary>Runs <paramref name="granted"/> when the gate is free (at once if it is). The grantee must
        /// call <see cref="Release"/> exactly once.</summary>
        public void Acquire(Action granted)
        {
            if (!_busy)
            {
                _busy = true;
                granted();
            }
            else
            {
                _waiting.Enqueue(granted);
            }
        }

        public void Release()
        {
            if (_waiting.Count > 0) _waiting.Dequeue()();
            else _busy = false;
        }
    }
}
