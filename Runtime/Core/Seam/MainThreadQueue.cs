using System;
using System.Collections.Generic;

namespace Magicweave
{
    /// <summary>
    /// Every callback the SDK hands the game is posted here and run by the host on the main thread:
    /// finished sends, socket events from worker threads, listeners. <see cref="Post"/> is the one member
    /// that may be called from any thread; <see cref="Drain"/> is called by the host's <c>Update</c> only.
    /// A callback that throws never stops the ones behind it and never breaks the SDK.
    /// </summary>
    internal sealed class MainThreadQueue
    {
        private readonly object _gate = new object();
        private readonly Queue<Action> _items = new Queue<Action>();
        private readonly Action<Exception> _onError;

        /// <param name="onError">Told about a callback that threw (the SDK log); may be null. It is itself
        /// guarded: a throwing handler is ignored.</param>
        public MainThreadQueue(Action<Exception> onError = null)
        {
            _onError = onError;
        }

        /// <summary>Callbacks posted and not yet run. A test host reads it.</summary>
        public int Count
        {
            get { lock (_gate) return _items.Count; }
        }

        public void Post(Action fn)
        {
            if (fn == null) throw new ArgumentNullException("fn");
            lock (_gate) _items.Enqueue(fn);
        }

        /// <summary>Runs the callbacks that were queued when the call began, in order, and returns how many ran.
        /// A callback posted while draining waits for the next drain, so one that re-posts itself cannot
        /// keep a frame forever.</summary>
        public int Drain()
        {
            int n;
            lock (_gate) n = _items.Count;
            for (int i = 0; i < n; i++)
            {
                Action fn;
                lock (_gate)
                {
                    if (_items.Count == 0) return i;
                    fn = _items.Dequeue();
                }
                Run(fn);
            }
            return n;
        }

        /// <summary>Runs <paramref name="fn"/> now, guarded like a queued callback. Used to call a list of
        /// listeners one by one so a throwing listener does not stop the others.</summary>
        public void Run(Action fn)
        {
            try
            {
                fn();
            }
            catch (Exception e)
            {
                Report(e);
            }
        }

        private void Report(Exception e)
        {
            if (_onError == null) return;
            try
            {
                _onError(e);
            }
            catch (Exception)
            {
                // A broken error handler must not break the host loop.
            }
        }
    }
}
