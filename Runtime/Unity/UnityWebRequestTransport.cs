using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine.Networking;

namespace Magicweave
{
    /// <summary>
    /// The game's HTTP stack: one <see cref="UnityWebRequest"/> per send, <c>UploadHandlerRaw</c> for the body,
    /// <c>DownloadHandlerBuffer</c> for the answer, its own <c>timeout</c> left at 0 (the 15 s limit is a timer on the
    /// clock seam). Completion is read from <c>request.isDone</c>, so the SDK's timer can take a reply that arrived
    /// during a frame gap without waiting for the callback; the callback only posts the answer to the host's
    /// <see cref="MainThreadQueue"/>.
    /// </summary>
    internal sealed class UnityWebRequestTransport : IHttpTransport
    {
        /// <summary>The hint on every send failed because the host was destroyed.</summary>
        public const string DestroyedHint = "the Magicweave host was destroyed";

        /// <summary>The hint on a send refused because the game's Player Settings forbid plain HTTP.</summary>
        public const string InsecureHint = "UnityWebRequest refused an http:// address: set Player Settings > Other Settings > "
            + "Allow downloads over HTTP to 'Always allowed' (or 'Allowed in development builds') for a local server, or use https.";

        private readonly MainThreadQueue _queue;
        private readonly List<UwrSend> _open = new List<UwrSend>();
        private bool _destroyed;

        public UnityWebRequestTransport(MainThreadQueue queue)
        {
            if (queue == null) throw new ArgumentNullException("queue");
            _queue = queue;
        }

        /// <summary>Sends begun and not finished.</summary>
        public int OpenCount
        {
            get
            {
                _open.RemoveAll(s => s.Delivered);
                return _open.Count;
            }
        }

        public IHttpSend Send(HttpRequestSpec spec)
        {
            if (_destroyed) return new UwrSend(HttpAnswer.Failed("the host is gone", DestroyedHint, false));
            _open.RemoveAll(s => s.Delivered);
            var send = new UwrSend(spec, _queue);
            _open.Add(send);
            return send;
        }

        /// <summary>The host was destroyed: every send not yet delivered fails with <c>network_error</c>, status 0, hint
        /// <see cref="DestroyedHint"/>, and later sends fail at once. Answers are completed here and now, not through
        /// the queue: nothing drains it any more.</summary>
        public void FailAll()
        {
            _destroyed = true;
            var open = _open.ToArray();
            _open.Clear();
            foreach (var s in open) s.Fail(HttpAnswer.Failed("the host was destroyed", DestroyedHint, false));
        }

        internal sealed class UwrSend : IHttpSend
        {
            private readonly TaskCompletionSource<HttpAnswer> _tcs = new TaskCompletionSource<HttpAnswer>();
            private readonly MainThreadQueue _queue;
            private UnityWebRequest _request;
            private HttpAnswer _final;

            /// <summary>True while a <c>UnityWebRequest</c> (and so its native upload buffer) is held; false once it is
            /// disposed. Tests read it to prove nothing leaks.</summary>
            internal bool HoldsRequest
            {
                get { return _request != null; }
            }

            /// <summary>A send that failed before it began.</summary>
            public UwrSend(HttpAnswer failed)
            {
                _final = failed;
                _tcs.TrySetResult(failed);
            }

            public UwrSend(HttpRequestSpec spec, MainThreadQueue queue)
            {
                _queue = queue;
                try
                {
                    // Assigned at once: whatever throws below, Dispose() frees the request and its upload buffer.
                    _request = new UnityWebRequest(spec.Url, spec.Method);
                    var request = _request;
                    request.downloadHandler = new DownloadHandlerBuffer();
                    if (spec.Body != null) request.uploadHandler = new UploadHandlerRaw(spec.Body);
                    request.timeout = 0; // the clock seam owns the limit
                    request.redirectLimit = 0; // WebGL's browser fetch follows redirects regardless
                    foreach (var h in spec.Headers) SetHeader(request, h.Key, h.Value);
                    var op = request.SendWebRequest();
                    op.completed += OnCompleted;
                }
                catch (HeaderRefused e)
                {
                    Dispose();
                    // Permanent: a resend would drop the same header again.
                    _final = HttpAnswer.Failed(e.Message, "The header is not one a game may set; the request was not sent.", false);
                    _tcs.TrySetResult(_final);
                }
                catch (Exception e)
                {
                    Dispose();
                    _final = FailedFor(e.Message);
                    _tcs.TrySetResult(_final);
                }
            }

            // Player Settings forbid http://: a setting of the game, not a network fault, so no resend and a hint that names it.
            // Unity may report it by throwing from SendWebRequest() or through request.error; both come here.
            private static HttpAnswer FailedFor(string why)
            {
                return why != null && why.IndexOf("Insecure connection not allowed", StringComparison.OrdinalIgnoreCase) >= 0
                    ? HttpAnswer.Failed(why, InsecureHint, false)
                    : HttpAnswer.Failed(why);
            }

