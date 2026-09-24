using System;
using System.IO;
using System.Text;
using Verse;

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
        // /tier observe|help|cheat|destructive, /undo last, /signal <kind> <severity> <text>, /confirm ask|do
        static void DevCommand(string line)
        {
            var s = RimlingMod.Settings;
            var parts = line.Split(new[] { ' ' }, 2);
            string cmd = parts[0].ToLowerInvariant(), arg = parts.Length > 1 ? parts[1].Trim() : "";
            try
            {
                switch (cmd)
                {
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
                            if (p2.Length > 1) s.cliKind = p2[1].StartsWith("claude") ? CliKind.ClaudeCode : p2[1].StartsWith("codex") ? CliKind.Codex : CliKind.Antigravity;
                            RimlingServices.Llm?.ResetSessions();
                            Out("[dev] billing=" + s.billingPath + " cli=" + s.cliKind); break;
                        }
                    case "/wizard":
                        {
                            var t = typeof(DevChannel).Assembly.GetType("Rimling.UI.Dialog_RimlingSetup");
                            if (t != null) Find.WindowStack.Add((Window)Activator.CreateInstance(t));
                            Out("[dev] wizard " + (t != null ? "opened" : "missing")); break;
                        }
                    case "/settings":
                        Find.WindowStack.Add(new RimWorld.Dialog_ModSettings(RimlingMod.Instance)); Out("[dev] settings opened"); break;
                    case "/chat":
                        RimlingServices.Chat?.Open(); Out("[dev] chat opened"); break;
                    case "/closeall":
                        foreach (var w in new System.Collections.Generic.List<Window>(Find.WindowStack.Windows))
                            if (!(w.GetType().Name.StartsWith("Window_Rimling")) && w.GetType().Name != "EditWindow_Log") w.Close(false);
                        Out("[dev] closed windows"); break;
                    case "/confirm": s.confirmMode = arg.StartsWith("do") ? ConfirmMode.JustDoIt : ConfirmMode.AskFirst; Out("[dev] confirm=" + s.confirmMode); break;
                    case "/undo":
                        {
                            ActionEntry last = null;
                            foreach (var e in ActionLog.Entries) if (e.CanUndo) last = e;
                            if (last == null) { Out("[dev] nothing to undo"); break; }
                            ActionLog.UndoEntry(last.Id, out var msg); Out("[dev] " + msg); break;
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
