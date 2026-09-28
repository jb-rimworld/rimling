using System;
using System.Collections.Generic;
using System.Linq;

namespace Rimling.Core
{
    // Remembers settings that the fair autopilot changed temporarily during one fight. It deliberately never
    // restores them itself: the calm recovery turn gets an explicit checklist and validates the live state first.
    public static class CombatRecoveryState
    {
        sealed class Entry
        {
            public string Original;
            public string Current;
            public string Restore;
        }

        static readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        public static void Reset() => entries.Clear();

        public static void Note(string key, string original, string current, string restore)
        {
            if (string.IsNullOrEmpty(key) || original == null || current == null || string.IsNullOrEmpty(restore)) return;
            if (!entries.TryGetValue(key, out var e))
            {
                if (original == current) return;
                e = new Entry { Original = original, Current = current, Restore = restore };
                entries[key] = e;
            }
            else
            {
                e.Current = current;
                e.Restore = restore;
            }
            if (e.Current == e.Original) entries.Remove(key);
        }

        public static string TakeRecoveryPrompt()
        {
            if (entries.Count == 0) return null;
            var lines = entries.OrderBy(x => x.Key).Select(x => "- " + x.Value.Restore).ToArray();
            entries.Clear();
            return "Temporary combat settings recorded for restoration (verify each live state; do not change automatically):\n" + string.Join("\n", lines);
        }
    }
}
