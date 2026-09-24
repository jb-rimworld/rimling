using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Mcp
{
    // In-game MCP server (Streamable HTTP, JSON responses only, no SSE) that exposes Rimling's ToolRegistry
    // to local coding CLIs (Claude Code, Codex, Antigravity) and other MCP clients.
    //
    //   Endpoint : http://127.0.0.1:<port>/mcp/  (settings.mcpPort, else the first free port in 47850..47870;
    //              http://localhost:<port>/mcp/ is added too when "localhost" resolves to a loopback address)
    //   Auth     : every request needs "Authorization: Bearer <token>" (32 random bytes hex per game session) → else 401.
    //              Token = external clients; AgentToken = only the CLI sessions Rimling starts itself (its calls are
    //              bound to the Brain's running turn; external calls never are).
    //   POST     : one JSON-RPC 2.0 message or a batch array → application/json; notifications/responses only → 202
    //   GET      : 405 (no SSE stream offered)          DELETE: 200 (session end; sessions are not required)
    //   Limits   : 1 MB request body delivered within 15 s (else the connection is dropped), JSON nesting depth 64
    //              (strict syntax check → -32700), 8 concurrent requests (each on its own background thread)
    //   Threading: the listener and request threads never touch Verse/Unity directly; game work is marshalled
    //              through RimlingMainThread / ToolRegistry.InvokeFromWorker. The main thread never waits on us.
    //
    // Self-test (PORT and TOKEN from Rimling's settings → Advanced; the token is never written to the log):
    //   curl -s -X POST http://127.0.0.1:PORT/mcp/ -H "Authorization: Bearer TOKEN" -H "Content-Type: application/json" \
    //        -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"1"}}}'
    //        → {"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{"listChanged":false}},"serverInfo":{"name":"rimling",...},"instructions":"..."}}
    //   curl -s -i -X POST http://127.0.0.1:PORT/mcp/ -H "Authorization: Bearer TOKEN" -H "Content-Type: application/json" \
    //        -d '{"jsonrpc":"2.0","method":"notifications/initialized"}'                         → HTTP 202, empty body
    //   curl -s -X POST http://127.0.0.1:PORT/mcp/ -H "Authorization: Bearer TOKEN" -H "Content-Type: application/json" \
    //        -d '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'                                 → {"result":{"tools":[{"name":...,"inputSchema":{...}}]}}
    //   curl -s -X POST http://127.0.0.1:PORT/mcp/ -H "Authorization: Bearer TOKEN" -H "Content-Type: application/json" \
    //        -d '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_screen","arguments":{}}}'
    //        → {"result":{"content":[{"type":"text","text":"{\"ok\":true,...}"}],"isError":false}}
    //   curl -s -o /dev/null -w "%{http_code}\n" -X POST http://127.0.0.1:PORT/mcp/ -d '{}'      → 401 (no token)
    //   curl -s -o /dev/null -w "%{http_code}\n" http://127.0.0.1:PORT/mcp/ -H "Authorization: Bearer TOKEN"  → 405
    public sealed class McpServer : IMcpHost
    {
        public const int AutoPortFirst = 47850;
        public const int AutoPortLast = 47870;
        const int MaxConcurrent = 8;
        const int MaxBodyBytes = 1024 * 1024;
        // Absolute time a client gets to deliver the whole request body. Separate from (and much shorter than) the
        // approval wait that may follow, so slow or unfinished bodies cannot pin the request slots.
        const int BodyDeadlineMs = 15000;

        readonly object gate = new object();
        HttpListener listener;
        Thread acceptThread;
        volatile bool running;
        int port;
        int active;
        bool notifiedFailure;

        public bool Running => running;
        public int Port => running ? port : 0;
        public string Url => running ? "http://127.0.0.1:" + port + "/mcp/" : "";
        public string Token => McpAuth.Token;
        public string AgentToken => McpAuth.AgentToken;
        public string LastError { get; private set; }     // English; null when fine

        // How MCP calls are recorded (ActionLog, plan cards). Approval, policy and trust of the Brain's own CLI turns
        // come from its AgentTurn (AgentToken calls only), never from this property.
        public ToolCaller Caller { get => McpToolCalls.Caller; set => McpToolCalls.Caller = value; }

        public void Start()
        {
            string url;
            lock (gate)
            {
                if (running) return;
                int preferred = RimlingMod.Settings?.mcpPort ?? 0;
                if (preferred < 1024 || preferred > 65535) preferred = 0;
                HttpListener bound = null;
                int boundPort = 0;
                foreach (int p in CandidatePorts(preferred))
                {
                    bound = TryBind(p);
                    if (bound != null) { boundPort = p; break; }
                }
                if (bound == null)
                {
                    LastError = preferred > 0
                        ? "Port " + preferred + " and ports " + AutoPortFirst + "-" + AutoPortLast + " are all busy."
                        : "Ports " + AutoPortFirst + "-" + AutoPortLast + " are all busy.";
                    McpLog.Warn("start", "MCP server could not start: " + LastError);
                    NotifyStartFailure();
                    return;
                }
                if (preferred > 0 && boundPort != preferred)
                    RLog.Warn("MCP: configured port " + preferred + " is busy, using " + boundPort + " instead.");
                listener = bound;
                port = boundPort;
                running = true;
                LastError = null;
                notifiedFailure = false;
                acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "Rimling MCP listener" };
                acceptThread.Start(bound);
                url = Url;
            }
            RLog.Msg("MCP server listening on " + url + " (bearer token required; shown in Rimling's settings).");
            McpConnectionFile.Sync(this);
        }

        public void Stop()
        {
            HttpListener l;
            Thread t;
            lock (gate)
            {
                if (!running && listener == null) return;
                running = false;
                l = listener; listener = null;
                t = acceptThread; acceptThread = null;
                port = 0;
            }
            try { l?.Close(); } catch (Exception e) { RLog.Debug("mcp close: " + e.Message); }
            try { if (t != null && t != Thread.CurrentThread) t.Join(500); } catch { }
            McpConnectionFile.Remove();
            // Closing the listener dropped every waiting client, so an open approval card for an MCP call would
            // run an action nobody receives anymore: decline it.
            RimlingMainThread.Enqueue(() =>
            {
                try
                {
                    PlanBroker.EndTrust();
                    var plan = PlanBroker.Current;
                    if (plan != null && plan.Decision == null && plan.Waiter != null) PlanBroker.Resolve(false);
                }
                catch (Exception e) { RLog.Debug("mcp stop: " + e.Message); }
            });
            RLog.Msg("MCP server stopped.");
        }

        static IEnumerable<int> CandidatePorts(int preferred)
        {
            if (preferred > 0) yield return preferred;
            for (int p = AutoPortFirst; p <= AutoPortLast; p++) if (p != preferred) yield return p;
        }

        // 127.0.0.1 always; "localhost" only if it resolves to loopback (Mono binds 0.0.0.0 for unresolvable hosts!).
        static HttpListener TryBind(int p)
        {
            string loop = "http://127.0.0.1:" + p + "/mcp/";
            if (LocalhostIsLoopback())
            {
                var both = NewListener(loop, "http://localhost:" + p + "/mcp/");
                if (both != null) return both;
            }
            return NewListener(loop);
        }

        static HttpListener NewListener(params string[] prefixes)
        {
            HttpListener l = null;
            try
            {
                l = new HttpListener { IgnoreWriteExceptions = true };
                foreach (var pre in prefixes) l.Prefixes.Add(pre);
                l.Start();
                return l;
            }
            catch
            {
                try { l?.Close(); } catch { }
                return null;
            }
        }

        static bool? localhostLoopback;
        static bool LocalhostIsLoopback()
        {
            if (localhostLoopback.HasValue) return localhostLoopback.Value;
            bool ok = false;
            try
            {
#pragma warning disable 618
                var entry = Dns.GetHostByName("localhost");   // the exact lookup Mono's EndPointManager performs
#pragma warning restore 618
                ok = entry != null && entry.AddressList != null && entry.AddressList.Length > 0 && IPAddress.IsLoopback(entry.AddressList[0]);
            }
            catch { ok = false; }
            localhostLoopback = ok;
            return ok;
        }

        void NotifyStartFailure()
        {
            if (notifiedFailure) return;
            notifiedFailure = true;
            var s = RimlingMod.Settings;
            if (s == null || s.billingPath != BillingPath.Cli) return;   // only the CLI path depends on the server
            RimlingMainThread.Enqueue(() =>
            {
                try
                {
                    if (Current.ProgramState == ProgramState.Playing)
                        Messages.Message("Rimling.Mcp.StartFailed".Translate(AutoPortFirst, AutoPortLast).Resolve(), MessageTypeDefOf.RejectInput, false);
                }
                catch (Exception e) { RLog.Debug("mcp notify: " + e.Message); }
            });
        }

        // ---------- listener thread ----------

        void AcceptLoop(object state)
        {
            var l = (HttpListener)state;
            while (running && ReferenceEquals(l, listener))
            {
                HttpListenerContext ctx;
                try { ctx = l.GetContext(); }
                catch (Exception e)
                {
                    if (!running || !l.IsListening) break;
                    McpLog.Warn("accept", "MCP accept failed: " + e.Message);
                    Thread.Sleep(100);
                    continue;
                }
                Dispatch(ctx);
            }
        }

        void Dispatch(HttpListenerContext ctx)
        {
            if (Interlocked.Increment(ref active) > MaxConcurrent)
            {
                Interlocked.Decrement(ref active);
                try
                {
                    ctx.Response.KeepAlive = false;   // never drain a body on the accept thread
                    ctx.Response.AddHeader("Retry-After", "2");
                    WriteJson(ctx.Response, 503, McpRpc.Error(null, McpRpc.InternalError, "Rimling is busy with other requests; retry shortly.").ToJson());
                }
                catch { }
                finally { SafeClose(ctx.Response); }
                return;
            }
            try
            {
                var t = new Thread(() =>
                {
                    try { Handle(ctx); }
                    finally { Interlocked.Decrement(ref active); }
                }) { IsBackground = true, Name = "Rimling MCP request" };
                t.Start();
            }
            catch (Exception e)
            {
                Interlocked.Decrement(ref active);
                McpLog.Warn("spawn", "MCP could not start a request thread: " + e.Message);
                try { ctx.Response.Abort(); } catch { }
            }
        }

        // ---------- request thread ----------

        void Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            bool aborted = false;
            try
            {
                // Until a body has been read completely, answer with "Connection: close": closing a kept-alive
                // connection would first drain the unread body (as slowly as the client likes) on this thread.
                resp.KeepAlive = false;
                if (!OriginAllowed(req.Headers["Origin"]))
                {
                    WriteJson(resp, 403, McpRpc.Error(null, McpRpc.InvalidRequest, "Forbidden origin.").ToJson());
                    return;
                }
                var identity = McpAuth.Identify(req.Headers["Authorization"]);
                if (identity == McpIdentity.None)
                {
                    resp.AddHeader("WWW-Authenticate", "Bearer realm=\"rimling\"");
                    WriteJson(resp, 401, McpRpc.Error(null, -32001, "Unauthorized: send 'Authorization: Bearer <token>' (the token is shown in Rimling's settings).").ToJson());
                    return;
                }
                switch ((req.HttpMethod ?? "").ToUpperInvariant())
                {
                    case "POST":
                        aborted = !HandlePost(req, resp, identity == McpIdentity.Agent);
                        break;
                    case "DELETE":
                        WriteEmpty(resp, 200);
                        break;
                    default:   // GET (no SSE stream), PUT, ...
                        resp.AddHeader("Allow", "POST, DELETE");
                        WriteEmpty(resp, 405);
                        break;
                }
            }
            catch (Exception e)
            {
                McpLog.Warn("request", "MCP request failed: " + e.Message);
                try { WriteJson(resp, 500, McpRpc.Error(null, McpRpc.InternalError, "Internal error.").ToJson()); } catch { }
            }
            finally
            {
                if (aborted) { try { resp.Abort(); } catch { } }   // drop the connection: no draining of the rest of the body
                else SafeClose(resp);
            }
        }

        // Returns false when the connection must be dropped instead of closed normally (body too large or too slow:
        // a normal close would first drain the rest of the body, which could take as long as the client likes).
        bool HandlePost(HttpListenerRequest req, HttpListenerResponse resp, bool agent)
        {
            if (req.ContentLength64 > MaxBodyBytes)
            {
                WriteJson(resp, 413, McpRpc.Error(null, McpRpc.InvalidRequest, "Request body too large (max 1 MB).").ToJson());
                return false;
            }
            string body = ReadBody(req.InputStream, out bool tooLarge, out bool timedOut);
            if (timedOut)
            {
                McpLog.Warn("body-timeout", "MCP request body not received within " + (BodyDeadlineMs / 1000) + " s; connection dropped.");
                return false;
            }
            if (tooLarge)
            {
                WriteJson(resp, 413, McpRpc.Error(null, McpRpc.InvalidRequest, "Request body too large (max 1 MB).").ToJson());
                return false;
            }
            resp.KeepAlive = true;   // body fully read: the connection may be reused
            var outcome = McpRpc.HandleBody(body, agent);
            if (outcome.NewSession) resp.AddHeader("Mcp-Session-Id", McpAuth.NewSessionId());
            if (outcome.Json == null) WriteEmpty(resp, outcome.Status);
            else WriteJson(resp, outcome.Status, outcome.Json);
            return true;
        }

        // Reads the body with an absolute deadline: each read waits at most for the time left, so a client that
        // trickles or stops sending cannot hold this request thread (and its slot) beyond BodyDeadlineMs.
        static string ReadBody(Stream input, out bool tooLarge, out bool timedOut)
        {
            tooLarge = false;
            timedOut = false;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using (var ms = new MemoryStream())
            {
                var buf = new byte[16384];   // per request: a read abandoned on timeout may still write into it later
                while (true)
                {
                    int left = BodyDeadlineMs - (int)clock.ElapsedMilliseconds;
                    if (left <= 0) { timedOut = true; return null; }
                    IAsyncResult ar = input.BeginRead(buf, 0, buf.Length, null, null);
                    if (!ar.IsCompleted && !ar.AsyncWaitHandle.WaitOne(left)) { timedOut = true; return null; }
                    int n = input.EndRead(ar);
                    if (n <= 0) break;
                    if (ms.Length + n > MaxBodyBytes) { tooLarge = true; return null; }
                    ms.Write(buf, 0, n);
                }
                var bytes = ms.ToArray();
                int offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;   // strip UTF-8 BOM
                return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
            }
        }

        // Browsers send Origin; CLI clients do not. Only loopback origins may talk to us (DNS-rebinding guard).
        static bool OriginAllowed(string origin)
        {
            if (string.IsNullOrEmpty(origin)) return true;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var u)) return false;
            string host = u.Host.Trim('[', ']');
            return host == "127.0.0.1" || host == "::1" || host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        }

        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        static void WriteJson(HttpListenerResponse resp, int status, string json)
        {
            var bytes = Utf8NoBom.GetBytes(json ?? "");
            resp.StatusCode = status;
            resp.ContentType = "application/json; charset=utf-8";
            resp.AddHeader("Cache-Control", "no-store");
            resp.ContentLength64 = bytes.Length;
            using (var os = resp.OutputStream) os.Write(bytes, 0, bytes.Length);
        }

        static void WriteEmpty(HttpListenerResponse resp, int status)
        {
            resp.StatusCode = status;
            resp.ContentLength64 = 0;
            try { resp.OutputStream.Close(); } catch { }
        }

        static void SafeClose(HttpListenerResponse resp)
        {
            try { resp.Close(); } catch { }
        }
    }
}
