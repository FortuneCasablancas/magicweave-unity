using System;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>Turns a non-2xx answer into a <see cref="MagicweaveException"/> and reads
    /// <c>Retry-After</c>.</summary>
    internal static class ErrorParser
    {
        /// <summary>The error for a failed answer. <paramref name="nowMs"/> converts an HTTP-date Retry-After.</summary>
        public static MagicweaveException FromAnswer(HttpAnswer answer, long nowMs)
        {
            if (answer.Status == 0)
                return MagicweaveException.Network(
                    "No response from the server: " + (answer.NetworkFailure ?? "no response"),
                    answer.NetworkHint ?? "This is retryable.", null, answer.NetworkRetryable);

            double? retryAfter = ParseRetryAfter(answer.Header("Retry-After"), nowMs);
            string requestId = answer.Header("X-Request-Id");

            var envelope = TryEnvelope(answer.Body);
            if (envelope != null)
            {
                return new MagicweaveException(answer.Status, envelope.Code, envelope.Message, envelope.Hint,
                    envelope.DocsUrl, envelope.RequestId ?? requestId, retryAfter);
            }

            // Not our body (a proxy page, a captive portal, nothing at all).
            string code = answer.Status >= 500 ? ErrorCodes.ServerError : ErrorCodes.BadRequest;
            return new MagicweaveException(answer.Status, code,
                "The server answered HTTP " + answer.Status.ToString(CultureInfo.InvariantCulture) + " with no Magicweave error body.",
                "The response carried no error envelope; a proxy, captive portal or outage may be answering instead of Magicweave.",
                null, requestId, retryAfter).MarkNoEnvelope();
        }

        private sealed class Envelope
        {
            public string Code, Message, Hint, DocsUrl, RequestId;
        }

        private static Envelope TryEnvelope(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            JToken token;
            try
            {
                token = MwJson.Parse(body);
            }
            catch (Exception)
            {
                return null;
            }
            var obj = token as JObject;
            var err = obj == null ? null : obj["error"] as JObject;
            if (err == null) return null;
            // Like the TS SDK: an envelope needs code AND message, both strings.
            var code = Str(err["code"]);
            var message = Str(err["message"]);
            if (code == null || message == null) return null;
            return new Envelope
            {
                Code = code,
                Message = message,
                Hint = Str(err["hint"]),
                DocsUrl = Str(err["docs_url"]),
                RequestId = Str(err["request_id"]),
            };
        }

        private static string Str(JToken t)
        {
            return t != null && t.Type == JTokenType.String ? (string)t : null;
        }

        private static readonly string[] HttpDateFormats =
        {
            "r",                          // IMF-fixdate: Sun, 06 Nov 1994 08:49:37 GMT
            "dddd, dd-MMM-yy HH:mm:ss 'GMT'",   // RFC 850: Sunday, 06-Nov-94 08:49:37 GMT
            "ddd MMM d HH:mm:ss yyyy",    // asctime: Sun Nov 6 08:49:37 1994
            "ddd MMM  d HH:mm:ss yyyy",   // asctime with the day padded by a space: Sun Nov  6 08:49:37 1994
        };

        /// <summary>Seconds from <c>Retry-After</c>, as the TS SDK reads it: delta-seconds are digits only
        /// (<c>2</c>; <c>1.5</c>, <c>.5</c>, <c>-4</c> are unreadable); a value with a letter in it is tried as an
        /// HTTP date (IMF-fixdate, RFC 850, asctime) and gives the seconds until then, at least 0. Anything else
        /// is null (the caller falls back to jitter). Nothing is ever filled in from the system clock.</summary>
        public static double? ParseRetryAfter(string value, long nowMs)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim();
            bool digits = true, letter = false;
            foreach (char c in value)
            {
                if (c < '0' || c > '9') digits = false;
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) letter = true;
            }
            if (digits)
            {
                double seconds;
                return double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
                    && !double.IsInfinity(seconds) ? seconds : (double?)null;
            }
            if (!letter) return null;
            DateTimeOffset date;
            if (DateTimeOffset.TryParseExact(value, HttpDateFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date))
            {
                double ms = date.ToUnixTimeMilliseconds() - nowMs;
                return ms <= 0 ? 0 : ms / 1000.0;
            }
            return null;
        }
    }
}
