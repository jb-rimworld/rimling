#if RIMLING_PROBE && RW17
// Rimling 0.3.0 in-game probe: models on the player's own computer (LM Studio / Ollama style). TEST ONLY, compiled with
// -p:RimlingProbe=true, never in a release build. Talks only to tools/fake_ai_server.py on 127.0.0.1.
//   step: localtools  = written tool calls run as real tools, the "never acts" notice, Test connection's tool check and
//                       context lines, the overflow error in plain words (chat and autopilot), the settings warning, and the
//                       measured size of Rimling's instructions + tool list.
using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Brain;
using Rimling.Core;
using Rimling.Llm;
using Rimling.UI;
using RimWorld;
using Verse;

namespace Rimling.Probe
{
    public sealed partial class Driver
    {
        static IBrainService Brn0 => RimlingServices.Brain;

        List<JsonValue> ChatPosts(string model)
        {
            var log = JsonValue.Parse(FakeLog());
            var res = new List<JsonValue>();
            if (log?.Arr == null) return res;
            foreach (var e in log.Arr)
                if (e.GetString("p") == "/v1/chat/completions" && (model == null || e.GetString("x") == model)) res.Add(e);
            return res;
        }

        // Sends one chat message and waits until the turn is over (plan cards are accepted, like a player clicking OK).
        IEnumerable<float> Turn(string text, float maxSeconds)
        {
            var b = Brn0;
            int before = b.Entries.Count;
            b.SubmitUserMessage(text, InputSource.Text);
            float t0 = UnityEngine.Time.realtimeSinceStartup;
            yield return 0.5f;
            while (UnityEngine.Time.realtimeSinceStartup - t0 < maxSeconds)
            {
                if (b.CurrentPlan != null) { Note("plan card shown, accepting it"); b.ResolvePlan(true); }
                if (!b.Busy && b.Entries.Count > before + 1) break;
                yield return 0.25f;
            }
            yield return 0.5f;
        }

        List<ChatEntry> EntriesSince(int mark) => Brn0.Entries.Skip(mark).ToList();
        static string Show(IEnumerable<ChatEntry> es) => string.Join(" | ", es.Select(e => e.Role + ": " + Cut(e.Text)));

