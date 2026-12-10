using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Rimling.Brain;
using Rimling.Core;
using Rimling.Llm;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    public enum TestOutcome
    {
        None, Running, Ok, OkEmpty,
        NoKey, NoModel, NotSetUp, CustomIncomplete,
        BadKey, NoCredit, ModelMissing, Unreachable, Timeout, RateLimited, BudgetReached,
        CliMissing, CliNotLoggedIn, CliNeedsKey, CliNeedsConsent, CliOk, CliOkUnknownLogin, CliOkKeySet,
        NoTools, ContextTooSmall,
        Other
    }

    // Own-provider path: did the model use the test tool? Structured = real tool call; Text = it wrote the call into its
    // answer and Rimling's fallback understood it; NotCalled = it only talked (Rimling will chat but not act).
    public enum ToolProbe { None, Structured, Text, NotCalled }

    // The "Test connection" button. It runs ONLY when the player presses it, never by itself:
    //  - OpenRouter / own provider: one tiny message ("say ok") through the real chat backend. That can cost a fraction
    //    of a cent on a paid service (free on a model on this computer), which the row says next to the button.
    //  - Subscription (command-line program): looks at the program and its sign-in only. Nothing is sent to the AI.
    // The result names the exact failure in plain words: key rejected, no credit, model missing, not reachable,
    // program missing, not signed in.
    public static class ConnectionTest
    {
        public static TestOutcome Outcome { get; private set; }
        public static string Detail { get; private set; }           // model name / address / program name for the sentence
        public static double Seconds { get; private set; }
        public static BillingPath ForPath { get; private set; }
        public static bool Running => Outcome == TestOutcome.Running;
        public static ToolProbe Tools { get; private set; }
        public static LocalModelFacts Facts { get; private set; }   // what a local server said about the model (null = nothing)
        public static int Need { get; private set; }                // context Rimling needs (tokens), for the sentences

        // The one test tool of the own-provider path. Never registered: it exists only in the test request.
        internal const string PingTool = "rimling_ping";
        static readonly ToolDef Ping = new ToolDef
        {
            Name = PingTool,
            Description = "Connection test. Call this tool once with text \"ok\".",
            ParametersSchema = "{\"type\":\"object\",\"properties\":{\"text\":{\"type\":\"string\",\"description\":\"Always ok.\"}},\"required\":[\"text\"]}",
            Tier = ToolTier.Observe, Mutates = false, Category = "meta"
        };

        static int runId;
        const int TimeoutSeconds = 45;

        // Settings changed: an old result no longer says anything about the new settings.
        public static void Invalidate()
        {
            if (Outcome == TestOutcome.None) return;
            runId++;
            Outcome = TestOutcome.None;
            Detail = null;
            Tools = ToolProbe.None;
            Facts = null;
        }

        static void Finish(int id, TestOutcome outcome, string detail, double seconds, BillingPath path, ToolProbe tools = ToolProbe.None, LocalModelFacts facts = null, int need = 0)
        {
            RimlingMainThread.Enqueue(() =>
            {
                if (id != runId) return;
                Outcome = outcome; Detail = detail; Seconds = seconds; ForPath = path;
                Tools = tools; Facts = facts; Need = need;
                ConnectionTestResult.Last = outcome + " (" + path + ")" + (tools != ToolProbe.None ? ", tools " + tools : "")
                    + (facts != null && facts.Found ? ", local context " + LocalModelInfo.Judge(facts, need) : "");
            });
        }

        static void FinishNow(int id, TestOutcome outcome, string detail, BillingPath path)
        {
            if (id != runId) return;
            Outcome = outcome; Detail = detail; Seconds = 0; ForPath = path;
            Tools = ToolProbe.None; Facts = null;
            ConnectionTestResult.Last = outcome + " (" + path + ")";
        }

        // MAIN THREAD.
        public static void Start(RimlingSettings s)
        {
            if (s == null || Running) return;
            int id = ++runId;
            var path = s.billingPath;
            ForPath = path;
            Outcome = TestOutcome.Running;
            Detail = null;
            Tools = ToolProbe.None;
            Facts = null;
            try
            {
                switch (path)
                {
                    case BillingPath.OpenRouter:
                        if (!s.HasOpenRouterKey) { FinishNow(id, TestOutcome.NoKey, null, path); return; }
                        RunApi(id, path);
                        return;
                    case BillingPath.Custom:
                        if (string.IsNullOrWhiteSpace(s.customTextBaseUrl) || string.IsNullOrWhiteSpace(s.customTextModel)) { FinishNow(id, TestOutcome.CustomIncomplete, null, path); return; }
                        RunApi(id, path);
                        return;
                    case BillingPath.Cli:
                        RunCli(id, s);
                        return;
                    default:
                        FinishNow(id, TestOutcome.NotSetUp, null, path);
                        return;
                }
            }
            catch (Exception e)
            {
                UiLog.Warn("connection test", e);
                FinishNow(id, TestOutcome.Other, Short(e.Message), path);
            }
        }

        static string Short(string t)
        {
            t = RLog.Redact(t ?? "").Replace("\r", " ").Replace("\n", " ");
            return t.Length > 160 ? t.Substring(0, 160) + "..." : t;
        }

        // ---------------- API paths ----------------
        static void RunApi(int id, BillingPath path)
        {
            var llm = RimlingServices.Llm;
            if (llm == null) { FinishNow(id, TestOutcome.NotSetUp, null, path); return; }
            var backend = llm.GetChatBackend(out _, out string whyNot);
            if (backend == null) { FinishNow(id, ClassifyReadiness(whyNot), Short(whyNot), path); return; }
            BrainText.RefreshErrorSignatures();   // main thread: lets Classify recognise the translated error sentences
            var cts = new CancellationTokenSource(TimeoutSeconds * 1000);
            var s = RimlingMod.Settings;
            // Own provider: the SAME single request also offers one dummy tool, because Rimling's real requests always carry
            // tools (a server that refuses them, or a model that never calls them, shows up here). Free on this computer;
            // on a paid service it stays one tiny request.
            bool custom = path == BillingPath.Custom;
            string localRoot = custom ? LocalServerCheck.LocalRoot(s?.customTextBaseUrl) : null;
            string model = s?.customTextModel?.Trim();
            int need = custom ? LocalServerCheck.NeedFor(s) : 0;
            var req = new LlmRequest
            {
                Messages = { LlmMessage.User(custom
                    ? "Connection test. Call the tool rimling_ping with text \"ok\" now. If you cannot call tools, reply with the single word: ok"
                    : "Reply with the single word: ok") },
                Temperature = 0f,
                MaxTokens = custom ? (localRoot != null ? 1024 : 64) : 32,
                Purpose = "probe",
                Cancel = cts.Token
            };
            if (custom) req.Tools.Add(Ping);
            Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var resp = backend.Complete(req);
                    double secs = sw.Elapsed.TotalSeconds;
                    // Local server: what it says about the model (loaded context, tool support). Short, best effort.
                    LocalModelFacts facts = localRoot != null && !cts.IsCancellationRequested ? LocalServerCheck.Fetch(localRoot, model) : null;
                    if (resp != null && resp.Ok)
                    {
                        var tools = !custom ? ToolProbe.None
                            : resp.ToolCalls.Exists(c => c != null && c.Name == PingTool) ? (resp.TextToolCallFormat != null ? ToolProbe.Text : ToolProbe.Structured)
                            : ToolProbe.NotCalled;
                        Finish(id, TestOutcome.Ok, resp.ModelUsed, secs, path, tools, facts, need);
                        return;
                    }
                    // The only thing that cancels this request is our own 45 s timer: say "too slow", not "Cancelled".
                    if (cts.IsCancellationRequested) { Finish(id, TestOutcome.Timeout, null, secs, path); return; }
                    string err = resp?.Error ?? "";
                    Finish(id, Classify(err, out string detail), detail, secs, path, ToolProbe.None, facts, need);
                }
                catch (Exception e) { Finish(id, cts.IsCancellationRequested ? TestOutcome.Timeout : TestOutcome.Other, cts.IsCancellationRequested ? null : Short(e.Message), sw.Elapsed.TotalSeconds, path); }
                finally { cts.Dispose(); }
            });
        }

        // Worker or main thread. Uses only cached translations (LlmText) and the error signatures of the Brain.
        static TestOutcome Classify(string error, out string detail)
        {
            detail = null;
            if (string.IsNullOrEmpty(error)) { return TestOutcome.Other; }
            if (error.StartsWith("budget_reached", StringComparison.Ordinal)) return TestOutcome.BudgetReached;
            if (Has(error, "Rimling.Llm.Err.Empty") || Has(error, "Rimling.Llm.Err.CutOff")) return TestOutcome.OkEmpty;
            if (Has(error, "Rimling.Llm.Err.NoToolSupport")) return TestOutcome.NoTools;
            var kind = BrainText.Classify(error);
            if (kind == ErrorKind.ContextTooSmall) { detail = BrainText.StripControl(error); return TestOutcome.ContextTooSmall; }
            switch (kind)
            {
                case ErrorKind.Auth: return TestOutcome.BadKey;
                case ErrorKind.Credits: return TestOutcome.NoCredit;
                case ErrorKind.ModelUnavailable: return TestOutcome.ModelMissing;
                case ErrorKind.Network: return TestOutcome.Unreachable;
                case ErrorKind.Timeout: return TestOutcome.Timeout;
                case ErrorKind.RateLimit: return TestOutcome.RateLimited;
            }
            detail = Short(error);
            return TestOutcome.Other;
        }

        static bool Has(string error, string key)
        {
            try
            {
                string t = LlmText.Get(key);
                return !string.IsNullOrEmpty(t) && t != key && error.IndexOf(t, StringComparison.Ordinal) >= 0;
            }
            catch { return false; }
        }

        static TestOutcome ClassifyReadiness(string why)
        {
            if (string.IsNullOrEmpty(why)) return TestOutcome.NotSetUp;
            if (Has(why, "Rimling.Llm.Err.NoKey")) return TestOutcome.NoKey;
            if (Has(why, "Rimling.Llm.Err.NoModel") || Has(why, "Rimling.Llm.Err.NoModelLoading")) return TestOutcome.NoModel;
            if (Has(why, "Rimling.Llm.Err.CustomIncomplete")) return TestOutcome.CustomIncomplete;
            return TestOutcome.NotSetUp;
        }

        // ---------------- subscription path ----------------
        static void RunCli(int id, RimlingSettings s)
        {
            var cli = RimlingServices.Cli;
            var kind = s.cliKind;
            string name = CliProgramName(kind);
            if (cli == null) { FinishNow(id, TestOutcome.CliMissing, name, BillingPath.Cli); return; }
            CliHealth.SetBusy(kind, true);
            cli.DetectAsync(kind, st =>
            {
                if (st != null) CliHealth.Set(st); else CliHealth.SetBusy(kind, false);
                var cur = RimlingMod.Settings;
                switch (CliHealth.StateFor(cur))
                {
                    case CliState.ProgramMissing: FinishNow(id, TestOutcome.CliMissing, name, BillingPath.Cli); return;
                    case CliState.NeedsConsent: FinishNow(id, TestOutcome.CliNeedsConsent, name, BillingPath.Cli); return;
                    case CliState.NeedsKey: FinishNow(id, TestOutcome.CliNeedsKey, name, BillingPath.Cli); return;
                    case CliState.NotLoggedIn: FinishNow(id, TestOutcome.CliNotLoggedIn, name, BillingPath.Cli); return;
                }
                if (kind == CliKind.ClaudeCompatible) { FinishNow(id, TestOutcome.CliOkKeySet, name, BillingPath.Cli); return; }
                FinishNow(id, st != null && st.LoggedIn == true ? TestOutcome.CliOk : TestOutcome.CliOkUnknownLogin, name, BillingPath.Cli);
            });
        }

        // ---------------- text ----------------
        public static string Describe()
        {
            string d = Detail ?? "";
            switch (Outcome)
            {
                case TestOutcome.Running: return T("Rimling.Up.Test.Running");
                case TestOutcome.Ok:
                    return string.IsNullOrEmpty(d)
                        ? T("Rimling.Up.Test.OkNoModel", Seconds.ToString("0.0"))
                        : T("Rimling.Up.Test.Ok", SafeText(d), Seconds.ToString("0.0"));
                case TestOutcome.OkEmpty: return T("Rimling.Up.Test.OkEmpty");
                case TestOutcome.NoKey: return T("Rimling.Up.Test.NoKey");
                case TestOutcome.NoModel: return T("Rimling.Up.Test.NoModel");
                case TestOutcome.NotSetUp: return T("Rimling.Up.Test.NotSetUp");
                case TestOutcome.CustomIncomplete: return T("Rimling.Up.Test.CustomIncomplete");
                case TestOutcome.BadKey: return T("Rimling.Up.Test.BadKey");
                case TestOutcome.NoCredit: return T("Rimling.Up.Test.NoCredit");
                case TestOutcome.ModelMissing: return T("Rimling.Up.Test.ModelMissing");
                case TestOutcome.Unreachable: return ForPath == BillingPath.Custom && IsLocalAddress(RimlingMod.Settings)
                        ? T("Rimling.Up.Test.UnreachableLocal", LocalHostPort(RimlingMod.Settings))
                        : T("Rimling.Up.Test.Unreachable");
                case TestOutcome.Timeout: return T("Rimling.Up.Test.Timeout", TimeoutSeconds);
                case TestOutcome.RateLimited: return T("Rimling.Up.Test.RateLimited");
                case TestOutcome.BudgetReached: return T("Rimling.Up.Test.BudgetReached");
                case TestOutcome.CliMissing: return T("Rimling.Up.Test.CliMissing", d);
                case TestOutcome.CliNotLoggedIn: return T("Rimling.Up.Test.CliLogin", d);
                case TestOutcome.CliNeedsKey: return T("Rimling.Up.Test.CliKey", d);
                case TestOutcome.CliNeedsConsent: return T("Rimling.Up.Test.CliConsent", d);
                case TestOutcome.CliOk: return T("Rimling.Up.Test.CliOk", d);
                case TestOutcome.CliOkUnknownLogin: return T("Rimling.Up.Test.CliOkUnknown", d);
                case TestOutcome.CliOkKeySet: return T("Rimling.Up.Test.CliOkKey", d);
                case TestOutcome.NoTools: return T("Rimling.Up.Test.NoTools") + " " + T("Rimling.Up.Test.ToolAdvice");
                case TestOutcome.ContextTooSmall: return SafeText(d);
                case TestOutcome.Other: return T("Rimling.Up.Test.Other", string.IsNullOrEmpty(d) ? "?" : SafeText(d));
                default: return "";
            }
        }

        // Extra lines under the result on the own-provider path: the tool check and what a local server said.
        public static List<KeyValuePair<string, Color>> Extras()
        {
            var res = new List<KeyValuePair<string, Color>>();
            if (Outcome == TestOutcome.None || Outcome == TestOutcome.Running || ForPath != BillingPath.Custom) return res;
            switch (Tools)
            {
                case ToolProbe.Structured: res.Add(Pair(T("Rimling.Up.Test.ToolsOk"), Good)); break;
                case ToolProbe.Text: res.Add(Pair(T("Rimling.Up.Test.ToolsText"), Good)); break;
                case ToolProbe.NotCalled: res.Add(Pair(T("Rimling.Up.Test.ToolsNone") + " " + T("Rimling.Up.Test.ToolAdvice"), Bad)); break;
            }
            var f = Facts;
            if (f != null && f.Found)
            {
                if (f.Tools == false && Tools != ToolProbe.Structured) res.Add(Pair(T("Rimling.Up.Test.ServerNoTools", f.Server), Warn));
                switch (LocalModelInfo.Judge(f, Need))
                {
                    case ContextVerdict.Enough: if (Outcome != TestOutcome.ContextTooSmall) res.Add(Pair(T("Rimling.Up.Test.ContextOk", f.Server, LocalModelInfo.RunningContext(f), Need), Good)); break;
                    case ContextVerdict.TooSmall:
                        res.Add(Pair(T("Rimling.Llm.Local.ContextNotice", f.Server, LocalModelInfo.RunningContext(f), Need), Bad));
                        break;
                    default:
                        if (LocalModelInfo.DefaultContextHint(f)) res.Add(Pair(T("Rimling.Llm.Local.ContextDefaultNotice", f.Server, LocalModelInfo.OllamaDefaultContext, Need), Warn));
                        break;
                }
            }
            return res;
        }

        static KeyValuePair<string, Color> Pair(string t, Color c) => new KeyValuePair<string, Color>(t, c);

        public static Color ColorOf()
        {
            switch (Outcome)
            {
                case TestOutcome.Running: return Grey;
                case TestOutcome.Ok: case TestOutcome.CliOk: return Good;
                case TestOutcome.OkEmpty: case TestOutcome.CliOkUnknownLogin: case TestOutcome.CliOkKeySet: case TestOutcome.RateLimited: return Warn;
                default: return Bad;
            }
        }

        // True when the own provider's address is on this computer (free to test, nothing leaves the machine).
        public static bool IsLocalAddress(RimlingSettings s)
        {
            return s != null && SupportReport.DescribeUrl(s.customTextBaseUrl).StartsWith("local", StringComparison.Ordinal);
        }

        static string LocalHostPort(RimlingSettings s)
        {
            string d = SupportReport.DescribeUrl(s?.customTextBaseUrl);
            int a = d.IndexOf('('), b = d.LastIndexOf(')');
            return a >= 0 && b > a ? d.Substring(a + 1, b - a - 1) : d;
        }

        // ---------------- the row in the settings ----------------
        // One plain row: the button, what it costs next to it, and the result below. Shown for the path that is
        // in use (OpenRouter key section, subscription list, own provider fields).
        public static void DrawRow(Listing_Standard l, RimlingSettings s, BillingPath only)
        {
            if (s == null || s.billingPath != only) return;
            l.Gap(6f);
            var r = l.GetRect(34f);
            if (Button(new Rect(r.x, r.y, 200f, 30f), Running ? T("Rimling.Up.Test.Running") : T("Rimling.Up.Test.Button"), !Running))
                Start(s);
            string costKey = s.billingPath == BillingPath.Cli ? "Rimling.Up.Test.NoteCli"
                : s.billingPath == BillingPath.Custom && IsLocalAddress(s) ? "Rimling.Up.Test.NoteLocal"
                : "Rimling.Up.Test.NoteApi";
            var old = Text.Font;
            Text.Font = GameFont.Tiny;
            LabelColored(new Rect(r.x + 208f, r.y - 2f, r.width - 208f, 36f), T(costKey), Grey);
            Text.Font = old;
            if (Outcome != TestOutcome.None && ForPath == s.billingPath)
            {
                Note(l, Describe(), ColorOf());
                foreach (var e in Extras()) Note(l, e.Key, e.Value);
            }
        }
    }
}
