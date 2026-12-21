using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// A signed-in player's handle to Magicweave. <see cref="Connect"/> signs in (or resumes a stored session);
    /// every other call is added in the same partial class and goes through <see cref="Call{T}"/>.
    /// </summary>
    public sealed partial class MagicweaveClient
    {
        /// <summary>What the Unity adapter assembly supplies in the game: the HTTP stack and the clock. Null in
        /// Core; tests pass both through the options instead.</summary>
        internal static Func<Platform> PlatformFactory;

        internal sealed class Platform
        {
            public IHttpTransport Transport;
            public IMwRuntime Runtime;
            /// <summary>Where listeners and socket events are posted; null in tests that drive no host.</summary>
            public MainThreadQueue Queue;
            /// <summary>One new socket per dial; null where the build has no socket adapter.</summary>
            public Func<IWebSocket> Sockets;
            /// <summary>Called once with each client Connect builds, so the host can forward the app's quit to it
            /// (<c>HandleQuit</c>, then <c>Shutdown</c>). The host keeps it weakly; null where there is no host.</summary>
            public Action<MagicweaveClient> Created;
        }

        private readonly MwSession _session;
        private readonly Platform _platform;
        private readonly string _realtimeUrl;
        private readonly SynchronizationContext _context;
        private readonly DialGate _gate = new DialGate();
        private readonly List<RealtimeEngine> _engines = new List<RealtimeEngine>();

        private readonly Analytics _analytics;

        private MagicweaveClient(MwSession session, Platform platform, string realtimeUrl, SynchronizationContext context, Analytics analytics)
        {
            _session = session;
            _analytics = analytics;
            _platform = platform;
            _realtimeUrl = realtimeUrl;
            _context = context;
        }

        /// <summary>The player's id, or null once the session has ended or the player signed out.</summary>
        public string PlayerId
        {
            get { return _session.PlayerId; }
        }

        /// <summary>The PostHog mirror. With no <see cref="MagicweaveOptions.PostHog"/> it does nothing.</summary>
        public Analytics Analytics
        {
            get { return _analytics; }
        }

        internal MwSession Session
        {
            get { return _session; }
        }

        /// <summary>Sends an authed call and reads the body as <typeparamref name="T"/>.</summary>
        internal Task<T> Call<T>(ApiRequest request)
        {
            return _session.Call<T>(request);
        }

        /// <summary>Signs in, or resumes the session in the token store. Options are checked first, before the
        /// store is read or anything is sent; a bad one fails with <c>invalid_configuration</c>.
        /// <para>Not thread-safe; call from the main thread. The client and its token store run on one thread, and
        /// the host must provide a single-threaded <see cref="SynchronizationContext"/> to bring awaits back to it:
        /// Unity's main thread has one; a non-Unity host installs one before <c>Connect</c>. With no
        /// <see cref="SynchronizationContext.Current"/> this fails with <c>invalid_configuration</c>.</para></summary>
        public static async Task<MagicweaveClient> Connect(MagicweaveOptions options)
        {
            if (options == null) throw Invalid("options are required.");
            CheckBase(options.BaseUrl, options.ClientId, options.ClientSecret);
            if (options.SignIn == null || string.IsNullOrWhiteSpace(options.SignIn.Provider))
                throw Invalid("SignIn.Provider is required.");
            Analytics.Validate(options.PostHog); // Before the token store is read and before any send
            // Read once, here: after the awaits below Current is whatever the host's Post left on the resuming thread.
            var context = SynchronizationContext.Current;
            if (context == null)
                throw Invalid("there is no SynchronizationContext on this thread.",
                    "The SDK is single-threaded and needs the host's context to resume awaits on the calling thread. "
                    + "Call Connect from Unity's main thread; outside Unity, install a single-threaded SynchronizationContext first.");

            var platform = Resolve(options.Transport, options.Runtime, options.Queue, options.SocketFactory);
            ShopHelpers.Clock = platform.Runtime; // what WhyNotBuyable reads when no `now` is passed
            var http = new MwTransport(options.BaseUrl, platform.Transport, platform.Runtime);
            var session = new MwSession(http, platform.Runtime, options);
            await session.Start(options.SignIn, options.ClientId, options.ClientSecret);
            var analytics = Analytics.Create(options.PostHog, session, platform.Transport, platform.Runtime);
            var client = new MagicweaveClient(session, platform, options.RealtimeUrl, context, analytics);
            if (platform.Created != null)
            {
                try { platform.Created(client); }
                catch (Exception e) { platform.Runtime.Log("The host could not register the client.", e); }
            }
            await analytics.Start(); // The consent read, if persisted; never throws
            return client;
        }

        /// <summary>The sign-in providers this environment accepts. Never retried.</summary>
        public static async Task<IReadOnlyList<SignInProvider>> SignInProviders(Credentials credentials)
        {
            var http = PreSession(credentials);
            var request = ApiRequest.Create("POST", "/v1/auth/providers");
            request.JsonBody = MwJson.Serialize(SecretBody(credentials));
            request.Retryable = false;
            var answer = await http.Send(request);
            var list = new List<SignInProvider>();
            if (string.IsNullOrWhiteSpace(answer.Body)) return list;
            JObject body;
            try
            {
                body = MwJson.ParseObject(answer.Body);
                var providers = body["providers"] as JArray; // An absent list is empty.
                if (providers != null) list = MwJson.ToModel<List<SignInProvider>>(providers) ?? list;
            }
            catch (Exception e)
            {
                throw new MagicweaveException(0, ErrorCodes.ServerError, "The server's providers answer could not be read.",
                    "The response body was not the JSON this call returns.", null, answer.Header("X-Request-Id"), null, false, e);
            }
            return list;
        }

        /// <summary>Asks for a sign-in code to be emailed. The answer is the same whether or not the address
        /// is known. Never retried.</summary>
        public static async Task RequestSignInCode(Credentials credentials, string email)
        {
            if (string.IsNullOrWhiteSpace(email)) throw Invalid("email is required.");
            var http = PreSession(credentials);
            var request = ApiRequest.Create("POST", "/v1/auth/code");
            var body = SecretBody(credentials);
            body["email"] = email;
            request.JsonBody = MwJson.Serialize(body);
            request.Retryable = false;
            await http.Send(request);
        }

        /// <summary>Local. Drops the held pair and clears the store, sends nothing and does not call
        /// <see cref="MagicweaveOptions.OnSessionEnded"/>. Later calls fail at once with a session-ended error.</summary>
        public Task SignOut()
        {
            return _session.SignOut();
        }

        // ---- helpers ----

        private static JObject SecretBody(Credentials c)
        {
            var o = new JObject();
            o["client_id"] = c.ClientId;
            o["client_secret"] = c.ClientSecret;
            return o;
        }

        private static MwTransport PreSession(Credentials c)
        {
            if (c == null) throw Invalid("credentials are required.");
            CheckBase(c.BaseUrl, c.ClientId, c.ClientSecret);
            var platform = Resolve(c.Transport, c.Runtime);
            return new MwTransport(c.BaseUrl, platform.Transport, platform.Runtime);
        }

        private static void CheckBase(string baseUrl, string clientId, string clientSecret)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) throw Invalid("BaseUrl is required.");
            Uri uri;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                throw Invalid("BaseUrl must be an http or https address.");
            if (string.IsNullOrWhiteSpace(clientId)) throw Invalid("ClientId is required.");
            // Never echoes the secret, or any part of it.
            if (string.IsNullOrWhiteSpace(clientSecret)) throw Invalid("ClientSecret is required.");
        }

        private static Platform Resolve(IHttpTransport transport, IMwRuntime runtime, MainThreadQueue queue = null, Func<IWebSocket> sockets = null)
        {
            // The host's factory is asked only when the caller left out the transport or the clock; a caller that injects
            // both means "no host", and the queue and sockets then come from the caller alone (or stay null).
            Platform p = null;
            if (transport == null || runtime == null)
            {
                var factory = PlatformFactory;
                if (factory == null)
                    throw Invalid("no HTTP transport or clock is available.",
                        "The Unity adapter (assembly Magicweave) supplies them; make sure it is part of the build.");
                p = factory();
            }
            return new Platform
            {
                Transport = transport ?? p.Transport,
                Runtime = runtime ?? p.Runtime,
                Queue = queue ?? (p == null ? null : p.Queue),
                Sockets = sockets ?? (p == null ? null : p.Sockets),
                Created = p == null ? null : p.Created,
            };
        }

        private static MagicweaveException Invalid(string message, string hint = null)
        {
            return new MagicweaveException(0, ErrorCodes.InvalidConfiguration, message, hint ?? "Fix the options passed to Connect.");
        }
    }
}
