using System;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Core;
using UnityEngine;

namespace Rimling.Llm
{
    // "Connect with OpenRouter" button: OAuth PKCE (S256) with a localhost callback. The browser login
    // creates a key for the player's own OpenRouter account; Rimling never sees their password.
    public sealed class OpenRouterAuth : IOpenRouterAuth
    {
        const int PortFirst = 47880, PortLast = 47899;
        const int WaitMs = 5 * 60 * 1000;
        const string VerifierChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
        const string NonceChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

        readonly object gate = new object();
        volatile bool inProgress;
        CancellationTokenSource cts;
        HttpListener listener;

        public bool InProgress => inProgress;
        volatile string pendingAuthUrl;
        public string PendingAuthUrl => inProgress ? pendingAuthUrl : null;

        public void StartConnect(Action<bool, string> onDone)
        {
            lock (gate)
            {
                if (inProgress) { Post(onDone, false, LlmText.Get("Rimling.Llm.Auth.AlreadyRunning")); return; }
                inProgress = true;
                cts = new CancellationTokenSource();
            }
            // Page texts are read here (main thread) so the worker never touches the language database.
            var page = new PageTexts
            {
                OkTitle = Both("Rimling.Llm.Auth.PageOkTitle"),
                OkBody = Both("Rimling.Llm.Auth.PageOkBody"),
                FailTitle = Both("Rimling.Llm.Auth.PageFailTitle"),
                FailBody = Both("Rimling.Llm.Auth.PageFailBody"),
            };
            var token = cts.Token;
            var t = new Thread(() => Run(onDone, page, token)) { IsBackground = true, Name = "Rimling OpenRouter login" };
            t.Start();
        }

        public void Cancel()
        {
            lock (gate)
            {
                try { cts?.Cancel(); } catch { }
                try { listener?.Stop(); } catch { }
            }
        }

        sealed class PageTexts { public string[] OkTitle, OkBody, FailTitle, FailBody; }

        // Active language first, plus English when the game runs in another language.
        static string[] Both(string key)
        {
            string active = LlmText.Get(key);
            string en = LlmText.GetDefaultLanguage(key);
            return string.IsNullOrEmpty(en) || en == active ? new[] { active } : new[] { active, en };
        }

        void Run(Action<bool, string> onDone, PageTexts page, CancellationToken token)
        {
            bool success = false;
            string result = null;
            try
            {
                string verifier = NewRandom(64, VerifierChars);
                string challenge = Base64Url(Sha256(Encoding.ASCII.GetBytes(verifier)));
                // Secret path segment: only the login page's redirect knows it, so another program or web page on this
                // computer cannot hand Rimling its own code (or break the login) by guessing the port.
                string nonce = NewRandom(32, NonceChars);
                var l = Bind(nonce, out int port, out string host);
                if (l == null) { result = LlmText.Get("Rimling.Llm.Auth.NoPort", PortFirst, PortLast); return; }
                lock (gate) listener = l;
                string callback = "http://" + host + ":" + port + "/callback/" + nonce;
                string url = OpenRouterApi.AuthorizeUrl + "?callback_url=" + Uri.EscapeDataString(callback) +
                             "&code_challenge=" + challenge + "&code_challenge_method=S256&key_label=Rimling";
                pendingAuthUrl = url;
                RimlingMainThread.Enqueue(() => { try { Application.OpenURL(url); } catch (Exception e) { RLog.Exception("open browser", e); } });
                RLog.Msg("OpenRouter login opened in your browser (the address is also shown in Rimling's settings).");

                string code = WaitForCode(l, token, out result, out HttpListenerContext ctx);
                if (code == null) { Respond(ctx, false, page); return; }
                string key = Exchange(code, verifier, out result);
                success = key != null;
                Respond(ctx, success, page);
                if (success) result = key;
            }
            catch (Exception e)
            {
                result = LlmText.Get("Rimling.Llm.Auth.Failed", LlmText.Trunc(e.Message, 120));
                RLog.Exception("OpenRouter login", e);
            }
            finally
            {
                lock (gate)
                {
                    try { listener?.Close(); } catch { }
                    listener = null;
                    inProgress = false;
                }
                if (!success && string.IsNullOrEmpty(result)) result = LlmText.Get("Rimling.Llm.Auth.Failed", "?");
                Post(onDone, success, result);
            }
        }

