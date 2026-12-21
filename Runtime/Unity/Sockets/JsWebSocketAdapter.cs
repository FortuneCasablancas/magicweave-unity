#if UNITY_WEBGL && !UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using AOT;

namespace Magicweave
{
    /// <summary>
    /// The WebGL socket: the browser's <c>WebSocket</c> through <c>MagicweaveSocket.jslib</c> (<c>MwWsOpen</c>, <c>MwWsSend</c>,
    /// <c>MwWsClose</c>, <c>MwWsAbort</c>, <c>MwWsReset</c>). Compiled only into a WebGL player; the Editor, even with the WebGL build target selected, uses
    /// <see cref="ClientWebSocketAdapter"/>. A WebGL player has one thread, so nothing here waits or locks.
    /// <list type="bullet">
    /// <item>The jslib calls three <c>[MonoPInvokeCallback]</c> statics with the adapter's id. Each looks the adapter up in
    /// <see cref="Live"/> and posts its event to the <see cref="MainThreadQueue"/>: a frame that arrives while the tab is hidden
    /// (Unity's frame loop stopped) waits in the queue, and the gap rule in <see cref="MagicweaveHost"/> delivers it first.</item>
    /// <item>A close frame gives <c>Closed(code, reason)</c> (the browser's <c>CloseEvent</c>); a handshake that failed or a link that
    /// dropped gives <c>1006</c> and an empty reason, as the browser reports it. Binary frames are not part of the protocol
    /// and are dropped in the jslib.</item>
    /// <item>The registry maps the id to the adapter. It is cleared in the statics-reset hook; ids are never reused, so an
    /// event from a socket of an earlier life finds nothing and is ignored.</item>
    /// <item>The backlog is bounded: while the frame loop is stopped (a hidden tab) nothing drains the queue, so past
    /// <see cref="MaxBacklogMessages"/> messages or <see cref="MaxBacklogBytes"/> bytes waiting, the adapter aborts the browser
    /// socket and reports <c>Closed(1006, "")</c> after the messages already queued. The engine redials and resumes from the last
    /// sequence it delivered, so nothing is lost and the heap stops growing.</item>
    /// <item>A string crosses to JS as a UTF-8 argument that the marshaller frees after the call; a string crosses to C# as
    /// (pointer, byte length) that the jslib frees right after the callback returns, so it is copied here.</item>
    /// </list>
    /// </summary>
    internal sealed class JsWebSocketAdapter : IWebSocket
    {
        private delegate void OpenCallback(int id);
        private delegate void MessageCallback(int id, IntPtr text, int length);
        private delegate void CloseCallback(int id, int code, IntPtr reason, int length);

        [DllImport("__Internal")] private static extern void MwWsOpen(int id, string url, OpenCallback onOpen, MessageCallback onMessage, CloseCallback onClose);
        [DllImport("__Internal")] private static extern int MwWsSend(int id, string text);
        [DllImport("__Internal")] private static extern void MwWsClose(int id, int code, string reason);
        [DllImport("__Internal")] private static extern void MwWsAbort(int id);
        [DllImport("__Internal")] private static extern void MwWsReset();

        // Static delegates, kept alive for the life of the player: the jslib holds only a function-table index.
        private static readonly OpenCallback OnOpenCallback = HandleOpen;
        private static readonly MessageCallback OnMessageCallback = HandleMessage;
        private static readonly CloseCallback OnCloseCallback = HandleClose;

        private static readonly Dictionary<int, JsWebSocketAdapter> Live = new Dictionary<int, JsWebSocketAdapter>();
        private static int _nextId;

        /// <summary>Messages posted to the queue and not yet delivered, above which the socket is dropped (see the class summary).</summary>
        internal const int MaxBacklogMessages = 10000;
        /// <summary>The same limit in UTF-8 bytes of those messages.</summary>
        internal const int MaxBacklogBytes = 16 * 1024 * 1024;

        private readonly MainThreadQueue _queue;
        private readonly int _id;
        private bool _started, _closedPosted;
        private int _backlogMessages, _backlogBytes;

