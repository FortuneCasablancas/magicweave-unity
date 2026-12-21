using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// A live socket to Magicweave: events, presence and status for one scope. It reconnects by itself
    /// until <see cref="Close"/> or a stop. Listeners run on the main thread. After the connection has
    /// closed, listeners are dropped: <c>OnStatus</c> then replays the final status to the caller and keeps nothing.
    /// </summary>
    public sealed class RealtimeConnection
    {
        private readonly RealtimeEngine _engine;

        internal RealtimeConnection(RealtimeEngine engine)
        {
            _engine = engine;
        }

        internal RealtimeEngine Engine { get { return _engine; } }

        /// <summary>Every event delivered, in order. Dispose the result to stop listening.</summary>
        public IDisposable OnEvent(Action<RealtimeEvent> listener) { return _engine.OnEvent(listener); }

        /// <summary>Every presence change: the roster arrives as a <c>Sync</c>, then joins and leaves.</summary>
        public IDisposable OnPresence(Action<PresenceChange> listener) { return _engine.OnPresence(listener); }

        /// <summary>Status changes. The current status is replayed to the new listener first.</summary>
        public IDisposable OnStatus(Action<ConnectionStatus> listener) { return _engine.OnStatus(listener); }

        /// <summary>Who is in the room: the last sync plus the joins and leaves since. Readable after the connection stops.</summary>
        public IReadOnlyList<string> Roster() { return _engine.Roster(); }

        /// <summary>The <c>seq</c> of the last ready or event, to save and pass as <see cref="RealtimeOptions.From"/> later.</summary>
        public long? LastSeq() { return _engine.LastSeq(); }

        /// <summary>Stops heartbeating, gives the presence lease back (best effort), closes the socket 1000 and reports
        /// <c>Closed</c>. Calling it again returns at once.</summary>
        public Task Close() { return _engine.Close(); }
    }
}
