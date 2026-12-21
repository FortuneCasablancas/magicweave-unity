using System;
using System.Collections.Generic;

namespace Magicweave
{
    // Realtime: the client owns the one dial gate and the list of live connections that
    // pause and resume reach. The state machine itself is RealtimeEngine.
    public sealed partial class MagicweaveClient
    {
        private bool _paused, _shutdown;

        internal bool IsPaused { get { return _paused; } }

        /// <summary>Opens a connection and returns at once; it mints, dials and reports through its listeners.
        /// With no room named it carries this player's own events. Fails with <c>invalid_configuration</c> only when
        /// the build has no socket adapter; every other trouble is a <c>Reconnecting</c> or <c>Closed</c> status.</summary>
        public RealtimeConnection Realtime(RealtimeOptions options = null)
        {
            if (_platform.Sockets == null)
                throw Invalid("no WebSocket adapter is available.",
                    "The Unity adapter (assembly Magicweave) supplies one; make sure it is part of the build.");
            var engine = new RealtimeEngine(this, _platform.Runtime, _platform.Queue, _context, _platform.Sockets, _gate, options, _realtimeUrl);
            if (_shutdown && !engine.IsTerminal) engine.Abort("client closed");
            else if (!engine.IsTerminal)
            {
                _engines.Add(engine);
                engine.Start(_paused);
            }
            return new RealtimeConnection(engine);
        }

        /// <summary>The host forwards <c>OnApplicationPause</c>. Pause closes every socket 1000 and reports
        /// <c>Reconnecting</c> "paused"; resume reconnects at once from the last seq and heartbeats at once.</summary>
        internal void HandlePause(bool paused)
        {
            _paused = paused; // a connection opened while paused starts paused (see Realtime)
            if (paused) _analytics.FlushInBackground(); // Best effort; the sockets close below
            foreach (var engine in _engines.ToArray()) engine.HandlePause(paused);
        }

        /// <summary>The host forwards <c>OnApplicationQuit</c>: the analytics queue is flushed, best effort.</summary>
        internal void HandleQuit()
        {
            _analytics.FlushInBackground();
        }

        /// <summary>The client's teardown: every live connection stops at once (socket closed 1000, heartbeats and backoff
        /// timers cancelled, <c>Closed</c> reported, no <c>present:false</c>), and a connection opened afterwards is
        /// closed from the start. The host calls it when the game quits or is torn down.</summary>
        internal void Shutdown()
        {
            _shutdown = true;
            _analytics.Close(); // the flush timer, a batch mid-retry and the queue; HandleQuit() runs first on quit
            foreach (var engine in _engines.ToArray()) engine.Abort("client closed");
            _engines.Clear();
        }

        internal void Unregister(RealtimeEngine engine)
        {
            _engines.Remove(engine);
        }
    }
}