        public JsWebSocketAdapter(MainThreadQueue queue)
        {
            if (queue == null) throw new ArgumentNullException("queue");
            _queue = queue;
            _id = ++_nextId;
        }

        public event Action Opened;
        public event Action<string> Message;
        public event Action<int, string> Closed;

        /// <summary>True once <c>Closed</c> was posted or the adapter was aborted (the host prunes such adapters).</summary>
        internal bool IsDisposed
        {
            get { return _closedPosted || (_started && !Live.ContainsKey(_id)); }
        }

        /// <summary>Forgets every adapter (the statics-reset hook) and detaches and closes every browser socket of an earlier life.</summary>
        internal static void ResetRegistry()
        {
            Live.Clear();
            MwWsReset();
        }

        internal static int LiveCount
        {
            get { return Live.Count; }
        }

        public void Open(string url)
        {
            if (_started) return;
            _started = true;
            Live[_id] = this;
            MwWsOpen(_id, url, OnOpenCallback, OnMessageCallback, OnCloseCallback);
        }

        public void Send(string text)
        {
            if (!Live.ContainsKey(_id)) return;
            MwWsSend(_id, text); // a socket that is not open drops it; the close event reports the loss
        }

        public void Close(int code, string reason)
        {
            if (!_started) { _closedPosted = true; return; } // never opened: nothing will end it
            if (!Live.ContainsKey(_id)) return;
            // The registry entry stays: the browser's close event (the server's echo, or 1006 for an abandoned handshake) still arrives.
            MwWsClose(_id, code, reason ?? "");
        }

        /// <summary>The host is going away: end the browser socket now and ignore everything it may still say.</summary>
        internal void Abort()
        {
            if (!_started || !Live.Remove(_id)) return;
            MwWsAbort(_id); // detaches the handlers first: the close event must not call into a host that is gone
        }

        private static JsWebSocketAdapter Find(int id)
        {
            JsWebSocketAdapter a;
            return Live.TryGetValue(id, out a) ? a : null;
        }

        private static string Decode(IntPtr ptr, int length)
        {
            if (ptr == IntPtr.Zero || length <= 0) return "";
            var bytes = new byte[length];
            Marshal.Copy(ptr, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }

        [MonoPInvokeCallback(typeof(OpenCallback))]
        private static void HandleOpen(int id)
        {
            var a = Find(id);
            if (a == null) return;
            a._queue.Post(() => { var h = a.Opened; if (h != null) h(); });
        }

        [MonoPInvokeCallback(typeof(MessageCallback))]
        private static void HandleMessage(int id, IntPtr text, int length)
        {
            var a = Find(id);
            if (a == null) return;
            var s = Decode(text, length); // copied before the jslib frees it
            a._backlogMessages++;
            a._backlogBytes += length;
            a._queue.Post(() =>
            {
                a._backlogMessages--;
                a._backlogBytes -= length;
                var h = a.Message;
                if (h != null) h(s);
            });
            if (a._backlogMessages > MaxBacklogMessages || a._backlogBytes > MaxBacklogBytes) a.DropForBacklog();
        }

        /// <summary>
        /// Nothing drains the queue (a hidden tab) and the server keeps sending: end the browser socket and report a dropped link
        /// behind the messages already queued. The engine redials and resumes from the last sequence it delivered.
        /// </summary>
        private void DropForBacklog()
        {
            if (_closedPosted || !Live.Remove(_id)) return;
            MwWsAbort(_id);
            _closedPosted = true;
            _queue.Post(() => { var h = Closed; if (h != null) h(1006, ""); });
        }

        [MonoPInvokeCallback(typeof(CloseCallback))]
        private static void HandleClose(int id, int code, IntPtr reason, int length)
        {
            var a = Find(id);
            if (a == null) return;
            Live.Remove(id); // the browser raises nothing after close
            var why = Decode(reason, length);
            if (a._closedPosted) return;
            a._closedPosted = true;
            a._queue.Post(() => { var h = a.Closed; if (h != null) h(code, why); });
        }
    }
}
#endif