        // 127.0.0.1 always; the "localhost" prefix (the usual redirect target) only when "localhost" resolves to
        // loopback - Mono binds 0.0.0.0 for a host it cannot resolve, which would open the callback to the network
        // (same rule as McpServer). Without it the login page is sent to 127.0.0.1 directly.
        static HttpListener Bind(string nonce, out int port, out string host)
        {
            bool localhost = LocalhostIsLoopback();
            host = localhost ? "localhost" : "127.0.0.1";
            string path = "/callback/" + nonce + "/";
            for (port = PortFirst; port <= PortLast; port++)
            {
                var l = new HttpListener();
                try
                {
                    l.Prefixes.Add("http://127.0.0.1:" + port + path);
                    if (localhost) l.Prefixes.Add("http://localhost:" + port + path);
                    l.Start();
                    return l;
                }
                catch { try { l.Close(); } catch { } }
            }
            port = 0;
            return null;
        }

        static bool LocalhostIsLoopback()
        {
            try
            {
#pragma warning disable 618
                var entry = Dns.GetHostByName("localhost");   // the exact lookup Mono's HttpListener performs
#pragma warning restore 618
                return entry != null && entry.AddressList != null && entry.AddressList.Length > 0 && IPAddress.IsLoopback(entry.AddressList[0]);
            }
            catch { return false; }
        }

        // Returns the code, or null with a plain-language reason. ctx (if any) still needs an answer page.
        static string WaitForCode(HttpListener l, CancellationToken token, out string error, out HttpListenerContext ctx)
        {
            error = null;
            ctx = null;
            var deadline = DateTime.UtcNow.AddMilliseconds(WaitMs);
            while (true)
            {
                int remaining = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (remaining <= 0) { error = LlmText.Get("Rimling.Llm.Auth.Timeout"); return null; }
                IAsyncResult ar;
                try { ar = l.BeginGetContext(null, null); }
                catch { error = LlmText.Get(token.IsCancellationRequested ? "Rimling.Llm.Auth.Cancelled" : "Rimling.Llm.Auth.Timeout"); return null; }
                int which = WaitHandle.WaitAny(new[] { ar.AsyncWaitHandle, token.WaitHandle }, remaining);
                if (which == 1 || token.IsCancellationRequested) { error = LlmText.Get("Rimling.Llm.Auth.Cancelled"); return null; }
                if (which == WaitHandle.WaitTimeout) { error = LlmText.Get("Rimling.Llm.Auth.Timeout"); return null; }
                HttpListenerContext c;
                try { c = l.EndGetContext(ar); }
                catch { error = LlmText.Get("Rimling.Llm.Auth.Cancelled"); return null; }
                var q = c.Request.QueryString;
                string code = q?["code"], err = q?["error"];
                if (!string.IsNullOrEmpty(code)) { ctx = c; return code; }
                if (!string.IsNullOrEmpty(err))
                {
                    ctx = c;
                    error = LlmText.Get("Rimling.Llm.Auth.Denied", LlmText.Trunc(q["error_description"] ?? err, 100));
                    return null;
                }
                // Something else (e.g. a browser pre-fetch): answer briefly and keep waiting.
                try { c.Response.StatusCode = 204; c.Response.Close(); } catch { }
            }
        }

        static string Exchange(string code, string verifier, out string error)
        {
            error = null;
            var body = JsonValue.NewObject().Set("code", code).Set("code_verifier", verifier).Set("code_challenge_method", "S256");
            var http = Http.PostJson(OpenRouterApi.AuthKeysUrl, body.ToJson(), OpenRouterApi.Headers(null), 30000);
            if (http.Ok)
            {
                string key = JsonValue.Parse(http.Body)?.GetString("key");
                if (!string.IsNullOrEmpty(key)) { RLog.Msg("connected to OpenRouter (" + RLog.Redact(key) + ")."); return key.Trim(); }
                error = LlmText.Get("Rimling.Llm.Auth.ExchangeFailed", LlmText.Get("Rimling.Llm.Err.Unreadable"));
                return null;
            }
            string msg = http.Error ?? JsonValue.Parse(http.Body)?["error"]?.GetString("message") ?? ("HTTP " + http.Status);
            error = LlmText.Get("Rimling.Llm.Auth.ExchangeFailed", LlmText.Trunc(RLog.Redact(msg), 120));
            RLog.Warn("OpenRouter key exchange failed: " + RLog.Redact(http.Describe()));
            return null;
        }

