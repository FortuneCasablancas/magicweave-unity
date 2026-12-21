using System;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// The player's session: the held token pair, the store, the one shared refresh and the end of
    /// the session. Every authed call goes through <see cref="Send"/>, which wraps <see cref="MwTransport.Send"/>:
    /// the transport asks it for the token before every send, retries included (it refreshes 60 s early), and
    /// on an auth failure it refreshes once and resends once. All of it runs on the one thread of the host's
    /// <see cref="System.Threading.SynchronizationContext"/> (Unity's main thread): transports complete from
    /// callbacks on it and awaits resume on it, so nothing here locks.
    /// </summary>
    internal sealed class MwSession
    {
        /// <summary>A token is refreshed when it is within this long of expiring.</summary>
        public const long RefreshEarlyMs = 60000;

        private readonly MwTransport _http;
        private readonly IMwRuntime _runtime;
        private readonly ITokenStore _store;
        private readonly Action<MagicweaveException> _onSessionEnded;
        private readonly Action<Exception> _onStoreError;

        private StoredSession _current;
        private Task<StoredSession> _refresh;
        private bool _ended;
        /// <summary>Set when Load failed and the store did not mark the entry corrupt. From then on this client never
        /// calls Save or Clear.</summary>
        private bool _storeReadOnly;
        private bool _signedOut;
        private bool _handlerCalled;
        private MagicweaveException _endedError;

        public MwSession(MwTransport http, IMwRuntime runtime, MagicweaveOptions options)
        {
            _http = http;
            _runtime = runtime;
            _store = options.TokenStore ?? new MemoryTokenStore();
            _onSessionEnded = options.OnSessionEnded;
            _onStoreError = options.OnStoreError;
        }

        public string PlayerId
        {
            get { return _current == null ? null : _current.PlayerId; }
        }

        /// <summary>The environment the session belongs to, or null while it is not known (a session stored by an
        /// older SDK gets it on its next refresh) or once the session has ended.</summary>
        public string EnvironmentId
        {
            get { return _current == null ? null : _current.EnvironmentId; }
        }

        /// <summary>A copy of the held session, or null once it has ended.</summary>
        public StoredSession Snapshot()
        {
            return _current == null ? null : _current.Clone();
        }

        // ---- connect ----

        /// <summary>Resumes the stored session if there is one, otherwise signs in and saves. The
        /// credentials are used for that one exchange and are not kept: nothing after it can reach the secret.</summary>
        public async Task Start(SignIn signIn, string clientId, string clientSecret)
        {
            StoredSession stored = null;
            try
            {
                var load = _store.Load();
                if (load != null) stored = await load;
            }
            catch (Exception e)
            {
                // A store that cannot be read is an empty one, so the player signs in. Unless the store says the entry
                // is corrupt (it exists and can never be read), the entry stays as it is: nothing is written to this store
                // again for the life of this client, so the next launch can resume it.
                ReportStoreError(e);
                var tse = e as TokenStoreException;
                if (tse == null || !tse.IsCorrupt) _storeReadOnly = true;
            }

            if (stored != null && !string.IsNullOrEmpty(stored.AccessToken))
            {
                // The stored pair wins, whatever sign_in says. It is refreshed before the first send if due.
                _current = stored.Clone();
                return;
            }

            var request = ApiRequest.Create("POST", "/v1/auth/token");
            var body = new JObject();
            body["client_id"] = clientId;
            body["client_secret"] = clientSecret;
            body["provider"] = signIn.Provider;
            if (signIn.Credential != null) body["credential"] = signIn.Credential;
            if (signIn.Identifier != null) body["identifier"] = signIn.Identifier;
            request.JsonBody = MwJson.Serialize(body);
            request.Retryable = false; // The game decides whether to try again.

            var answer = await _http.Send(request);
            _current = FromToken(ReadToken(answer), null);
            await SaveCurrent(_current);
        }

        // ---- authed sends ----

        /// <summary>Sends an authed call and returns its 2xx answer.</summary>
        public async Task<HttpAnswer> Send(ApiRequest request)
        {
            bool resent = false;
            string sent = null; // the token of the latest send; null while it is being asked for or when that failed
            // The transport awaits this before every send, so a retry after a sleep carries a current token.
            request.Authorize = async () =>
            {
                sent = null;
                // After a 401 the refreshed token is used as it is: it is not re-checked against the clock, so a
                // token that expires at once cannot cause a second refresh for the same call.
                string token = resent ? Held().AccessToken : await FreshToken();
                sent = token;
                return token;
            };
            for (;;)
            {
                try
                {
                    return await _http.Send(request);
                }
                // `sent != null`: the error came from a send, not from the token hook. A refresh that failed
                // or a session that ended reaches the caller as it is and is not refreshed for again.
                catch (MagicweaveException e) when (sent != null && e.IsAuthFailure && !resent && request.Sends < MwTransport.MaxSends)
                {
                    // One refresh and one resend, and the resend is one of the 3 sends the call may
                    // use. A call whose 3 sends are spent throws what it got.
                    resent = true;
                    await ReauthenticateAfter401(sent);
                }
            }
        }

        /// <summary>Sends an authed call and reads the body as <typeparamref name="T"/> (default for 204).</summary>
        public async Task<T> Call<T>(ApiRequest request)
        {
            return MwTransport.Read<T>(await Send(request));
        }

        private StoredSession Held()
        {
            if (_ended || _current == null) throw EndedError();
            return _current;
        }

        private async Task<string> FreshToken()
        {
            var held = Held();
            if (_runtime.Now() >= held.ExpiresAt - RefreshEarlyMs)
            {
                var refreshed = await Refresh();
                return refreshed.AccessToken;
            }
            return held.AccessToken;
        }

        private async Task ReauthenticateAfter401(string rejectedToken)
        {
            var held = Held();
            // Another caller already replaced the token this call was refused with: use theirs, rotate nothing.
            if (held.AccessToken != rejectedToken) return;
            await Refresh();
        }

        // ---- refresh ----

        /// <summary>The one refresh in flight: callers that arrive while it runs wait for it and use its
        /// result. It is forgotten when it settles, so a later caller starts a new one.</summary>
        private Task<StoredSession> Refresh()
        {
            if (_refresh != null) return _refresh;
            var done = new TaskCompletionSource<StoredSession>();
            _refresh = done.Task;
            RunRefresh(done); // may settle (and clear _refresh) before it returns, so hand back the task itself
            return done.Task;
        }

        private async void RunRefresh(TaskCompletionSource<StoredSession> done)
        {
            StoredSession result = null;
            Exception failure = null;
            try
            {
                result = await DoRefresh();
            }
            catch (Exception e)
            {
                failure = e;
            }
            _refresh = null;
            if (failure != null) done.TrySetException(failure);
            else done.TrySetResult(result);
        }

        private async Task<StoredSession> DoRefresh()
        {
            var held = Held();
            if (string.IsNullOrEmpty(held.RefreshToken))
            {
                // Nothing to refresh with.
                await EndSession(new MagicweaveException(401, ErrorCodes.TokenExpired,
                    "The session has no refresh token.", "Sign in again."));
            }

            var request = ApiRequest.Create("POST", "/v1/auth/refresh"); // No client secret, no bearer.
            var body = new JObject();
            body["refresh_token"] = held.RefreshToken;
            request.JsonBody = MwJson.Serialize(body);
            request.RetryBareUnauthorized = true; // A 401 from a proxy is a failure of the moment.

            HttpAnswer answer;
            try
            {
                answer = await _http.Send(request);
            }
            catch (MagicweaveException e)
            {
                if (_ended) throw EndedError();
                if (IsRefusal(e)) await EndSession(e); // The only thing that ends a session.
                // Keep the pair and the store; the call that needed the refresh fails with this error.
                throw e.Status == 401 && e.NoEnvelope ? e.AsRetryable() : e;
            }

            if (_ended) throw EndedError(); // SignOut came first; a late answer must not bring the session back.
            // A 2xx the SDK cannot use throws here with the pair kept (not retryable).
            var fresh = FromToken(ReadToken(answer), _current);
            _current = fresh;
            await SaveCurrent(fresh);
            if (_ended)
            {
                // SignOut (or the end of the session) came while the save was running: the store may have taken the
                // pair after SignOut cleared it, so clear it again. The pair is not handed to the waiting calls.
                await ClearStore();
                throw EndedError();
            }
            return fresh;
        }

        private static bool IsRefusal(MagicweaveException e)
        {
            return e.Status == 401 && !e.NoEnvelope
                && (e.Code == ErrorCodes.InvalidCredentials || e.Code == ErrorCodes.TokenExpired
                    || e.Code == ErrorCodes.Unauthenticated);
        }

        // ---- the end of the session ----

        /// <summary>Drop the pair, clear the store and wait for it, tell the game once, then fail
        /// the waiting calls. Always throws.</summary>
        private async Task EndSession(MagicweaveException cause)
        {
            var ended = cause.AsSessionEnded();
            _ended = true;
            _endedError = ended;
            _current = null;
            await ClearStore();
            if (!_handlerCalled)
            {
                _handlerCalled = true;
                // A player the game signed out while the store was clearing is not told the session ended.
                if (_onSessionEnded != null && !_signedOut)
                {
                    try { _onSessionEnded(ended); }
                    catch (Exception e)
                    {
                        // The game's handler must not break the SDK; the SDK's log hears of it.
                        SafeLog("The OnSessionEnded handler threw.", e);
                    }
                }
            }
            throw ended;
        }

        /// <summary>Local only. Drops the pair, clears the store, sends nothing, tells nobody.</summary>
        public async Task SignOut()
        {
            _ended = true;
            _signedOut = true;
            if (_endedError == null)
            {
                _endedError = new MagicweaveException(401, ErrorCodes.TokenExpired, "The player signed out.",
                    "Call Connect to sign in again.", null, null, null, true);
            }
            _current = null;
            await ClearStore();
        }

        private MagicweaveException EndedError()
        {
            return _endedError ?? new MagicweaveException(401, ErrorCodes.TokenExpired, "The session has ended.",
                "Call Connect to sign in again.", null, null, null, true);
        }

        // ---- token and store plumbing ----

        private static TokenResponse ReadToken(HttpAnswer answer)
        {
            TokenResponse token = null;
            try
            {
                token = MwJson.Deserialize<TokenResponse>(answer.Body);
            }
            catch (Exception e)
            {
                throw Unusable(answer, e);
            }
            if (token == null || string.IsNullOrEmpty(token.AccessToken)) throw Unusable(answer, null);
            return token;
        }

        private static MagicweaveException Unusable(HttpAnswer answer, Exception inner)
        {
            return new MagicweaveException(0, ErrorCodes.ServerError, "The server's token answer could not be used.",
                "The response had no access_token.", null, answer.Header("X-Request-Id"), null, false, inner);
        }

        /// <summary>The value of <c>expires_at</c> is the clock at receipt plus expires_in x 1000; a refresh answer without
        /// environment_id keeps the stored one. A refresh answer without refresh_token does not keep the old one
        /// (as the TS SDK): the server rotates the token. The
        /// session then holds no refresh token and ends the next time it is due.</summary>
        private StoredSession FromToken(TokenResponse t, StoredSession previous)
        {
            long seconds = t.ExpiresIn < 0 ? 0 : Math.Min(t.ExpiresIn, 100L * 365 * 24 * 3600);
            return new StoredSession
            {
                AccessToken = t.AccessToken,
                RefreshToken = string.IsNullOrEmpty(t.RefreshToken) ? null : t.RefreshToken,
                ExpiresAt = _runtime.Now() + seconds * 1000,
                // Keeping the player_id when an answer omits it is not in the TS SDK; the player cannot change
                // across a refresh, so it only spares callers a null PlayerId.
                PlayerId = string.IsNullOrEmpty(t.PlayerId) && previous != null ? previous.PlayerId : t.PlayerId,
                EnvironmentId = string.IsNullOrEmpty(t.EnvironmentId) && previous != null ? previous.EnvironmentId : t.EnvironmentId,
            };
        }

        /// <summary>Saves the held pair before the call that caused it continues. A store that fails is
        /// reported and the pair stays in memory; the next refresh saves again.</summary>
        private async Task SaveCurrent(StoredSession session)
        {
            if (_storeReadOnly) return; // A load failure not marked corrupt protects the entry the store could not read.
            try
            {
                var save = _store.Save(session.Clone());
                if (save != null) await save;
            }
            catch (Exception e)
            {
                ReportStoreError(e);
            }
        }

        private async Task ClearStore()
        {
            if (_storeReadOnly) return; // The entry stays for the next launch.
            try
            {
                var clear = _store.Clear();
                if (clear != null) await clear;
            }
            catch (Exception e)
            {
                ReportStoreError(e); // The session is over in memory regardless.
            }
        }

        private void ReportStoreError(Exception e)
        {
            if (_onStoreError == null)
            {
                SafeLog("The token store failed; the session carries on in memory.", e);
                return;
            }
            try { _onStoreError(e); }
            catch (Exception handler)
            {
                // A throwing handler must not turn a store fault into a failed call; the SDK's log hears of it.
                SafeLog("The OnStoreError handler threw.", handler);
            }
        }

        /// <summary>The SDK's log must never replace the error a call is about to throw (a throwing sink would).</summary>
        private void SafeLog(string message, Exception error)
        {
            try { _runtime.Log(message, error); }
            catch (Exception) { /* the log is best effort */ }
        }
    }
}
