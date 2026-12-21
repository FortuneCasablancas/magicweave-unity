#if !UNITY_WEBGL || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// The native socket, compiled out of WebGL player builds (the browser socket is <c>JsWebSocketAdapter</c>). The SDK owns the dial,
    /// because <c>ClientWebSocket.ConnectAsync</c> cannot be cancelled once the peer stalls the TLS or the upgrade, and it has
    /// no usable proxy. <c>System.Net.WebSockets.WebSocket.CreateFromStream</c> (netstandard 2.1) runs the frames on the stream we hand it:
    /// <list type="number">
    /// <item>DNS, then a raw <see cref="Socket"/> per address in the order DNS gives them (IPv4 and IPv6).</item>
    /// <item>With <see cref="MagicweaveSocketOptions.ProxyUrl"/> set, the TCP connection is to the proxy, which gets
    /// <c>CONNECT host:port</c> (basic auth from the URL's userinfo) and must answer <c>200</c>; the rest runs through the tunnel.
    /// No proxy is ever auto-detected.</item>
    /// <item><c>wss</c>: an <see cref="SslStream"/> with the host name (SNI) and strict certificate validation: our own callback
    /// accepts only <c>SslPolicyErrors.None</c>, so a game's global accept-all
    /// (<c>ServicePointManager.ServerCertificateValidationCallback</c>) cannot weaken this dial. No bypass.</item>
    /// <item>The HTTP/1.1 upgrade is written by us; the response head is read with a 16 KiB cap and must be <c>101</c> with
    /// <c>Sec-WebSocket-Accept</c> = base64(SHA1(key + GUID)) exactly. Anything else gives <c>Closed(1006, "")</c> and no <c>Opened</c>.</item>
    /// </list>
    /// Every stage is raced against the abort and the sockets and streams are tracked, so <c>Close()</c> (and a host destroy)
    /// disposes them at once, which unblocks a pending read. The engine's 15 s ready timeout reaches the dial
    /// through <c>Close()</c>. Only DNS itself (<c>Dns.GetHostAddressesAsync</c>, no token) cannot be stopped: the dial stops
    /// waiting for it, and it holds no connection.
    /// <para>Its receive loop runs on thread-pool continuations and uses <c>ConfigureAwait(false)</c>.</para>
    /// <list type="bullet">
    /// <item>One <c>ReceiveAsync</c> is always pending: the next receive starts before the previous message is posted.</item>
    /// <item>Every event (<c>Opened</c>, <c>Message</c>, <c>Closed</c>) is posted to the <see cref="MainThreadQueue"/>; the
    /// continuations run off the main thread, the listeners never do. <c>Opened</c> once, <c>Closed</c> once, never
    /// <c>Opened</c> after <c>Close()</c>.</item>
    /// <item>A close frame gives <c>Closed(code, reason)</c>. A <c>WebSocketException</c>, or a receive that ends with no
    /// close frame (the connection dropped, the socket aborted), gives <c>Closed(1006, "")</c>.</item>
    /// <item>The dial failing (DNS, TLS, refused, a proxy that refuses, a reply that is not a valid 101) also gives
    /// <c>Closed(1006, "")</c> before <c>Opened</c>: a failed handshake, which the engine resumes.</item>
    /// <item>Messages are decoded whole, across fragments. All writes (text frames and our close frame) go through one
    /// chain, because a <c>WebSocket</c> allows one send at a time. The limit for the server's echo of our close
    /// starts before the close frame is written, on the clock seam (no <c>Task.Delay</c>). The socket and its token are
    /// disposed when the loop ends.</item>
    /// </list>
    /// </summary>
    internal sealed class ClientWebSocketAdapter : IWebSocket
    {
        /// <summary>How long a close may wait for the server's close frame before the socket is aborted.</summary>
        internal const int DefaultCloseTimeoutMs = 5000;

        /// <summary>The largest inbound message (text, summed over fragments) the adapter will gather; above it the socket is
        /// aborted and <c>Closed(1009, "")</c> is reported.</summary>
        internal const int MaxMessageBytes = 1024 * 1024;

        /// <summary>The most a response head (the proxy's or the server's) may be, terminator included.</summary>
        internal const int MaxHeadBytes = 16 * 1024;

        private const string HandshakeGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

        private readonly MainThreadQueue _queue;
        private readonly IMwRuntime _runtime;
        private readonly string _proxyUrl;
        private readonly OnceLog _onceLog;
        private WebSocket _ws;                // guarded by _gate; null until the dial finished
        private Socket _socket;               // the dial's live socket and stream, guarded by _gate; null once released
        private Stream _stream;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        // Completed by Abort: every dial stage is raced against it, because a stack whose disposed socket does not unblock a read
        // must not be able to hold the dial.
        private readonly TaskCompletionSource<bool> _gone = new TaskCompletionSource<bool>();
        private readonly object _gate = new object();
        private readonly int _closeTimeoutMs;
        private bool _started, _opened, _abandoned, _closedPosted, _closeSent, _disposed;
        private Action _cancelWatch;          // main thread only
        private Task _tail = Task.CompletedTask; // guarded by _gate
        private volatile string _stage;       // the dial stage in progress: dns, tcp, proxy, tls, upgrade; null before and after
        private volatile string _failedStage; // the stage that failed the dial (not one that an abort cut short)

        /// <param name="proxyUrl">An explicit CONNECT proxy (<c>http://[user:pass@]host:port</c>); null takes
        /// <see cref="MagicweaveSocketOptions.ProxyUrl"/>, which is empty (direct) unless the game set it.</param>
        /// <param name="onceLog">Shared by every adapter one factory makes, so a bad proxy URL or a refusing proxy is logged once
        /// and not on every redial; null gives this adapter its own.</param>
        public ClientWebSocketAdapter(MainThreadQueue queue, IMwRuntime runtime, int closeTimeoutMs = DefaultCloseTimeoutMs, string proxyUrl = null, OnceLog onceLog = null)
        {
            if (queue == null) throw new ArgumentNullException("queue");
            if (runtime == null) throw new ArgumentNullException("runtime");
            _queue = queue;
            _runtime = runtime;
            _closeTimeoutMs = closeTimeoutMs;
            _proxyUrl = string.IsNullOrWhiteSpace(proxyUrl) ? MagicweaveSocketOptions.ProxyUrl : proxyUrl.Trim();
            _onceLog = onceLog ?? new OnceLog();
        }

        /// <summary>Logs each distinct message once (any thread). One per adapter factory.</summary>
        internal sealed class OnceLog
        {
            private readonly HashSet<string> _seen = new HashSet<string>();

            public bool First(string message)
            {
                lock (_seen) return _seen.Add(message);
            }
        }

        /// <summary>For tests (not API): the dial stage that failed (<c>dns</c>, <c>tcp</c>, <c>proxy</c>, <c>tls</c> or <c>upgrade</c>), or
        /// null if the dial has not failed. A dial cut short by <c>Close()</c> or an abort is not a failure and leaves it null.</summary>
        internal string LastFailedStage { get { return _failedStage; } }

        /// <summary>True once the receive loop is over and the socket is released (the host prunes such adapters).</summary>
        internal bool IsDisposed
        {
            get { lock (_gate) return _disposed; }
        }

        public event Action Opened;
        public event Action<string> Message;
        public event Action<int, string> Closed;

        public static Func<IWebSocket> Factory(MainThreadQueue queue, IMwRuntime runtime)
        {
            var once = new OnceLog();
            return () => new ClientWebSocketAdapter(queue, runtime, DefaultCloseTimeoutMs, null, once);
        }

        public void Open(string url)
        {
            lock (_gate) { _started = true; }
            var _ = Run(url);
        }

        private async Task Run(string url)
        {
            try
            {
                await Receive(url).ConfigureAwait(false);
            }
            catch (Exception)
            {
                PostClosed(1006, ""); // nothing above may escape a fire-and-forget task
            }
            finally
            {
                Dispose();
            }
        }

        /// <summary>Once the receive loop is over nothing can use the socket again: release it and its token.</summary>
        private void Dispose()
        {
            lock (_gate) { if (_disposed) return; _disposed = true; }
            // The watch timer belongs to the main thread's heap: cancel it there, not from this continuation.
            _queue.Post(() => { var c = _cancelWatch; _cancelWatch = null; if (c != null) c(); });
            CloseHandles();
            WebSocket ws;
            lock (_gate) { ws = _ws; }
            if (ws != null)
            {
                try { ws.Abort(); } catch (Exception) { }
                try { ws.Dispose(); } catch (Exception) { }
            }
            _gone.TrySetResult(true);
            try { _cts.Dispose(); } catch (Exception) { }
        }

        private async Task Receive(string url)
        {
            WebSocket ws;
            try
            {
                ws = await Dial(url).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // An abort (Close(), a destroy) is not a stage that failed. It usually surfaces as a cancellation, but closing the
                // socket under a pending read can also surface as an IOException or ObjectDisposedException first (seen on Linux).
                bool abandoned;
                lock (_gate) { abandoned = _abandoned; }
                if (!abandoned && !(e is OperationCanceledException)) _failedStage = _stage;
                _stage = null;
                PostClosed(1006, "");
                return;
            }
            _stage = null;
            lock (_gate)
            {
                // Close() abandoned the handshake while it was running: the dial that finished anyway is not an open socket
                // (the socket is kept so that Dispose releases it).
                _ws = ws;
                if (!_abandoned) _opened = true;
            }
            if (!_opened)
            {
                PostClosed(1006, "");
                return;
            }
            _queue.Post(() => { var h = Opened; if (h != null) h(); });

            var buffer = new byte[16 * 1024];
            // Bytes are gathered up to the end of the message and decoded once: a multi-byte character can straddle two reads.
            var bytes = new MemoryStream();
            bool text = false;
            try
            {
                var pending = _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token);
                while (true)
                {
                    var r = await pending.ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        int code = r.CloseStatus.HasValue ? (int)r.CloseStatus.Value : 1005;
                        PostClosed(code, r.CloseStatusDescription ?? "");
                        // A server-initiated close has no Close() to arm the limit: the echo of its close frame is limited too.
                        // FIFO: this runs before Dispose's cancel post.
                        _queue.Post(() => { if (_cancelWatch == null) _cancelWatch = _runtime.SetTimeout(AbortSocket, _closeTimeoutMs, TimerKind.Timeout); });
                        try { await EnsureCloseSent((int)(r.CloseStatus ?? WebSocketCloseStatus.NormalClosure), "").ConfigureAwait(false); }
                        catch (Exception) { }
                        return;
                    }
                    if (bytes.Length == 0) text = r.MessageType == WebSocketMessageType.Text;
                    if (text) bytes.Write(buffer, 0, r.Count);
                    if (bytes.Length > MaxMessageBytes)
                    {
                        PostClosed(1009, "");
                        Abort();
                        return;
                    }
                    string message = null;
                    if (r.EndOfMessage)
                    {
                        // A binary message is not part of the protocol: dropped.
                        if (text) message = Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
                        bytes.SetLength(0);
                    }
                    // The next receive is already pending before this message is handed over.
                    Exception startFailed = null;
                    try { pending = _ws.ReceiveAsync(new ArraySegment<byte>(buffer), _cts.Token); }
                    catch (Exception e) { startFailed = e; }
                    if (message != null) PostMessage(message);
                    if (startFailed != null) { PostClosed(1006, ""); return; }
                }
            }
            catch (Exception)
            {
                // WebSocketException, an aborted socket, a connection that ended with no close frame.
                PostClosed(1006, "");
            }
        }

        // ---- the dial ----

        private async Task<WebSocket> Dial(string url)
        {
            var uri = new Uri(url);
            bool tls = uri.Scheme == "wss";
            if (!tls && uri.Scheme != "ws") throw new FormatException("the realtime URL must be ws or wss");
            int defaultPort = tls ? 443 : 80;
            int port = uri.Port > 0 ? uri.Port : defaultPort;
            // IdnHost: the punycode form a name server, the CONNECT line, the Host header and the TLS name check all need.
            string host = ProxyEndpoint.Bare(uri.IdnHost);

            ProxyEndpoint proxy = null;
            if (!string.IsNullOrEmpty(_proxyUrl))
            {
                _stage = "proxy";
                try { proxy = ProxyEndpoint.Parse(_proxyUrl); }
                catch (FormatException e)
                {
                    var message = "The realtime proxy is not used and the dial fails: " + e.Message + "."; // never holds the value
                    if (_onceLog.First(message)) _queue.Post(() => _runtime.Log(message, null));
                    throw;
                }
            }

            Socket socket = await Race(ConnectTcp(proxy != null ? proxy.Host : host, proxy != null ? proxy.Port : port)).ConfigureAwait(false);
            Stream stream = new NetworkStream(socket, true);
            TrackStream(stream);

            if (proxy != null)
            {
                _stage = "proxy";
                await Race(Tunnel(stream, ProxyEndpoint.Authority(host, port), proxy)).ConfigureAwait(false);
            }
            if (tls)
            {
                // The host name (SNI and the name check) and strict validation: the callback is ours and accepts nothing but a clean
                // chain and name, so a game's global accept-all (ServicePointManager) is never consulted for this dial.
                _stage = "tls";
                var ssl = new SslStream(stream, false, (sender, certificate, chain, errors) => errors == SslPolicyErrors.None);
                TrackStream(ssl);
                stream = ssl;
                await Race(ssl.AuthenticateAsClientAsync(host)).ConfigureAwait(false);
            }
            _stage = "upgrade";
            await Race(Upgrade(stream, uri, port == defaultPort ? HostHeaderName(host) : ProxyEndpoint.Authority(host, port))).ConfigureAwait(false);
            return WebSocket.CreateFromStream(stream, false, null, WebSocket.DefaultKeepAliveInterval);
        }

        private static string HostHeaderName(string host)
        {
            return host.IndexOf(':') >= 0 ? "[" + host + "]" : host;
        }

        /// <summary>Waits for <paramref name="work"/> unless the dial is aborted first (then it stops waiting; the work fails on
        /// its own as the handles close, and its fault is observed).</summary>
        private async Task Race(Task work)
        {
            var first = await Task.WhenAny(work, _gone.Task).ConfigureAwait(false);
            if (first != work)
            {
                var _ = Observe(work);
                throw new OperationCanceledException();
            }
            await work.ConfigureAwait(false);
        }

        private async Task<T> Race<T>(Task<T> work)
        {
            await Race((Task)work).ConfigureAwait(false);
            return await work.ConfigureAwait(false);
        }

        private static async Task Observe(Task work)
        {
            try { await work.ConfigureAwait(false); } catch (Exception) { }
        }

        private void ThrowIfGone()
        {
            lock (_gate) { if (_abandoned || _disposed) throw new OperationCanceledException(); }
        }

        /// <summary>DNS, then each address in turn; the connected socket is tracked so an abort closes it.</summary>
        private async Task<Socket> ConnectTcp(string host, int port)
        {
            _stage = "dns";
            var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
            _stage = "tcp";
            Exception last = null;
            foreach (var address in addresses)
            {
                ThrowIfGone();
                Socket s = null;
                try
                {
                    s = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                    try { s.NoDelay = true; } catch (Exception) { }
                    TrackSocket(s);
                    await s.ConnectAsync(address, port).ConfigureAwait(false);
                    return s;
                }
                catch (Exception e)
                {
                    last = e;
                    ReleaseSocket(s);
                    ThrowIfGone();
                }
            }
            throw last ?? new SocketException((int)SocketError.HostNotFound);
        }

        private void TrackSocket(Socket s)
        {
            lock (_gate) { if (!_abandoned && !_disposed) { _socket = s; return; } }
            DisposeSocket(s);
            throw new OperationCanceledException();
        }

        private void TrackStream(Stream s)
        {
            lock (_gate) { if (!_abandoned && !_disposed) { _stream = s; return; } }
            try { s.Dispose(); } catch (Exception) { }
            CloseHandles();
            throw new OperationCanceledException();
        }

        private void ReleaseSocket(Socket s)
        {
            if (s == null) return;
            lock (_gate) { if (_socket == s) _socket = null; }
            DisposeSocket(s);
        }

        /// <summary>Closes the dial's socket and stream (any thread, idempotent). The socket goes first: shutting it down
        /// is what makes a read parked on it return, and the stream above it (TLS) then has nothing left to wait for.</summary>
        private void CloseHandles()
        {
            Socket s; Stream st;
            lock (_gate) { s = _socket; st = _stream; _socket = null; _stream = null; }
            DisposeSocket(s);
            if (st != null) { try { st.Dispose(); } catch (Exception) { } }
        }

        private static void DisposeSocket(Socket s)
        {
            if (s == null) return;
            try { s.Shutdown(SocketShutdown.Both); } catch (Exception) { }
            try { s.Close(); } catch (Exception) { }
        }

        /// <summary>Asks the proxy for a tunnel to <paramref name="authority"/> (<c>host:port</c>); it must answer 200.</summary>
        private async Task Tunnel(Stream stream, string authority, ProxyEndpoint proxy)
        {
            var request = "CONNECT " + authority + " HTTP/1.1\r\nHost: " + authority + "\r\n"
                + (proxy.Authorization != null ? "Proxy-Authorization: " + proxy.Authorization + "\r\n" : "")
                + "\r\n";
            var bytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            var head = await ReadHead(stream).ConfigureAwait(false);
            int status = StatusOf(head, false);
            if (status != 200)
            {
                // The status code only: never the request, which holds the credentials.
                var message = "The realtime proxy " + proxy + " refused the tunnel (status " + (status < 0 ? "unreadable" : status.ToString()) + ").";
                if (_onceLog.First(message)) _queue.Post(() => _runtime.Log(message, null));
                throw new IOException("the proxy did not open a tunnel");
            }
        }

        /// <summary>Writes the upgrade request and checks the answer: 101 and the exact <c>Sec-WebSocket-Accept</c>.</summary>
        private static async Task Upgrade(Stream stream, Uri uri, string hostHeader)
        {
            var nonce = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            var key = Convert.ToBase64String(nonce);
            var request = "GET " + uri.PathAndQuery + " HTTP/1.1\r\nHost: " + hostHeader + "\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + "Sec-WebSocket-Key: " + key + "\r\nSec-WebSocket-Version: 13\r\n\r\n";
            var bytes = Encoding.ASCII.GetBytes(request);
            await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            var head = await ReadHead(stream).ConfigureAwait(false);
            if (StatusOf(head, true) != 101) throw new IOException("the server did not answer 101");
            var headers = HeadersOf(head);
            string accept;
            using (var sha = SHA1.Create()) accept = Convert.ToBase64String(sha.ComputeHash(Encoding.ASCII.GetBytes(key + HandshakeGuid)));
            string v;
            if (!headers.TryGetValue("Sec-WebSocket-Accept", out v) || !string.Equals(v, accept, StringComparison.Ordinal))
                throw new IOException("Sec-WebSocket-Accept is wrong");
            if (!headers.TryGetValue("Upgrade", out v) || !string.Equals(v, "websocket", StringComparison.OrdinalIgnoreCase))
                throw new IOException("the answer is not a websocket upgrade");
            if (!headers.TryGetValue("Connection", out v) || v.IndexOf("upgrade", StringComparison.OrdinalIgnoreCase) < 0)
                throw new IOException("the answer is not a websocket upgrade");
            // We offered no extension and no sub-protocol: an answer that picks one is not an answer to our request.
            if (headers.ContainsKey("Sec-WebSocket-Extensions") || headers.ContainsKey("Sec-WebSocket-Protocol"))
                throw new IOException("the server chose an extension or protocol nobody offered");
        }

        /// <summary>Reads up to and including the blank line that ends a response head, one byte at a time so nothing past it
        /// (the first frame, the TLS records of a tunnel) is consumed. More than <see cref="MaxHeadBytes"/> fails.</summary>
        private static async Task<string> ReadHead(Stream stream)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                int n = await stream.ReadAsync(one, 0, 1).ConfigureAwait(false);
                if (n == 0) throw new IOException("the connection ended inside the response head");
                head.Append((char)one[0]);
                int len = head.Length;
                if (len >= 4 && head[len - 1] == '\n' && head[len - 2] == '\r' && head[len - 3] == '\n' && head[len - 4] == '\r') return head.ToString();
                if (len >= MaxHeadBytes) throw new IOException("the response head is over the limit");
            }
        }

        /// <summary>The status code of the head's first line, or -1 if it is not <c>HTTP/1.1 ddd</c> (for a proxy, <c>HTTP/1.0</c> too).</summary>
        private static int StatusOf(string head, bool strict11)
        {
            int eol = head.IndexOf("\r\n", StringComparison.Ordinal);
            var line = eol < 0 ? head : head.Substring(0, eol);
            bool v11 = line.StartsWith("HTTP/1.1 ", StringComparison.Ordinal);
            if (!v11 && (strict11 || !line.StartsWith("HTTP/1.0 ", StringComparison.Ordinal))) return -1;
            if (line.Length < 12) return -1;
            int code = 0;
            for (int i = 9; i < 12; i++)
            {
                if (line[i] < '0' || line[i] > '9') return -1;
                code = code * 10 + (line[i] - '0');
            }
            if (line.Length > 12 && line[12] != ' ') return -1;
            return code;
        }

        /// <summary>The head's header fields, names case-insensitive; a repeated field joins its values with a comma.</summary>
        private static Dictionary<string, string> HeadersOf(string head)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon <= 0) continue;
                var name = lines[i].Substring(0, colon).Trim();
                var value = lines[i].Substring(colon + 1).Trim();
                string old;
                headers[name] = headers.TryGetValue(name, out old) ? old + "," + value : value;
            }
            return headers;
        }

        private void PostMessage(string s)
        {
            _queue.Post(() => { var h = Message; if (h != null) h(s); });
        }

        public void Send(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            var _ = Chain(() => SendAsync(bytes));
        }

        private async Task SendAsync(byte[] bytes)
        {
            try { await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _cts.Token).ConfigureAwait(false); }
            catch (Exception) { /* the receive loop reports the loss */ }
        }

        // ClientWebSocket allows one send at a time, and a close frame is a send: two overlapping calls throw and the frame is
        // lost. Every write (text frames and the close frame) goes through this chain, in the order it was asked for.
        private Task Chain(Func<Task> step)
        {
            lock (_gate)
            {
                _tail = RunAfter(_tail, step);
                return _tail;
            }
        }

        private static async Task RunAfter(Task previous, Func<Task> step)
        {
            try { await previous.ConfigureAwait(false); } catch (Exception) { }
            try { await step().ConfigureAwait(false); } catch (Exception) { }
        }

        /// <summary>Main thread (the engine calls it). Before the handshake finished it abandons it.</summary>
        public void Close(int code, string reason)
        {
            bool opened, gone;
            bool started;
            lock (_gate)
            {
                opened = _opened; gone = _disposed; started = _started;
                if (!opened) _abandoned = true;
            }
            if (gone) return;
            if (!started) { Dispose(); return; } // never opened: nothing will end it, release it here
            if (!opened)
            {
                Abort();
                return;
            }
            if (!ClaimClose()) return;
            // The limit for the server's echo starts BEFORE the close frame is written, so a write that stalls (a peer
            // that stopped reading, a send ahead of it that never finishes) is aborted too.
            _cancelWatch = _runtime.SetTimeout(AbortSocket, _closeTimeoutMs, TimerKind.Timeout);
            var _ = WriteClose(code, reason ?? "");
        }

        /// <summary>Hard stop, any thread: ends the dial or the loop at once, no close frame. The sockets are closed first (that
        /// is what unblocks a pending read), then the token and the stage race are released. Each step is guarded.</summary>
        internal void Abort()
        {
            lock (_gate) { if (!_opened) _abandoned = true; } // a dial that finishes after this is not an open socket
            CloseHandles();
            WebSocket ws;
            lock (_gate) { ws = _ws; }
            if (ws != null) { try { ws.Abort(); } catch (Exception) { } }
            try { _cts.Cancel(); } catch (Exception) { }
            _gone.TrySetResult(true); // last: a continuation it runs inline finds everything already closed
        }

        /// <summary>The host is going away: abort once everything already asked for is written, so the 1000 a client's
        /// <c>Shutdown</c> just queued still goes out (a quit closes the way a close does). If nothing was queued it
        /// aborts at once.</summary>
        internal void AbortAfterWrites()
        {
            bool closeQueued;
            lock (_gate) { closeQueued = _closeSent; }
            if (!closeQueued) { Abort(); return; }
            var _ = Chain(() => { Abort(); return Task.CompletedTask; });
        }

        private void AbortSocket()
        {
            // The receive loop then ends with an exception and a Closed(1006) the engine ignores (it closed first).
            Abort();
        }

        /// <summary>True for the one caller that may send the close frame.</summary>
        private bool ClaimClose()
        {
            lock (_gate) { if (_closeSent) return false; _closeSent = true; }
            return true;
        }

        private async Task<bool> EnsureCloseSent(int code, string reason)
        {
            return ClaimClose() && await WriteClose(code, reason).ConfigureAwait(false);
        }

        private Task<bool> WriteClose(int code, string reason)
        {
            var done = new TaskCompletionSource<bool>();
            var _ = Chain(async () =>
            {
                try
                {
                    await _ws.CloseOutputAsync((WebSocketCloseStatus)code, reason, CancellationToken.None).ConfigureAwait(false);
                    done.TrySetResult(true);
                }
                catch (Exception) { done.TrySetResult(false); }
            });
            return done.Task;
        }

        private void PostClosed(int code, string reason)
        {
            lock (_gate) { if (_closedPosted) return; _closedPosted = true; }
            _queue.Post(() => { var h = Closed; if (h != null) h(code, reason); });
        }
    }
}
#endif
