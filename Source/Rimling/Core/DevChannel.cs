using System;
using System.IO;
using System.Linq;
using System.Text;
using Verse;
using Rimling.Core.Compat;

namespace Rimling.Core
{
    // Developer test channel. Only active while BOTH the hidden developer switch Settings.devChannelEnabled (never
    // shown in the UI; set by hand in the settings file) AND Settings.debugLog are on - the normal "debug log"
    // toggle alone never opens it, because the channel can approve plans and change permissions:
    // every new line appended to <SaveData>/Rimling/dev-inbox.txt is sent to Rimling as a chat message;
    // new transcript entries are appended to dev-outbox.txt. Lets automated tests talk to the brain
    // without clicking through the UI. Local files only; nothing is exposed over the network.
    [RimlingStartup(95)]
    public static class DevChannel
    {
        static string dir, inbox, outbox;
        static long inboxPos;
        static int lastEntryCount;
        static float nextPoll;

        public static void Init()
        {
            try
            {
                dir = Path.Combine(GenFilePaths.SaveDataFolderPath, "Rimling");
                inbox = Path.Combine(dir, "dev-inbox.txt");
                outbox = Path.Combine(dir, "dev-outbox.txt");
            }
            catch (Exception e) { RLog.Exception("dev channel init", e); return; }
            RimlingRuntime.OnSlowUpdate += Poll;
        }

