using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Rimling.Core;
using UnityEngine;

namespace Rimling.Llm
{
    public sealed class LocalAiFinding
    {
        public string Name;                       // "Ollama" | "LM Studio"
        public string BaseUrl;                    // OpenAI-compatible base address, e.g. http://127.0.0.1:11434/v1
        public List<string> Models = new List<string>();
    }

    // Looks for a local AI server on this computer: Ollama (127.0.0.1:11434) and LM Studio (127.0.0.1:1234), by asking
    // their OpenAI-compatible model list. It only talks to the loopback address, never to the internet, and only
    // while a window that offers the local route (settings, setup assistant) is being drawn: Touch is called from
    // those windows and does nothing otherwise. One probe at a time, at most one every 10 seconds.
    public static class LocalAiProbe
    {
        internal sealed class Target { public string Name, BaseUrl; }
        // Internal and not readonly only so the in-game probe can point the search at a fake server (test builds).
        internal static Target[] Targets =
        {
            new Target { Name = "Ollama", BaseUrl = "http://127.0.0.1:11434/v1" },
            new Target { Name = "LM Studio", BaseUrl = "http://127.0.0.1:1234/v1" }
        };

        static readonly object gate = new object();
        static List<LocalAiFinding> found = new List<LocalAiFinding>();
        static volatile bool probing;
        static float lastStart = -1000f;
        static bool everProbed;
        const float MinGapSeconds = 10f;
        const int TimeoutMs = 1500;

        public static bool Probing => probing;
        public static bool EverProbed { get { lock (gate) return everProbed; } }
        public static List<LocalAiFinding> Found { get { lock (gate) return new List<LocalAiFinding>(found); } }

        static float Now { get { try { return Time.realtimeSinceStartup; } catch { return 0f; } } }

        // MAIN THREAD, from a window's draw. force: the "Look again" button (still at most one at a time).
        public static void Touch(bool force = false)
        {
            if (probing) return;
            if (!force && Now - lastStart < MinGapSeconds) return;
            lastStart = Now;
            probing = true;
            Task.Run(() =>
            {
                var result = new List<LocalAiFinding>();
                try
                {
                    foreach (var t in Targets)
                    {
                        var f = Ask(t);
                        if (f != null) result.Add(f);
                    }
                }
                catch (Exception e) { RLog.Debug("local AI probe: " + e.Message); }
                finally
                {
                    lock (gate) { found = result; everProbed = true; }
                    probing = false;
                }
            });
        }

        static LocalAiFinding Ask(Target t)
        {
            try
            {
                var r = Http.Get(t.BaseUrl + "/models", null, TimeoutMs);
                if (r == null || !r.Ok || string.IsNullOrEmpty(r.Body)) return null;
                var j = JsonValue.Parse(r.Body);
                var data = j?["data"];
                var f = new LocalAiFinding { Name = t.Name, BaseUrl = t.BaseUrl };
                if (data != null && data.IsArray)
                    foreach (var m in data.Arr)
                    {
                        string id = m?.GetString("id");
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        if (id.IndexOf("embed", StringComparison.OrdinalIgnoreCase) >= 0) continue;   // not a chat model
                        f.Models.Add(id.Trim());
                    }
                return f;   // the server answers even with no model loaded: say so instead of "not found"
            }
            catch { return null; }
        }

        // Puts a local server into the "own provider" settings and switches the thinking path to it. The key stays empty
        // (local servers need none). Small local models have small windows: unless the player changed the limits,
        // they are set to what such models usually cope with.
        public static void Use(RimlingSettings s, LocalAiFinding f, string model)
        {
            if (s == null || f == null) return;
            s.billingPath = BillingPath.Custom;
            s.customTextBaseUrl = f.BaseUrl;
            if (!string.IsNullOrWhiteSpace(model)) s.customTextModel = model.Trim();
            LowerLimitsIfDefault(s);
        }

        public static void LowerLimitsIfDefault(RimlingSettings s)
        {
            if (s.customContextTokens == 65536 && s.customMaxOutputTokens == 16384) { s.customContextTokens = 32768; s.customMaxOutputTokens = 4096; }
        }
    }
}
