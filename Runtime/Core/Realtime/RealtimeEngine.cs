using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// One realtime connection: mint a ticket per dial, dial, send the one subscribe frame,
    /// deliver frames, reconnect by the close group, keep the presence lease. All state is touched on the main thread:
    /// socket events arrive through the <see cref="MainThreadQueue"/>, HTTP answers on the host's context, timers from the
    /// clock seam. Timers are only <see cref="IMwRuntime.SetTimeout"/>.
    /// <para>Every dial is an <c>Attempt</c>. Whatever ends an attempt (pause, close, timeout, a close frame) marks it dead,
    /// and every late event, mint result or timer of a dead attempt is ignored; that is the only staleness check.</para>
    /// <para>After the terminal <c>Closed</c> status every listener list is cleared and the engine leaves the client's
    /// live list, so a listener that captures the connection cannot keep it alive.</para>
    /// </summary>
    internal sealed class RealtimeEngine
    {
        internal const long ReadyTimeoutMs = 15000;
        internal const long DefaultHeartbeatMs = 10000;

        private sealed class Attempt
        {
            public bool Dead, Held, Minting, Ready;
            public IWebSocket Socket;
            public Action CancelTimeout, Detach;
        }

        internal sealed class Sub<T> : IDisposable
        {
            public Action<T> Fn;
            public bool Disposed;
            private List<Sub<T>> _owner;

            public Sub(Action<T> fn, List<Sub<T>> owner) { Fn = fn; _owner = owner; }

            public void Dispose()
            {
                Disposed = true;
                Fn = null;
                var owner = _owner;
                _owner = null;
                if (owner != null) owner.Remove(this);
            }
        }

        private static readonly IDisposable NoSub = new Sub<object>(null, null);

        private readonly MagicweaveClient _client;
        private readonly IMwRuntime _runtime;
        private readonly MainThreadQueue _queue;
        private readonly SynchronizationContext _context;
        private readonly Func<IWebSocket> _sockets;
        private readonly DialGate _gate;
        private readonly string _room;
        private readonly IReadOnlyList<string> _types;
        private readonly bool _join;
        private readonly string _url;
        private readonly string _fallbackUrl;

        private long? _lastSeq;
        private readonly List<string> _roster = new List<string>();
        private ConnectionStatus _status = new ConnectionStatus(ConnectionState.Connecting, null, null);
        private readonly List<Sub<RealtimeEvent>> _onEvent = new List<Sub<RealtimeEvent>>();
        private readonly List<Sub<PresenceChange>> _onPresence = new List<Sub<PresenceChange>>();
        private readonly List<Sub<ConnectionStatus>> _onStatus = new List<Sub<ConnectionStatus>>();

        private int _attempts;
        private bool _restarted, _paused, _terminal;
        private Attempt _att;
        private Action _cancelBackoff, _cancelHeartbeat;
        private int _heartbeatGen;
        private Task _closeTask;

        public RealtimeEngine(MagicweaveClient client, IMwRuntime runtime, MainThreadQueue queue, SynchronizationContext context,
            Func<IWebSocket> sockets, DialGate gate, RealtimeOptions options, string fallbackUrl)
        {
            _client = client;
            _runtime = runtime;
            _queue = queue;
            _context = context;
            _sockets = sockets;
            _gate = gate;
            options = options ?? new RealtimeOptions();
            _fallbackUrl = fallbackUrl;
            var bad = Validate(options);
            if (bad != null)
            {
                // Realtime() is synchronous and never throws for a bad option: the connection is already closed (as in the
                // Godot SDK), with a reason that starts `invalid_configuration`. It dials nothing and is never registered.
                _terminal = true;
                _status = new ConnectionStatus(ConnectionState.Closed, null, "invalid_configuration: " + bad);
                return;
            }
            _room = options.Room;
            _types = options.Types;
            _join = _room != null && (options.Join ?? true);
            _url = options.Url;
            _lastSeq = options.From;
        }

        internal const int TypesMax = 16;

        /// <summary>Null when the options are fine, else what is wrong.</summary>
        private static string Validate(RealtimeOptions o)
        {
            if (o.Room != null && o.Room.Length == 0) return "Room must be null or a non-empty string";
            if (o.Types != null)
            {
                if (o.Types.Count > TypesMax) return "Types holds at most " + TypesMax + " event types";
                foreach (var t in o.Types)
                    if (string.IsNullOrEmpty(t)) return "Types must hold non-empty strings";
            }
            if (o.From != null && o.From.Value < 0) return "From must not be negative";
            if (o.Url != null && o.Url.Length == 0) return "Url must be null or a non-empty string";
            return null;
        }

        /// <summary>True once the connection can do nothing more: closed by the caller, a stop, an abort, or bad options.</summary>
        internal bool IsTerminal { get { return _terminal; } }

        // ---- the public surface (through RealtimeConnection) ----

        public long? LastSeq() { return _lastSeq; }

        public IReadOnlyList<string> Roster() { return _roster.ToArray(); }

        public IDisposable OnEvent(Action<RealtimeEvent> fn) { return Add(_onEvent, fn); }

        public IDisposable OnPresence(Action<PresenceChange> fn) { return Add(_onPresence, fn); }

        /// <summary>The current status is replayed to the new listener (queued, so it runs on the main thread after
        /// whatever was emitted before it). After the terminal status the replay is all it gets and nothing is kept.</summary>
        public IDisposable OnStatus(Action<ConnectionStatus> fn)
        {
            if (fn == null) throw new ArgumentNullException("fn");
            var status = _status;
            if (_terminal)
            {
                PostRun(() => fn(status));
                return NoSub;
            }
            var sub = new Sub<ConnectionStatus>(fn, _onStatus);
            _onStatus.Add(sub);
            PostRun(() => { if (!sub.Disposed) fn(status); });
            return sub;
        }

        private IDisposable Add<T>(List<Sub<T>> list, Action<T> fn)
        {
            if (fn == null) throw new ArgumentNullException("fn");
            if (_terminal) return NoSub;
            var sub = new Sub<T>(fn, list);
            list.Add(sub);
            return sub;
        }

        // ---- start, close, pause ----

        public void Start(bool paused)
        {
            if (paused)
            {
                // Opened while the app is paused: nothing is minted, dialled or heartbeated until the resume.
                _paused = true;
                Emit(ConnectionState.Reconnecting, null, "paused");
                return;
            }
            if (_join) StartHeartbeat();
            BeginAttempt();
        }

        /// <summary>Idempotent. Stops the heartbeat, closes the socket 1000, reports <c>Closed</c>, and posts
        /// <c>present:false</c> best effort; the task ends when that post has.</summary>
        public Task Close()
        {
            if (_closeTask != null) return _closeTask;
            _closeTask = CloseOnce();
            return _closeTask;
        }

        /// <summary>The client's teardown (quit, restart, <see cref="MagicweaveClient.Shutdown"/>): everything stops at once,
        /// the socket closes 1000, <c>Closed</c> is reported, and no <c>present:false</c> is posted (the lease lapses).</summary>
        public void Abort(string reason)
        {
            Terminate(reason);
        }

        private async Task CloseOnce()
        {
            if (_terminal) return;
            Terminate("closed by caller");
            if (_join) await PostLeave();
        }

        /// <summary>Pause closes the socket 1000 and reports <c>reconnecting</c> "paused"; heartbeats stop and no
        /// <c>present:false</c> is sent. Resume reconnects at once (attempt 0, <c>from</c> = last seq) and heartbeats at once.</summary>
        public void HandlePause(bool paused)
        {
            if (_terminal) return;
            if (paused)
            {
                if (_paused) return;
                _paused = true;
                StopHeartbeat();
                CancelBackoff();
                Kill(_att, "paused");
                _att = null;
                Emit(ConnectionState.Reconnecting, null, "paused");
            }
            else
            {
                if (!_paused) return;
                _paused = false;
                _attempts = 0;
                if (_join) StartHeartbeat();
                BeginAttempt();
            }
        }

        // ---- the dial: gate, mint, open ----

        private void BeginAttempt()
        {
            if (_terminal || _paused) return;
            Kill(_att, "superseded");
            var att = new Attempt();
            _att = att;
            _gate.Acquire(() => Granted(att));
        }

        private void Granted(Attempt att)
        {
            att.Held = true;
            // A pause that is still going round the client's connections: this attempt is about to be killed, so the gate
            // it was just handed goes on without minting (nothing is sent while paused).
            if (att.Dead || _client.IsPaused)
            {
                Release(att);
                return;
            }
            att.Minting = true;
            Mint(att);
        }

        private void Release(Attempt att)
        {
            if (!att.Held) return;
            att.Held = false;
            _gate.Release();
        }

        private async void Mint(Attempt att)
        {
            RealtimeTicket ticket = null;
            string failure = null;
            bool retryable = true, sessionEnded = false;
            try
            {
                ticket = await _client.Call<RealtimeTicket>(MagicweaveClient.Req("POST", "/v1/realtime/ticket"));
            }
            catch (MagicweaveException e)
            {
                failure = string.IsNullOrEmpty(e.Message) ? e.Code : e.Message;
                retryable = e.IsRetryable;
                sessionEnded = e.IsSessionEnded;
            }
            catch (Exception e)
            {
                failure = "the ticket call failed: " + e.Message;
            }
            att.Minting = false;
            // A pause, close or restart came while the mint was in flight: the gate was kept until now so no other mint
            // could overlap it, and its ticket is ignored (a fresh attempt mints its own).
            if (att.Dead)
            {
                Release(att);
                return;
            }
            if (failure != null)
            {
                Release(att);
                att.Dead = true;
                if (_att == att) _att = null;
                if (retryable) Reconnect(failure);
                else StopAfterMint(failure, sessionEnded);
                return;
            }
            Dial(att, ticket);
        }

        private void Dial(Attempt att, RealtimeTicket ticket)
        {
            string baseUrl = !string.IsNullOrEmpty(_url) ? _url
                : ticket != null && !string.IsNullOrEmpty(ticket.Url) ? ticket.Url : _fallbackUrl;
            if (ticket == null || string.IsNullOrEmpty(ticket.Ticket))
            {
                Fail(att, "the ticket answer had no ticket");
                return;
            }
            if (string.IsNullOrEmpty(baseUrl))
            {
                // A missing address is a reported failure, never a throw out of Realtime().
                Fail(att, "no realtime URL: set RealtimeUrl in the options, or use a deployment that publishes one");
                return;
            }
            string sep = baseUrl.IndexOf('?') < 0 ? "?" : baseUrl.EndsWith("?", StringComparison.Ordinal) || baseUrl.EndsWith("&", StringComparison.Ordinal) ? "" : "&";
            string url = baseUrl + sep + "ticket=" + Uri.EscapeDataString(ticket.Ticket) + "&sdk=" + Uri.EscapeDataString(SdkInfo.Header);

            IWebSocket socket;
            try
            {
                socket = _sockets();
            }
            catch (Exception e)
            {
                Fail(att, "no socket could be created: " + e.Message);
                return;
            }
            att.Socket = socket;
            Action opened = () => OnOpened(att);
            Action<string> message = text => OnMessage(att, text);
            Action<int, string> closed = (code, reason) => OnClosed(att, code, reason);
            socket.Opened += opened;
            socket.Message += message;
            socket.Closed += closed;
            att.Detach = () =>
            {
                socket.Opened -= opened;
                socket.Message -= message;
                socket.Closed -= closed;
            };
            // The open and the ready frame share one 15 s limit.
            att.CancelTimeout = _runtime.SetTimeout(() => OnReadyTimeout(att), ReadyTimeoutMs, TimerKind.Timeout);
            try
            {
                socket.Open(url);
            }
            catch (Exception e)
            {
                Fail(att, "the socket could not be opened: " + e.Message);
            }
        }

        private void OnOpened(Attempt att)
        {
            if (att.Dead) return;
            try
            {
                att.Socket.Send(SubscribeFrame());
            }
            catch (Exception e)
            {
                Fail(att, "the subscribe frame could not be sent: " + e.Message);
                return;
            }
            Release(att); // the handshake has opened: the next dial may mint
        }

        /// <summary>The one frame the SDK ever sends.</summary>
        private string SubscribeFrame()
        {
            var sub = new JObject();
            sub["scope"] = "self";
            if (_types != null && _types.Count > 0)
            {
                var types = new JArray();
                foreach (var t in _types) types.Add(t);
                sub["types"] = types;
            }
            if (_room != null) sub["room"] = _room;
            if (_lastSeq != null) sub["from"] = _lastSeq.Value;
            var frame = new JObject();
            frame["op"] = "subscribe";
            frame["subscribe"] = sub;
            return MwJson.Serialize(frame);
        }

        // ---- frames ----

        private void OnMessage(Attempt att, string text)
        {
            if (att.Dead) return;
            JObject frame;
            try
            {
                frame = MwJson.Parse(text) as JObject;
            }
            catch (Exception)
            {
                return; // not JSON: ignored
            }
            if (frame == null) return;
            var type = frame["type"] != null && frame["type"].Type == JTokenType.String ? (string)frame["type"] : null;
            switch (type)
            {
                case "ready":
                    OnReady(att, frame);
                    break;
                case "event":
                    OnEventFrame(frame);
                    break;
                case "presence.sync":
                    OnSync(frame);
                    break;
                case "presence.join":
                case "presence.leave":
                    OnJoinLeave(frame, type == "presence.join");
                    break;
                // "error" is survived (the stream goes on) and any other type is ignored.
            }
        }

        private void OnReady(Attempt att, JObject frame)
        {
            if (att.Ready) return;
            att.Ready = true;
            if (att.CancelTimeout != null) att.CancelTimeout();
            att.CancelTimeout = null;
            _attempts = 0;
            long seq;
            if (TrySeq(frame, out seq)) _lastSeq = seq;
            bool? resumed = _restarted ? (bool?)false : null;
            _restarted = false;
            Emit(ConnectionState.Live, resumed, null);
        }

        /// <summary>The one rule, the same in the Godot SDK: an event frame with a numeric <c>seq</c> moves the resume
        /// point, whether or not its event can be delivered; an event with no <c>seq</c> is delivered all the same.</summary>
        private void OnEventFrame(JObject frame)
        {
            long seq;
            if (TrySeq(frame, out seq)) _lastSeq = seq;
            var body = frame["event"] as JObject;
            if (body == null) return;
            RealtimeEvent ev;
            try
            {
                ev = MwJson.ToModel<RealtimeEvent>(body);
            }
            catch (Exception e)
            {
                SafeLog("A realtime event could not be read and was dropped.", e);
                return;
            }
            if (ev == null)
            {
                SafeLog("A realtime event could not be read and was dropped.", null);
                return;
            }
            Notify(_onEvent, ev);
        }

        private void OnSync(JObject frame)
        {
            var players = frame["players"] as JArray;
            var list = new List<string>();
            if (players != null) foreach (var p in players) if (p.Type == JTokenType.String) list.Add((string)p);
            _roster.Clear();
            foreach (var p in list) if (!_roster.Contains(p)) _roster.Add(p);
            Notify(_onPresence, new PresenceChange(PresenceChangeType.Sync, Str(frame, "room"), list, null));
        }

        private void OnJoinLeave(JObject frame, bool join)
        {
            var player = Str(frame, "player");
            if (player == null) return;
            if (join) { if (!_roster.Contains(player)) _roster.Add(player); }
            else _roster.Remove(player);
            Notify(_onPresence, new PresenceChange(join ? PresenceChangeType.Join : PresenceChangeType.Leave, Str(frame, "room"), null, player));
        }

        private static string Str(JObject o, string key)
        {
            var t = o[key];
            return t != null && t.Type == JTokenType.String ? (string)t : null;
        }

        private static bool TrySeq(JObject frame, out long seq)
        {
            seq = 0;
            var t = frame["seq"];
            if (t == null) return false;
            if (t.Type == JTokenType.Integer)
            {
                try { seq = (long)t; return true; }
                catch (OverflowException) { return false; } // beyond a long: not a usable seq
            }
            if (t.Type == JTokenType.Float)
            {
                double d = (double)t;
                // 2^63 is the first double a long cannot hold. Truncates toward zero, like the Godot SDK's int().
                if (double.IsNaN(d) || d >= 9223372036854775808.0 || d < -9223372036854775808.0) return false;
                seq = (long)d;
                return true;
            }
            return false;
        }

        // ---- close groups and backoff ----

        private void OnClosed(Attempt att, int code, string reason)
        {
            if (att.Dead) return;
            Retire(att);
            string why = string.IsNullOrEmpty(reason) ? "the connection closed (code " + code + ")" : reason;
            if (code == 4011 || (code >= 4020 && code <= 4029))
            {
                Terminate(why); // stop: the game opens a new connection when it believes the cause is gone
                return;
            }
            if (code >= 4010 && code <= 4019)
            {
                _lastSeq = null; // restart: no `from`, and the next live says resumed: false
                _restarted = true;
            }
            Reconnect(why);
        }

        private void OnReadyTimeout(Attempt att)
        {
            if (att.Dead) return;
            Fail(att, "the socket was not ready within 15 s");
        }

        /// <summary>A dial that failed before or during the handshake: the resume group.</summary>
        private void Fail(Attempt att, string reason)
        {
            if (att.Dead) return;
            Kill(att, "handshake failed");
            if (_att == att) _att = null;
            Reconnect(reason);
        }

        private void Reconnect(string reason)
        {
            if (_terminal || _paused) return;
            int n = ++_attempts;
            double cap = Math.Min(10000d, 250d * Math.Pow(2, n - 1));
            // The clock takes whole milliseconds.
            long ms = (long)Math.Floor(_runtime.Random() * cap);
            Emit(ConnectionState.Reconnecting, null, reason);
            CancelBackoff();
            _cancelBackoff = _runtime.SetTimeout(() =>
            {
                _cancelBackoff = null;
                BeginAttempt();
            }, ms, TimerKind.Sleep);
        }

        private void CancelBackoff()
        {
            if (_cancelBackoff == null) return;
            _cancelBackoff();
            _cancelBackoff = null;
        }

        /// <summary>The attempt ended by itself (a close frame): nothing to close, only to forget.</summary>
        private void Retire(Attempt att)
        {
            att.Dead = true;
            if (att.CancelTimeout != null) att.CancelTimeout();
            att.CancelTimeout = null;
            if (att.Detach != null) att.Detach();
            att.Detach = null;
            att.Socket = null;
            if (!att.Minting) Release(att); // a mint in flight keeps the gate; it releases when it returns
            if (_att == att) _att = null;
        }

        /// <summary>Ends an attempt from our side: its socket is closed 1000, its timer cancelled, its events ignored.
        /// The gate is released unless a mint is still in flight; that mint releases it when it returns.</summary>
        private void Kill(Attempt att, string reason)
        {
            if (att == null || att.Dead) return;
            var socket = att.Socket;
            Retire(att);
            if (socket != null)
            {
                try { socket.Close(1000, reason); }
                catch (Exception) { /* a socket that cannot close is already gone */ }
            }
        }

        // ---- the end ----

        private void StopAfterMint(string reason, bool sessionEnded)
        {
            // A non-retryable mint failure (a session that ended, any 4xx but a rate limit, a 401 after the refresh) stops
            // the connection. The lease is given back unless the session is over: then there is nobody to tell.
            Terminate(reason);
            if (_join && !sessionEnded) PostLeaveDetached();
        }

        /// <summary>The one terminal path (close, stop, <see cref="Abort"/>): <c>Closed</c> is emitted once, every listener
        /// list is cleared and the engine leaves the client's live list.</summary>
        private void Terminate(string reason)
        {
            if (_terminal) return;
            _terminal = true;
            CancelBackoff();
            StopHeartbeat();
            Kill(_att, "closed by caller");
            _att = null;
            Emit(ConnectionState.Closed, null, reason);
            foreach (var s in _onEvent) s.Fn = null;
            foreach (var s in _onPresence) s.Fn = null;
            foreach (var s in _onStatus) s.Fn = null;
            _onEvent.Clear();
            _onPresence.Clear();
            _onStatus.Clear();
            _client.Unregister(this);
        }

        // ---- presence lease ----

        private void StartHeartbeat()
        {
            StopHeartbeat();
            Heartbeat(++_heartbeatGen);
        }

        private void StopHeartbeat()
        {
            if (_cancelHeartbeat != null) _cancelHeartbeat();
            _cancelHeartbeat = null;
            _heartbeatGen++;
        }

        private async void Heartbeat(int gen)
        {
            long next = DefaultHeartbeatMs;
            try
            {
                var accepted = await _client.Call<PresenceAccepted>(PresenceRequest(true));
                if (accepted != null && accepted.HeartbeatSeconds > 0) next = Math.Min(accepted.HeartbeatSeconds, long.MaxValue / 1000) * 1000;
            }
            catch (MagicweaveException e) when (e.IsSessionEnded)
            {
                return; // nobody to hold a lease for
            }
            catch (Exception)
            {
                // 10 s after a failed one; a missed heartbeat never reconnects.
            }
            if (gen != _heartbeatGen || _terminal || _paused) return;
            _cancelHeartbeat = _runtime.SetTimeout(() =>
            {
                _cancelHeartbeat = null;
                if (gen != _heartbeatGen || _terminal || _paused) return;
                Heartbeat(gen);
            }, next, TimerKind.Heartbeat);
        }

        private ApiRequest PresenceRequest(bool present)
        {
            var request = MagicweaveClient.Req("POST", "/v1/realtime/presence");
            var body = new JObject();
            body["room"] = _room;
            body["present"] = present;
            request.JsonBody = MwJson.Serialize(body);
            return request;
        }

        private async Task PostLeave()
        {
            try { await _client.Send(PresenceRequest(false)); }
            catch (Exception) { /* best effort */ }
        }

        private async void PostLeaveDetached()
        {
            await PostLeave();
        }

        // ---- status and listeners ----

        private void Emit(ConnectionState state, bool? resumed, string reason)
        {
            var status = new ConnectionStatus(state, resumed, reason);
            _status = status;
            Notify(_onStatus, status);
        }

        private void Notify<T>(List<Sub<T>> list, T value)
        {
            if (list.Count == 0) return;
            foreach (var s in list.ToArray())
            {
                var sub = s;
                var fn = s.Fn;
                PostRun(() => { if (!sub.Disposed) fn(value); });
            }
        }

        /// <summary>Posts to the main thread; each listener runs guarded, so one that throws never stops the others.</summary>
        private void PostRun(Action fn)
        {
            if (_queue != null)
            {
                _queue.Post(fn); // Drain runs each item guarded
            }
            else
            {
                _context.Post(_ =>
                {
                    try { fn(); }
                    catch (Exception e) { SafeLog(e); }
                }, null);
            }
        }

        private void SafeLog(Exception e)
        {
            SafeLog("A realtime listener threw.", e);
        }

        private void SafeLog(string message, Exception e)
        {
            try { _runtime.Log(message, e); }
            catch (Exception) { /* the log is best effort */ }
        }
    }
}