            public Task<HttpAnswer> Answer
            {
                get { return _tcs.Task; }
            }

            public bool IsDone
            {
                get { return _final != null || RequestDone(); }
            }

            public bool TryGetAnswer(out HttpAnswer answer)
            {
                answer = null;
                if (_final == null && RequestDone()) _final = Read();
                answer = _final;
                return answer != null;
            }

            public void Abort()
            {
                if (_final != null || _request == null) return;
                try { _request.Abort(); } catch (Exception) { /* already finished */ }
                // Abort completes the request; the callback usually follows, but the contract says it may not.
                var a = Read();
                _final = a;
                _queue.Post(() => _tcs.TrySetResult(a));
            }

            /// <summary>The host is gone: complete now, abort the request if it is still open.</summary>
            public void Fail(HttpAnswer failed)
            {
                if (_tcs.Task.IsCompleted) return;
                // A reply that arrived but is still waiting in the queue is delivered as it is.
                if (_final == null && RequestDone()) _final = Read();
                if (_final == null)
                {
                    if (_request != null)
                    {
                        try { _request.Abort(); } catch (Exception) { /* already finished */ }
                        Dispose();
                    }
                    _final = failed;
                }
                _tcs.TrySetResult(_final);
            }

            /// <summary>The answer has been handed to the SDK.</summary>
            public bool Delivered
            {
                get { return _tcs.Task.IsCompleted; }
            }

            private void OnCompleted(UnityEngine.AsyncOperation op)
            {
                var a = _final ?? Read();
                _final = a;
                _queue.Post(() => _tcs.TrySetResult(a));
            }

            private bool RequestDone()
            {
                try { return _request != null && _request.isDone; }
                catch (Exception) { return false; } // a disposed request
            }

            /// <summary>Builds the answer of a finished request and frees it. A connection failure, or no status, is
            /// <c>network_error</c>; a 4xx or 5xx is an answer with its body.</summary>
            private HttpAnswer Read()
            {
                if (_final != null) return _final;
                var request = _request;
                if (request == null) return HttpAnswer.Failed("no request");
                HttpAnswer a;
                try
                {
                    long code = request.responseCode;
                    if (request.result == UnityWebRequest.Result.ConnectionError || code <= 0)
                    {
                        string why = string.IsNullOrEmpty(request.error) ? "no response" : request.error;
                        a = FailedFor(why);
                    }
                    else
                    {
                        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var raw = request.GetResponseHeaders();
                        if (raw != null) foreach (var h in raw) headers[h.Key] = h.Value;
                        var bytes = request.downloadHandler == null ? null : request.downloadHandler.data;
                        // UTF-8 whatever the charset header says: the API speaks JSON.
                        a = new HttpAnswer((int)code, bytes == null ? "" : Encoding.UTF8.GetString(bytes), headers);
                    }
                }
                catch (Exception e)
                {
                    a = HttpAnswer.Failed(e.Message);
                }
                Dispose();
                return a;
            }

            private void Dispose()
            {
                var r = _request;
                _request = null;
                if (r == null) return;
                try { r.Dispose(); } catch (Exception) { /* nothing to free */ }
            }

            /// <summary>Headers <c>UnityWebRequest</c> manages itself and rejects in <c>SetRequestHeader</c>. The
            /// SDK never needs to set them, so leaving them out is not a loss; any other refusal is.</summary>
            internal static bool IsManagedHeader(string name)
            {
                if (string.IsNullOrEmpty(name)) return false;
                foreach (var managed in ManagedHeaders)
                    if (string.Equals(name, managed, StringComparison.OrdinalIgnoreCase)) return true;
                return name.StartsWith("proxy-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("sec-", StringComparison.OrdinalIgnoreCase);
            }

            private static readonly string[] ManagedHeaders =
            {
                "Content-Length", "Connection", "Keep-Alive", "Transfer-Encoding", "Host", "Expect", "Upgrade", "Trailer", "Date", "TE",
            };

            /// <summary>The platform refused a header that is not on the managed list (an <c>Authorization</c> or
            /// <c>Idempotency-Key</c> that silently went missing would be worse than a failed send).</summary>
            private sealed class HeaderRefused : Exception
            {
                public HeaderRefused(string name, Exception inner)
                    : base("UnityWebRequest refused the request header '" + name + "': " + inner.Message, inner)
                {
                }
            }

            private static void SetHeader(UnityWebRequest request, string name, string value)
            {
                if (IsManagedHeader(name)) return;
                try { request.SetRequestHeader(name, value); }
                catch (Exception e) { throw new HeaderRefused(name, e); }
            }
        }
    }
}
