using System;
using System.Collections.Generic;
using UnityEngine;

namespace Magicweave
{
    /// <summary>
    /// The game's clock seam: the wall clock, the timers and <c>System.Random</c> live
    /// here and nowhere else. Timers sit in a min-heap ordered by due time, ties by creation, against
    /// <c>Time.realtimeSinceStartupAsDouble</c>. They fire from <see cref="FireDue"/>, which
    /// <see cref="MagicweaveHost"/> calls once per <c>Update</c>, after the main-thread queue is drained.
    /// <list type="bullet">
    /// <item>A timer armed while timers fire waits for the next <c>FireDue</c>, however short its delay.</item>
    /// <item>Cancel is safe before, during and after firing; a timer cancelled by an earlier callback of the same
    /// <c>FireDue</c> does not fire.</item>
    /// <item>After a gap (a hidden WebGL tab, an Android resume) every overdue timer fires once, in due order.
    /// A heartbeat that re-arms does so from now, never from its old due time.</item>
    /// <item>A throwing callback is logged and never stops the others.</item>
    /// </list>
    /// After <see cref="Shutdown"/> (the host was destroyed) a <c>Sleep</c> timer fires at once, so a call waiting out a
    /// retry goes on to its next send, which fails; every other timer is dropped.
    /// </summary>
    internal sealed class UnityRuntime : IMwRuntime
    {
        private sealed class Timer
        {
            public double Due;
            public long Seq;
            public Action Fn;
            public TimerKind Kind;
            public bool Cancelled, Fired;
        }

        private readonly Func<double> _seconds;
        private readonly System.Random _random = new System.Random();
        private readonly List<Timer> _heap = new List<Timer>();
        private readonly List<Timer> _batch = new List<Timer>(); // reused: FireDue runs every frame and must not allocate
        private long _seq;
        private bool _dead;
        private bool _firing;

        /// <summary>The game's clock: engine real time, which keeps counting while the game is paused.</summary>
        public UnityRuntime() : this(() => Time.realtimeSinceStartupAsDouble)
        {
        }

        /// <summary>Tests pass their own seconds source to make due times exact.</summary>
        internal UnityRuntime(Func<double> seconds)
        {
            _seconds = seconds;
        }

        public long Now()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public double Random()
        {
            return _random.NextDouble();
        }

        public void Log(string message, Exception error)
        {
            try
            {
                Debug.LogWarning("[Magicweave] " + message + (error == null ? "" : " (" + error.GetType().Name + ": " + error.Message + ")"));
            }
            catch (Exception)
            {
                // The log must never throw.
            }
        }

        /// <summary>Timers armed and not yet fired or cancelled.</summary>
        public int Pending
        {
            get
            {
                int n = 0;
                foreach (var t in _heap) if (!t.Cancelled && !t.Fired) n++;
                return n;
            }
        }

        /// <summary>Timers in the heap that still hold their callback (a cancelled one lets go of it at once).</summary>
        internal int HeldCallbacks
        {
            get
            {
                int n = 0;
                foreach (var t in _heap) if (t.Fn != null) n++;
                return n;
            }
        }

        public Action SetTimeout(Action fn, long ms, TimerKind kind)
        {
            if (fn == null) throw new ArgumentNullException("fn");
            if (_dead)
            {
                if (kind == TimerKind.Sleep) RunGuarded(fn);
                return Nothing;
            }
            var t = new Timer { Due = _seconds() + Math.Max(0, ms) / 1000.0, Seq = ++_seq, Fn = fn, Kind = kind };
            Push(t);
            return () =>
            {
                t.Cancelled = true;
                t.Fn = null; // a cancelled timer stays in the heap until it is due; do not keep its closure (send, answer body) alive
            };
        }

        private static void Nothing()
        {
        }

        /// <summary>Fires every timer that is due now, in due order (ties by creation). A timer armed by one of these
        /// callbacks is not in the batch (the batch is taken before any callback runs), so it waits for the next call.
        /// Returns how many fired. Allocates nothing when no timer is due.</summary>
        public int FireDue()
        {
            if (_heap.Count == 0 || _firing) return 0; // a callback calling FireDue again must not reuse the batch under it
            double now = _seconds();
            _batch.Clear();
            while (_heap.Count > 0)
            {
                var top = _heap[0];
                if (top.Cancelled || top.Fired) { Pop(); continue; }
                if (top.Due > now) break;
                Pop();
                _batch.Add(top);
            }
            if (_batch.Count == 0) return 0;
            _firing = true;
            int fired = 0;
            for (int i = 0; i < _batch.Count; i++)
            {
                var t = _batch[i];
                if (t.Cancelled || t.Fired) continue; // an earlier callback of this batch cancelled it
                t.Fired = true;
                fired++;
                var fn = t.Fn;
                t.Fn = null;
                RunGuarded(fn);
            }
            _batch.Clear();
            _firing = false;
            return fired;
        }

        /// <summary>The host was destroyed: pending <c>Sleep</c> timers fire now (their calls fail on the next send),
        /// everything else is cancelled, and the heap is emptied.</summary>
        public void Shutdown()
        {
            if (_dead) return;
            _dead = true;
            var sleeping = new List<Timer>(_heap);
            _heap.Clear();
            sleeping.Sort(Before);
            foreach (var t in sleeping)
            {
                if (t.Cancelled || t.Fired) continue;
                // Only a Sleep is something a call is waiting on. Limits (their sends were failed already) and
                // heartbeats (their owner is gone with the host) are dropped.
                if (t.Kind != TimerKind.Sleep) { t.Cancelled = true; continue; }
                t.Fired = true;
                RunGuarded(t.Fn);
            }
        }

        private void RunGuarded(Action fn)
        {
            try
            {
                fn();
            }
            catch (Exception e)
            {
                Log("a timer callback threw", e);
            }
        }

        // ---- the heap: ordered by (Due, Seq) ----

        private static int Compare(Timer a, Timer b)
        {
            int c = a.Due.CompareTo(b.Due);
            return c != 0 ? c : a.Seq.CompareTo(b.Seq);
        }

        private static int Before(Timer a, Timer b)
        {
            return Compare(a, b);
        }

        private void Push(Timer t)
        {
            _heap.Add(t);
            int i = _heap.Count - 1;
            while (i > 0)
            {
                int parent = (i - 1) / 2;
                if (Compare(_heap[i], _heap[parent]) >= 0) break;
                Swap(i, parent);
                i = parent;
            }
        }

        private void Pop()
        {
            int last = _heap.Count - 1;
            _heap[0] = _heap[last];
            _heap.RemoveAt(last);
            int i = 0;
            while (true)
            {
                int l = 2 * i + 1, r = l + 1, m = i;
                if (l < _heap.Count && Compare(_heap[l], _heap[m]) < 0) m = l;
                if (r < _heap.Count && Compare(_heap[r], _heap[m]) < 0) m = r;
                if (m == i) break;
                Swap(i, m);
                i = m;
            }
        }

        private void Swap(int a, int b)
        {
            var t = _heap[a];
            _heap[a] = _heap[b];
            _heap[b] = t;
        }
    }
}
