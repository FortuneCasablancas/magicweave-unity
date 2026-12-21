using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// The one hidden <c>DontDestroyOnLoad</c> MonoBehaviour the SDK needs. <c>MagicweaveClient.Connect</c> creates it
    /// through <see cref="MagicweaveClient.PlatformFactory"/>. It owns the main-thread queue, the clock (<see cref="UnityRuntime"/>)
    /// and the HTTP transport, and every <c>Update</c> runs, in this order:
    /// <list type="number">
    /// <item>drain the queue (finished sends, socket events);</item>
    /// <item>fire the timers that are due;</item>
    /// <item>drain the queue again.</item>
    /// </list>
    /// Completions therefore beat timers: after a gap (a hidden WebGL tab where <c>Update</c> stopped, an Android resume)
    /// a reply that arrived during the gap is delivered before the overdue timeout is looked at, and the timeout itself asks
    /// the transport whether the send finished. <c>OnDestroy</c> fails every pending call with <c>network_error</c>,
    /// status 0, hint "the Magicweave host was destroyed", shuts down every client still tracked, aborts every live socket (after
    /// the 1000 close a client queued) and cancels the timers.
    /// </summary>
    internal sealed class MagicweaveHost : MonoBehaviour
    {
        private static MagicweaveHost _instance;

        private readonly List<Action> _ticks = new List<Action>();
        private readonly List<Action> _tickBuffer = new List<Action>();
        private List<TaskCompletionSource<bool>> _waiters = new List<TaskCompletionSource<bool>>();
        private readonly List<WeakReference<MagicweaveClient>> _clients = new List<WeakReference<MagicweaveClient>>();
#if !UNITY_WEBGL || UNITY_EDITOR
        // Every socket this host's factory built and that is not finished: OnDestroy aborts them (a socket and its receive
        // loop belong to no GameObject, so nothing else would end them).
        private readonly List<ClientWebSocketAdapter> _adapters = new List<ClientWebSocketAdapter>();
#else
        // The same on a WebGL player: every browser socket this host's factory built and that is not finished.
        private readonly List<JsWebSocketAdapter> _jsAdapters = new List<JsWebSocketAdapter>();
#endif
        private bool _initialised;
        private int _callbackThrows;

        /// <summary>Everything the SDK posts to the main thread.</summary>
        public MainThreadQueue Queue { get; private set; }

        public UnityRuntime Runtime { get; private set; }

        /// <summary>Tests swap the clock for one whose seconds they move.</summary>
        internal void UseRuntime(UnityRuntime runtime)
        {
            Runtime = runtime;
        }

        public UnityWebRequestTransport Transport { get; private set; }

        /// <summary>Callbacks that threw inside the queue since this host started.</summary>
        public int CallbackThrows
        {
            get { return _callbackThrows; }
        }

        /// <summary>Frames this host has run (for a test host).</summary>
        public long Frames { get; private set; }

        /// <summary>The live host, or null. Unity's destroyed-object null check applies.</summary>
        public static MagicweaveHost Current
        {
            get { return _instance != null ? _instance : null; }
        }

        /// <summary>The host, created on first use. Main thread only.</summary>
        public static MagicweaveHost Ensure()
        {
            if (_instance != null) return _instance;
            RequirePlaying(Application.isPlaying);
            var go = new GameObject("Magicweave");
            // HideInHierarchy only. DontSave / DontSaveInEditor exempt an object from scene teardown, so on leaving Play Mode
            // OnDestroy would never run (pending calls not failed, the old host still pumping next to the new one).
            // A DontDestroyOnLoad object is never saved into a scene anyway.
            go.hideFlags = HideFlags.HideInHierarchy;
            DontDestroyOnLoad(go);
            return go.AddComponent<MagicweaveHost>(); // Awake sets _instance
        }

        /// <summary>Edit mode has no <c>Update</c> and no <c>DontDestroyOnLoad</c>: a call made there would never finish.</summary>
        internal static void RequirePlaying(bool isPlaying)
        {
            if (isPlaying) return;
            throw new MagicweaveException(0, ErrorCodes.InvalidConfiguration,
                "The Magicweave host needs Play Mode.",
                "Connect from a running game (Play Mode or a player build), not from edit-mode code.");
        }

        /// <summary>One new WebSocket per dial: the native <see cref="ClientWebSocketAdapter"/> on every platform but a
        /// WebGL player, where it is the browser's socket (<see cref="JsWebSocketAdapter"/> over <c>MagicweaveSocket.jslib</c>).
        /// It reads the host's queue and clock when it is called, so a test that swaps the runtime gets the swapped one.</summary>
        internal Func<IWebSocket> Sockets
        {
            get
            {
#if !UNITY_WEBGL || UNITY_EDITOR
                // One log gate and one proxy warning per factory: a redial every 15-25 s must not repeat them.
                var once = new ClientWebSocketAdapter.OnceLog();
                bool proxyChecked = false;
                return () =>
                {
                    if (!proxyChecked)
                    {
                        proxyChecked = true;
                        var warning = MagicweaveSettings.ProxyNotAppliedWarning();
                        if (warning != null) Runtime.Log(warning, null);
                    }
                    var adapter = new ClientWebSocketAdapter(Queue, Runtime, ClientWebSocketAdapter.DefaultCloseTimeoutMs, null, once);
                    _adapters.RemoveAll(a => a.IsDisposed);
                    _adapters.Add(adapter);
                    return adapter;
                };
#else
                return () =>
                {
                    var adapter = new JsWebSocketAdapter(Queue);
                    _jsAdapters.RemoveAll(a => a.IsDisposed);
                    _jsAdapters.Add(adapter);
                    return adapter;
                };
#endif
            }
        }

        /// <summary>What <c>MagicweaveClient.Connect</c> gets when the game passes no transport or clock.</summary>
        internal static MagicweaveClient.Platform PlatformFor()
        {
            var host = Ensure();
            return new MagicweaveClient.Platform
            {
                Transport = host.Transport,
                Runtime = host.Runtime,
                Queue = host.Queue,
                Sockets = host.Sockets,
                Created = host.Track,
            };
        }

        /// <summary>Remembers a client, weakly: a client the game dropped is not kept alive by the host.</summary>
        private void Track(MagicweaveClient client)
        {
            _clients.RemoveAll(w => { MagicweaveClient c; return !w.TryGetTarget(out c); });
            _clients.Add(new WeakReference<MagicweaveClient>(client));
        }

        /// <summary>The app was paused or resumed (Android and iOS focus loss, an editor pause): every live client gets
        /// <c>HandlePause</c>: sockets close 1000 and report <c>reconnecting</c> "paused", heartbeats stop and the
        /// analytics queue flushes; on resume the sockets reconnect at once from the last seq and heartbeat at once.
        /// Not forwarded on WebGL: browsers have no pause hook, and the SDK does nothing on <c>visibilitychange</c>
        ///; Unity does not raise this there.</summary>
        private void OnApplicationPause(bool paused)
        {
#if UNITY_WEBGL && !UNITY_EDITOR
            return;
#else
            if (!_initialised) return;
            foreach (var w in _clients.ToArray())
            {
                MagicweaveClient client;
                if (!w.TryGetTarget(out client)) continue;
                try
                {
                    client.HandlePause(paused);
                }
                catch (Exception e)
                {
                    Runtime.Log("the Magicweave client could not handle pause", e);
                }
            }
#endif
        }

        /// <summary>The app is quitting: every live client flushes its analytics queue (best effort) and then shuts
        /// down (sockets closed, timers cancelled, the mirror stopped). Unity calls this before <c>OnDestroy</c>.</summary>
        private void OnApplicationQuit()
        {
            var live = _clients.ToArray();
            _clients.Clear();
            foreach (var w in live)
            {
                MagicweaveClient client;
                if (!w.TryGetTarget(out client)) continue;
                try
                {
                    client.HandleQuit();
                    client.Shutdown();
                }
                catch (Exception e)
                {
                    Runtime.Log("the Magicweave client could not shut down on quit", e);
                }
            }
        }

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(this); // a second host would split the queue; the first one wins
                return;
            }
            _instance = this;
            Queue = new MainThreadQueue(OnCallbackThrew);
            Runtime = new UnityRuntime();
            Transport = new UnityWebRequestTransport(Queue);
            _initialised = true;
        }

        private void OnCallbackThrew(Exception e)
        {
            _callbackThrows++;
            Runtime.Log("a callback handed to the Magicweave host threw", e);
        }

        /// <summary>Runs on every pump after the timers (a test host's clock may be a virtual tick).</summary>
        public void AddTick(Action tick)
        {
            _ticks.Add(tick);
        }

        public void RemoveTick(Action tick)
        {
            _ticks.Remove(tick);
        }

        /// <summary>Completes at the end of the next <see cref="Pump"/>.</summary>
        public Task NextPump()
        {
            var tcs = new TaskCompletionSource<bool>();
            _waiters.Add(tcs);
            return tcs.Task;
        }

        private void Update()
        {
            Pump();
        }

        /// <summary>One frame of the host, in the order that makes completions beat timers.</summary>
        internal void Pump()
        {
            if (!_initialised) return;
            Frames++;
            Queue.Drain();                      // (1) finished sends, socket events
            Runtime.FireDue();                  // (2) due timers, each once
            if (_ticks.Count > 0)
            {
                _tickBuffer.Clear();
                _tickBuffer.AddRange(_ticks); // a tick may add or remove ticks
                for (int i = 0; i < _tickBuffer.Count; i++) Queue.Run(_tickBuffer[i]);
                _tickBuffer.Clear();
            }
            Queue.Drain();                      // (3) what the timers just caused
            // Test plumbing: allocate nothing on a frame where nobody waits (this runs every frame in every game).
            if (_waiters.Count > 0)
            {
                var waiters = _waiters;
                _waiters = new List<TaskCompletionSource<bool>>();
                foreach (var w in waiters) w.TrySetResult(true);
            }
        }

        private void OnDestroy()
        {
            if (!_initialised) return; // the duplicate that Awake destroyed
            if (_instance == this) _instance = null;
            EndSockets();
            // Fail what is waiting on the network first, then let Sleep timers go so a call waiting out a retry
            // makes its next send, which fails at once; everything else is cancelled.
            Transport.FailAll();
            Runtime.Shutdown();
            foreach (var w in _waiters) w.TrySetResult(true);
            _waiters.Clear();
            _ticks.Clear();
        }

        /// <summary>Destroyed without a quit (Play Mode exit, a scene teardown, a test): every client still tracked shuts down
        /// (its realtime socket gets the close it would get on quit), then every adapter still alive is aborted once its
        /// queued writes are out, so the 1000 still goes first and no socket or receive loop outlives the host. Must run before
        /// <c>Runtime.Shutdown</c>: <c>Shutdown</c> of a client arms timers on the runtime.</summary>
        private void EndSockets()
        {
            var live = _clients.ToArray();
            _clients.Clear();
            foreach (var w in live)
            {
                MagicweaveClient client;
                if (!w.TryGetTarget(out client)) continue;
                try { client.Shutdown(); }
                catch (Exception e) { Runtime.Log("the Magicweave client could not shut down on destroy", e); }
            }
#if !UNITY_WEBGL || UNITY_EDITOR
            var adapters = _adapters.ToArray();
            _adapters.Clear();
            foreach (var a in adapters)
            {
                try { a.AbortAfterWrites(); }
                catch (Exception e) { Runtime.Log("a Magicweave socket could not be aborted on destroy", e); }
            }
#else
            // A browser socket sends at once (no write queue), so the 1000 a client's Shutdown just sent is already out.
            var jsAdapters = _jsAdapters.ToArray();
            _jsAdapters.Clear();
            foreach (var a in jsAdapters)
            {
                try { a.Abort(); }
                catch (Exception e) { Runtime.Log("a Magicweave socket could not be aborted on destroy", e); }
            }
#endif
        }

        /// <summary>Resets every static the SDK owns: the host reference, <c>ShopHelpers.Clock</c> and, on WebGL, the jslib callback registry. Runs at
        /// <c>SubsystemRegistration</c> (Enter Play Mode with domain reload off starts clean) and between tests.</summary>
        internal static void ResetStatics()
        {
            _instance = null;
            ShopHelpers.Clock = null;
            MagicweaveSocketOptions.Reset();
#if UNITY_WEBGL && !UNITY_EDITOR
            JsWebSocketAdapter.ResetRegistry(); // the jslib callback registry
#endif
        }
    }

    internal static class MagicweaveBootstrap
    {
        /// <summary>Resets the SDK's statics and installs the platform. Runs before any scene loads and on every
        /// Enter Play Mode, whether or not the domain reloads.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void Reset()
        {
            MagicweaveHost.ResetStatics();
            MagicweaveClient.PlatformFactory = MagicweaveHost.PlatformFor;
        }
    }
}
