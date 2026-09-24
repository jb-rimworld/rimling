using System.Collections.Generic;
using System.Threading;
using Rimling.Core;

namespace Rimling.Cli
{
    // Thread-safe FIFO of parsed protocol events between the stdout reader thread and the turn thread.
    public sealed class CliQueue
    {
        readonly Queue<JsonValue> items = new Queue<JsonValue>();
        readonly object gate = new object();
        bool closed;

        public bool Closed { get { lock (gate) return closed; } }

        public void Push(JsonValue v)
        {
            if (v == null) return;
            lock (gate)
            {
                if (closed) return;
                items.Enqueue(v);
                Monitor.PulseAll(gate);
            }
        }

        public void Close()
        {
            lock (gate) { closed = true; Monitor.PulseAll(gate); }
        }

        public void Clear()
        {
            lock (gate) items.Clear();
        }

        // Returns the next event, or null on timeout. eof = queue closed and empty (process gone).
        public JsonValue Take(int timeoutMs, out bool eof)
        {
            lock (gate)
            {
                if (items.Count == 0 && !closed) Monitor.Wait(gate, timeoutMs);
                if (items.Count > 0) { eof = false; return items.Dequeue(); }
                eof = closed;
                return null;
            }
        }
    }
}
