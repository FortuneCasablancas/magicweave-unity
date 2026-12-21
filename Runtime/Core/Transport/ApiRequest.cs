using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>One call's request, before the base URL and the SDK header are applied.</summary>
    internal sealed class ApiRequest
    {
        public string Method { get; private set; }

        /// <summary>The operation path with every segment already percent-encoded: <c>/v1/rooms/a%20b/state</c>.</summary>
        public string Path { get; private set; }

        /// <summary>Query pairs in order; a list parameter is the same name repeated.</summary>
        public List<KeyValuePair<string, string>> Query { get; private set; }

        /// <summary>The JSON body text, or null for an operation with no body.</summary>
        public string JsonBody { get; set; }

        /// <summary>The access token for an authed send; null for the pre-session calls.</summary>
        public string BearerToken { get; set; }

        /// <summary>Asked for the access token before every send of this call, the retries included ("before
        /// every authed send"). The session sets it; the transport awaits it and sets only the <c>Authorization</c>
        /// header, so a token refreshed while the call slept is the one the next send carries. A failure it throws
        /// propagates and nothing is sent. Null for the pre-session calls.</summary>
        internal Func<Task<string>> Authorize { get; set; }

        /// <summary>Sent as <c>Idempotency-Key</c> (<c>startSession</c>); the same on every send.</summary>
        public string IdempotencyKey { get; set; }

        /// <summary>False for <c>adIntent</c>, <c>createDocument</c> and the sign-in calls: sent once.</summary>
        public bool Retryable { get; set; }

        /// <summary>When true, a 401 that carries no Magicweave error body (a proxy page) is retried like a
        /// 503. Set only on the refresh call; for every other call a bare 401 is a plain auth failure.</summary>
        public bool RetryBareUnauthorized { get; set; }

        /// <summary>True for a call to a host that is not Magicweave (the PostHog batch): none of our
        /// headers go with it, so no <c>x-mw-sdk</c>, no <c>Authorization</c> (a bearer is only ever set by the session)
        /// and no <c>Idempotency-Key</c>. The body's own content type is all it carries.</summary>
        public bool External { get; set; }

        /// <summary>Asked before every send, the first included, and again after each wait: when it answers true the
        /// call stops and the transport throws <see cref="OperationCanceledException"/> without sending. The analytics
        /// mirror uses it so a withdrawal ends a batch that is sleeping between retries.</summary>
        public Func<bool> Cancelled { get; set; }

        /// <summary>Sends made for this call so far, counted by <see cref="MwTransport"/>. The session reads it
        /// so the resend after a refresh counts toward the 3 sends.</summary>
        public int Sends { get; internal set; }

        private ApiRequest(string method, string path)
        {
            Method = method;
            Path = path;
            Query = new List<KeyValuePair<string, string>>();
            Retryable = true;
        }

        /// <summary>A request for a path template: <c>"/v1/rooms/{0}/state"</c> with each argument escaped as
        /// one segment (a space is <c>%20</c>, a <c>/</c> inside a value is <c>%2F</c>).</summary>
        public static ApiRequest Create(string method, string pathTemplate, params string[] segments)
        {
            var escaped = new object[segments.Length];
            for (int i = 0; i < segments.Length; i++)
            {
                if (segments[i] == null) throw new ArgumentNullException("segments");
                escaped[i] = PercentEncode(segments[i]);
            }
            return new ApiRequest(method, string.Format(CultureInfo.InvariantCulture, pathTemplate, escaped));
        }

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        /// <summary>RFC 3986 percent-encoding of one path segment or query value: UTF-8 bytes, everything but
        /// the unreserved set (ALPHA DIGIT <c>-</c> <c>.</c> <c>_</c> <c>~</c>) as uppercase <c>%XX</c>. Our own,
        /// because <c>Uri.EscapeDataString</c> leaves <c>!*'()</c> alone on Unity's Mono/IL2CPP and escapes them
        /// on .NET Core.</summary>
        internal static string PercentEncode(string value)
        {
            const string hex = "0123456789ABCDEF";
            var bytes = Utf8.GetBytes(value);
            var sb = new StringBuilder(bytes.Length + 8);
            foreach (byte b in bytes)
            {
                bool unreserved = (b >= (byte)'A' && b <= (byte)'Z') || (b >= (byte)'a' && b <= (byte)'z')
                    || (b >= (byte)'0' && b <= (byte)'9') || b == (byte)'-' || b == (byte)'.' || b == (byte)'_' || b == (byte)'~';
                if (unreserved) sb.Append((char)b);
                else sb.Append('%').Append(hex[b >> 4]).Append(hex[b & 15]);
            }
            return sb.ToString();
        }

        /// <summary>Adds <c>name=value</c>; a null value is left off, never sent empty.</summary>
        public ApiRequest With(string name, string value)
        {
            if (value != null) Query.Add(new KeyValuePair<string, string>(name, value));
            return this;
        }

        /// <summary>Adds a whole-number parameter as <c>10</c>, never <c>10.0</c>; null is left off.</summary>
        public ApiRequest With(string name, long? value)
        {
            if (value.HasValue) Query.Add(new KeyValuePair<string, string>(name, value.Value.ToString(CultureInfo.InvariantCulture)));
            return this;
        }

        /// <summary>Builds the one <see cref="HttpRequestSpec"/> every send of this call uses.</summary>
        internal HttpRequestSpec Build(string baseUrl)
        {
            var url = new StringBuilder(baseUrl.TrimEnd('/')).Append(Path);
            for (int i = 0; i < Query.Count; i++)
            {
                url.Append(i == 0 ? '?' : '&')
                   .Append(PercentEncode(Query[i].Key)).Append('=').Append(PercentEncode(Query[i].Value));
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!External) headers["x-mw-sdk"] = SdkInfo.Header;
            if (BearerToken != null && !External) headers["Authorization"] = "Bearer " + BearerToken;
            if (IdempotencyKey != null && !External) headers["Idempotency-Key"] = IdempotencyKey;
            byte[] body = null;
            if (JsonBody != null)
            {
                headers["Content-Type"] = "application/json";
                body = new UTF8Encoding(false).GetBytes(JsonBody);
            }
            return new HttpRequestSpec(Method, url.ToString(), headers, body);
        }
    }
}