        static void Respond(HttpListenerContext ctx, bool ok, PageTexts page)
        {
            if (ctx == null) return;
            try
            {
                var title = ok ? page.OkTitle : page.FailTitle;
                var text = ok ? page.OkBody : page.FailBody;
                var sb = new StringBuilder();
                sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Rimling</title>");
                sb.Append("<style>body{font-family:system-ui,sans-serif;background:#1d1f22;color:#e8e6df;display:flex;align-items:center;justify-content:center;min-height:100vh;margin:0}");
                sb.Append("main{max-width:32rem;padding:2rem;text-align:center}h1{color:").Append(ok ? "#9fd67a" : "#e0936a").Append(";font-size:1.6rem}p{line-height:1.5}hr{border:0;border-top:1px solid #444;margin:1.5rem 0}</style></head><body><main>");
                for (int i = 0; i < title.Length; i++)
                {
                    if (i > 0) sb.Append("<hr>");
                    sb.Append("<h1>").Append(WebUtilityEncode(title[i])).Append("</h1><p>").Append(WebUtilityEncode(i < text.Length ? text[i] : "")).Append("</p>");
                }
                sb.Append("</main></body></html>");
                var bytes = Encoding.UTF8.GetBytes(sb.ToString());
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
                ctx.Response.Close();
            }
            catch (Exception e) { RLog.Debug("login page answer failed: " + e.Message); }
        }

        static string WebUtilityEncode(string s) => WebUtility.HtmlEncode(s ?? "");

        // ---------- key check ----------
        public void CheckKey(string key, Action<bool, double, double, string> onDone)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                string msg = LlmText.Get("Rimling.Llm.Key.Empty");
                RimlingMainThread.Enqueue(() => Safe(() => onDone?.Invoke(false, 0, -1, msg)));
                return;
            }
            string k = key.Trim();
            Task.Run(() =>
            {
                bool ok = false; double usage = 0, remaining = -1; string msg;
                try
                {
                    var http = Http.Get(OpenRouterApi.KeyUrl, OpenRouterApi.Headers(k), 20000);
                    if (http.Ok)
                    {
                        var data = JsonValue.Parse(http.Body)?["data"];
                        usage = data?.GetDouble("usage", 0) ?? 0;
                        var lr = data?["limit_remaining"];
                        remaining = lr == null || lr.IsNull ? -1 : lr.AsDouble(-1);
                        ok = data != null;
                        msg = !ok ? LlmText.Get("Rimling.Llm.Key.Failed", LlmText.Get("Rimling.Llm.Err.Unreadable"))
                            : remaining < 0 ? LlmText.Get("Rimling.Llm.Key.OkNoLimit", LlmText.Usd(usage))
                            : LlmText.Get("Rimling.Llm.Key.Ok", LlmText.Usd(usage), LlmText.Usd(remaining));
                    }
                    else if (http.Status == 401 || http.Status == 403) msg = LlmText.Get("Rimling.Llm.Err.KeyRejected");
                    else msg = LlmText.Get("Rimling.Llm.Key.Failed", LlmText.Trunc(RLog.Redact(http.Error ?? ("HTTP " + http.Status)), 100));
                }
                catch (Exception e) { msg = LlmText.Get("Rimling.Llm.Key.Failed", LlmText.Trunc(e.Message, 100)); }
                bool fOk = ok; double fUsage = usage, fRem = remaining; string fMsg = msg;
                RimlingMainThread.Enqueue(() => Safe(() => onDone?.Invoke(fOk, fUsage, fRem, fMsg)));
            });
        }

        // ---------- helpers ----------
        static void Post(Action<bool, string> cb, bool ok, string text)
        {
            if (cb == null) return;
            RimlingMainThread.Enqueue(() => Safe(() => cb(ok, text)));
        }

        static void Safe(Action a)
        {
            try { a(); } catch (Exception e) { RLog.Exception("OpenRouter callback", e); }
        }

        static string NewRandom(int length, string chars)
        {
            var bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder(length);
            foreach (var b in bytes) sb.Append(chars[b % chars.Length]);
            return sb.ToString();
        }

        static byte[] Sha256(byte[] data)
        {
            using (var sha = SHA256.Create()) return sha.ComputeHash(data);
        }

        static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
