#pragma warning disable SYSLIB0014 // WebRequest is obsolete on net10 but is what the 1.4-1.6 builds share
using System;
using System.Collections.Generic;
using System.Net;
#if RW16
using System.Net.Http;
using System.Net.Http.Headers;
#else
using Rimling.Core.Compat;
#endif
using System.Text;
using System.Threading;

namespace Rimling.Core
{
    public sealed class HttpResult
    {
        public int Status;
        public string Body = "";
        public byte[] Bytes;              // for binary responses (audio)
        public string ContentType;
        public string Error;
        public double LatencyMs;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public bool Ok => Status >= 200 && Status < 300 && Error == null;
        public string Describe() => Error ?? ("HTTP " + Status + ": " + (Body != null && Body.Length > 300 ? Body.Substring(0, 300) : Body));
    }

    // Synchronous HTTP wrapper. Callers MUST be on a worker thread (never the Unity main thread).
    public static class Http
    {
#if RW16
        static readonly HttpClient client;
#endif

        static Http()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
#if RW16
            client = new HttpClient();
            client.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts via CancellationTokenSource
#endif
        }

        public static HttpResult PostJson(string url, string json, Dictionary<string, string> headers = null, int timeoutMs = 120000, bool binary = false, CancellationToken cancel = default(CancellationToken))
        {
#if RW16
            var content = new StringContent(json ?? "{}", Encoding.UTF8, "application/json");
            return Send(HttpMethod.Post, url, content, headers, timeoutMs, binary, cancel);
#else
            return GameCompat.HttpSend("POST", url, Encoding.UTF8.GetBytes(json ?? "{}"), "application/json; charset=utf-8", headers, timeoutMs, binary, cancel);
#endif
        }

        public static HttpResult Get(string url, Dictionary<string, string> headers = null, int timeoutMs = 30000, CancellationToken cancel = default(CancellationToken))
#if RW16
            => Send(HttpMethod.Get, url, null, headers, timeoutMs, false, cancel);
#else
            => GameCompat.HttpSend("GET", url, null, null, headers, timeoutMs, false, cancel);
#endif

        // multipart/form-data: file part + string fields. Built by hand: OpenRouter rejects .NET's default
        // encoding (unquoted part names + filename*=); it needs quoted names and an unquoted boundary.
        public static HttpResult PostMultipart(string url, byte[] fileBytes, string fileName, string fileContentType, Dictionary<string, string> fields,
            Dictionary<string, string> headers = null, int timeoutMs = 120000, CancellationToken cancel = default(CancellationToken))
        {
            string boundary = "rimling" + Guid.NewGuid().ToString("N");
            var ms = new System.IO.MemoryStream();
            void W(string t) { var b = Encoding.UTF8.GetBytes(t); ms.Write(b, 0, b.Length); }
            if (fields != null)
                foreach (var kv in fields)
                {
                    if (kv.Value == null) continue;
                    W("--" + boundary + "\r\n");
                    W("Content-Disposition: form-data; name=\"" + kv.Key + "\"\r\n\r\n");
                    W(kv.Value + "\r\n");
                }
            W("--" + boundary + "\r\n");
            W("Content-Disposition: form-data; name=\"file\"; filename=\"" + (fileName ?? "audio.wav") + "\"\r\n");
            W("Content-Type: " + (fileContentType ?? "application/octet-stream") + "\r\n\r\n");
            var fb = fileBytes ?? new byte[0]; ms.Write(fb, 0, fb.Length);
            W("\r\n--" + boundary + "--\r\n");
#if RW16
            var content = new ByteArrayContent(ms.ToArray());
            content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);
            return Send(HttpMethod.Post, url, content, headers, timeoutMs, false, cancel);
#else
            return GameCompat.HttpSend("POST", url, ms.ToArray(), "multipart/form-data; boundary=" + boundary, headers, timeoutMs, false, cancel);
#endif
        }

#if RW16
        static HttpResult Send(HttpMethod method, string url, HttpContent content, Dictionary<string, string> headers, int timeoutMs, bool binary, CancellationToken cancel)
        {
            var result = new HttpResult();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    cts.CancelAfter(timeoutMs);
                    var msg = new HttpRequestMessage(method, url);
                    if (content != null) msg.Content = content;
                    if (headers != null)
                        foreach (var kv in headers)
                        {
                            if (kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                            msg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                        }
                    var resp = client.SendAsync(msg, HttpCompletionOption.ResponseContentRead, cts.Token).GetAwaiter().GetResult();
                    result.Status = (int)resp.StatusCode;
                    result.ContentType = resp.Content?.Headers?.ContentType?.MediaType;
                    foreach (var h in resp.Headers) result.Headers[h.Key] = string.Join(",", h.Value);
                    if (resp.Content != null) foreach (var h in resp.Content.Headers) result.Headers[h.Key] = string.Join(",", h.Value);
                    bool isBinary = binary && result.Status >= 200 && result.Status < 300 && (result.ContentType == null || !result.ContentType.Contains("json"));
                    if (isBinary) result.Bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
                    else result.Body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                }
            }
            catch (OperationCanceledException) { result.Error = cancel.IsCancellationRequested ? "cancelled" : "timeout after " + (timeoutMs / 1000) + " s"; }
            catch (Exception e) { result.Error = (e.InnerException ?? e).Message; }
            result.LatencyMs = sw.Elapsed.TotalMilliseconds;
            return result;
        }
#endif
    }
}
