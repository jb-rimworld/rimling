using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace Rimling.Core
{
    // Mod authors may register a typed operation with native Validate/Execute in ToolRegistry and
    // expose its live status here. No blanket permission for arbitrary gizmo callbacks.
    public static class CapabilityRegistry
    {
        public sealed class Capability
        {
            public string Id, Domain, Tool, Description;
            public Func<Map,string> BlockedReason;
        }
        static readonly Dictionary<string,Capability> adapters = new Dictionary<string,Capability>();
        public static void Register(Capability capability)
        {
            if (capability == null || string.IsNullOrWhiteSpace(capability.Id)) throw new ArgumentException("Capability needs an id.");
            lock(adapters) adapters[capability.Id] = capability;
        }
        public static JsonValue Snapshot(Map map)
        {
            var rows = JsonValue.NewArray();
            void Add(string id,string domain,string tool,string limitation = null,string blocked = null)
            {
                bool present = tool != null && ToolRegistry.Get(tool) != null;
                var row = JsonValue.NewObject().Set("operation",id).Set("domain",domain).Set("status",!present ? "unsupported" : blocked != null ? "blocked" : "available");
                if (tool != null) row.Set("tool",tool); if (limitation != null) row.Set("conditions",limitation); if (blocked != null) row.Set("reason",blocked); rows.Add(row);
            }
            Add("storage.native_settings","mods","manage_storage","IStoreSettingsParent only; runtime capacity or refrigeration overrides need their own adapter.");
            Add("abilities.local_cast","gameplay","pawn_abilities","Learned native abilities; cooldowns, resources, target and controllable pawn validated. World/multistage unsupported.");
            if (ModsConfig.IdeologyActive)
            { Add("ideology.assign_role","ideology","set_pawn_options","Use ideo_role; native role eligibility enforced.");
#if RW16
              Add("ideology.rituals","ideology","manage_rituals","Native normal ritual dialog with real target/role/quality/obligation checks; custom dialog and role-change rituals require adapters.");
#else
              Add("ideology.rituals","ideology",null,"List/obligations readable; start adapter currently supports 1.6 only.");
#endif
             }
            if (ModsConfig.RoyaltyActive)
            { Add("royalty.psycasts","royalty","pawn_abilities"); Add("royalty.permits","royalty","royal_permits","Known native map permit workers with native targeting, warnings, favor and cooldown checks; custom/world permits unsupported."); }
            if (ModsConfig.BiotechActive)
            { Add("biotech.gene_abilities","biotech","pawn_abilities"); Add("biotech.controlled_mech_combat","biotech","attack"); Add("biotech.mech_groups","biotech","manage_mechs","Existing owned groups: native Work/Recharge/SelfShutdown/Escort modes, assignment, recharge thresholds.",map?.mapPawns.FreeColonistsSpawned.Any(p => p.mechanitor != null) == true ? null : "No spawned colony mechanitor on this map."); Add("biotech.gestation","biotech",null,"Ordinary gestation bills/buildings may use generic bill tools; gestator-specific controls need an adapter."); }
#if RW15_OR_NEWER
            if (ModsConfig.AnomalyActive) { Add("anomaly.containment_buildings","anomaly","place_blueprints"); Add("anomaly.study_rituals","anomaly",null,"Needs entity-specific native validation adapter."); }
#endif
#if RW16
            if (ModsConfig.OdysseyActive) Add("odyssey.gravship_flight","odyssey",null,"Map/building observations available; launch/destination/landing workflow not yet typed.");
#endif
            lock(adapters)
                foreach (var c in adapters.Values)
                {
                    string reason;
                    try { reason = c.BlockedReason?.Invoke(map); } catch (Exception e) { reason = "Adapter validation failed: " + e.Message; }
                    bool known = c.Tool != null && ToolRegistry.Get(c.Tool) != null;
                    var row = JsonValue.NewObject().Set("operation",c.Id).Set("domain",c.Domain).Set("tool",c.Tool).Set("status",!known ? "unsupported" : reason != null ? "blocked" : "available").Set("description",c.Description);
                    if (reason != null) row.Set("reason",reason); rows.Add(row);
                }
            return rows;
        }
    }
}
