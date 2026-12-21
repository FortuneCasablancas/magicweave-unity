using System;

namespace Magicweave
{
    /// <summary>
    /// The one error every failed call throws. Branch on <see cref="Code"/> or the flags, never on
    /// <see cref="Exception.Message"/>. <see cref="Status"/> is 0 when there was no HTTP response or when
    /// the SDK refused an answer.
    /// </summary>
    public sealed class MagicweaveException : Exception
    {
        public int Status { get; private set; }
        public string Code { get; private set; }
        public string Hint { get; private set; }
        public string DocsUrl { get; private set; }
        public string RequestId { get; private set; }

        /// <summary>Seconds, from a <c>Retry-After</c> header; null when the answer had none.</summary>
        public double? RetryAfter { get; private set; }

        /// <summary>Status 500 or more, code <c>rate_limited</c>, or no HTTP response. Never true for a
        /// session-ended error.</summary>
        public bool IsRetryable { get; private set; }

        /// <summary>Status 401 or code <c>unauthenticated</c> / <c>token_expired</c>.</summary>
        public bool IsAuthFailure { get; private set; }

        /// <summary>Code <c>forbidden</c> or <c>insufficient_scope</c>.</summary>
        public bool IsPermissionFailure { get; private set; }

        /// <summary>The refresh was refused and the session is over; sign in again.</summary>
        public bool IsSessionEnded { get; private set; }

        /// <summary>True when the answer carried no Magicweave error body: a proxy or captive portal.</summary>
        internal bool NoEnvelope { get; private set; }

        public MagicweaveException(int status, string code, string message, string hint = null, string docsUrl = null,
            string requestId = null, double? retryAfter = null)
            : this(status, code, message, hint, docsUrl, requestId, retryAfter, false)
        {
        }

        internal MagicweaveException(int status, string code, string message, string hint, string docsUrl,
            string requestId, double? retryAfter, bool sessionEnded, Exception inner = null, bool forceRetryable = false,
            bool forceNotRetryable = false)
            : base(string.IsNullOrEmpty(message) ? (code ?? "error") : message, inner)
        {
            Status = status;
            Code = code ?? string.Empty;
            Hint = hint;
            DocsUrl = docsUrl;
            RequestId = requestId;
            RetryAfter = retryAfter;
            IsSessionEnded = sessionEnded;
            IsRetryable = !sessionEnded
                && (status >= 500 || Code == ErrorCodes.RateLimited || Code == ErrorCodes.NetworkError);
            if (forceRetryable) IsRetryable = true;
            if (forceNotRetryable) IsRetryable = false;
            IsAuthFailure = status == 401 || Code == ErrorCodes.Unauthenticated || Code == ErrorCodes.TokenExpired;
            IsPermissionFailure = Code == ErrorCodes.Forbidden || Code == ErrorCodes.InsufficientScope;
        }

        /// <summary>True when <see cref="Code"/> equals <paramref name="code"/>. Compare with <see cref="ErrorCodes"/>.</summary>
        public bool Is(string code)
        {
            return string.Equals(Code, code, StringComparison.Ordinal);
        }

        /// <summary>The same failure marked as the end of the session: status, code, message and request
        /// id are kept, <c>IsSessionEnded</c> is true and <c>IsRetryable</c> false.</summary>
        internal MagicweaveException AsSessionEnded()
        {
            return new MagicweaveException(Status, Code, Message, Hint, DocsUrl, RequestId, RetryAfter, true, this);
        }

        /// <summary>The same failure flagged retryable: a refresh answered by something that is not Magicweave
        /// is a failure of the moment although its status is 401.</summary>
        internal MagicweaveException AsRetryable()
        {
            var e = new MagicweaveException(Status, Code, Message, Hint, DocsUrl, RequestId, RetryAfter, false, this, true);
            e.NoEnvelope = NoEnvelope;
            return e;
        }

        internal MagicweaveException MarkNoEnvelope()
        {
            NoEnvelope = true;
            return this;
        }

        /// <summary>No HTTP response: status 0, <c>network_error</c>, retryable unless the transport says the
        /// failure is permanent (<paramref name="retryable"/> false: the host was destroyed, a header was refused).</summary>
        internal static MagicweaveException Network(string message, string hint = null, Exception inner = null, bool retryable = true)
        {
            return new MagicweaveException(0, ErrorCodes.NetworkError, message, hint, null, null, null, false, inner,
                false, !retryable);
        }
    }
}
