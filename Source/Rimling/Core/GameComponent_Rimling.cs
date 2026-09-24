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

    // Per-save companion state: conversation, long-term notes, curiosity bookkeeping.
    public class GameComponent_Rimling : GameComponent
    {
        public List<SavedTurn> history = new List<SavedTurn>();
        public string memory = "";            // model-written notes (remember tool), <= 2000 chars
        public int wakesToday = 0;
        public int wakesDay = -1;
        public int friendship = 0;            // grows with interactions; cosmetic

        public GameComponent_Rimling(Game game) { }

        public static GameComponent_Rimling Get() => Current.Game?.GetComponent<GameComponent_Rimling>();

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
            Scribe_Values.Look(ref wakesToday, "wakesToday", 0);
            Scribe_Values.Look(ref wakesDay, "wakesDay", -1);
            Scribe_Values.Look(ref friendship, "friendship", 0);
            if (history == null) history = new List<SavedTurn>();
            if (memory == null) memory = "";
            if (Scribe.mode == LoadSaveMode.LoadingVars) memory = XmlSafe.Clean(memory);
        }
    }
}
