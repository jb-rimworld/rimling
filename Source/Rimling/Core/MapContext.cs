using System;
using System.Linq;
using Verse;

namespace Rimling.Core
{
    // An action addresses a map, not the player's camera. Scoped to a main-thread invocation;
    // nesting inherits it. Never changes Find.CurrentMap or the player's UI selection.
    public static class MapContext
    {
        [ThreadStatic] static Map selected;
        public static Map Current => selected ?? Find.CurrentMap;
        public static Map Resolve(int id) => Find.Maps?.FirstOrDefault(m => m.uniqueID == id);
        public static IDisposable Enter(JsonValue args, ToolContext ctx, out ToolResult error)
        {
            error = null;
            var before = selected;
            int? id = args != null && args.Has("map_id") ? (int?)args.GetInt("map_id") : ctx?.MapId;
            if (id.HasValue)
            {
                var map = Resolve(id.Value);
                if (map == null) { error = ToolResult.Fail("stale_state", "Map " + id + " is not loaded. Read list_maps again."); return new Scope(before); }
                selected = map;
            }
            return new Scope(before);
        }
        sealed class Scope : IDisposable
        {
            readonly Map before;
            public Scope(Map before) { this.before = before; }
            public void Dispose() { selected = before; }
        }
    }
}
