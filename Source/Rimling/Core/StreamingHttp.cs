#pragma warning disable SYSLIB0014 // WebRequest is obsolete on net10 but is what the 1.4-1.6 builds share
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using Rimling.Llm;

namespace Rimling.Core
{
    public static class StreamingHttp
    {
        // HttpWebRequest works on all three supported game runtimes. Abort unblocks synchronous reads on cancellation.
        public static HttpResult Post(string url, string json, Dictionary<string, string> headers, CancellationToken cancel,
            int connectMs = 30000, int firstProgressMs = 90000, int idleMs = 45000, int responseMs = 300000)
        {
            var result = new HttpResult(); var clock = System.Diagnostics.Stopwatch.StartNew();
            string phase = "connect", timeoutPhase = null;
            ChatStream stream = null;
            try
            {
                var request = (HttpWebRequest)WebRequest.Create(url);
                request.Method = "POST"; request.ContentType = "application/json"; request.Accept = "text/event-stream";
                request.Timeout = connectMs; request.ReadWriteTimeout = responseMs > 0 ? responseMs : Math.Max(firstProgressMs, idleMs);
                if (headers != null) foreach (var h in headers) request.Headers[h.Key] = h.Value;
                using (var absolute = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                using (var phaseTimer = new CancellationTokenSource())
                using (var linked = CancellationTokenSource.CreateLinkedTokenSource(absolute.Token, phaseTimer.Token))
                using (linked.Token.Register(() => { timeoutPhase = cancel.IsCancellationRequested ? "cancelled" : phaseTimer.IsCancellationRequested ? phase : "response_deadline"; request.Abort(); }))
                {
                    if (responseMs > 0) absolute.CancelAfter(responseMs);
                    phaseTimer.CancelAfter(connectMs);
                    var bytes = Encoding.UTF8.GetBytes(json); request.ContentLength = bytes.Length;
                    using (var output = request.GetRequestStream()) output.Write(bytes, 0, bytes.Length);
                    phase = "first_progress"; phaseTimer.CancelAfter(firstProgressMs); request.Timeout = firstProgressMs;
                    HttpWebResponse response;
                    try { response = (HttpWebResponse)request.GetResponse(); }
                    catch (WebException e) when (e.Response is HttpWebResponse) { response = (HttpWebResponse)e.Response; }
                    using (response)
                    using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                    {
                        result.Status = (int)response.StatusCode; result.ContentType = response.ContentType;
                        if (result.Status < 200 || result.Status >= 300)
                        { result.Body = reader.ReadToEnd(); return result; }
                        if (!(result.ContentType ?? "").Contains("text/event-stream"))
                        { result.Body = reader.ReadToEnd(); return result; } // compatible provider returning ordinary JSON
                        stream = new ChatStream();
                        while (!stream.Done && stream.Error == null)
                        {
                            string line = reader.ReadLine(); if (line == null) break;
                            int progress = stream.ProgressVersion;
                            stream.Line(line);
                            if (stream.ProgressVersion > progress) { phase = "stream_idle"; phaseTimer.CancelAfter(idleMs); }
                            cancel.ThrowIfCancellationRequested();
                        }
                        linked.Token.ThrowIfCancellationRequested();
                        result.Body = stream.Finish();
                    }
                }
            }
            catch (Exception e)
            {
                if (stream != null) result.Body = stream.AccountingOnly();
                result.Error = cancel.IsCancellationRequested ? "cancelled (turn deadline or caller)" : timeoutPhase != null ? timeoutPhase + " timeout" :
                    (e is WebException || e is IOException ? phase + " timeout/disconnect: " : "stream_invalid: ") + RLog.Redact(e.Message);
            }
            finally
            {
                result.LatencyMs = clock.Elapsed.TotalMilliseconds;
                SessionLog.Write("http_request", o => o.Set("streaming", true).Set("phase", phase).Set("ms", result.LatencyMs)
                    .Set("status", result.Status).Set("ok", result.Ok).Set("error", result.Error ?? ""));
            }
            return result;
        }
    }
}
