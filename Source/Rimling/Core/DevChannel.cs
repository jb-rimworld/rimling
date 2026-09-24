using System;
using System.IO;
using System.Text;
using Verse;

namespace Rimling.Core
{
    // Developer test channel (only active while Settings.debugLog is on):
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
            if (s == null || !s.debugLog || dir == null) return;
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
                        if (line == "/plan no") { PlanBroker.Resolve(false); Out("[dev] plan declined"); continue; }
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

        static void Out(string line)
        {
            try { File.AppendAllText(outbox, DateTime.Now.ToString("HH:mm:ss ") + line.Replace("\n", " / ") + "\n"); } catch { }
        }
    }
}
