using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.Sound;
using Rimling.Core.Compat;

namespace Rimling.Core
{
    // Research comfort built into Rimling (replaces the mods "Auto Close Research Popup", "Research Whatever" and a
    // research queue). Always active, also without the autopilot; each part can be switched off in the settings.
    //  - researchPopupToLetter: the pausing "research finished" window becomes a normal letter.
    //  - research queue (per save, up to 5): when the current project finishes, the next queued one starts.
    //  - researchAutoPick: nothing queued and nothing researched -> the cheapest project that can start now.
    // MAIN THREAD.
    [RimlingStartup(97)]
    public static class ResearchAssist
    {
        public const int MaxQueue = 5;
        static float accum;

        public static void Init()
        {
            RimlingRuntime.OnSlowUpdate += Tick;
        }

        static GameComponent_Rimling Comp => GameComponent_Rimling.Get();

        public static List<string> Queue => Comp?.researchQueue;

        static void Tick()
        {
            accum += 0.5f;
            if (accum < 2f) return;
            accum = 0f;
            try
            {
                if (Current.ProgramState != ProgramState.Playing || Find.ResearchManager == null || LongEventHandler.AnyEventNowOrWaiting) return;
                var s = RimlingMod.Settings;
                if (s == null) return;
                var rm = Find.ResearchManager;
                if (rm.GetProject() != null) return;
                // queued projects first: the first one that can start; a blocked head gets its startable prerequisite first
                var q = Queue;
                if (q != null)
                {
                    q.RemoveAll(d => { var p = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(d); return p == null || p.IsFinished; });
                    foreach (var d in q.ToList())
                    {
                        var next = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(d);
                        if (CanStart(next)) { q.Remove(d); rm.SetCurrentProject(next); RLog.Debug("research queue: started " + d); return; }
                        var pre = StartablePrerequisite(next, 0);
                        if (pre != null) { rm.SetCurrentProject(pre); RLog.Debug("research queue: prerequisite " + pre.defName + " for " + d); return; }
                    }
                }
                if (!s.researchAutoPick) return;
                var cheapest = DefDatabase<ResearchProjectDef>.AllDefsListForReading
                    .Where(CanStart)
                    .OrderBy(p => p.CostApparent).ThenBy(p => p.defName)
                    .FirstOrDefault();
                if (cheapest != null) { rm.SetCurrentProject(cheapest); RLog.Debug("research auto-pick: " + cheapest.defName); }
            }
            catch (Exception e) { RLog.Debug("research assist: " + e.Message); }
        }

        static ResearchProjectDef StartablePrerequisite(ResearchProjectDef p, int depth)
        {
            if (p?.prerequisites == null || depth > 6) return null;
            foreach (var pre in p.prerequisites)
            {
                if (pre == null || pre.IsFinished) continue;
                if (CanStart(pre)) return pre;
                var deeper = StartablePrerequisite(pre, depth + 1);
                if (deeper != null) return deeper;
            }
            return null;
        }

        public static bool CanStart(ResearchProjectDef p)
        {
            try
            {
                if (p == null || p.IsFinished || !p.CanStartNow) return false;
#if RW15_OR_NEWER
                if (p.knowledgeCategory != null) return false;   // Anomaly knowledge projects are studied, not researched at a bench
#endif
                return true;
            }
            catch { return false; }
        }

        public static string Describe()
        {
            var q = Queue;
            if (q == null || q.Count == 0) return "empty";
            return string.Join(" -> ", q.Select(d => DefDatabase<ResearchProjectDef>.GetNamedSilentFail(d)?.LabelCap.ToString() ?? d).ToArray());
        }
    }