        static void Poll()
        {
            var s = RimlingMod.Settings;
            if (s == null || !s.devChannelEnabled || !s.debugLog || dir == null) return;
            try
            {
                Directory.CreateDirectory(dir);
                if (!File.Exists(inbox)) { File.WriteAllText(inbox, ""); inboxPos = 0; }
                var len = new FileInfo(inbox).Length;
                if (len < inboxPos) inboxPos = 0;
                if (len > inboxPos)
                {
                    string chunk;
                    using (var fs = new FileStream(inbox, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        fs.Seek(inboxPos, SeekOrigin.Begin);
                        var buf = new byte[len - inboxPos];
                        int read = fs.Read(buf, 0, buf.Length);
                        chunk = Encoding.UTF8.GetString(buf, 0, read);
                        inboxPos += read;
                    }
                    foreach (var raw in chunk.Split('\n'))
                    {
                        var line = raw.Trim();
                        if (line.Length == 0) continue;
                        if (line == "/plan yes") { PlanBroker.Resolve(true); Out("[dev] plan accepted"); continue; }
                        if (line == "/plan all") { PlanBroker.Resolve(true, true); Out("[dev] plan accepted (all)"); continue; }
                        if (line == "/plan no") { PlanBroker.Resolve(false); Out("[dev] plan declined"); continue; }
                        if (line.StartsWith("/plan trust")) { int m = 5; int.TryParse(line.Substring(11).Trim(), out m); PlanBroker.Resolve(true, m > 0 ? m : 5); Out("[dev] plan accepted, trust " + PlanBroker.TrustSecondsLeft.ToString("0") + " s"); continue; }
                        if (line.StartsWith("/")) { DevCommand(line); continue; }
                        if (RimlingServices.Brain == null) { Out("[dev] no brain service"); continue; }
                        Out("[dev>] " + line);
                        RimlingServices.Brain.SubmitUserMessage(line, InputSource.Text);
                    }
                }
                var b = RimlingServices.Brain;
                if (b != null)
                {
                    var entries = b.Entries;
                    if (entries.Count < lastEntryCount) lastEntryCount = 0;
                    for (int i = lastEntryCount; i < entries.Count; i++)
                    {
                        var e = entries[i];
                        Out("[" + e.Role + "] " + e.Text + (e.CostUsd > 0 ? "  (" + e.CostUsd.ToString("0.00000") + " $)" : ""));
                    }
                    lastEntryCount = entries.Count;
                    var plan = PlanBroker.Current;
                    if (plan != null && plan.Decision == null && plan.Id != lastPlanId)
                    {
                        lastPlanId = plan.Id;
                        var sb = new StringBuilder("[plan " + plan.Id + "] ");
                        foreach (var c in PlanBroker.SnapshotCalls()) sb.Append(" | ").Append(c.Tool).Append(": ").Append(c.Preview);
                        Out(sb.ToString());
                    }
                }
            }
            catch (Exception e) { RLog.Debug("dev channel: " + e.Message); }
        }

        static string lastPlanId;

        // Test-only commands: /speak <text>, /voice off|babble|speech, /mode ondemand|curious|random|autopilot,
        // /tier observe|help|cheat|destructive, /undo last, /signal <kind> <severity> <text>, /confirm ask|do,
        // /approval ask|auto|allow, /trust <minutes>|off, /tempauto <minutes> [goal] | off, /personality <id>,
        // /billing cli claude|codex|agy|qwen|compat, /shot <name> [hide], /offer <text>
        static void DevCommand(string line)
        {
            var s = RimlingMod.Settings;
            var parts = line.Split(new[] { ' ' }, 2);
            string cmd = parts[0].ToLowerInvariant(), arg = parts.Length > 1 ? parts[1].Trim() : "";
            try
            {
                switch (cmd)
                {
                    case "/autotest":
                        {
                            var service = Rimling.Brain.BrainModule.Service;
                            if (arg == "config")
                            {
                                var values = JsonValue.NewObject();
                                foreach (string field in new[] { "mode", "billingPath", "cliKind", "cliClaudeModel", "cliClaudeEffort", "cliCodexModel", "cliCodexEffort", "cliAgyModel", "cliAgyEffort", "orTextModel", "orTextFallback", "voiceOutput", "autopilotSeconds", "autopilotCapUsdPerHour", "autopilotAllowCheats", "autopilotWhilePaused", "autopilotPauseOnThreat", "autopilotSaveMinutes", "autopilotAdaptiveEffort", "autopilotFirstActionSeconds", "autopilotTurnSeconds", "autopilotPlanningScale", "orConnectSeconds", "orFirstProgressSeconds", "orStreamIdleSeconds", "orResponseSeconds", "customRequestSeconds", "approvalMode", "maxTier", "allowDestructive", "sessionLog" })
                                {
                                    var f = typeof(RimlingSettings).GetField(field);
                                    if (f != null) values.Set(field, Convert.ToString(f.GetValue(s), System.Globalization.CultureInfo.InvariantCulture));
                                }
                                SessionLog.Write("test_config", o => o.Set("settings", values).Set("buildHash", SessionLog.BuildHash));
                            }
                            else if (arg.StartsWith("reset "))
                            {
                                s.mode = CompanionMode.OnDemand;
                                service?.Cancel(); service?.Modes.Reset();
                                var comp = Current.Game?.GetComponent<GameComponent_Rimling>();
                                if (comp != null) { comp.notebook = ""; comp.wakeups.Clear(); comp.autopilotCycles = 0; comp.lastReviewTick = comp.lastOrientationTick = -1; }
                                RimlingServices.Llm?.ResetSessions();
                                AutopilotTelemetry.Reset(arg.Substring(6).Trim());
                                SessionLog.Write("test_reset", o => o.Set("buildHash", SessionLog.BuildHash).Set("toolCount", ToolRegistry.All.Count())
                                    .Set("loadedMvid", SessionLog.LoadedMvid).Set("gameBuild", SessionLog.GameBuild)
                                    .Set("environment", AutopilotTelemetry.EnvironmentFingerprint()).Set("allowCheats", s.autopilotAllowCheats).Set("snapshot", Rimling.Brain.PromptBuilder.Snapshot()));
                                Out("[dev] autotest reset " + AutopilotTelemetry.RunId);
                            }
                            else if (arg == "snapshot") { AutopilotTelemetry.Capture("explicit"); Out("[dev] autotest snapshot"); }
                            else if (arg == "stop") { AutopilotTelemetry.Capture("final"); AutopilotTelemetry.Reset(); Out("[dev] autotest stopped"); }
                            else Out("[dev] /autotest reset <unique-id> | snapshot | stop");
                            break;
                        }
                    case "/speak": RimlingServices.Voice?.Speak(arg); Out("[dev] speaking"); break;
                    case "/voice": s.voiceOutput = (VoiceOutput)Enum.Parse(typeof(VoiceOutput), arg, true); Out("[dev] voiceOutput=" + s.voiceOutput); break;
                    case "/mode": s.mode = (CompanionMode)Enum.Parse(typeof(CompanionMode), arg, true); Out("[dev] mode=" + s.mode); break;
                    case "/tier":
                        if (arg.Equals("destructive", StringComparison.OrdinalIgnoreCase)) { s.maxTier = ToolTier.Cheat; s.allowDestructive = true; }
                        else { s.maxTier = (ToolTier)Enum.Parse(typeof(ToolTier), arg, true); s.allowDestructive = false; }
                        Out("[dev] maxTier=" + s.maxTier + " destructive=" + s.allowDestructive); break;
                    case "/billing":
                        {
                            var p2 = arg.Split(' ');
                            s.billingPath = (BillingPath)Enum.Parse(typeof(BillingPath), p2[0], true);
                            if (p2.Length > 1)
                            {
                                string k = p2[1].ToLowerInvariant();
                                s.cliKind = k.StartsWith("compat") ? CliKind.ClaudeCompatible : k.StartsWith("claude") ? CliKind.ClaudeCode
                                          : k.StartsWith("codex") ? CliKind.Codex : k.StartsWith("qwen") ? CliKind.QwenCode : CliKind.Antigravity;
                            }
                            RimlingServices.Llm?.ResetSessions();
                            Out("[dev] billing=" + s.billingPath + " cli=" + s.cliKind); break;
                        }
                    case "/set":
                        {
                            // /set <settings field> <value>  (test runs: model, effort, caps ... without a restart)
                            var p3 = arg.Split(new[] { ' ' }, 2);
                            var f = typeof(RimlingSettings).GetField(p3[0], System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                            if (f == null) { Out("[dev] no settings field " + p3[0]); break; }
                            string v = p3.Length > 1 ? p3[1].Trim() : "";
                            object val;
                            if (f.FieldType == typeof(string)) val = v;
                            else if (f.FieldType == typeof(bool)) val = bool.Parse(v);
                            else if (f.FieldType == typeof(int)) val = int.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                            else if (f.FieldType == typeof(float)) val = float.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
                            else if (f.FieldType.IsEnum) val = Enum.Parse(f.FieldType, v, true);
                            else { Out("[dev] unsupported type " + f.FieldType.Name); break; }
                            f.SetValue(s, val);
                            if (!p3[0].EndsWith("Effort", StringComparison.OrdinalIgnoreCase)) RimlingServices.Llm?.ResetSessions();
                            bool secret = p3[0].IndexOf("key", StringComparison.OrdinalIgnoreCase) >= 0 || p3[0].IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0;
                            Out("[dev] " + p3[0] + "=" + (secret ? "(hidden)" : v)); break;
                        }
                    case "/finishrooms": Out("[dev] " + DevScenario.FinishRooms(arg)); break;
                    case "/conduitwalls": Out("[dev] " + DevScenario.ConduitWalls()); break;
                    case "/tab":
                        {
                            var def = DefDatabase<RimWorld.MainButtonDef>.AllDefsListForReading.FirstOrDefault(d => string.Equals(d.defName, arg, StringComparison.OrdinalIgnoreCase));
                            if (def == null) { Out("[dev] no main button " + arg); break; }
                            Find.MainTabsRoot.SetCurrentTab(def);
                            Out("[dev] opened " + def.defName); break;
                        }
                    case "/finishresearch":
                        {
                            // Finishes the current project exactly like natural completion (with the completion dialog flag).
                            var cur = Find.ResearchManager.GetProject();
                            if (cur == null) { Out("[dev] nothing researched"); break; }
                            Find.ResearchManager.FinishProject(cur, true);
                            Out("[dev] finished " + cur.defName); break;
                        }
                    case "/instantbuild": Out("[dev] " + DevScenario.InstantBuild()); break;
                    case "/sowzones": Out("[dev] " + DevScenario.SowZones(arg.Length > 0 ? float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture) : 0.6f)); break;
                    case "/skipdays": Out("[dev] " + DevScenario.SkipDays(arg.Length > 0 ? float.Parse(arg, System.Globalization.CultureInfo.InvariantCulture) : 1f)); break;
                    case "/mark":
                        SessionLog.Write("mark", o => o.Set("text", arg));
                        Out("[dev] mark " + arg); break;
                    case "/wizard":
                        {
                            var t = typeof(DevChannel).Assembly.GetType("Rimling.UI.Dialog_RimlingSetup");
                            if (t != null) Find.WindowStack.Add((Window)Activator.CreateInstance(t));
                            Out("[dev] wizard " + (t != null ? "opened" : "missing")); break;
                        }
                    case "/settings":
                        {
                            // /settings [Tab]: opens Rimling's mod settings, optionally on a tab (Connection, Cli, Custom, Voice, Behaviour, Creature, Advanced).
                            if (arg.Length > 0)
                            {
                                var ui = typeof(DevChannel).Assembly.GetType("Rimling.UI.SettingsUI");
                                var f = ui?.GetField("tab", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                                if (f != null) { try { f.SetValue(null, Enum.Parse(f.FieldType, arg, true)); } catch (Exception te) { Out("[dev] tab: " + te.Message); } }
                            }
                            Find.WindowStack.Add(new RimWorld.Dialog_ModSettings(RimlingMod.Instance)); Out("[dev] settings opened"); break;
                        }
                    case "/lang":
                        s.language = arg; Out("[dev] reply language=" + (arg.Length > 0 ? arg : "(game language)")); break;
                    case "/wake":
                        {
                            // /wake random [flavor:<id>] | /wake curious <text>: starts that wake now (tests personalities).
                            var pw = arg.Split(new[] { ' ' }, 2);
                            var reason = (WakeReason)Enum.Parse(typeof(WakeReason), pw[0], true);
                            RimlingServices.Brain?.Wake(reason, pw.Length > 1 ? pw[1] : null);
                            Out("[dev] wake " + reason); break;
                        }
                    case "/sneaky":
                        s.allowSneakyActions = arg != "off"; Out("[dev] allowSneakyActions=" + s.allowSneakyActions); break;
                    case "/newchat":
                        RimlingServices.Brain?.ClearConversation(); Out("[dev] conversation cleared"); break;
                    case "/chat":
                        RimlingServices.Chat?.Open(); Out("[dev] chat opened"); break;
                    case "/closeall":
                        foreach (var w in new System.Collections.Generic.List<Window>(Find.WindowStack.Windows))
                            if (!(w.GetType().Name.StartsWith("Window_Rimling")) && (w.GetType().Name != "EditWindow_Log" || arg == "all")) w.Close(false);   // "/closeall all" also closes the debug log
                        Out("[dev] closed windows"); break;
                    case "/confirm":
                        s.confirmMode = arg.StartsWith("do") ? ConfirmMode.JustDoIt : ConfirmMode.AskFirst;
                        s.approvalMode = arg.StartsWith("do") ? ApprovalMode.AlwaysAllow : ApprovalMode.AlwaysAsk;
                        Out("[dev] approval=" + s.approvalMode); break;
                    case "/approval":
                        s.approvalMode = arg.StartsWith("ask") ? ApprovalMode.AlwaysAsk : arg.StartsWith("allow") ? ApprovalMode.AlwaysAllow : ApprovalMode.Auto;
                        Out("[dev] approval=" + s.approvalMode); break;
                    case "/trust":
                        {
                            if (arg.StartsWith("off")) PlanBroker.RevokeTrust();
                            else { double.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var m); PlanBroker.GrantTrust(m > 0 ? m : s.TrustMinutesClamped); }
                            Out("[dev] trust " + PlanBroker.TrustSecondsLeft.ToString("0") + " s"); break;
                        }
                    case "/tempauto":
                        {
                            var br = RimlingServices.Brain;
                            if (br == null) { Out("[dev] no brain service"); break; }
                            if (arg.StartsWith("off")) { br.StopTemporaryAutopilot(); Out("[dev] temporary autopilot stopped"); break; }
                            var p3 = arg.Split(new[] { ' ' }, 2);
                            float.TryParse(p3.Length > 0 ? p3[0] : "", System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mins);
                            br.StartTemporaryAutopilot(mins > 0 ? mins : s.TempAutopilotMinutesClamped, p3.Length > 1 ? p3[1] : null);
                            Out("[dev] temporary autopilot " + (br.TemporaryAutopilotActive ? br.TemporaryAutopilotSecondsLeft.ToString("0") + " s" : "requested")); break;
                        }
                    case "/personality": s.personality = arg; s.personality = s.EffectivePersonality(); Out("[dev] personality=" + s.personality); break;
                    case "/undo":
                        {
                            ActionEntry last = null;
                            foreach (var e in ActionLog.Entries) if (e.CanUndo) last = e;
                            if (last == null) { Out("[dev] nothing to undo"); break; }
                            ActionLog.UndoEntry(last.Id, out var msg); Out("[dev] " + msg); break;
                        }
                    case "/shot":
                        {
                            // /shot <name> [hide]: full-resolution PNG via save_screenshot_file (workshop pictures). The tool
                            // refuses the main thread, so it runs from a worker; the result goes to the outbox.
                            var p4 = arg.Split(new[] { ' ' }, 2);
                            var args = JsonValue.NewObject();
                            if (p4.Length > 0 && p4[0].Length > 0) args.Set("name", p4[0]);
                            if (p4.Length > 1 && p4[1].Trim().StartsWith("hide", StringComparison.OrdinalIgnoreCase)) args.Set("hide_rimling", true);
                            System.Threading.Tasks.Task.Run(() =>
                            {
                                try
                                {
                                    var r = ToolRegistry.InvokeFromWorker("save_screenshot_file", args, new ToolContext { Caller = ToolCaller.User }, 20000);
                                    string msg = "[dev] shot: " + (r == null ? "no result" : (r.Ok ? "" : r.Error + ": ") + r.Text);
                                    RimlingMainThread.Enqueue(() => Out(msg));
                                }
                                catch (Exception e) { string m2 = "[dev] shot failed: " + e.Message; RimlingMainThread.Enqueue(() => Out(m2)); }
                            });
                            Out("[dev] shot requested"); break;
                        }
                    case "/offer":
                        {
                            // /offer <text>: shows a help offer at the creature (tests ICreatureService.ShowOffer).
                            var cr = RimlingServices.Creature;
                            if (cr == null) { Out("[dev] no creature service"); break; }
                            cr.ShowOffer(arg.Length > 0 ? arg : "Test offer?", "Yes", "No", () => Out("[dev] offer: yes"), () => Out("[dev] offer: no"), 20f);
                            Out("[dev] offer shown"); break;
                        }
                    case "/signal":
                        {
                            var p = arg.Split(new[] { ' ' }, 3);
                            RimlingEvents.Raise(new GameSignal { Kind = (SignalKind)Enum.Parse(typeof(SignalKind), p[0], true), Severity = p.Length > 1 ? int.Parse(p[1]) : 2, Text = p.Length > 2 ? p[2] : p[0] });
                            Out("[dev] signal raised"); break;
                        }
                    default: Out("[dev] unknown command " + cmd); break;
                }
            }
            catch (Exception e) { Out("[dev] command failed: " + e.Message); }
        }

        static void Out(string line)
        {
            try { File.AppendAllText(outbox, DateTime.Now.ToString("HH:mm:ss ") + line.Replace("\n", " / ") + "\n"); } catch { }
        }
    }
}
