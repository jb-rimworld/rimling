using System;
using System.Collections.Generic;
using System.Threading;

namespace Rimling.Core
{
    // Worker threads (HTTP, processes, MCP listener) marshal game/Unity work onto the main thread here.
    // Drained every frame by RimlingRuntime.Update (works in main menu and while paused).
    public static class RimlingMainThread
    {
        static readonly Queue<Action> queue = new Queue<Action>();
        static readonly object gate = new object();
        static int mainThreadId = -1;

        public static void CaptureMainThread() { mainThreadId = Thread.CurrentThread.ManagedThreadId; }
        public static bool IsMainThread => Thread.CurrentThread.ManagedThreadId == mainThreadId;

        public static void Enqueue(Action a)
        {
            if (a == null) return;
            lock (gate) queue.Enqueue(a);
        }

        // Blocking call from a WORKER thread: runs f on the main thread and waits for the result.
        // If already on the main thread, runs inline. Throws TimeoutException on timeout.
        public static T Run<T>(Func<T> f, int timeoutMs = 30000)
        {
            if (IsMainThread) return f();
            T result = default(T);
            Exception error = null;
            var state = new RunState();
            var done = new ManualResetEventSlim(false);   // not disposed on timeout: the queued action may still Set() it
            Enqueue(() =>
            {
                lock (state) { if (state.Abandoned) return; state.Started = true; }   // caller gave up: never run stale work
                try { result = f(); }
                catch (Exception e) { error = e; }
                finally { try { done.Set(); } catch { } }
            });
            if (!done.Wait(timeoutMs))
            {
                bool started;
                lock (state) { started = state.Started; if (!started) state.Abandoned = true; }
                if (!started) throw new TimeoutException("main thread did not respond within " + timeoutMs + " ms");
                done.Wait();   // already running on the main thread: wait for it to finish instead of racing it
            }
            if (error != null) throw new Exception(error.Message, error);
            return result;
        }

        sealed class RunState { public bool Abandoned; public bool Started; }

        public static void Drain(int maxItems = 200)
        {
            for (int i = 0; i < maxItems; i++)
            {
                Action a;
                lock (gate)
                {
                    if (queue.Count == 0) return;
                    a = queue.Dequeue();
                }
                try { a(); }
                catch (Exception e) { RLog.Exception("main-thread action", e); }
            }
        }
    }
}
