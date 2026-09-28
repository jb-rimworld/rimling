using System;
using System.Collections.Generic;
using Verse;

namespace Rimling.Core
{
    public class SavedTurn : IExposable
    {
        public string role;   // user | assistant
        public string text;
        public int tick;
        public SavedTurn() { }
        public SavedTurn(string r, string t, int tk) { role = r; text = t; tick = tk; }
        public void ExposeData()
        {
            // Model/CLI/speech text may carry characters XML cannot hold; one of them would make every save fail.
            if (Scribe.mode == LoadSaveMode.Saving) { role = XmlSafe.Clean(role); text = XmlSafe.Clean(text); }
            Scribe_Values.Look(ref role, "role");
            Scribe_Values.Look(ref text, "text");
            Scribe_Values.Look(ref tick, "tick");
            if (Scribe.mode == LoadSaveMode.LoadingVars) { role = XmlSafe.Clean(role); text = XmlSafe.Clean(text); }
        }
    }

    // One wake-up the autopilot scheduled for itself (schedule_wakeup): a time, conditions, or both (whichever comes first).
    public class SavedWakeup : IExposable
    {
        public int id;
        public string reason = "";
        public string conditionsJson = "";   // JSON array of {type, value, pawn, def}
        public string mode = "any";          // any | all
        public float secondsLeft = -1f;      // real seconds of unpaused play until it fires (-1 = none)
        public int dueTick = -1;             // game tick when it fires (-1 = none)
        public int createdTick;
        public int mapId = -1;
        public void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving) { reason = XmlSafe.Clean(reason); conditionsJson = XmlSafe.Clean(conditionsJson); }
            Scribe_Values.Look(ref id, "id");
            Scribe_Values.Look(ref reason, "reason", "");
            Scribe_Values.Look(ref conditionsJson, "conditions", "");
            Scribe_Values.Look(ref mode, "mode", "any");
            Scribe_Values.Look(ref secondsLeft, "secondsLeft", -1f);
            Scribe_Values.Look(ref dueTick, "dueTick", -1);
            Scribe_Values.Look(ref createdTick, "createdTick", 0);
            Scribe_Values.Look(ref mapId, "mapId", -1);
        }
    }

    // Per-save companion state: conversation, long-term notes, curiosity bookkeeping.
    public class GameComponent_Rimling : GameComponent
    {
        public List<SavedTurn> history = new List<SavedTurn>();
        public string memory = "";            // model-written notes (remember tool), <= 2000 chars
        public string auditLineageId = Guid.NewGuid().ToString("N");
        public List<SavedOperation> operations = new List<SavedOperation>();
        public List<SavedAgentEvent> agentEvents = new List<SavedAgentEvent>();
        public int operationSeq, agentEventSeq;
        public List<SavedNativeOrder> nativeOrders = new List<SavedNativeOrder>();
        public int nativeOrderSeq;
        public int wakesToday = 0;
        public int wakesDay = -1;
        public int friendship = 0;            // grows with interactions; cosmetic
        // Autopilot (round 4): its own hidden notebook for this colony, self-scheduled wake-ups, and when it last took
        // stock of the colony (orientation) or reviewed its own plans critically.
        public string notebook = "";
        public List<SavedWakeup> wakeups = new List<SavedWakeup>();
        public int wakeupSeq;
        public int lastOrientationTick = -1;
        public int lastReviewTick = -1;
        public int autopilotCycles;
        public List<string> researchQueue = new List<string>();   // ResearchAssist: up to 5 project defNames

        public GameComponent_Rimling(Game game) { }

        public static GameComponent_Rimling Get() => Current.Game?.GetComponent<GameComponent_Rimling>();

        public override void FinalizeInit()
        {
            base.FinalizeInit();
            PawnOrderTracker.Bind(this);
        }
        public override void GameComponentTick()
        {
            if ((Find.TickManager?.TicksGame ?? 0) % 250 == 0) PawnOrderTracker.Poll();
        }

        public void AddTurn(string role, string text)
        {
            text = XmlSafe.Clean(text);
            if (string.IsNullOrEmpty(text)) return;
            int tick = 0; try { tick = Find.TickManager?.TicksGame ?? 0; } catch { }
            history.Add(new SavedTurn(XmlSafe.Clean(role), text, tick));
            if (history.Count > 120) history.RemoveRange(0, history.Count - 120);
        }

        public override void ExposeData()
        {
            if (Scribe.mode == LoadSaveMode.Saving)
            {
                memory = XmlSafe.Clean(memory);
                history?.RemoveAll(t => t == null);
            }
            Scribe_Collections.Look(ref history, "history", LookMode.Deep);
            Scribe_Values.Look(ref memory, "memory", "");
            Scribe_Values.Look(ref auditLineageId, "auditLineageId", "");
            Scribe_Collections.Look(ref operations, "operations", LookMode.Deep);
            Scribe_Collections.Look(ref agentEvents, "agentEvents", LookMode.Deep);
            Scribe_Values.Look(ref operationSeq, "operationSeq", 0);
            Scribe_Values.Look(ref agentEventSeq, "agentEventSeq", 0);
            Scribe_Collections.Look(ref nativeOrders, "nativeOrders", LookMode.Deep);
            Scribe_Values.Look(ref nativeOrderSeq, "nativeOrderSeq", 0);
            Scribe_Values.Look(ref wakesToday, "wakesToday", 0);
            Scribe_Values.Look(ref wakesDay, "wakesDay", -1);
            Scribe_Values.Look(ref friendship, "friendship", 0);
            if (Scribe.mode == LoadSaveMode.Saving) { notebook = XmlSafe.Clean(notebook); wakeups?.RemoveAll(w => w == null); }
            Scribe_Values.Look(ref notebook, "notebook", "");
            Scribe_Collections.Look(ref wakeups, "wakeups", LookMode.Deep);
            Scribe_Values.Look(ref wakeupSeq, "wakeupSeq", 0);
            Scribe_Values.Look(ref lastOrientationTick, "lastOrientationTick", -1);
            Scribe_Values.Look(ref lastReviewTick, "lastReviewTick", -1);
            Scribe_Values.Look(ref autopilotCycles, "autopilotCycles", 0);
            Scribe_Collections.Look(ref researchQueue, "researchQueue", LookMode.Value);
            if (researchQueue == null) researchQueue = new List<string>();
            if (notebook == null) notebook = "";
            if (wakeups == null) wakeups = new List<SavedWakeup>();
            if (history == null) history = new List<SavedTurn>();
            if (memory == null) memory = "";
            if (string.IsNullOrEmpty(auditLineageId)) auditLineageId = Guid.NewGuid().ToString("N");
            if (nativeOrders == null) nativeOrders = new List<SavedNativeOrder>();
            nativeOrders.RemoveAll(o => o == null);
            if (nativeOrders.Count > 256) nativeOrders.RemoveRange(0, nativeOrders.Count - 256);
            if (operations == null) operations = new List<SavedOperation>();
            if (agentEvents == null) agentEvents = new List<SavedAgentEvent>();
            operations.RemoveAll(o => o == null);
            agentEvents.RemoveAll(e => e == null);
            if (Scribe.mode == LoadSaveMode.LoadingVars) memory = XmlSafe.Clean(memory);
        }
    }
}
