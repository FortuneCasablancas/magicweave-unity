using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>One HTTP send, fully built. Immutable: a retry sends the same object, so the body bytes and
    /// the <c>Idempotency-Key</c> are the same on every send.</summary>
    internal sealed class HttpRequestSpec
    {
        public string Method { get; private set; }
        public string Url { get; private set; }

        /// <summary>Header names as written (<c>x-mw-sdk</c>, <c>Authorization</c>, ...); look-ups ignore case.</summary>
        public IReadOnlyDictionary<string, string> Headers { get; private set; }

        /// <summary>The body bytes, or null when the operation has no body. Never mutate.</summary>
        public byte[] Body { get; private set; }

        public HttpRequestSpec(string method, string url, IReadOnlyDictionary<string, string> headers, byte[] body)
        {
            Method = method;
            Url = url;
            Headers = headers;
            Body = body;
        }

        public string Header(string name)
        {
            string value;
            return Headers.TryGetValue(name, out value) ? value : null;
        }

        /// <summary>The same send with only the <c>Authorization</c> header replaced: same method, URL, body bytes
        /// and every other header (<c>Idempotency-Key</c> included).</summary>
        internal HttpRequestSpec WithBearer(string token)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in Headers) headers[pair.Key] = pair.Value;
            headers["Authorization"] = "Bearer " + token;
            return new HttpRequestSpec(Method, Url, headers, Body);
        }
    }

    /// <summary>What came back. Status 0 means no HTTP response (<see cref="NetworkFailure"/> says why).</summary>
    internal sealed class HttpAnswer
    {
        public int Status { get; private set; }

        /// <summary>Response headers; names compare ignoring case.</summary>
        public IReadOnlyDictionary<string, string> Headers { get; private set; }

        /// <summary>The body as UTF-8 text; empty when there was none.</summary>
        public string Body { get; private set; }

        /// <summary>Non-null when there was no HTTP response (refused, reset, DNS, TLS, aborted, timeout).</summary>
        public string NetworkFailure { get; private set; }

        /// <summary>The hint for the <c>network_error</c> this answer becomes; null means the default
        /// ("This is retryable."). The host sets it when the failure is not a network fault (host destroyed).</summary>
        public string NetworkHint { get; private set; }

        /// <summary>False when the failure is permanent and a resend cannot help (the host was destroyed, a header was
        /// refused): the <c>network_error</c> it becomes has <c>IsRetryable</c> false and the SDK does not resend.</summary>
        public bool NetworkRetryable { get; private set; }

        public HttpAnswer(int status, string body, IReadOnlyDictionary<string, string> headers = null)
        {
            Status = status;
            Body = body ?? string.Empty;
            Headers = headers ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            NetworkRetryable = true;
        }

        public static HttpAnswer Failed(string reason, string hint = null, bool retryable = true)
        {
            var a = new HttpAnswer(0, null);
            a.NetworkFailure = string.IsNullOrEmpty(reason) ? "no response" : reason;
            a.NetworkHint = hint;
            a.NetworkRetryable = retryable;
            return a;
        }

        public string Header(string name)
        {
            string value;
            return Headers.TryGetValue(name, out value) ? value : null;
        }
    }

    /// <summary>A send in progress. The transport completes <see cref="Answer"/> from a main-thread callback
    /// (UnityWebRequest's <c>completed</c>, the jslib callback), never from a thread-pool thread.
    /// Handle contract: IsDone true means the answer is final; Abort may complete Answer synchronously, later, or never.
    /// So the SDK never waits on <see cref="Answer"/> alone: its 15 s timer reads <see cref="IsDone"/> and, when
    /// true, takes the answer with <see cref="TryGetAnswer"/>.</summary>
    internal interface IHttpSend
    {
        /// <summary>Completes with the answer (or with <see cref="HttpAnswer.Failed"/>). May fault; the
        /// transport layer turns a fault, or a null answer, into <c>network_error</c>.</summary>
        Task<HttpAnswer> Answer { get; }

        /// <summary>True once the last byte arrived or the send failed, even if <see cref="Answer"/> has not
        /// been delivered yet. IsDone true means the answer is final. The timeout asks this first.</summary>
        bool IsDone { get; }

        /// <summary>The final answer, read straight from the finished request without waiting for
        /// <see cref="Answer"/> to be delivered. Returns false when there is none (not done, or the request
        /// was lost); the caller then treats the send as timed out.</summary>
        bool TryGetAnswer(out HttpAnswer answer);

        /// <summary>Gives up on a send still open. Safe after it finished. May complete <see cref="Answer"/>
        /// synchronously, later, or never.</summary>
        void Abort();
    }

    /// <summary>The engine's HTTP stack. <c>UnityWebRequestTransport</c> in the game, a fake in tests,
    /// an <c>HttpClient</c> one outside Unity. Leaves its own timeout off: the clock seam owns it.</summary>
    internal interface IHttpTransport
    {
        IHttpSend Send(HttpRequestSpec spec);
    }
}