    // The pausing research-finished window (Dialog_NodeTree) becomes a letter (setting researchPopupToLetter).
    [HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.FinishProject))]
    static class Patch_ResearchFinishedPopup
    {
        static void Prefix(ref bool doCompletionDialog, out bool __state)
        {
            __state = false;
            var s = RimlingMod.Settings;
            if (s == null || !s.researchPopupToLetter || !doCompletionDialog) return;
            doCompletionDialog = false;
            __state = true;
        }

        static void Postfix(ResearchProjectDef proj, bool __state)
        {
            if (!__state || proj == null) return;
            try
            {
                string label = "ResearchFinished".Translate(proj.LabelCap).Resolve();
                string text = label + "\n\n" + proj.description;
                var q = ResearchAssist.Queue;
                if (q != null && q.Count > 0) text += "\n\n" + "Rimling.Research.NextQueued".Translate(ResearchAssist.Describe()).Resolve();
                Find.LetterStack.ReceiveLetter(label, text, LetterDefOf.PositiveEvent);
            }
            catch (Exception e) { RLog.Debug("research letter: " + e.Message); }
        }
    }
}

namespace Rimling.Core
{
    // Shift + left click on a project in the Research tab adds it to / removes it from Rimling's research queue (like the mod
    // "Vanilla Research Panel - Queue"); the queue is shown in the bottom-right corner of the window.
    [HarmonyPatch(typeof(MainTabWindow_Research), nameof(MainTabWindow_Research.DoWindowContents))]
    static class Patch_ResearchQueueUi
    {
        static readonly AccessTools.FieldRef<MainTabWindow_Research, ResearchProjectDef> selectedRef =
            AccessTools.FieldRefAccess<MainTabWindow_Research, ResearchProjectDef>("selectedProject");

        static void Prefix(out bool __state)
        {
            var e = UnityEngine.Event.current;
            __state = e != null && e.type == UnityEngine.EventType.MouseDown && e.button == 0 && e.shift;
        }

        static void Postfix(MainTabWindow_Research __instance, UnityEngine.Rect inRect, bool __state)
        {
            var s = RimlingMod.Settings;
            if (s == null || !s.researchQueueUi || Current.ProgramState != ProgramState.Playing) return;
            var q = ResearchAssist.Queue;
            if (q == null) return;
            try
            {
                var e = UnityEngine.Event.current;
                if (__state && e != null && e.type == UnityEngine.EventType.Used)
                {
                    var p = selectedRef(__instance);
                    if (p != null && !p.IsFinished)
                    {
                        if (q.Remove(p.defName)) { }
                        else if (q.Count < ResearchAssist.MaxQueue && Find.ResearchManager.GetProject() != p) q.Add(p.defName);
                        try { SoundDefOf.Tick_High.PlayOneShotOnCamera(); } catch { }
                    }
                }
                // queue box, bottom right
                var lines = new List<string> { "Rimling.Research.QueueTitle".Translate(ResearchAssist.MaxQueue).Resolve() };
                for (int i = 0; i < q.Count; i++)
                {
                    var d = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(q[i]);
                    lines.Add((i + 1) + ". " + (d != null ? d.LabelCap.ToString() : q[i]));
                }
                if (q.Count == 0) lines.Add("Rimling.Research.QueueEmpty".Translate().Resolve());
                float h = 8f + lines.Count * 20f, w = UnityEngine.Mathf.Min(420f, inRect.width * 0.4f);
                var box = new UnityEngine.Rect(inRect.xMax - w - 6f, inRect.yMax - h - 6f, w, h);
                Widgets.DrawBoxSolid(box, new UnityEngine.Color(0.08f, 0.08f, 0.1f, 0.85f));
                var old = Text.Font; Text.Font = GameFont.Small;
                float y = box.y + 4f;
                foreach (var l in lines) { Widgets.Label(new UnityEngine.Rect(box.x + 8f, y, w - 12f, 22f), l.Truncate(w - 12f)); y += 20f; }
                Text.Font = old;
            }
            catch (Exception ex) { RLog.Debug("research queue ui: " + ex.Message); }
        }
    }
}
