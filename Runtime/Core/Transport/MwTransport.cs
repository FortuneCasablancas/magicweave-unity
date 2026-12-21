using System;
using System.Threading.Tasks;

namespace Magicweave
{
    /// <summary>
    /// The send loop every call goes through. It owns no thread and no
    /// timer of its own: waits and limits are timers on the clock seam, completions come from the
    /// transport's main-thread callbacks.
    /// </summary>
    internal sealed class MwTransport
    {
        /// <summary>A call is sent at most 3 times in total.</summary>
        public const int MaxSends = 3;

        /// <summary>Every send is abandoned after 15 s.</summary>
        public const long SendTimeoutMs = 15000;

        /// <summary>A Retry-After above this is thrown at once, not waited.</summary>
        public const double MaxRetryAfterSeconds = 30;

        private const double JitterBaseMs = 250;

        private readonly string _baseUrl;
        private readonly IHttpTransport _http;
        private readonly IMwRuntime _runtime;

        public MwTransport(string baseUrl, IHttpTransport http, IMwRuntime runtime)
        {
            if (string.IsNullOrEmpty(baseUrl)) throw new ArgumentException("baseUrl is required", "baseUrl");
            _baseUrl = baseUrl;
            _http = http ?? throw new ArgumentNullException("http");
            _runtime = runtime ?? throw new ArgumentNullException("runtime");
        }

        /// <summary>Sends the call, retrying as documented, and returns the 2xx answer.</summary>
        /// <exception cref="MagicweaveException">The last error, once the call is out of sends or the error is not retryable.</exception>
        public async Task<HttpAnswer> Send(ApiRequest request)
        {
            // Built once: every send of this call carries the same body bytes and Idempotency-Key.
            var built = request.Build(_baseUrl);
            // A call that already used a send (the one a refresh answered 401 to) continues the count:
            // allows 3 sends in total, the resend after a refresh included.
            for (int attempt = request.Sends + 1; ; attempt++)
            {
                if (request.Cancelled != null && request.Cancelled()) throw new OperationCanceledException();
                var spec = built;
                if (request.Authorize != null)
                {
                    // The token is asked for before every send, so one that was refreshed (or went due) while
                    // this call slept is the one that goes out. A failure here leaves the call unsent.
                    string token = await request.Authorize();
                    spec = built.WithBearer(token);
                }
                request.Sends = attempt;
                var answer = await SendOnce(spec);
                if (request.Cancelled != null && request.Cancelled()) throw new OperationCanceledException();
                if (answer.Status >= 200 && answer.Status < 300) return answer;

                var error = ErrorParser.FromAnswer(answer, _runtime.Now());
                if (!request.Retryable || !IsRetried(error, request) || attempt >= MaxSends) throw error;

                double wait;
                if (error.RetryAfter.HasValue)
                {
                    // Exactly what the server said, or fail now when that is too long to freeze a game for.
                    if (error.RetryAfter.Value > MaxRetryAfterSeconds) throw error;
                    wait = Math.Round(error.RetryAfter.Value * 1000.0, MidpointRounding.AwayFromZero);
                }
                else
                {
                    // Full jitter, random() * 250 * 2^(n-1) with n the send that just failed.
                    wait = Math.Round(_runtime.Random() * JitterBaseMs * Math.Pow(2, attempt - 1), MidpointRounding.AwayFromZero);
                }
                await Sleep((long)wait);
            }
        }

        /// <summary>Sends the call and reads the body as <typeparamref name="T"/>; an empty body (204) is the default.</summary>
        public async Task<T> Call<T>(ApiRequest request)
        {
            return Read<T>(await Send(request));
        }

        /// <summary>Reads a 2xx body as <typeparamref name="T"/>; an empty body (204) is the default.</summary>
        internal static T Read<T>(HttpAnswer answer)
        {
            if (string.IsNullOrWhiteSpace(answer.Body)) return default(T);
            try
            {
                return MwJson.Deserialize<T>(answer.Body);
            }
            catch (Exception e)
            {
                // The SDK refused the answer: status 0, never retried (a resend would get the same body).
                throw new MagicweaveException(0, ErrorCodes.ServerError,
                    "The server's answer could not be read as " + typeof(T).Name + ".",
                    "The response body was not the JSON this call returns.", null,
                    answer.Header("X-Request-Id"), null, false, e);
            }
        }

        // Retry a server fault, a rate limit or a missing answer; never a 409 and never another 4xx.
        private static bool IsRetried(MagicweaveException error, ApiRequest request)
        {
            if (error.Status == 409) return false;
            // A host that is not Magicweave (PostHog) has no Magicweave envelope, so its 429 is not "rate_limited" by code.
            return error.IsRetryable || (request.RetryBareUnauthorized && error.Status == 401 && error.NoEnvelope)
                || (request.External && error.Status == 429);
        }

        private Task Sleep(long ms)
        {
            var done = new TaskCompletionSource<bool>();
            _runtime.SetTimeout(() => done.TrySetResult(true), ms, TimerKind.Sleep);
            return done.Task;
        }

        private const string NoAnswer = "the transport returned no answer";

        private static HttpAnswer TimedOut()
        {
            return HttpAnswer.Failed("timed out after " + (SendTimeoutMs / 1000) + " s");
        }

        /// <summary>One send with the 15 s limit. When the timer fires it asks the transport whether the
        /// send already finished (IsDone true means the answer is final): if so it pulls the answer itself with
        /// <see cref="IHttpSend.TryGetAnswer"/>, so a reply that arrived during a gap is never reported as a
        /// timeout and the call never waits on a completion that may not come. A finished send with no answer
        /// to pull counts as a timeout. A send still open gets its outcome set to the timeout first and is
        /// aborted after, so an Abort that completes <c>Answer</c> synchronously cannot win with "aborted".</summary>
        private async Task<HttpAnswer> SendOnce(HttpRequestSpec spec)
        {
            IHttpSend send;
            try
            {
                send = _http.Send(spec);
                if (send == null) return HttpAnswer.Failed(NoAnswer);
            }
            catch (Exception e)
            {
                return HttpAnswer.Failed(e.Message);
            }

            var outcome = new TaskCompletionSource<HttpAnswer>();
            Action cancel = _runtime.SetTimeout(() =>
            {
                bool done;
                try { done = send.IsDone; } catch (Exception) { done = false; }
                if (done)
                {
                    HttpAnswer pulled = null;
                    bool ok;
                    try { ok = send.TryGetAnswer(out pulled); } catch (Exception) { ok = false; }
                    outcome.TrySetResult(ok && pulled != null ? pulled : TimedOut());
                    return;
                }
                outcome.TrySetResult(TimedOut());
                try { send.Abort(); } catch (Exception) { /* already gone */ }
            }, SendTimeoutMs, TimerKind.Timeout);

            Relay(send, outcome);
            var result = await outcome.Task;
            cancel();
            return result ?? HttpAnswer.Failed(NoAnswer);
        }

        private static async void Relay(IHttpSend send, TaskCompletionSource<HttpAnswer> outcome)
        {
            try
            {
                var task = send.Answer;
                outcome.TrySetResult(task == null ? HttpAnswer.Failed(NoAnswer) : (await task) ?? HttpAnswer.Failed(NoAnswer));
            }
            catch (Exception e)
            {
                outcome.TrySetResult(HttpAnswer.Failed(e.Message));
            }
        }
    }
}
