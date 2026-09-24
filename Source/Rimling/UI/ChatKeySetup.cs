using System;
using Verse;

namespace Rimling.UI
{
    // The chat key's defs (Defs/Rimling_UI.xml) carry English only. This puts the translated labels on them,
    // so German players see German under Options > Keyboard, and wires conflict detection in both directions:
    // the chat key against the vanilla key categories and against the Voice module's "Rimling" category
    // (push-to-talk), so the game warns when two keys clash. Re-applied after a language switch, because
    // RimWorld then reloads every def from XML.
    public static class ChatKeySetup
    {
        public const string CategoryName = "Rimling_UI";
        public const string KeyName = "Rimling_ToggleChat";

        static readonly string[] Partners = { "GameMapCamera", "Game", "SelectionMisc", "MainTabs", "Architect", "Development", "Rimling" };
        static LoadedLanguage appliedFor;

        // MAIN THREAD. One reference compare when nothing changed.
        public static void EnsureApplied()
        {
            var lang = LanguageDatabase.activeLanguage;
            if (lang == null || ReferenceEquals(lang, appliedFor)) return;
            if (LongEventHandler.AnyEventNowOrWaiting) return;   // defs may be reloading right now
            appliedFor = lang;
            try { Apply(); } catch (Exception e) { UiLog.Warn("key setup", e); }
        }

        static void Apply()
        {
            var cat = DefDatabase<KeyBindingCategoryDef>.GetNamedSilentFail(CategoryName);
            if (cat != null)
            {
                cat.label = UiUtil.T("Rimling.UI.Key.Category");
                cat.description = UiUtil.T("Rimling.UI.Key.CategoryDesc");
                cat.ClearCachedData();
                if (cat.checkForConflicts == null) cat.checkForConflicts = new System.Collections.Generic.List<KeyBindingCategoryDef>();
                for (int i = 0; i < Partners.Length; i++)
                {
                    var other = DefDatabase<KeyBindingCategoryDef>.GetNamedSilentFail(Partners[i]);
                    if (other == null || other == cat) continue;
                    if (!cat.checkForConflicts.Contains(other)) cat.checkForConflicts.Add(other);
                    if (other.checkForConflicts != null && !other.checkForConflicts.Contains(cat)) other.checkForConflicts.Add(cat);
                }
            }
            var key = DefDatabase<KeyBindingDef>.GetNamedSilentFail(KeyName);
            if (key != null)
            {
                key.label = UiUtil.T("Rimling.UI.Key.ToggleChat");
                key.description = UiUtil.T("Rimling.UI.Key.ToggleChatDesc");
                key.ClearCachedData();
            }
        }
    }
}
