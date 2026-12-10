#if RIMLING_PROBE && RW17
// Rimling in-game probe (RimWorld 1.7). TEST ONLY: a local mod that tools/jbmod loads next to Rimling in an isolated profile.
// It drives Rimling's settings window, setup assistant, start-up report, support report, per-tab reset, local-AI search and
// "Test connection" without any AI call: the only server it talks to is the fake one on 127.0.0.1 (tools/fake_ai_server.py).
// Environment (set by tools/run_probe.sh):
//   RIMLING_PROBE        comma list of steps, or "all"
//   RIMLING_PROBE_OUT    result file (one line per check), RIMLING_PROBE_SHOTS screenshot folder
//   RIMLING_FAKE_PORT    port of the fake server that answers /v1/models and /v1/chat/completions
//   RIMLING_DEAD_PORT    a port nothing listens on
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using HarmonyLib;
using Rimling.Core;
using Rimling.Llm;
using Rimling.UI;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Probe
{
    [StaticConstructorOnStartup]
    public static class ProbeMod
    {
        static ProbeMod()
        {
            if (string.IsNullOrEmpty(Env("RIMLING_PROBE"))) return;
            Application.logMessageReceivedThreaded += Driver.OnLog;
            var go = new GameObject("RimlingProbe");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<Driver>();
            Log.Message("[RIMLINGPROBE] loaded, steps: " + Env("RIMLING_PROBE"));
        }

        internal static string Env(string k) { var v = Environment.GetEnvironmentVariable(k); return string.IsNullOrEmpty(v) ? null : v; }
    }

    // A window that only draws Rimling's start-up failure page (what the player sees when the settings page itself failed).
    sealed class FailPageWindow : Window
    {
        public override Vector2 InitialSize => new Vector2(900f, 700f);
        public FailPageWindow() { doCloseX = true; forcePause = false; absorbInputAroundWindow = false; closeOnClickedOutside = false; }
        public override void DoWindowContents(Rect inRect) { StartupFailurePage.Draw(inRect, RimlingMod.Settings); }
    }

    public sealed partial class Driver : MonoBehaviour
    {
        static readonly object gate = new object();
        static readonly List<string> issues = new List<string>();   // red errors and Rimling warnings, in order
        static int errorCount;

        internal static void OnLog(string msg, string stack, LogType type)
        {
            if (type == LogType.Error || type == LogType.Exception || type == LogType.Assert)
            {
                string first = (msg ?? "").Split('\n')[0];
                if (first.Contains("Root level exception in OnGUI") && first.Contains("UIScale")) return;   // vanilla start-up noise
                lock (gate) { errorCount++; issues.Add("ERROR " + Cut(first)); }
            }
            else if (type == LogType.Warning && msg != null && msg.Contains("[Rimling]"))
            {
                // Rimling's UiLog.Warn / RLog.Exception land here: "[Rimling] ui settings tab Advanced: System.X..."
                lock (gate) issues.Add("WARN " + Cut(msg.Split('\n')[0]));
            }
        }

        static string Cut(string s) => s != null && s.Length > 300 ? s.Substring(0, 300) : s;
        static int Mark() { lock (gate) return issues.Count; }
        static List<string> Since(int mark) { lock (gate) return issues.Skip(mark).ToList(); }

        // ---------------------------------------------------------------------------------------------------------- plumbing
        IEnumerator<float> script;
        float waitUntil;
        int checks, fails;
        string outPath, shotDir;
        HashSet<string> steps;
        int fakePort, deadPort;
        string FakeBase => "http://127.0.0.1:" + fakePort + "/v1";

        void Awake()
        {
            outPath = ProbeMod.Env("RIMLING_PROBE_OUT") ?? Path.Combine(Path.GetTempPath(), "rimling_probe_out.txt");
            shotDir = ProbeMod.Env("RIMLING_PROBE_SHOTS");
            int.TryParse(ProbeMod.Env("RIMLING_FAKE_PORT"), out fakePort);
            int.TryParse(ProbeMod.Env("RIMLING_DEAD_PORT"), out deadPort);
            var list = (ProbeMod.Env("RIMLING_PROBE") ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0);
            steps = new HashSet<string>(list);
            try { File.WriteAllText(outPath, ""); } catch { }
            script = Script();
        }

        void Update()
        {
            if (script == null || Time.realtimeSinceStartup < waitUntil) return;
            try
            {
                if (script.MoveNext()) waitUntil = Time.realtimeSinceStartup + script.Current;
                else Finish();
            }
            catch (Exception e)
            {
                Write("FAIL script threw: " + e);
                fails++;
                Finish();
            }
        }

        bool Want(string step) => steps.Contains("all") || steps.Contains(step);

        void Write(string line)
        {
            try { File.AppendAllText(outPath, line + "\n"); } catch { }
            Log.Message("[RIMLINGPROBE] " + line);
        }

        void Check(bool ok, string what) { checks++; if (!ok) fails++; Write((ok ? "ok   " : "FAIL ") + what); }
        void Note(string what) => Write("note " + what);

        static IEnumerable<float> Frames(int n) { for (int i = 0; i < n; i++) yield return 0f; }
        static IEnumerable<float> Seconds(float s) { yield return s; }

        void Shot(string name)
        {
            if (string.IsNullOrEmpty(shotDir)) return;
            try { Directory.CreateDirectory(shotDir); ScreenCapture.CaptureScreenshot(Path.Combine(shotDir, name + ".png")); }
            catch (Exception e) { Note("screenshot failed: " + e.Message); }
        }

        void Finish()
        {
            script = null;
            Write("RESULT " + (fails == 0 ? "PASS" : "FAIL") + " " + checks + " checks, " + fails + " failures");
            try { File.WriteAllText(ProbeMod.Env("JB_PROBE_OUT") ?? outPath + ".probe", "PROBE DONE errors=" + errorCount + " (rimling in-game probe: " + checks + " checks, " + fails + " failures)\n"); } catch { }
            LongEventHandler.ExecuteWhenFinished(() => Root.Shutdown());
        }

        // ---------------------------------------------------------------------------------------------------------- reflection helpers
        static readonly BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        static Type RType(string name) => typeof(RimlingMod).Assembly.GetType(name, true);
        static object GetStatic(Type t, string name) => t.GetField(name, AnyStatic)?.GetValue(null) ?? t.GetProperty(name, AnyStatic)?.GetValue(null);
        static RimlingSettings S => RimlingMod.Settings;

        static readonly Type SettingsUiType = typeof(SettingsUI);
        static FieldInfo TabField => SettingsUiType.GetField("tab", AnyStatic);
        static string[] TabNames => Enum.GetNames(TabField.FieldType);
        static void SelectTab(int i) => TabField.SetValue(null, Enum.ToObject(TabField.FieldType, i));

        static Dialog_ModSettings OpenSettings()
        {
            var dlg = new Dialog_ModSettings(RimlingMod.Instance) { forcePause = false, absorbInputAroundWindow = false, closeOnClickedOutside = false };
            Find.WindowStack.Add(dlg);
            return dlg;
        }

        // ---------------------------------------------------------------------------------------------------------- fake server
        static string HttpText(string url)
        {
            try
            {
                var req = (System.Net.HttpWebRequest)System.Net.WebRequest.Create(url);
                req.Timeout = 3000;
                using (var r = req.GetResponse()) using (var rd = new StreamReader(r.GetResponseStream())) return rd.ReadToEnd();
            }
            catch { return null; }
        }

        string FakeLog() => HttpText("http://127.0.0.1:" + fakePort + "/__log") ?? "";
        int Hits(string path) => Regex.Matches(FakeLog(), "\"p\": \"" + Regex.Escape(path) + "\"").Count;
        void FakeReset() => HttpText("http://127.0.0.1:" + fakePort + "/__reset");

        // ---------------------------------------------------------------------------------------------------------- the script
        IEnumerator<float> Script()
        {
            // wait for a running game
            while (!(Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null && !LongEventHandler.AnyEventNowOrWaiting)) yield return 0f;
            foreach (var w in Seconds(4f)) yield return w;
            // The jbmod probe's day-runner would end the game (and close windows) while this runs: this probe drives instead.
            try
            {
                int removed = Current.Game.components.RemoveAll(c => c.GetType().FullName == "JBProbe.ProbeRunner");
                Note("removed jbmod day runner: " + removed);
                Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            }
            catch (Exception e) { Note("could not pause: " + e.Message); }
            Note("language " + LanguageDatabase.activeLanguage?.folderName + ", screen " + Verse.UI.screenWidth + "x" + Verse.UI.screenHeight + ", ui scale " + Prefs.UIScale.ToString("0.00"));

            if (Want("startup")) foreach (var w in StepStartup()) yield return w;
            if (Want("setup")) foreach (var w in StepSetup()) yield return w;
            if (Want("silence")) foreach (var w in StepSilence()) yield return w;
            if (Want("ui")) foreach (var w in StepUi()) yield return w;
            if (Want("mic")) foreach (var w in StepMic()) yield return w;
            if (Want("wizardwalk")) foreach (var w in StepWizardWalk()) yield return w;
            if (Want("localai")) foreach (var w in StepLocalAi()) yield return w;
            if (Want("conn")) foreach (var w in StepConn()) yield return w;
            if (Want("cli")) foreach (var w in StepCli()) yield return w;
            if (Want("localtools")) foreach (var w in StepLocalTools()) yield return w;
            if (Want("reset")) foreach (var w in StepReset()) yield return w;
            if (Want("report")) foreach (var w in StepReport()) yield return w;
            if (Want("failpage")) foreach (var w in StepFailPage()) yield return w;
            if (Want("wizardpersist")) foreach (var w in StepWizardPersist()) yield return w;
            if (Want("gallery")) foreach (var w in StepGallery()) yield return w;
            if (Want("clip")) foreach (var w in StepClip()) yield return w;
        }

        // ---- start-up report, patch isolation -------------------------------------------------------------------------
        IEnumerable<float> StepStartup()
        {
            Write("== startup");
            var patches = StartupReport.Snapshot(StartupReport.AreaPatch);
            var bad = patches.Where(p => !p.Ok).ToList();
            bool probeBuild = typeof(RimlingMod).Assembly.GetType("Rimling.Core.ProbeFailingPatch") != null;
            Note("patch classes: " + patches.Count + " listed, " + patches.Count(p => p.Ok) + " applied, " + bad.Count + " skipped, " + StartupReport.PatchMethodsApplied + " methods");
            Check(patches.Count > 0, "the start-up report lists the patch classes (" + string.Join(", ", patches.Select(p => p.Name).Take(5)) + ", ...)");
            Check(patches.All(p => !string.IsNullOrEmpty(p.Name)), "every entry has a name");
            Check(!StartupReport.CoreFailed, "no core start-up step failed (" + string.Join(", ", StartupReport.Snapshot(StartupReport.AreaCore).Where(i => !i.Ok).Select(i => i.Name)) + ")");
            int modBad = StartupReport.Count(StartupReport.AreaModule, false);
            Check(modBad == 0, "all " + StartupReport.Count(StartupReport.AreaModule, true) + " modules started (failed: " + modBad + ")");
            if (probeBuild)
            {
                Check(bad.Count == 1 && bad[0].Name == "ProbeFailingPatch", "the deliberately failing patch class is the only one skipped: " + string.Join(", ", bad.Select(b => b.Name + " (" + b.Detail + ")")));
                Check(bad.Count == 1 && !string.IsNullOrWhiteSpace(bad[0].Detail), "the skipped class says why");
                Check(StartupReport.AnyProblem, "the report knows there is a problem (status line turns yellow)");
                int ok = patches.Count(p => p.Ok);
                Check(ok >= 20, "the other patch classes still applied (" + ok + ")");
                var mine = Harmony.GetAllPatchedMethods().Where(m => { var pi = Harmony.GetPatchInfo(m); return pi != null && pi.Owners.Contains("juliusberger00.rimling"); }).ToList();
                Check(mine.Count > 0 && mine.Count <= StartupReport.PatchMethodsApplied, "Harmony really holds Rimling patches on " + mine.Count + " game methods (report says " + StartupReport.PatchMethodsApplied + ")");
                bool failedOneHasNone = !Harmony.GetAllPatchedMethods().Any(m => { var pi = Harmony.GetPatchInfo(m); return pi != null && pi.Postfixes.Any(x => x.PatchMethod.DeclaringType?.Name == "ProbeFailingPatch"); });
                Check(failedOneHasNone, "nothing of the failing class is installed");
            }
            else Check(bad.Count == 0, "release build: no patch class skipped (" + patches.Count(p => p.Ok) + " of " + patches.Count + ")");
            // the support report lists the failure as well
            string rep = SupportReport.Build();
            Check(rep.Contains("patch classes applied: " + patches.Count(p => p.Ok) + " of " + patches.Count), "support report: patch counts");
            if (probeBuild) Check(rep.Contains("FAILED [patch] ProbeFailingPatch"), "support report lists the skipped class");
            yield break;
        }

        // ---- configure fake values ------------------------------------------------------------------------------------
        object originalTargets;
        IEnumerable<float> StepSetup()
        {
            Write("== setup");
            var s = S;
            var targetsField = typeof(LocalAiProbe).GetField("Targets", AnyStatic);
            originalTargets = targetsField.GetValue(null);
            var tType = typeof(LocalAiProbe).GetNestedType("Target", BindingFlags.NonPublic | BindingFlags.Public);
            var one = Array.CreateInstance(tType, 1);
            var t = Activator.CreateInstance(tType);
            tType.GetField("Name").SetValue(t, "Ollama");
            tType.GetField("BaseUrl").SetValue(t, FakeBase);
            one.SetValue(t, 0);
            targetsField.SetValue(null, one);
            s.billingPath = BillingPath.Custom;
            s.customTextBaseUrl = FakeBase;
            s.customTextModel = "ok";
            SettingsApplier.MarkApi();
            FakeReset();
            Note("billing path Custom -> " + FakeBase + ", local search pointed at the fake server");
            yield break;
        }

        // ---- no probing and no requests while no window is open ---------------------------------------------------------
        IEnumerable<float> StepSilence()
        {
            Write("== silence (nothing open)");
            foreach (var w in Seconds(12f)) yield return w;
            Check(!LocalAiProbe.EverProbed && !LocalAiProbe.Probing, "no local-AI probe ran while no window was open");
            Check(Hits("/v1/models") == 0, "fake server saw no /v1/models request");
            Check(Hits("/v1/chat/completions") == 0, "fake server saw no chat request");
        }

        // ---- settings window, every tab, two screen sizes ---------------------------------------------------------------
        IEnumerable<float> StepUi()
        {
            Write("== settings window");
            var scales = new[] { new { Scale = 1.0f, Tag = "1920x1080" }, new { Scale = 1.5f, Tag = "1280x720" } };
            string lang = LanguageDatabase.activeLanguage?.folderName.Split(' ')[0].ToLowerInvariant() ?? "x";
            foreach (var sc in scales)
            {
                Prefs.UIScale = sc.Scale;
                foreach (var w in Frames(3)) yield return w;
                Note(sc.Tag + ": logical screen " + Verse.UI.screenWidth + "x" + Verse.UI.screenHeight);
                int mark = Mark();
                var dlg = OpenSettings();
                foreach (var w in Frames(4)) yield return w;
                Check(dlg.IsOpen, sc.Tag + ": settings window opened");
                var wr = dlg.windowRect;
                Check(wr.x >= -0.5f && wr.y >= -0.5f && wr.xMax <= Verse.UI.screenWidth + 0.5f && wr.yMax <= Verse.UI.screenHeight + 0.5f, sc.Tag + ": window " + wr.width.ToString("0") + "x" + wr.height.ToString("0") + " at (" + wr.x.ToString("0") + "," + wr.y.ToString("0") + ") inside the " + Verse.UI.screenWidth + "x" + Verse.UI.screenHeight + " screen");
                var names = TabNames;
                for (int i = 0; i < names.Length; i++)
                {
                    int m2 = Mark();
                    SelectTab(i);
                    foreach (var w in Frames(3)) yield return w;
                    if (i == 0) foreach (var w in Seconds(2.5f)) yield return w;   // let the local-AI search answer
                    Shot("ui_" + lang + "_" + sc.Tag + "_" + i + "_" + names[i]);
                    foreach (var w in Frames(3)) yield return w;
                    var now = Since(m2);
                    Check(now.Count == 0 && dlg.IsOpen, sc.Tag + ": tab " + names[i] + " drawn without errors or warnings" + (now.Count > 0 ? " -> " + string.Join(" | ", now) : ""));
                    if (names[i] == "Advanced")
                    {
                        var scrolls = (System.Collections.IDictionary)SettingsUiType.GetField("scrolls", AnyStatic).GetValue(null);
                        foreach (System.Collections.DictionaryEntry kv in scrolls)
                            if (kv.Key.ToString() == "Advanced") ((ScrollListing)kv.Value).Position = new Vector2(0f, 100000f);
                        foreach (var w in Frames(4)) yield return w;
                        Shot("ui_" + lang + "_" + sc.Tag + "_" + i + "_Advanced_bottom");
                        foreach (var w in Frames(3)) yield return w;
                    }
                }
                Check(Since(mark).Count == 0, sc.Tag + ": all " + names.Length + " tabs together: nothing logged");
                dlg.Close();
                foreach (var w in Frames(3)) yield return w;
            }
            Prefs.UIScale = 1.0f;
            SelectTab(0);
        }

        // ---- microphone absent on 1.7 -----------------------------------------------------------------------------------
        IEnumerable<float> StepMic()
        {
            Write("== microphone on 1.7");
            Check(!Rimling.Voice.VoiceService.MicSupported, "VoiceService.MicSupported is false on this build");
            Check(!UiUtil.MicSupported, "UiUtil.MicSupported is false");
            int mark = Mark();
            RimlingServices.Chat?.Open();
            foreach (var w in Seconds(2f)) yield return w;
            Shot("chat_window");
            foreach (var w in Frames(3)) yield return w;
            Check(RimlingServices.Chat != null && RimlingServices.Chat.IsOpen, "chat window opens");
            Check(Since(mark).Count == 0, "chat window drew without errors or warnings" + (Since(mark).Count > 0 ? " -> " + string.Join(" | ", Since(mark)) : ""));
            RimlingServices.Chat?.Close();
            foreach (var w in Frames(3)) yield return w;
        }

        // ---- setup assistant: every step, two sizes ---------------------------------------------------------------------
        IEnumerable<float> StepWizardWalk()
        {
            Write("== setup assistant walk-through");
            string lang = LanguageDatabase.activeLanguage?.folderName.Split(' ')[0].ToLowerInvariant() ?? "x";
            foreach (var sc in new[] { new { Scale = 1.0f, Tag = "1920x1080" }, new { Scale = 1.5f, Tag = "1280x720" } })
            {
                Prefs.UIScale = sc.Scale;
                foreach (var w in Frames(3)) yield return w;
                int mark = Mark();
                var dlg = new Dialog_RimlingSetup { forcePause = false, absorbInputAroundWindow = false };
                Find.WindowStack.Add(dlg);
                foreach (var w in Frames(4)) yield return w;
                var idxF = typeof(Dialog_RimlingSetup).GetField("index", BindingFlags.NonPublic | BindingFlags.Instance);
                var stepsF = (System.Collections.IList)typeof(Dialog_RimlingSetup).GetField("steps", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(dlg);
                var wr = dlg.windowRect;
                Check(wr.xMin >= -0.5f && wr.yMin >= -0.5f && wr.xMax <= Verse.UI.screenWidth + 0.5f && wr.yMax <= Verse.UI.screenHeight + 0.5f, sc.Tag + ": assistant window " + wr.width.ToString("0") + "x" + wr.height.ToString("0") + " inside the screen");
                for (int i = 0; i < stepsF.Count; i++)
                {
                    idxF.SetValue(dlg, i);
                    foreach (var w in Frames(3)) yield return w;
                    if (stepsF[i].ToString() == "Path") foreach (var w in Seconds(2.5f)) yield return w;
                    Shot("wizard_" + lang + "_" + sc.Tag + "_" + i + "_" + stepsF[i]);
                    foreach (var w in Frames(3)) yield return w;
                }
                Check(dlg.IsOpen, sc.Tag + ": assistant still open after " + stepsF.Count + " steps");
                Check(Since(mark).Count == 0, sc.Tag + ": all assistant steps drew without errors or warnings" + (Since(mark).Count > 0 ? " -> " + string.Join(" | ", Since(mark)) : ""));
                dlg.Close();
                foreach (var w in Frames(3)) yield return w;
            }
            Prefs.UIScale = 1.0f;
            Check(Hits("/v1/chat/completions") == 0, "walking through the assistant sent no chat request");
        }

        // ---- local AI card ----------------------------------------------------------------------------------------------
        IEnumerable<float> StepLocalAi()
        {
            Write("== local AI search");
            var s = S;
            // (1) found: the fake server answers with 3 ids, one of them an embedding model
            Check(Hits("/v1/models") >= 1, "the search asked the fake server while windows were open (" + Hits("/v1/models") + " requests so far)");
            var found = LocalAiProbe.Found;
            Check(found.Count == 1 && found[0].Models.Count == 2, "found 1 server with 2 chat models, embedding model left out (" + string.Join("; ", found.Select(f => f.Name + ": " + string.Join(",", f.Models))) + ")");
            if (found.Count == 1)
            {
                var cardT = typeof(LocalAiCard);
                var onClick = cardT.GetMethod("OnClick", AnyStatic);
                var apply = cardT.GetMethod("Apply", AnyStatic);
                // clicking with two models offers a menu
                int mark = Mark();
                onClick.Invoke(null, new object[] { s, found });
                var menu = Find.WindowStack.WindowOfType<FloatMenu>();   // the menu closes itself when the mouse is far away: look at once
                Check(menu != null, "clicking the card with two models opens a menu");
                foreach (var w in Frames(3)) yield return w;
                if (menu != null) Find.WindowStack.TryRemove(menu, false);
                // choosing one fills in the own-provider settings
                s.billingPath = BillingPath.OpenRouter; s.customTextBaseUrl = ""; s.customTextModel = ""; s.customContextTokens = 65536; s.customMaxOutputTokens = 16384;
                apply.Invoke(null, new object[] { s, found[0], found[0].Models[0] });
                Check(s.billingPath == BillingPath.Custom && s.customTextBaseUrl == FakeBase && s.customTextModel == found[0].Models[0], "choosing a model sets path Custom, address and model");
                Check(s.customContextTokens == 32768 && s.customMaxOutputTokens == 4096, "default limits lowered to 32768 / 4096");
                s.customContextTokens = 12345; s.customMaxOutputTokens = 999;
                apply.Invoke(null, new object[] { s, found[0], found[0].Models[1] });
                Check(s.customContextTokens == 12345 && s.customMaxOutputTokens == 999, "limits the player changed are left alone");
                Check(Since(mark).Count == 0, "no error or warning while clicking" + (Since(mark).Count > 0 ? " -> " + string.Join(" | ", Since(mark)) : ""));
                s.customTextModel = "ok"; s.customContextTokens = 65536; s.customMaxOutputTokens = 16384;
            }
            // (2) rate limit while the window is open, then silence after it is closed
            SelectTab(0);
            var dlg = OpenSettings();
            int before = Hits("/v1/models");
            float t0 = Time.realtimeSinceStartup;
            foreach (var w in Seconds(24f)) yield return w;
            int during = Hits("/v1/models") - before;
            Check(during >= 2 && during <= 4, "Connection tab open for " + (Time.realtimeSinceStartup - t0).ToString("0") + " s: " + during + " searches (limit: one per 10 s)");
            dlg.Close();
            foreach (var w in Seconds(1f)) yield return w;
            int afterClose = Hits("/v1/models");
            foreach (var w in Seconds(13f)) yield return w;
            Check(Hits("/v1/models") == afterClose, "no further search 13 s after the window was closed");
            // (3) nothing answers
            var tf = typeof(LocalAiProbe).GetField("Targets", AnyStatic);
            var arr = (Array)tf.GetValue(null);
            arr.GetValue(0).GetType().GetField("BaseUrl").SetValue(arr.GetValue(0), "http://127.0.0.1:" + deadPort + "/v1");
            dlg = OpenSettings();
            SelectTab(0);
            foreach (var w in Seconds(1f)) yield return w;
            LocalAiProbe.Touch(true);
            int guard = 0;
            while (LocalAiProbe.Probing && guard++ < 600) yield return 0f;
            foreach (var w in Seconds(1.5f)) yield return w;
            Check(LocalAiProbe.Found.Count == 0 && LocalAiProbe.EverProbed, "nothing listening: no server found");
            Shot("localai_none");
            foreach (var w in Frames(3)) yield return w;
            dlg.Close();
            // (4) the real addresses (Ollama 11434, LM Studio 1234): a read-only GET on this computer
            tf.SetValue(null, originalTargets);
            dlg = OpenSettings(); SelectTab(0);
            foreach (var w in Seconds(1f)) yield return w;
            LocalAiProbe.Touch(true);
            guard = 0;
            while (LocalAiProbe.Probing && guard++ < 600) yield return 0f;
            foreach (var w in Seconds(1.5f)) yield return w;
            var real = LocalAiProbe.Found;
            Note("real default addresses: " + (real.Count == 0 ? "no server" : string.Join("; ", real.Select(f => f.Name + " with " + f.Models.Count + " chat models"))));
            Shot("localai_real");
            foreach (var w in Frames(3)) yield return w;
            dlg.Close();
            // back to the fake server
            Array back = Array.CreateInstance(arr.GetType().GetElementType(), 1);
            var again = Activator.CreateInstance(arr.GetType().GetElementType());
            again.GetType().GetField("Name").SetValue(again, "Ollama");
            again.GetType().GetField("BaseUrl").SetValue(again, FakeBase);
            back.SetValue(again, 0);
            tf.SetValue(null, back);
            s.billingPath = BillingPath.Custom; s.customTextBaseUrl = FakeBase; s.customTextModel = "ok";
        }

        // ---- Test connection against the fake server only ---------------------------------------------------------------
        IEnumerable<float> StepConn()
        {
            Write("== test connection");
            var s = S;
            Check(Hits("/v1/chat/completions") == 0, "before the button: no chat request at all (settings, tabs, assistant, local search all ran)");
            Check(ConnectionTest.Outcome == TestOutcome.None, "no test result before the button");
            var dlg = OpenSettings();
            SelectTab(2);   // Custom
            foreach (var w in Frames(3)) yield return w;
            Shot("conn_before");
            foreach (var w in Frames(3)) yield return w;
            var cases = new[]
            {
                new { Model = "ok", Expect = TestOutcome.Ok, Shot = true },
                new { Model = "s401", Expect = TestOutcome.BadKey, Shot = true },
                new { Model = "s402", Expect = TestOutcome.NoCredit, Shot = false },
                new { Model = "s404", Expect = TestOutcome.ModelMissing, Shot = false },
                new { Model = "s429", Expect = TestOutcome.RateLimited, Shot = true },
                new { Model = "empty", Expect = TestOutcome.OkEmpty, Shot = true },
                new { Model = "s500", Expect = TestOutcome.Other, Shot = false },
            };
            foreach (var c in cases)
            {
                s.customTextModel = c.Model;
                FakeReset();
                ConnectionTest.Invalidate();
                ConnectionTest.Start(s);
                int g = 0;
                while (ConnectionTest.Running && g++ < 3000) yield return 0f;
                foreach (var w in Seconds(0.3f)) yield return w;
                string text = ConnectionTest.Describe();
                int posts = Hits("/v1/chat/completions");
                Check(ConnectionTest.Outcome == c.Expect, "model '" + c.Model + "': outcome " + ConnectionTest.Outcome + " (expected " + c.Expect + "), " + posts + " request(s), sentence: " + text);
                Check(!string.IsNullOrWhiteSpace(text), "model '" + c.Model + "': a sentence for the player");
                if (c.Shot) { foreach (var w in Frames(3)) yield return w; Shot("conn_" + c.Model); foreach (var w in Frames(3)) yield return w; }
            }
            // result is cleared when a connection setting changes
            s.customTextModel = "ok"; ConnectionTest.Start(s);
            { int g = 0; while (ConnectionTest.Running && g++ < 3000) yield return 0f; }
            Check(ConnectionTest.Outcome == TestOutcome.Ok, "ok again");
            SettingsApplier.MarkApi();
            Check(ConnectionTest.Outcome == TestOutcome.None, "changing a connection setting clears the result");
            // address nobody listens on (this computer): the sentence names it
            s.customTextBaseUrl = "http://127.0.0.1:" + deadPort + "/v1";
            FakeReset();
            ConnectionTest.Start(s);
            { int g = 0; while (ConnectionTest.Running && g++ < 3000) yield return 0f; }
            string unreach = ConnectionTest.Describe();
            Check(ConnectionTest.Outcome == TestOutcome.Unreachable && unreach.Contains("127.0.0.1:" + deadPort), "unreachable local port: " + ConnectionTest.Outcome + " - " + unreach);
            foreach (var w in Frames(3)) yield return w;
            Shot("conn_unreachable");
            foreach (var w in Frames(3)) yield return w;
            // incomplete setups answer without any network
            s.customTextBaseUrl = ""; ConnectionTest.Start(s);
            Check(ConnectionTest.Outcome == TestOutcome.CustomIncomplete, "own provider without address: " + ConnectionTest.Outcome + " - " + ConnectionTest.Describe());
            s.billingPath = BillingPath.OpenRouter; s.openRouterKey = ""; ConnectionTest.Start(s);
            Check(ConnectionTest.Outcome == TestOutcome.NoKey, "OpenRouter without key: " + ConnectionTest.Outcome + " - " + ConnectionTest.Describe());
            s.billingPath = BillingPath.None; ConnectionTest.Start(s);
            Check(ConnectionTest.Outcome == TestOutcome.NotSetUp, "no connection chosen: " + ConnectionTest.Outcome + " - " + ConnectionTest.Describe());
            Check(Hits("/v1/chat/completions") == 0, "those three incomplete cases sent nothing");
            // slow server: gives up after 45 s with a sentence
            s.billingPath = BillingPath.Custom; s.customTextBaseUrl = FakeBase; s.customTextModel = "slow";
            ConnectionTest.Invalidate();
            float t0 = Time.realtimeSinceStartup;
            ConnectionTest.Start(s);
            { int g = 0; while (ConnectionTest.Running && g++ < 100000) yield return 0f; }
            float took = Time.realtimeSinceStartup - t0;
            Check(ConnectionTest.Outcome == TestOutcome.Timeout && took > 40f && took < 55f, "slow server: " + ConnectionTest.Outcome + " after " + took.ToString("0.0") + " s - " + ConnectionTest.Describe());
            foreach (var w in Frames(3)) yield return w;
            Shot("conn_timeout");
            foreach (var w in Frames(3)) yield return w;
            dlg.Close();
            s.customTextModel = "ok"; ConnectionTest.Invalidate();
        }

        // ---- subscription program missing -------------------------------------------------------------------------------
        IEnumerable<float> StepCli()
        {
            Write("== subscription program");
            var s = S;
            FakeReset();
            // forget what the Subscription tab learned earlier in this run (it looks at every program when it is drawn)
            foreach (var fn in new[] { "status", "checkedAt", "busy" })
            {
                var o = typeof(CliHealth).GetField(fn, AnyStatic).GetValue(null);
                o.GetType().GetMethod("Clear").Invoke(o, null);
            }
            // pure state checks (nothing is spawned)
            s.billingPath = BillingPath.Cli; s.cliKind = CliKind.Antigravity; s.cliAgyConsent = false;
            Check(CliHealth.StateFor(s) == CliState.NeedsConsent && ConnectionStatus.ColorFor(s) == UiUtil.Warn, "Antigravity without consent: state " + CliHealth.StateFor(s) + ", yellow");
            s.cliKind = CliKind.ClaudeCompatible; s.cliCompatKey = "";
            Check(CliHealth.StateFor(s) == CliState.NeedsKey && ConnectionStatus.ColorFor(s) == UiUtil.Warn, "Claude-compatible without key: state " + CliHealth.StateFor(s) + ", yellow");
            // a program that is not installed on this computer
            s.cliKind = CliKind.QwenCode; s.cliPathOverride = "";
            Check(CliHealth.Get(CliKind.QwenCode) == null && CliHealth.StateFor(s) == CliState.Unknown, "not looked at yet: state Unknown");
            Check(ConnectionStatus.ColorFor(s) == UiUtil.Grey, "status line is grey while nothing is known");
            string lineBefore = ConnectionStatus.Line(s, "ready text");
            Note("line before the check: " + lineBefore);
            Check(s.HasChatBackendConfigured(), "Unknown counts as usable (nothing known against it)");
            var dlg = OpenSettings();
            SelectTab(0);
            foreach (var w in Frames(3)) yield return w;
            Shot("cli_unknown");
            int g = 0;
            while (CliHealth.Get(CliKind.QwenCode) == null && g++ < 3000) yield return 0.1f;
            foreach (var w in Frames(4)) yield return w;
            var st = CliHealth.Get(CliKind.QwenCode);
            Check(st != null && !st.Found, "detection found no program 'qwen' (found=" + (st != null && st.Found) + ")");
            Check(CliHealth.StateFor(s) == CliState.ProgramMissing, "state ProgramMissing");
            Check(ConnectionStatus.ColorFor(s) == UiUtil.Bad, "status line is red");
            Check(!s.HasChatBackendConfigured(), "chat does not count as configured");
            Note("line after the check: " + ConnectionStatus.Line(s, "ready text"));
            Shot("cli_missing_connection");
            SelectTab(1);
            foreach (var w in Frames(4)) yield return w;
            Shot("cli_missing_subscription");
            foreach (var w in Frames(3)) yield return w;
            dlg.Close();
            // the test button on the CLI path only looks, it asks nothing
            ConnectionTest.Start(s);
            g = 0; while (ConnectionTest.Running && g++ < 3000) yield return 0.1f;
            Check(ConnectionTest.Outcome == TestOutcome.CliMissing, "Test connection on the missing program: " + ConnectionTest.Outcome + " - " + ConnectionTest.Describe());
            Check(Hits("/v1/chat/completions") == 0, "no chat request on the subscription path");
            s.billingPath = BillingPath.Custom; s.cliKind = CliKind.ClaudeCode;
            ConnectionTest.Invalidate();
        }

        // ---- per-tab reset keeps keys -----------------------------------------------------------------------------------
        IEnumerable<float> StepReset()
        {
            Write("== per-tab reset");
            var s = S;
            Check(SettingsReset.SettingsResetCheck().Count == 0, "every field named in the reset table exists (" + string.Join(",", SettingsReset.SettingsResetCheck()) + ")");
            var unassigned = SettingsReset.Unassigned();
            Note("fields on no tab and not on the kept list: " + (unassigned.Count == 0 ? "(none)" : string.Join(", ", unassigned)));
            string FAKE_OR = "sk-or-v1-FAKE0123456789abcdef0123456789abcdef", FAKE_C = "FAKE-custom-key-7777", FAKE_COMPAT = "FAKE-compat-key-5555";
            s.openRouterKey = FAKE_OR; s.customTextKey = FAKE_C; s.cliCompatKey = FAKE_COMPAT; s.customSttKey = "FAKE-stt-1"; s.customTtsKey = "FAKE-tts-1";
            s.billingPath = BillingPath.Custom; s.cliKind = CliKind.Codex;
            var fresh = new RimlingSettings();
            var T = typeof(RimlingSettings);
            var groupsF = typeof(SettingsReset).GetField("Fields", AnyStatic);
            var table = (Dictionary<SettingsReset.Group, string[]>)groupsF.GetValue(null);
            // make EVERY listed field non-default
            int changed = 0, skipped = 0;
            foreach (var kv in table)
                foreach (var name in kv.Value)
                {
                    if (name == "skin") continue;   // an invalid skin name only makes the creature log its fallback
                    var f = T.GetField(name);
                    if (f == null) continue;
                    if (!Perturb(f, s)) skipped++; else changed++;
                }
            s.mcpEnabled = false;   // never start the MCP server in a test
            Note("made " + changed + " fields non-default, " + skipped + " could not be changed");
            var keptNames = SettingsReset.Kept;
            foreach (var g in table.Keys)
            {
                var before = Snapshot(s);
                int mark = Mark();
                SettingsReset.Reset(s, g);
                foreach (var w in Frames(2)) yield return w;
                var after = Snapshot(s);
                var listed = new HashSet<string>(table[g]);
                var notDefault = listed.Where(n => !Equals(T.GetField(n).GetValue(s), T.GetField(n).GetValue(fresh)) && n != "mcpEnabled").ToList();
                Check(notDefault.Count == 0, g + ": every field of this tab is at its default" + (notDefault.Count > 0 ? " (not: " + string.Join(",", notDefault) + ")" : ""));
                var disturbed = after.Where(kv => !listed.Contains(kv.Key) && !Equals(kv.Value, before[kv.Key])).Select(kv => kv.Key).ToList();
                Check(disturbed.Count == 0, g + ": nothing outside this tab changed" + (disturbed.Count > 0 ? " (changed: " + string.Join(",", disturbed) + ")" : ""));
                Check(s.openRouterKey == FAKE_OR && s.customTextKey == FAKE_C && s.cliCompatKey == FAKE_COMPAT && s.customSttKey == "FAKE-stt-1" && s.customTtsKey == "FAKE-tts-1", g + ": all keys kept");
                Check(s.billingPath == BillingPath.Custom && s.cliKind == CliKind.Codex, g + ": connection and program choice kept");
                Check(Since(mark).Count == 0, g + ": no error or warning" + (Since(mark).Count > 0 ? " -> " + string.Join(" | ", Since(mark)) : ""));
                // put the tab's fields back to non-default for the next group's "nothing else changed" check
            }
        }

        static bool Perturb(FieldInfo f, RimlingSettings s)
        {
            var t = f.FieldType; var v = f.GetValue(s);
            if (f.IsInitOnly || f.IsLiteral) return false;
            if (t == typeof(bool)) f.SetValue(s, !(bool)v);
            else if (t == typeof(int)) f.SetValue(s, (int)v + 7);
            else if (t == typeof(float)) f.SetValue(s, (float)v + 0.37f);
            else if (t == typeof(double)) f.SetValue(s, (double)v + 0.37);
            else if (t == typeof(string)) f.SetValue(s, ((string)v ?? "") + "x");
            else if (t.IsEnum)
            {
                var vals = Enum.GetValues(t);
                if (vals.Length < 2) return false;
                f.SetValue(s, vals.GetValue(((int)Array.IndexOf(vals, v) + 1) % vals.Length));
            }
            else return false;
            return true;
        }

        static Dictionary<string, object> Snapshot(RimlingSettings s)
        {
            var d = new Dictionary<string, object>();
            foreach (var f in typeof(RimlingSettings).GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                if (f.FieldType.IsPrimitive || f.FieldType == typeof(string) || f.FieldType.IsEnum) d[f.Name] = f.GetValue(s);
            }
            return d;
        }

        // ---- support report ---------------------------------------------------------------------------------------------
        IEnumerable<float> StepReport()
        {
            Write("== support report");
            var s = S;
            const string KEY_OR = "sk-or-v1-FAKEREPORT0123456789abcdefABCDEF", KEY_C = "FAKE-custom-report-key-424242", KEY_COMPAT = "FAKE-compat-report-key-131313";
            const string URL = "https://reportuser:hunter2pass@llm.internal.example.invalid:8443/v1/secretpath";
            string userName = Environment.UserName ?? "";
            string cliPath = "/Users/" + userName + "/secret-tools/bin/qwen";
            const string CHAT = "CHATTEXT-UNIQUE-purple-giraffe-77";
            s.openRouterKey = KEY_OR; s.customTextKey = KEY_C; s.cliCompatKey = KEY_COMPAT;
            s.customTextBaseUrl = URL; s.customTextModel = "my-private-model-name";
            s.cliPathOverride = cliPath;
            // chat text: a log line and the clipboard path are the nearest things a player's chat can reach; also seed it into the session log API if present
            try { RLog.Msg("player said: " + CHAT); } catch { }
            string rep = SupportReport.Build();
            File.WriteAllText(outPath + ".supportreport.txt", rep);
            Note("support report is " + rep.Length + " chars, " + rep.Split('\n').Length + " lines (saved next to the result file)");
            void NoneOf(string what, params string[] needles)
            {
                foreach (var n in needles)
                    if (!string.IsNullOrEmpty(n)) Check(rep.IndexOf(n, StringComparison.OrdinalIgnoreCase) < 0, "report does not contain " + what + " ('" + (n.Length > 14 ? n.Substring(0, 14) + "..." : n) + "')");
            }
            NoneOf("the OpenRouter key", KEY_OR, KEY_OR.Substring(0, 20), KEY_OR.Substring(KEY_OR.Length - 12));
            NoneOf("the own provider key", KEY_C, "report-key-424242");
            NoneOf("the Claude-compatible key", KEY_COMPAT, "report-key-131313");
            NoneOf("the address", URL, "llm.internal", "example.invalid", "secretpath", "hunter2", "reportuser", "8443");
            NoneOf("the CLI path", cliPath, "secret-tools");
            Check(rep.Contains("my-private-model-name"), "(decision) model names are in the report on purpose: they are what support needs, not a secret");
            NoneOf("the user name or a home path", userName, "/Users/", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "/private/tmp", "claude-501");
            NoneOf("chat text", CHAT, "purple-giraffe");
            Check(rep.Contains("remote address"), "report says 'remote address' for the address");
            Check(rep.Contains("Rimling support report") && rep.Contains("== Setup ==") && rep.Contains("== Start-up ==") && rep.Contains("== Optional parts =="), "report has its four parts");
            Check(rep.Contains("Game: ") && rep.Contains("Harmony: ") && rep.Contains("Rimling: "), "report names the versions");
            Check(rep.Contains("microphone supported here: no"), "report says the microphone is not supported here");
            // a local address is shown as host:port
            s.customTextBaseUrl = "http://127.0.0.1:11434/v1";
            string rep2 = SupportReport.Build();
            Check(rep2.Contains("local (127.0.0.1:11434)"), "a local address shows as local (host:port)");
            // the redactor on its own
            string red = SupportReport.Redact("key=" + KEY_OR + " home=" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + "/x user=" + userName);
            Check(!red.Contains("FAKEREPORT") && !red.Contains(userName), "Redact removes key-shaped tokens, the home folder and the user name");
            s.openRouterKey = ""; s.customTextKey = ""; s.cliCompatKey = ""; s.cliPathOverride = ""; s.customTextBaseUrl = FakeBase; s.customTextModel = "ok";
            yield break;
        }

        // ---- the failure page -------------------------------------------------------------------------------------------
        IEnumerable<float> StepFailPage()
        {
            Write("== failure page");
            Prefs.UIScale = 1.5f;
            foreach (var w in Frames(3)) yield return w;
            int mark = Mark();
            var win = new FailPageWindow();
            Find.WindowStack.Add(win);
            foreach (var w in Frames(4)) yield return w;
            Shot("failpage_1280x720");
            foreach (var w in Frames(3)) yield return w;
            Check(win.IsOpen && Since(mark).Count == 0, "failure page drew" + (Since(mark).Count > 0 ? " -> " + string.Join(" | ", Since(mark)) : ""));
            win.Close();
            Prefs.UIScale = 1.0f;
            foreach (var w in Frames(3)) yield return w;
        }

        // ---- "Do not ask again" persists; the assistant opens by itself at the main menu only when not dismissed ----------
        IEnumerable<float> StepWizardPersist()
        {
            Write("== setup assistant opt-out");
            var s = S;
            s.firstRunDone = false; s.wizardDismissed = false;
            // what the checkbox does
            s.wizardDismissed = true; SettingsApplier.MarkSave(); SettingsApplier.Flush(true);
            foreach (var w in Seconds(1f)) yield return w;
            string cfg = Path.Combine(GenFilePaths.ConfigFolderPath, GenText.SanitizeFilename(string.Format("Mod_{0}_{1}.xml", RimlingMod.Content.FolderName, "RimlingMod")));
            Check(File.Exists(cfg), "settings file written: " + Path.GetFileName(cfg));
            string xml = File.Exists(cfg) ? File.ReadAllText(cfg) : "";
            Check(Regex.IsMatch(xml, "<wizardDismissed>\\s*True\\s*</wizardDismissed>"), "file contains wizardDismissed = True");
            RimlingSettings reread = null;
            try { reread = LoadedModManager.ReadModSettings<RimlingSettings>(RimlingMod.Content.FolderName, "RimlingMod"); } catch (Exception e) { Note("re-read threw " + e.Message); }
            Check(reread != null && reread.wizardDismissed && !reread.firstRunDone, "a fresh read of the file gives wizardDismissed = true");
            Check(!xml.Contains(s.openRouterKey ?? "\u0001") || string.IsNullOrEmpty(s.openRouterKey), "(file holds no key: none set at this point)");
            // back to the main menu: dismissed -> the assistant must not open
            int mark = Mark();
            GenScene.GoToMainMenu();
            float t0 = Time.realtimeSinceStartup;
            while (!(Current.ProgramState == ProgramState.Entry && !LongEventHandler.AnyEventNowOrWaiting) && Time.realtimeSinceStartup - t0 < 90f) yield return 0.2f;
            Check(Current.ProgramState == ProgramState.Entry, "back at the main menu");
            Check(Find.WindowStack.WindowOfType<Dialog_RimlingSetup>() == null, "main menu: no assistant yet");
            foreach (var w in Seconds(9f)) yield return w;
            Check(Find.WindowStack.WindowOfType<Dialog_RimlingSetup>() == null, "dismissed: the assistant did NOT open by itself within 9 s at the main menu");
            // control: untick -> it opens (proves the test could have seen it)
            s.wizardDismissed = false; SettingsApplier.MarkSave(); SettingsApplier.Flush(true);
            t0 = Time.realtimeSinceStartup;
            while (Find.WindowStack.WindowOfType<Dialog_RimlingSetup>() == null && Time.realtimeSinceStartup - t0 < 15f) yield return 0.25f;
            Check(Find.WindowStack.WindowOfType<Dialog_RimlingSetup>() != null, "control: not dismissed -> the assistant opens by itself at the main menu (" + (Time.realtimeSinceStartup - t0).ToString("0.0") + " s)");
            foreach (var w in Seconds(1.5f)) yield return w;
            Shot("wizard_mainmenu");
            foreach (var w in Frames(3)) yield return w;
            Check(Since(mark).Count == 0, "main menu phase: no error or warning" + (Since(mark).Count > 0 ? " -> " + string.Join(" | ", Since(mark)) : ""));
        }
    }
}
#endif
