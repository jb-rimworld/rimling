using System.Collections.Generic;
using Verse;

namespace Rimling.Core
{
    // Public plans and observed outcomes only. Never stores model reasoning or scratchpads.
    public sealed class SavedOperation : IExposable
    {
        public string id, title, status = "planned", blocker = "", evidence = "";
        public string predicates = "[]", reservations = "[]", provenance = "";
        public List<string> dependencies = new List<string>();
        public int mapId = -1, createdTick, updatedTick, nextCheckTick, checks, dueTick = -1;
        public bool Terminal => PlanningRules.IsTerminal(status);
        public void ExposeData()
        {
            // Model text (title, blocker, pawn ids in predicates/evidence) may hold characters XML cannot store;
            // cleaning after the Look calls would already have written them and every later save would fail.
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                title = XmlSafe.Clean(title); blocker = XmlSafe.Clean(blocker); evidence = XmlSafe.Clean(evidence);
                predicates = XmlSafe.Clean(predicates); reservations = XmlSafe.Clean(reservations); provenance = XmlSafe.Clean(provenance);
            }
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref title, "title");
            Scribe_Values.Look(ref status, "status", "planned");
            Scribe_Values.Look(ref blocker, "blocker", "");
            Scribe_Values.Look(ref evidence, "evidence", "");
            Scribe_Values.Look(ref predicates, "predicates", "[]");
            Scribe_Values.Look(ref reservations, "reservations", "[]");
            Scribe_Values.Look(ref provenance, "provenance", "");
            Scribe_Collections.Look(ref dependencies, "dependencies", LookMode.Value);
            Scribe_Values.Look(ref mapId, "mapId", -1);
            Scribe_Values.Look(ref createdTick, "createdTick");
            Scribe_Values.Look(ref updatedTick, "updatedTick");
            Scribe_Values.Look(ref nextCheckTick, "nextCheckTick");
            Scribe_Values.Look(ref checks, "checks");
            Scribe_Values.Look(ref dueTick, "dueTick", -1);
            if (dependencies == null) dependencies = new List<string>();
        }
    }

    public sealed class SavedAgentEvent : IExposable
    {
        public int id, mapId = -1, severity, firstTick, lastTick, count = 1, deliveredTick = -1;
        public string key, text;
        public bool acknowledged;
        public int shownTurns;   // not saved: autopilot turns whose context listed this content (a reload shows it again once)
        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving) { key = XmlSafe.Clean(key); text = XmlSafe.Clean(text); }
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref mapId, "mapId", -1);
            Scribe_Values.Look(ref severity, "severity");
            Scribe_Values.Look(ref firstTick, "firstTick");
            Scribe_Values.Look(ref lastTick, "lastTick");
            Scribe_Values.Look(ref count, "count", 1);
            Scribe_Values.Look(ref deliveredTick, "deliveredTick", -1);
            Scribe_Values.Look(ref key, "key");
            Scribe_Values.Look(ref text, "text");
            Scribe_Values.Look(ref acknowledged, "acknowledged", false);
        }
    }
}
