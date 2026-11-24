#pragma warning disable SYSLIB0014 // ServicePointManager is what the net472 builds share
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
#if RW16
using System.Net.Http;
#endif
using System.Text;
using System.Threading;
using Rimling.Core;
#if !RW16
using Rimling.Core.Compat;
#endif

namespace Rimling.Voice
{
    // Hand-built multipart/form-data upload (WORKER THREAD).
    // Why not Core Http.PostMultipart: System.Net.Http's MultipartFormDataContent writes
    // `Content-Disposition: form-data; name=file; filename=speech.wav; filename*=utf-8''speech.wav` (unquoted
    // names + filename*), which OpenRouter rejects with HTTP 400 "Invalid multipart/form-data body" (verified
    // live 24.09.2026; the same body with quoted names is accepted). Mono ships the same implementation.
    public static class VoiceHttp
    {
#if RW16
        static readonly HttpClient client;
#endif

        static VoiceHttp()
        {
            try { ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; } catch { }
#if RW16
            client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
#endif
        }

        public static HttpResult PostMultipart(string url, byte[] fileBytes, string fileName, string fileContentType,
            Dictionary<string, string> fields, Dictionary<string, string> headers, int timeoutMs, CancellationToken cancel)
        {
            string boundary = "RimlingBoundary" + Guid.NewGuid().ToString("N");
            byte[] body;
            using (var ms = new MemoryStream((fileBytes?.Length ?? 0) + 1024))
            {
                void W(string s) { var b = Encoding.UTF8.GetBytes(s); ms.Write(b, 0, b.Length); }
                if (fields != null)
                    foreach (var kv in fields)
                    {
                        if (kv.Value == null) continue;
                        W("--" + boundary + "\r\nContent-Disposition: form-data; name=\"" + Esc(kv.Key) + "\"\r\n\r\n" + kv.Value + "\r\n");
                    }
                W("--" + boundary + "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"" + Esc(fileName ?? "audio.wav") + "\"\r\n"
                  + "Content-Type: " + (fileContentType ?? "application/octet-stream") + "\r\n\r\n");
                if (fileBytes != null) ms.Write(fileBytes, 0, fileBytes.Length);
                W("\r\n--" + boundary + "--\r\n");
                body = ms.ToArray();
            }

#if !RW16
            return GameCompat.HttpSend("POST", url, body, "multipart/form-data; boundary=" + boundary, headers, timeoutMs, false, cancel);
#else
            var result = new HttpResult();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    cts.CancelAfter(timeoutMs);
                    var msg = new HttpRequestMessage(HttpMethod.Post, url);
                    var content = new ByteArrayContent(body);
                    content.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=" + boundary);
                    msg.Content = content;
                    if (headers != null)
                        foreach (var kv in headers)
                            if (!kv.Key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) msg.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    var resp = client.SendAsync(msg, HttpCompletionOption.ResponseContentRead, cts.Token).GetAwaiter().GetResult();
                    result.Status = (int)resp.StatusCode;
                    result.ContentType = resp.Content?.Headers?.ContentType?.MediaType;
                    foreach (var h in resp.Headers) result.Headers[h.Key] = string.Join(",", h.Value);
                    if (resp.Content != null)
                    {
                        foreach (var h in resp.Content.Headers) result.Headers[h.Key] = string.Join(",", h.Value);
                        result.Body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                    }
                }
            }
            catch (OperationCanceledException) { result.Error = cancel.IsCancellationRequested ? "cancelled" : "timeout after " + (timeoutMs / 1000) + " s"; }
            catch (Exception e) { result.Error = (e.InnerException ?? e).Message; }
            result.LatencyMs = sw.Elapsed.TotalMilliseconds;
            return result;
#endif
        }

        static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "");
    }
}
