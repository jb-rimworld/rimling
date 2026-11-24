using System;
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
        Other
    }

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

        static int runId;
        const int TimeoutSeconds = 45;

        // Settings changed: an old result no longer says anything about the new settings.
        public static void Invalidate()
        {
            if (Outcome == TestOutcome.None) return;
            runId++;
            Outcome = TestOutcome.None;
            Detail = null;
        }

        static void Finish(int id, TestOutcome outcome, string detail, double seconds, BillingPath path)
        {
            RimlingMainThread.Enqueue(() =>
            {
                if (id != runId) return;
                Outcome = outcome; Detail = detail; Seconds = seconds; ForPath = path;
                ConnectionTestResult.Last = outcome + " (" + path + ")";
            });
        }

        static void FinishNow(int id, TestOutcome outcome, string detail, BillingPath path)
        {
            if (id != runId) return;
            Outcome = outcome; Detail = detail; Seconds = 0; ForPath = path;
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
            var req = new LlmRequest
            {
                Messages = { LlmMessage.User("Reply with the single word: ok") },
                Temperature = 0f,
                MaxTokens = 32,
                Purpose = "probe",
                Cancel = cts.Token
            };
            Task.Run(() =>
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var resp = backend.Complete(req);
                    double secs = sw.Elapsed.TotalSeconds;
                    if (resp != null && resp.Ok) { Finish(id, TestOutcome.Ok, resp.ModelUsed, secs, path); return; }
                    // The only thing that cancels this request is our own 45 s timer: say "too slow", not "Cancelled".
                    if (cts.IsCancellationRequested) { Finish(id, TestOutcome.Timeout, null, secs, path); return; }
                    string err = resp?.Error ?? "";
                    Finish(id, Classify(err, out string detail), detail, secs, path);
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
            var kind = BrainText.Classify(error);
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
                case TestOutcome.Other: return T("Rimling.Up.Test.Other", string.IsNullOrEmpty(d) ? "?" : SafeText(d));
                default: return "";
            }
        }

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
            if (Outcome != TestOutcome.None && ForPath == s.billingPath) Note(l, Describe(), ColorOf());
        }
    }
}
