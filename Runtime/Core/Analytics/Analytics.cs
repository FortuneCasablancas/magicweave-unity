using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>
    /// The PostHog mirror: four economy actions copied to the studio's own PostHog over its
    /// HTTP batch API, once the player consented. Memory only: the queue, the once-keys and the consent state live
    /// as long as the client and nothing is written to disk. Nothing here ever throws to the game or logs the key.
    /// <para>The object keeps no reference to the <see cref="MagicweaveClient"/> that owns it (it holds the session,
    /// the clock and the transport, none of which point back), so a pending timer or an in-flight batch cannot keep
    /// a client the game dropped alive.</para>
    /// </summary>
    public sealed class Analytics
    {
        internal const string DefaultHost = "https://us.i.posthog.com";
        internal const string ConsentPurpose = "analytics";
        internal const int FlushAt = 20;
        internal const int MaxQueue = 1000;
        internal const int MaxBatch = 100;
        /// <summary>10 s since the oldest unsent event; a <c>timeout</c> on the clock seam, never a sleep.</summary>
        internal const long FlushIntervalMs = 10000;

        internal const string OptIn = "$opt_in";
        internal const string EventReported = "magicweave_event_reported";
        internal const string WheelSpun = "magicweave_wheel_spun";
        internal const string BoxOpened = "magicweave_box_opened";
        internal const string PurchaseCompleted = "magicweave_purchase_completed";

        private readonly bool _configured;
        private readonly string _key;
        private readonly bool _persist;
        private readonly bool _optionConsent;
        private readonly MwSession _session;
        private readonly IMwRuntime _runtime;
        private readonly MwTransport _posthog;

        private readonly List<JObject> _queue = new List<JObject>();
        private readonly HashSet<string> _once = new HashSet<string>(StringComparer.Ordinal);

        private bool _consented;
        private bool _closed;

        // The send loop: one at a time. A withdrawal bumps the generation; a loop that sees it change stops.
        private int _generation;
        private Task _sending;
        private Action _cancelTimer;

        // The consent write: one PUT in flight; afterwards only the latest decision, and only if it differs from
        // what the server is known to hold. A failed write forgets what is stored, so a later change is always written.
        private bool? _stored;
        private bool? _wanted;
        private Task _writing;

        /// <summary>No analytics: <see cref="SetConsent"/> does nothing and <see cref="Consented"/> stays false.</summary>
        internal Analytics()
        {
        }

        private Analytics(PostHogOptions options, string host, MwSession session, IHttpTransport http, IMwRuntime runtime)
        {
            _configured = true;
            _key = options.Key;
            _persist = options.Persist;
            _optionConsent = options.Consent;
            _session = session;
            _runtime = runtime;
            _posthog = new MwTransport(host, http, runtime);
        }

        /// <summary>Checked before any send and before the token store is read. Returns the normalised host
        /// (null for no analytics). Neither the key nor the host is echoed in the error.</summary>
        internal static string Validate(PostHogOptions options)
        {
            if (options == null) return null;
            if (string.IsNullOrEmpty(options.Key))
                throw Bad("posthog.key is required when posthog is set.", "Use the public project key (phc_...) from the PostHog project settings, or leave PostHog unset.");
            if (!options.Key.StartsWith("phc_", StringComparison.Ordinal))
                throw Bad("posthog.key must start with \"phc_\".", "Use the public project key (phc_...) from the PostHog project settings. A personal API key must never go in a game build.");
            var host = string.IsNullOrEmpty(options.Host) ? DefaultHost : options.Host;
            Uri uri;
            bool ok = Uri.TryCreate(host, UriKind.Absolute, out uri)
                && (uri.Scheme == "https" || (uri.Scheme == "http" && (uri.Host == "127.0.0.1" || uri.Host == "localhost")));
            // A query, fragment or userinfo would make "<host>/batch/" a different address, so every batch would drop.
            if (ok && (uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0 || host.Contains("?") || host.Contains("#"))) ok = false;
            if (!ok)
                throw Bad("posthog.host must be an https:// address.",
                    "Use https://us.i.posthog.com or https://eu.i.posthog.com. Plain http is accepted only for 127.0.0.1 and localhost, for tests.");
            return host.TrimEnd('/');
        }

        private static MagicweaveException Bad(string message, string hint)
        {
            return new MagicweaveException(0, ErrorCodes.InvalidConfiguration, message, hint);
        }

        internal static Analytics Create(PostHogOptions options, MwSession session, IHttpTransport http, IMwRuntime runtime)
        {
            var host = Validate(options);
            if (host == null) return new Analytics();
            return new Analytics(options, host, session, http, runtime);
        }

        /// <summary>Whether the player has consented and the mirror is sending.</summary>
        public bool Consented
        {
            get { return _consented; }
        }

        /// <summary>Records the player's decision. Granting enqueues the <c>$opt_in</c> and resumes mirroring; withdrawing
        /// stops at once and discards what is unsent, including a batch that is mid-retry. With <c>Persist</c> the
        /// decision is also written to <c>/v1/me/consent/analytics</c>, fire and forget. A repeated decision
        /// that does not change the state does nothing, with one exception: an explicit <c>SetConsent(false)</c> with
        /// <c>Persist</c> still goes to the write path, so a refusal is recorded on the server even when the mirror was never
        /// on (the write is skipped only when the last write already stored <c>false</c>). Without PostHog configured this
        /// does nothing.</summary>
        public void SetConsent(bool granted)
        {
            if (!_configured || _closed) return;
            try { Apply(granted, true); }
            catch (Exception e) { Fault("SetConsent", e); }
        }

        /// <summary>Sends everything queued and returns once nothing is queued, in flight or being written (the consent
        /// PUT included). Never throws; a batch that cannot be delivered is dropped.</summary>
        public async Task Flush()
        {
            if (!_configured) return;
            try
            {
                while (true)
                {
                    var sending = _sending;
                    if (sending != null) { await sending; continue; }
                    if (_consented && _queue.Count > 0)
                    {
                        int before = _queue.Count;
                        int generation = _generation;
                        StartPump(true);
                        // A pump that sent nothing and left the queue as it was cannot make progress: do not spin.
                        if (_sending != null || _queue.Count < before || generation != _generation) continue;
                    }
                    // Events first, then the consent write: a slow PUT must not hold the batch back.
                    var writing = _writing;
                    if (writing != null) { await writing; continue; }
                    return;
                }
            }
            catch (Exception e)
            {
                Fault("Flush", e);
            }
        }

        // ---- the client's side ----

        /// <summary>At connect: the stored decision wins over the option and is applied without being written
        /// back; with nothing stored (or the read failed) the option applies, and a grant is a new decision and is
        /// written. Never throws.</summary>
        internal async Task Start()
        {
            if (!_configured || _closed) return;
            try
            {
                bool? stored = null;
                if (_persist)
                {
                    try
                    {
                        var answer = await _session.Send(ApiRequest.Create("GET", "/v1/me/consent"));
                        foreach (var c in Wire.ReadList<Consent>(answer, "consents"))
                            if (c != null && c.Purpose == ConsentPurpose) stored = c.Granted;
                    }
                    catch (Exception)
                    {
                        stored = null; // A failed read falls back to the option
                    }
                    _stored = stored;
                }
                if (_closed) return;
                Apply(stored ?? _optionConsent);
            }
            catch (Exception e)
            {
                Fault("Start", e);
            }
        }

        /// <summary>A mirrored action: dropped unless consented; a once-key sends it at most once per event name
        /// and key for the life of the client, withdrawals included.</summary>
        internal void Mirror(string name, string onceKey, JObject properties)
        {
            if (!_configured || _closed) return;
            try
            {
                if (!_consented) return; // Dropped for good, not queued, and not recorded as sent
                if (onceKey != null && !_once.Add(name + ":" + onceKey)) return;
                Enqueue(name, properties);
            }
            catch (Exception e)
            {
                Fault("Mirror", e);
            }
        }

        /// <summary>The app is paused, backgrounded or quitting. Best effort, never awaited.</summary>
        internal void FlushInBackground()
        {
            if (!_configured || _closed) return;
            var ignored = Flush();
        }

        /// <summary>The client's teardown (Godot <c>_shutdown</c>): stops mirroring, cancels the flush timer, drops the
        /// queue and stops a batch that is mid-retry. Nothing is sent afterwards; <c>SetConsent</c> and the mirror do
        /// nothing. Call <c>FlushInBackground</c> first if the queue should still go out. Never throws.</summary>
        internal void Close()
        {
            if (!_configured || _closed) return;
            _closed = true;
            try
            {
                _generation++;
                _queue.Clear();
                CancelTimer();
            }
            catch (Exception e)
            {
                Fault("Close", e);
            }
        }

        // ---- consent ----

        /// <summary><paramref name="explicitly"/> is a call to <see cref="SetConsent"/>: an explicit "no" is written
        /// even when the state already is "no" (an explicit first false is recorded; a failed withdrawal can be
        /// retried). <c>WriteConsent</c> skips it when the server is known to hold false or a write is in flight.
        /// <see cref="Start"/> never passes it: connecting must not write a false the player did not just choose.</summary>
        private void Apply(bool granted, bool explicitly = false)
        {
            if (granted == _consented)
            {
                if (explicitly && !granted && _persist) WriteConsent(false);
                return;
            }
            _consented = granted;
            if (granted)
            {
                Enqueue(OptIn, new JObject());
            }
            else
            {
                _generation++; // a batch in flight stops at its next check
                _queue.Clear();
                CancelTimer();
            }
            if (_persist) WriteConsent(granted);
        }

        private void WriteConsent(bool want)
        {
            _wanted = want;
            if (_writing != null) return; // the loop in flight picks up the latest decision
            if (_stored == want) return;
            var done = new TaskCompletionSource<bool>();
            _writing = done.Task;
            var ignored = RunWrites(done);
        }

        private async Task RunWrites(TaskCompletionSource<bool> done)
        {
            try
            {
                while (_wanted.HasValue && _wanted != _stored)
                {
                    bool value = _wanted.Value;
                    try
                    {
                        var request = ApiRequest.Create("PUT", "/v1/me/consent/{0}", ConsentPurpose);
                        var body = new JObject();
                        body["granted"] = value;
                        request.JsonBody = MwJson.Serialize(body);
                        await _session.Send(request);
                        _stored = value;
                    }
                    catch (Exception)
                    {
                        // Swallowed: the in-memory decision applies. What the server holds is now unknown, so a
                        // later change is always written; a newer decision made meanwhile still goes out.
                        _stored = null;
                        if (_wanted == value) break;
                    }
                }
            }
            finally
            {
                _writing = null;
                done.TrySetResult(true);
            }
        }

        // ---- the queue and the send loop ----

        private void Enqueue(string name, JObject properties)
        {
            var player = _session.PlayerId;
            if (player == null) return; // no distinct id: nothing to attribute the event to
            var props = new JObject();
            props["distinct_id"] = player;
            var environment = _session.EnvironmentId;
            if (!string.IsNullOrEmpty(environment)) props["magicweave_environment"] = environment;
            props["$lib"] = SdkInfo.Name;
            props["$lib_version"] = SdkInfo.Version;
            foreach (var kv in properties) if (props[kv.Key] == null) props[kv.Key] = kv.Value;
            var ev = new JObject();
            ev["event"] = name;
            ev["uuid"] = Guid.NewGuid().ToString();
            ev["timestamp"] = Iso(_runtime.Now());
            ev["properties"] = props;
            _queue.Add(ev);
            if (_queue.Count > MaxQueue) _queue.RemoveRange(0, _queue.Count - MaxQueue);
            if (_queue.Count >= FlushAt) StartPump(false);
            else ArmTimer();
        }

        internal static string Iso(long ms)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'", CultureInfo.InvariantCulture);
        }

        private void ArmTimer()
        {
            if (_cancelTimer != null || _queue.Count == 0) return;
            _cancelTimer = _runtime.SetTimeout(() =>
            {
                _cancelTimer = null;
                try { StartPump(false); }
                catch (Exception e) { Fault("timer", e); }
            }, FlushIntervalMs, TimerKind.Timeout);
        }

        private void CancelTimer()
        {
            var cancel = _cancelTimer;
            _cancelTimer = null;
            if (cancel != null) cancel();
        }

        private void StartPump(bool all)
        {
            if (_sending != null || !_consented || _queue.Count == 0) return;
            CancelTimer();
            var done = new TaskCompletionSource<bool>();
            _sending = done.Task;
            var ignored = Pump(_generation, all, done);
        }

        private async Task Pump(int generation, bool all, TaskCompletionSource<bool> done)
        {
            try
            {
                bool first = true;
                // The first batch always goes; the rest only while a flush wants everything or a full batch is waiting.
                while (generation == _generation && _queue.Count > 0 && (first || all || _queue.Count >= FlushAt))
                {
                    first = false;
                    int n = Math.Min(MaxBatch, _queue.Count);
                    var batch = _queue.GetRange(0, n);
                    _queue.RemoveRange(0, n);
                    await SendBatch(batch, generation);
                }
            }
            catch (Exception e)
            {
                Fault("send", e);
            }
            finally
            {
                _sending = null;
                try
                {
                    // Events that arrived during the send: a full batch goes at once, a part-batch waits for its 10 s.
                    if (_consented && _queue.Count > 0)
                    {
                        if (_queue.Count >= FlushAt) StartPump(false);
                        else ArmTimer();
                    }
                }
                catch (Exception e)
                {
                    Fault("send", e);
                }
                done.TrySetResult(true);
            }
        }

        /// <summary>One batch (3 sends, full jitter) with a 15 s limit. The body is built once, so every
        /// send carries the same event uuids. A 4xx other than 429, a spent retry budget, a Retry-After over 30 s and a
        /// withdrawal all drop the batch; the failure goes nowhere.</summary>
        private async Task SendBatch(List<JObject> batch, int generation)
        {
            var body = new JObject();
            body["api_key"] = _key;
            body["batch"] = new JArray(batch);
            var request = ApiRequest.Create("POST", "/batch/");
            request.JsonBody = MwJson.Serialize(body);
            request.External = true;
            request.Cancelled = () => generation != _generation;
            try
            {
                await _posthog.Send(request);
            }
            catch (Exception)
            {
                // Dropped. Nothing is thrown to the game and nothing is logged: an error here could carry the key's host.
            }
        }

        private void Fault(string where, Exception e)
        {
            try { _runtime.Log("The analytics mirror failed in " + where + ".", e); }
            catch (Exception) { /* the log sink must not matter */ }
        }
    }
}
