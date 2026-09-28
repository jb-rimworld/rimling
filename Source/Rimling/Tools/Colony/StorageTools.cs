using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // Vanilla storage contracts also cover mods that implement IStoreSettingsParent. No guessed
    // private fields, capacity cheats, or UI clicks; parent restrictions remain authoritative.
    [RimlingToolProvider]
    public static class StorageTools
    {
        sealed class Store
        {
            public string Id, Label;
            public IStoreSettingsParent Parent;
            public Thing Thing;
            public Zone_Stockpile Zone;
            public StorageSettings Settings => Parent.GetStoreSettings();
            public IEnumerable<IntVec3> Cells => Zone != null ? Zone.Cells : Thing is ISlotGroupParent slot ? slot.AllSlotCells() : Thing.OccupiedRect().Cells;
        }
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef {
                Name = "manage_storage", Category = "storage", Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true,
                ReadActions = new HashSet<string> { "list", "inspect" },
                Description = "Read or configure real stockpiles, shelves and mod containers using native storage settings. list/inspect show ids, occupancy, effective filters and linked groups. configure edits filters/priority; copy copies source settings; link joins compatible storage groups, unlink separates them. Linked settings affect all members. No capacity/rule cheats. Mod containers without the native interface are reported unsupported.",
                ParametersSchema = Schema.Object().Prop("action", Schema.Enum("Operation", "list", "inspect", "configure", "copy", "link", "unlink"), true)
                    .Prop("target", Schema.String("Storage id from list (thing:<id> or zone:<load id>)."))
                    .Prop("targets", Schema.Array(Schema.String("Storage id"), "For link: at least two matching native storage group members."))
                    .Prop("source", Schema.String("copy: source storage id. link: optional source member whose group/settings are retained."))
                    .Prop("priority", Schema.Enum("Storage priority", "low", "normal", "preferred", "important", "critical"))
                    .Prop("reset", Schema.Enum("Filter baseline; omit to preserve existing allowances.", "none", "all"))
                    .Prop("allow_defs", Schema.Array(Schema.String("Exact item defName"), "Allow these item types."))
                    .Prop("disallow_defs", Schema.Array(Schema.String("Exact item defName"), "Disallow these item types."))
                    .Prop("allow_categories", Schema.Array(Schema.String("Exact ThingCategoryDef name"), "Allow category descendants."))
                    .Prop("disallow_categories", Schema.Array(Schema.String("Exact ThingCategoryDef name"), "Disallow category descendants."))
                    .Prop("hitpoints_min", JsonValue.NewObject().Set("type","number").Set("minimum",0).Set("maximum",1).Set("description","Minimum remaining hitpoints fraction."))
                    .Prop("hitpoints_max", JsonValue.NewObject().Set("type","number").Set("minimum",0).Set("maximum",1).Set("description","Maximum remaining hitpoints fraction."))
                    .Prop("quality_min", Schema.Enum("Minimum quality","Awful","Poor","Normal","Good","Excellent","Masterwork","Legendary"))
                    .Prop("quality_max", Schema.Enum("Maximum quality","Awful","Poor","Normal","Good","Excellent","Masterwork","Legendary"))
                    .Prop("special_filters", Schema.Array(Schema.Object().Prop("def", Schema.String("SpecialThingFilterDef name"), true).Prop("allow", Schema.Boolean("Whether allowed"), true).Build(), "Optional special filters, e.g. rotten or tainted. Read inspect first."))
                    .Prop("offset", Schema.Integer("Paging offset", 0)).Prop("limit", Schema.Integer("Rows per page (default 20)", 1, 100)).ToJson(),
                Preview = (ctx,a) => "Storage " + a.GetString("action") + ": " + (a.GetString("target") ?? a["targets"]?.ToJson() ?? ""), Execute = Execute
            });
        }
        static List<Store> Stores(Map map)
        {
            var all = new List<Store>();
            foreach (var z in map.zoneManager.AllZones.OfType<Zone_Stockpile>())
                all.Add(new Store { Id = "zone:" + z.GetUniqueLoadID(), Label = z.label, Parent = z, Zone = z });
            foreach (var t in map.listerThings.AllThings.Where(t => t.Faction == Faction.OfPlayer && t.Spawned && !t.Position.Fogged(map)))
                if (t is IStoreSettingsParent parent && parent.StorageTabVisible && parent.GetStoreSettings() != null)
                    all.Add(new Store { Id = "thing:" + t.thingIDNumber, Label = Label(t), Parent = parent, Thing = t });
            return all;
        }
        static Store Find(List<Store> all, string id) => all.FirstOrDefault(s => s.Id == id || s.Thing != null && s.Thing.thingIDNumber.ToString() == id);
        static JsonValue Describe(Store s, int offset, int limit, bool full)
        {
            var settings = s.Settings;
            var cells = s.Cells.ToList();
            var stored = cells.SelectMany(c => c.GetThingList(s.Thing?.Map ?? s.Zone.Map)).Where(t => t.def.category == ThingCategory.Item).Distinct().ToList();
            var data = JsonValue.NewObject().Set("id", s.Id).Set("label", s.Label).Set("priority", settings.Priority.ToString()).Set("cells", cells.Count)
                .Set("occupied_stacks", stored.Count).Set("stored_units", stored.Sum(t => t.stackCount)).Set("allowed_def_count", settings.filter.AllowedDefCount)
                .Set("contract", "native IStoreSettingsParent").Set("hitpoints_min",settings.filter.AllowedHitPointsPercents.min).Set("hitpoints_max",settings.filter.AllowedHitPointsPercents.max)
                .Set("quality_min",settings.filter.AllowedQualityLevels.min.ToString()).Set("quality_max",settings.filter.AllowedQualityLevels.max.ToString());
            if (s.Thing != null)
            {
                data.Set("def", s.Thing.def.defName).Set("mod", s.Thing.def.modContentPack?.PackageId ?? "");
                data.Set("declared_stack_capacity", cells.Count * EnvironmentTools.StacksPerCell(s.Thing.def));
                data.Set("capacity_note", "Declared capacity; mods may impose dynamic weight/item limits. Occupancy is observed.");
                var power = s.Thing.TryGetComp<CompPowerTrader>(); if (power != null) data.Set("powered", power.PowerOn);
            }
            if (cells.Count > 0) data.Set("ambient_temperature_c", cells[0].GetTemperature(s.Thing?.Map ?? s.Zone.Map));
#if RW15_OR_NEWER
            if (s.Parent is IStorageGroupMember member && member.Group != null)
                data.Set("group", member.Group.GetUniqueLoadID()).Set("group_members", member.Group.MemberCount);
#endif
            data.Set("rejected_stacks", stored.Count(t => !settings.AllowedToAccept(t)));
            if (full)
            {
                var defs = settings.filter.AllowedThingDefs.OrderBy(d => d.defName).ToList();
                var rows = JsonValue.NewArray(); foreach (var def in defs.Skip(offset).Take(limit)) rows.Add(JsonValue.NewObject().Set("def", def.defName).Set("effective", settings.AllowedToAccept(def)));
                data["allowed_defs"] = rows; data.Set("offset", offset); if (offset + rows.Count < defs.Count) data.Set("next_offset", offset + rows.Count);
                var special = JsonValue.NewArray(); foreach (var def in DefDatabase<SpecialThingFilterDef>.AllDefsListForReading) special.Add(JsonValue.NewObject().Set("def", def.defName).Set("label", def.label).Set("allowed", settings.filter.Allows(def))); data["special_filters"] = special;
                data["contents"] = JsonValue.ArrayOf(stored.Take(limit).Select(t => t.def.defName + ":" + t.stackCount));
            }
            return data;
        }
        static ToolResult Execute(ToolContext ctx, JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var all = Stores(map); string action = a.GetString("action");
            int offset = Math.Max(0,a.GetInt("offset")), limit = Math.Max(1,Math.Min(100,a.GetInt("limit",20)));
            if (action == "list")
            {
                var data = JsonValue.NewObject().Set("total", all.Count).Set("offset",offset).Set("map_id",map.uniqueID);
                var rows = JsonValue.NewArray(); foreach (var s in all.Skip(offset).Take(limit)) rows.Add(Describe(s,0,limit,false)); data["stores"] = rows;
                if (offset + rows.Count < all.Count) data.Set("next_offset",offset+rows.Count);
                return ToolResult.NoChange("Native storage contracts; inspect a target for full settings. Mod storage outside this interface needs an adapter.",data);
            }
            if (action == "link") return Link(all,a,map);
            var target = Find(all,a.GetString("target"));
            if (target == null) return NotFound("Unknown storage target on this map; use manage_storage action=list.");
            if (action == "inspect") return ToolResult.NoChange("Observed storage and effective allowances.",Describe(target,offset,limit,true));
            if (action == "unlink") return Unlink(target);
            if (action != "copy" && action != "configure") return Invalid("Unknown storage action.");
            var proposed = new StorageSettings(); proposed.CopyFrom(target.Settings);
            if (action == "copy")
            {
                var source = Find(all,a.GetString("source")); if (source == null) return NotFound("Unknown source storage.");
                proposed.CopyFrom(source.Settings);
            }
            if (a.Has("priority"))
            { if (!Enum.TryParse<StoragePriority>(a.GetString("priority"),true,out var priority)) return Invalid("Unknown priority."); proposed.Priority = priority; }
            var parent = target.Parent.GetParentStoreSettings();
            if (a.GetString("reset") == "none") proposed.filter.SetDisallowAll();
            if (a.GetString("reset") == "all") proposed.filter.SetAllowAll(parent?.filter);
            foreach (string key in new[] { "allow_defs", "disallow_defs" })
                foreach (var name in a.GetStringList(key))
                { var def = DefDatabase<ThingDef>.GetNamedSilentFail(name); if (def == null) return NotFound("Unknown item def " + name); if (key == "allow_defs" && parent != null && !parent.AllowedToAccept(def)) return ToolResult.Fail("blocked", "This container's native restrictions do not accept " + name); proposed.filter.SetAllow(def,key == "allow_defs"); }
            foreach (string key in new[] { "allow_categories", "disallow_categories" })
                foreach (var name in a.GetStringList(key))
                { var def = DefDatabase<ThingCategoryDef>.GetNamedSilentFail(name); if (def == null) return NotFound("Unknown category " + name); proposed.filter.SetAllow(def,key == "allow_categories"); }
            float hpMin = (float)a.GetDouble("hitpoints_min",proposed.filter.AllowedHitPointsPercents.min), hpMax = (float)a.GetDouble("hitpoints_max",proposed.filter.AllowedHitPointsPercents.max);
            if (hpMin < 0 || hpMax > 1 || hpMin > hpMax) return Invalid("Use 0 <= hitpoints_min <= hitpoints_max <= 1.");
            proposed.filter.AllowedHitPointsPercents = new FloatRange(hpMin,hpMax);
            var qMin=proposed.filter.AllowedQualityLevels.min; var qMax=proposed.filter.AllowedQualityLevels.max;
            if(a.Has("quality_min") && !Enum.TryParse(a.GetString("quality_min"),out qMin)) return Invalid("Unknown minimum quality.");
            if(a.Has("quality_max") && !Enum.TryParse(a.GetString("quality_max"),out qMax)) return Invalid("Unknown maximum quality.");
            if(qMin>qMax) return Invalid("quality_min must not exceed quality_max.");
            proposed.filter.AllowedQualityLevels = new QualityRange(qMin,qMax);
            if (a["special_filters"]?.IsArray == true)
                foreach (var row in a["special_filters"].Arr)
                { var def = DefDatabase<SpecialThingFilterDef>.GetNamedSilentFail(row.GetString("def")); if (def == null) return NotFound("Unknown special filter " + row.GetString("def")); proposed.filter.SetAllow(def,row.GetBool("allow")); }
            if (parent != null) foreach (var def in proposed.filter.AllowedThingDefs.ToList()) if (!parent.AllowedToAccept(def)) proposed.filter.SetAllow(def,false);
            if (SettingsKey(target.Settings) == SettingsKey(proposed)) return ToolResult.NoChange("Storage settings already match.",Describe(target,0,limit,true));
            var before = new StorageSettings(); before.CopyFrom(target.Settings);
            var applied = target.Settings;
            try { applied.CopyFrom(proposed); target.Parent.Notify_SettingsChanged(); }
            catch (Exception e) { try { applied.CopyFrom(before); target.Parent.Notify_SettingsChanged(); } catch { } return ToolResult.Fail("failed", "Storage settings failed; rollback attempted: " + e.Message); }
            var r = ToolResult.Success("Storage settings applied through the game's native contract; linked members share these settings. Hauling is not yet completed.",Describe(target,0,limit,true)).WithChange("Configured " + target.Label);
            return r.WithUndo(() => { applied.CopyFrom(before); target.Parent.Notify_SettingsChanged(); }, "Restore storage settings");
        }
        static string SettingsKey(StorageSettings settings) => settings.Priority + "|" + settings.filter.AllowedHitPointsPercents + "|" + settings.filter.AllowedQualityLevels + "|" +
            string.Join(",",settings.filter.AllowedThingDefs.Select(d => d.defName).OrderBy(s => s)) + "|" +
            string.Join(",",DefDatabase<SpecialThingFilterDef>.AllDefsListForReading.Where(d => settings.filter.Allows(d)).Select(d => d.defName).OrderBy(s => s));
        static ToolResult Link(List<Store> all, JsonValue a, Map map)
        {
#if RW15_OR_NEWER
            var stores = a.GetStringList("targets").Select(id => Find(all,id)).ToList();
            if (stores.Count < 2 || stores.Any(s => s == null || !(s.Parent is IStorageGroupMember))) return Invalid("Link needs at least two native storage group members from list.");
            var source = a.Has("source") ? Find(all,a.GetString("source")) : stores[0];
            if (source == null || !stores.Contains(source)) return Invalid("source must be one of targets.");
            var members = stores.Select(s => (IStorageGroupMember)s.Parent).Distinct().ToList();
            if (members.Count < 2) return Invalid("Choose at least two distinct storage members.");
            if (members.Any(m => m.StorageGroupTag != members[0].StorageGroupTag || m.Map != map)) return ToolResult.Fail("blocked","These native storage groups are incompatible.");
            var anchor = (IStorageGroupMember)source.Parent;
            if (anchor.Group != null && members.All(m => m.Group == anchor.Group)) return ToolResult.NoChange("Already linked.");
            var group = anchor.Group ?? map.storageGroups.NewGroup(); if (anchor.Group == null) group.InitFrom(anchor);
            foreach (var member in members) member.SetStorageGroup(group);
            return ToolResult.Success("Linked storage settings; source group's filters/priority now apply to all linked members.",JsonValue.NewObject().Set("group",group.GetUniqueLoadID()).Set("members",group.MemberCount)).WithChange("Linked storage settings");
#else
            return ToolResult.Fail("unavailable","Storage group editing requires RimWorld 1.5 or newer; use copy instead.");
#endif
        }
        static ToolResult Unlink(Store store)
        {
#if RW15_OR_NEWER
            if (!(store.Parent is IStorageGroupMember member)) return ToolResult.Fail("unavailable","This storage does not implement the game's group interface.");
            if (member.Group == null) return ToolResult.NoChange("Already independent.");
            member.SetStorageGroup(null);
            return ToolResult.Success("Storage unlinked; its effective settings were retained.").WithChange("Unlinked " + store.Label);
#else
            return ToolResult.Fail("unavailable","Storage group editing requires RimWorld 1.5 or newer.");
#endif
        }
    }
}