        IEnumerable<float> StepLocalTools()
        {
            Write("== local models: tools and context");
            if (Current.Game == null || Find.CurrentMap == null) { Check(false, "localtools needs a running game (an earlier step left it)"); yield break; }
            var s = S;
            s.billingPath = BillingPath.Custom;
            s.customTextBaseUrl = FakeBase;
            s.customTextKey = "";
            s.customContextTokens = 65536;
            s.customMaxOutputTokens = 16384;
            s.maxTier = ToolTier.Help;
            s.approvalMode = ApprovalMode.Auto;
            SettingsApplier.MarkApi();
            Note("approval " + s.approvalMode + ", max tier " + s.maxTier + ", companion mode " + s.mode);

            // ---- 1. a call written in the answer runs as a real tool (three formats) ------------------------------------
            var cases = new[]
            {
                new { Model = "tools-structured", Speed = TimeSpeed.Fast, Text = false },
                new { Model = "tools-hermes", Speed = TimeSpeed.Superfast, Text = true },
                new { Model = "tools-gemma", Speed = TimeSpeed.Normal, Text = true },
            };
            bool measured = false;
            foreach (var c in cases)
            {
                s.customTextModel = c.Model;
                FakeReset();
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
                int mark = Brn0.Entries.Count;
                foreach (var w in Turn("Please set the game speed.", 90f)) yield return w;
                var posts = ChatPosts(c.Model);
                var mine = EntriesSince(mark);
                Note(c.Model + ": " + posts.Count + " request(s); chat: " + Show(mine));
                Check(Find.TickManager.CurTimeSpeed == c.Speed, c.Model + ": the game speed is now " + Find.TickManager.CurTimeSpeed + " (expected " + c.Speed + ", set by the model's tool call)");
                Check(posts.Count >= 2, c.Model + ": a second request carried the tool result back (" + posts.Count + " requests)");
                Check(!mine.Any(e => (e.Text ?? "").Contains("<tool_call>") || (e.Text ?? "").Contains("tool_code") || (e.Text ?? "").Contains("default_api")), c.Model + ": the written call is not shown in the chat");
                Check(mine.Any(e => e.Role == "assistant" && (e.Text ?? "").Contains("new speed")), c.Model + ": the model's final answer is shown");
                if (c.Text && posts.Count >= 2)
                {
                    var follow = posts[1]["i"];
                    var roles = follow?["roles"]?.Arr?.Select(r => r.Str).ToList() ?? new List<string>();
                    Check(!roles.Contains("tool") && follow.GetInt("tool_calls_sent") == 0, c.Model + ": the follow-up request has no role 'tool' and no tool_calls (" + string.Join(",", roles) + ")");
                }
                if (!measured && posts.Count > 0)
                {
                    measured = true;
                    var i = posts[0]["i"];
                    int sysB = i.GetInt("sys_bytes"), toolB = i.GetInt("tools_bytes"), all = i.GetInt("bytes");
                    Note("MEASURED first chat request: " + all + " bytes in all, instructions " + sysB + " bytes, " + i.GetInt("tools") + " tools " + toolB + " bytes, max_tokens " + i.GetInt("max_tokens"));
                    Note("MEASURED instructions + tools = " + (sysB + toolB) + " bytes = about " + ((sysB + toolB) / 3) + " tokens by Rimling's estimate (bytes/3), about " + ((sysB + toolB) / 4) + " at 4 bytes/token; whole request about " + (all / 3) + " tokens (bytes/3)");
                    Note("MEASURED Rimling's own base estimate " + LocalServerCheck.BaseTokens + " tokens (measured: " + LocalServerCheck.BaseMeasured + "), context it asks for: " + LocalServerCheck.NeedFor(s));
                }
            }
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

            // ---- 2. a model that never uses a tool: small talk never counts, three action turns give one notice ----------
            s.customTextModel = "tools-never";
            FakeReset();
            string notice = "Rimling.Brain.NeverActs".Translate("tools-never").Resolve();
            int nm = Brn0.Entries.Count;
            for (int k = 1; k <= 4; k++)
            {
                foreach (var w in Turn((k % 2 == 0 ? "Thanks" : "Hello") + " there (" + k + ").", 60f)) yield return w;
                Check(Brn0.Entries.Skip(nm).Count(e => e.Text == notice) == 0, "never acts, small talk " + k + ": no notice (a turn without an expected action does not count)");
            }
            for (int k = 1; k <= 5; k++)
            {
                foreach (var w in Turn("Build a wall around the base, please (" + k + ").", 60f)) yield return w;
                int seen = Brn0.Entries.Skip(nm).Count(e => e.Text == notice);
                if (k <= 2) Check(seen == 0, "never acts, action turn " + k + ": no notice yet");
                else Check(seen == 1, "never acts, action turn " + k + ": exactly one notice (" + seen + ")");
                if (k == 3) { foreach (var w in Frames(10)) yield return w; Shot("never_acts_bubble"); RimlingServices.Chat?.Open(); foreach (var w in Frames(6)) yield return w; Shot("never_acts_chat"); foreach (var w in Frames(3)) yield return w; RimlingServices.Chat?.Close(); }
            }
            Note("never-acts notice text: " + notice + " / bubble: " + "Rimling.Brain.NeverActsBubble".Translate().Resolve());

            // ---- 2b. Ollama model that is not loaded (/api/show knows it, /api/ps lists nothing): context unknown, the
            //          request is still sent (0.3.0 review: a 4096 guess blocked every request before the model could load)
            s.customTextModel = "ollama-cold";
            FakeReset();
            var cold = LocalServerCheck.Fetch("http://127.0.0.1:" + fakePort, "ollama-cold");
            Check(cold != null && cold.Found && cold.Server == "Ollama" && cold.Loaded == false && LocalModelInfo.RunningContext(cold) == 0
                  && LocalModelInfo.Judge(cold, LocalServerCheck.NeedFor(s)) == ContextVerdict.Unknown && LocalServerCheck.EffectiveContext(s, cold) == s.customContextTokens,
                "Ollama, model not loaded: facts read, running context unknown, budget keeps " + s.customContextTokens + " (" + (cold == null ? "none" : cold.Server + " loaded=" + cold.Loaded + " ctx=" + cold.LoadedContext) + ")");
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            int cm = Brn0.Entries.Count;
            foreach (var w in Turn("Please set the game speed.", 90f)) yield return w;
            Check(ChatPosts("ollama-cold").Count >= 2 && Find.TickManager.CurTimeSpeed == TimeSpeed.Fast, "Ollama, model not loaded: the chat request is sent and the tool runs (" + ChatPosts("ollama-cold").Count + " requests, speed " + Find.TickManager.CurTimeSpeed + "): " + Show(EntriesSince(cm)));
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

            // ---- 3. Test connection: tool check, server facts, context lines ---------------------------------------------
            var dlg = OpenSettings();
            SelectTab(2);   // Custom
            foreach (var w in Frames(3)) yield return w;
            var tests = new[]
            {
                new { Model = "tools-structured", Outcome = TestOutcome.Ok, Tools = ToolProbe.Structured },
                new { Model = "tools-hermes", Outcome = TestOutcome.Ok, Tools = ToolProbe.Text },
                new { Model = "tools-gemma", Outcome = TestOutcome.Ok, Tools = ToolProbe.Text },
                new { Model = "tools-never", Outcome = TestOutcome.Ok, Tools = ToolProbe.NotCalled },
                new { Model = "ctx-small", Outcome = TestOutcome.Ok, Tools = ToolProbe.Structured },
                new { Model = "notools", Outcome = TestOutcome.NoTools, Tools = ToolProbe.None },
                new { Model = "ctx-overflow", Outcome = TestOutcome.ContextTooSmall, Tools = ToolProbe.None },
                new { Model = "ollama-cold", Outcome = TestOutcome.Ok, Tools = ToolProbe.Structured },
            };
            foreach (var t in tests)
            {
                s.customTextModel = t.Model;
                FakeReset();
                ConnectionTest.Invalidate();
                ConnectionTest.Start(s);
                int g = 0;
                while (ConnectionTest.Running && g++ < 3000) yield return 0f;
                foreach (var w in Seconds(0.3f)) yield return w;
                var extras = ConnectionTest.Extras().Select(e => e.Key).ToList();
                int posts = ChatPosts(t.Model).Count;
                string line = ConnectionTest.Describe() + " // " + string.Join(" // ", extras);
                Check(ConnectionTest.Outcome == t.Outcome && ConnectionTest.Tools == t.Tools && posts == 1,
                    "Test connection '" + t.Model + "': " + ConnectionTest.Outcome + ", tools " + ConnectionTest.Tools + ", " + posts + " request(s): " + line);
                var f = ConnectionTest.Facts;
                if (t.Model == "ctx-small")
                    Check(f != null && f.Found && f.LoadedContext == 8192 && extras.Any(x => x.Contains("8192")), "Test connection 'ctx-small': LM Studio's 8192 loaded tokens give the context warning");
                if (t.Model == "tools-structured")
                    Check(f != null && f.Found && f.Server == "LM Studio" && f.Tools == true && extras.Count == 2, "Test connection 'tools-structured': tools OK line and context OK line (" + extras.Count + " lines)");
                if (t.Model == "ollama-cold")
                    Check(f != null && f.Server == "Ollama" && LocalModelInfo.Judge(f, ConnectionTest.Need) == ContextVerdict.Unknown && extras.Any(x => x.Contains("not loaded")) && !extras.Any(x => x.Contains("runs this model with a context")),
                        "Test connection 'ollama-cold': only the soft 'not loaded yet' hint, no hard context warning");
                if (t.Model == "tools-never")
                    Check(extras.Any(x => x.Contains("LM Studio")) && extras.Count >= 2, "Test connection 'tools-never': not-called line plus 'LM Studio reports no tool support'");
                foreach (var w in Frames(4)) yield return w;
                Shot("test_" + t.Model);
                foreach (var w in Frames(2)) yield return w;
            }

            // ---- 4. settings warning without pressing anything (ctx-small) -----------------------------------------------
            s.customTextModel = "ctx-small";
            ConnectionTest.Invalidate();
            for (int k = 0; k < 40 && (LocalServerCheck.Cached(s) == null || !LocalServerCheck.Cached(s).Found); k++) yield return 0.25f;
            var cached = LocalServerCheck.Cached(s);
            Check(cached != null && LocalModelInfo.Judge(cached, LocalServerCheck.NeedFor(s)) == ContextVerdict.TooSmall,
                "settings page: the server facts for 'ctx-small' are read while the page is open and judged too small (" + (cached == null ? "none" : cached.LoadedContext.ToString()) + ")");
            foreach (var w in Frames(4)) yield return w;
            Shot("settings_ctx_small");
            dlg.Close();
            foreach (var w in Frames(3)) yield return w;

            // ---- 5. context too small in chat: plain words ---------------------------------------------------------------
            string unknown = LlmText.Get("Rimling.Llm.Err.LocalContextUnknown", LocalServerCheck.NeedFor(s));
            s.customTextModel = "ctx-overflow";
            FakeReset();
            int om = Brn0.Entries.Count;
            foreach (var w in Turn("How is the colony doing?", 60f)) yield return w;
            var oe = EntriesSince(om);
            Check(oe.Any(e => e.Role == "error" && e.Text == unknown), "server says 'context too small' in chat: the plain sentence is shown: " + Show(oe));
            s.customTextModel = "ctx-small";
            FakeReset();
            int sm = Brn0.Entries.Count;
            foreach (var w in Turn("How is the colony doing?", 60f)) yield return w;
            var se = EntriesSince(sm);
            string small = LlmText.Get("Rimling.Llm.Err.LocalContext", "LM Studio", 8192, LocalServerCheck.NeedFor(s));
            Check(se.Any(e => e.Role == "error" && e.Text == small) && ChatPosts("ctx-small").Count == 0,
                "loaded context 8192: nothing is sent, the chat names LM Studio, 8192 and the size needed: " + Show(se));
            RimlingServices.Chat?.Open(); foreach (var w in Frames(6)) yield return w; Shot("context_errors_chat"); foreach (var w in Frames(3)) yield return w; RimlingServices.Chat?.Close();

            // ---- 6. autopilot with a too-small context: plain words instead of "retry in 30 s" -----------------------------
            s.customTextModel = "ctx-overflow";
            FakeReset();
            int am = Brn0.Entries.Count;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            Brn0.StartTemporaryAutopilot(5f, null);
            float a0 = UnityEngine.Time.realtimeSinceStartup;
            while (UnityEngine.Time.realtimeSinceStartup - a0 < 150f)
            {
                if (EntriesSince(am).Any(e => e.Role == "error" && (e.Text ?? "").StartsWith(unknown.Substring(0, 40)))) break;
                yield return 0.5f;
            }
            Brn0.StopTemporaryAutopilot();
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            foreach (var post in ChatPosts("ctx-overflow"))
            {
                var i = post["i"];
                if (i == null) continue;
                int sysB = i.GetInt("sys_bytes"), toolB = i.GetInt("tools_bytes");
                Note("MEASURED autopilot request: " + i.GetInt("bytes") + " bytes in all, instructions " + sysB + " bytes, " + i.GetInt("tools") + " tools " + toolB + " bytes = about " + ((sysB + toolB) / 3) + " tokens (bytes/3), " + ((sysB + toolB) / 4) + " at 4 bytes/token");
            }
            Note("MEASURED largest base this session " + LocalServerCheck.BaseTokens + " tokens, context it asks for: " + LocalServerCheck.NeedFor(s));
            unknown = LlmText.Get("Rimling.Llm.Err.LocalContextUnknown", LocalServerCheck.NeedFor(s));
            var ae = EntriesSince(am);
            Note("autopilot: " + ChatPosts("ctx-overflow").Count + " request(s) in " + (UnityEngine.Time.realtimeSinceStartup - a0).ToString("0") + " s; chat: " + Show(ae));
            Check(ae.Any(e => e.Role == "error" && e.Text == unknown), "autopilot with too little context: the chat says why in plain words");
            Check(!ae.Any(e => e.Role == "error" && e.Text != unknown && (e.Detail ?? "").Contains("tokens to keep")), "no generic error with the raw server text");
            s.customTextModel = "ok";
        }
    }
}
#endif
