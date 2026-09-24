using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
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
        static readonly HttpClient client;

        static Http()
        {
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12; } catch { }
            client = new HttpClient();
            client.Timeout = Timeout.InfiniteTimeSpan; // per-request timeouts via CancellationTokenSource
        }

        public static HttpResult PostJson(string url, string json, Dictionary<string, string> headers = null, int timeoutMs = 120000, bool binary = false, CancellationToken cancel = default(CancellationToken))
        {
            var content = new StringContent(json ?? "{}", Encoding.UTF8, "application/json");
            return Send(HttpMethod.Post, url, content, headers, timeoutMs, binary, cancel);
        }

        public static HttpResult Get(string url, Dictionary<string, string> headers = null, int timeoutMs = 30000, CancellationToken cancel = default(CancellationToken))
            => Send(HttpMethod.Get, url, null, headers, timeoutMs, false, cancel);

        // multipart/form-data: file part + string fields
        public static HttpResult PostMultipart(string url, byte[] fileBytes, string fileName, string fileContentType, Dictionary<string, string> fields,
            Dictionary<string, string> headers = null, int timeoutMs = 120000, CancellationToken cancel = default(CancellationToken))
        {
            var mp = new MultipartFormDataContent();
            var fc = new ByteArrayContent(fileBytes ?? new byte[0]);
            fc.Headers.ContentType = new MediaTypeHeaderValue(fileContentType ?? "application/octet-stream");
            mp.Add(fc, "file", fileName ?? "audio.wav");
            if (fields != null) foreach (var kv in fields) if (kv.Value != null) mp.Add(new StringContent(kv.Value, Encoding.UTF8), kv.Key);
            return Send(HttpMethod.Post, url, mp, headers, timeoutMs, false, cancel);
        }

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
    }
}
