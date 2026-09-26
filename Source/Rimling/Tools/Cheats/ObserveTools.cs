using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using RimWorld;
using Verse;
using Rimling.Core;
using Rimling.Core.Mods;

namespace Rimling.Tools.Cheats
{
    // Observe-tier tool: list_defs. Pure read, works everywhere (Scope Any) so the model can browse
    // what's available even in the main menu / pre-game. Majestas' list_options, extended with proper
    // offset paging and a few more categories (faction, research; pawn -> pawn_kind).
    [RimlingToolProvider]
    public static class ObserveToolsProvider
    {
        static readonly string[] Categories =
        {
            "incident", "quest", "item", "weapon", "apparel", "pawn_kind", "xenotype", "gene", "weather",
            "game_condition", "disease", "mental_state", "inspiration", "trait", "skill", "factor", "faction", "research", "building", "storage", "recipe", "any"
        };

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "list_defs",
                Category = "cheat",
                Tier = ToolTier.Observe,
                Scope = ToolScope.Any,
                Mutates = false,
                Description = "List concrete, currently-loaded game content in one category (includes modded content), so you know exact defNames before calling a cheat tool. " +
                              "Supports paging via offset+limit for large categories. Optional mod = only content added by that mod (packageId or name, see list_mods); " +
                              "with mod the category may be left out (= any: every def the mod adds, with its type). building = things you can place with place_blueprints, storage = storage buildings incl. mod storage (stacks capacity, whether researched), recipe = bills for add_bill. " +
                              "Categories: " + string.Join(", ", Categories) + ".",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{" +
                    "\"category\":{\"type\":\"string\",\"enum\":[" + string.Join(",", Categories.Select(c => "\"" + c + "\"")) + "]}," +
                    "\"filter\":{\"type\":\"string\",\"description\":\"case-insensitive substring on defName/label\"}," +
                    "\"mod\":{\"type\":\"string\",\"description\":\"only defs added by this mod: packageId (preferred) or name, see list_mods\"}," +
                    "\"limit\":{\"type\":\"integer\",\"description\":\"default 40, max 80\"}," +
                    "\"offset\":{\"type\":\"integer\",\"description\":\"default 0, for paging past a previous 'more' note\"}" +
                    "},\"required\":[]}",
                Execute = (ctx, a) =>
                {
                    string category = a.GetString("category", "");
                    if (string.IsNullOrEmpty(category)) category = a.GetString("type", "");   // common alias
                    if (string.IsNullOrEmpty(category) && a.Has("mod")) category = "any";
                    if (string.IsNullOrEmpty(category) || Array.IndexOf(Categories, category) < 0)
                        return ToolResult.Fail("invalid_args", "Unknown category '" + category + "'. Valid: " + string.Join(", ", Categories) + ".");

                    string filter = (a.GetString("filter", "") ?? "").Trim();
                    int limit = Math.Max(1, Math.Min(80, a.GetInt("limit", 40)));
                    int offset = Math.Max(0, a.GetInt("offset", 0));

                    ModInfo mod = null;
                    string modQuery = (a.GetString("mod", "") ?? "").Trim();
                    if (modQuery.Length > 0)
                    {
                        mod = ModLookup.Find(modQuery, out var modErr);
                        if (mod == null) return ToolResult.Fail("not_found", modErr);
                        if (category == "factor") return ToolResult.Fail("invalid_args", "Difficulty factors do not come from mods; call list_defs factor without mod.");
                    }

                    List<string> all;
                    try { all = BuildLines(category, ctx.Map, filter, mod?.Pack); }
                    catch (Exception e) { return ToolResult.Fail("failed", "list_defs '" + category + "' failed: " + e.Message); }

                    int total = all.Count;
                    var page = all.Skip(offset).Take(limit).ToList();
                    var sb = new StringBuilder();
                    sb.Append(category).Append(": ").Append(total).Append(" total");
                    if (filter.Length > 0) sb.Append(", filter='").Append(filter).Append('\'');
                    if (mod != null) sb.Append(", mod='").Append(mod.Name).Append("' [").Append(mod.PackageIdPlayerFacing).Append(']');
                    sb.AppendLine();
                    foreach (var line in page) sb.AppendLine("  " + line);
                    int shown = offset + page.Count;
                    if (shown < total) sb.AppendLine("… " + (total - shown) + " more (call again with offset=" + shown + ")");

                    var data = JsonValue.NewObject().Set("total", total).Set("offset", offset).Set("returned", page.Count);
                    return ToolResult.Success(sb.ToString().TrimEnd(), data);
                }
            });
        }

        // Which permission fire_incident / start_condition will need for this def.
        static string SafetyTag(bool gameOver, bool harmless) => gameOver ? " [ends the game: always refused]" : harmless ? "" : " [harmful: needs Destructive]";

        static List<string> BuildLines(string category, Map map, string filter, ModContentPack pack = null)
        {
            var res = new List<string>();
            bool F(string s) => CheatCommon.Match(filter, s);
            bool M(Def d) => pack == null || (d != null && d.modContentPack == pack);   // optional mod filter

            switch (category)
            {
                case "building":
                    foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading.Where(t => t.category == ThingCategory.Building && t.designationCategory != null && !t.IsFrame && !t.IsBlueprint))
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ") [" + d.designationCategory.defName + "]");
                    break;
                case "storage":
                    foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading.Where(t => t.designationCategory != null && Rimling.Tools.Colony.EnvironmentTools.IsStorageBuilding(t)))
                        if (M(d) && (F(d.defName) || F(d.label)))
                            res.Add(Rimling.Tools.Colony.EnvironmentTools.StorageDefLine(d) + (d.IsResearchFinished ? "" : " [needs research]"));
                    break;
                case "recipe":
                    foreach (var d in DefDatabase<RecipeDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label)))
                        {
                            var users = d.AllRecipeUsers?.Take(3).Select(u => u.defName).ToList();
                            res.Add(d.defName + " (" + d.label + ")" + (users != null && users.Count > 0 ? " at " + string.Join("/", users) : ""));
                        }
                    break;
                case "any":
                    if (pack == null) throw new ArgumentException("category 'any' needs mod=<packageId>");
                    foreach (var d in pack.AllDefs)
                        if (d != null && !(d.defName ?? "").StartsWith("Blueprint_") && !(d.defName ?? "").StartsWith("Frame_") && (F(d.defName) || F(d.label))) res.Add(d.defName + (string.IsNullOrEmpty(d.label) ? "" : " (" + d.label + ")") + " [" + d.GetType().Name + "]");
                    break;
                case "incident":
                    foreach (var d in DefDatabase<IncidentDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ") [cat=" + d.category?.defName + "]" + SafetyTag(CheatSafety.IsGameOverIncident(d), CheatSafety.IsHarmlessIncident(d)));
                    break;
                case "quest":
                    foreach (var d in DefDatabase<QuestScriptDef>.AllDefsListForReading.Where(q => q.rootSelectionWeight > 0f))
                        if (M(d) && F(d.defName)) res.Add(d.defName);
                    break;
                case "item":
                    foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading.Where(t => t.BaseMarketValue > 0f && t.category == ThingCategory.Item && ItemsPawnsToolsProvider.IsGivableItem(t)))
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ", mv=" + (int)d.BaseMarketValue + ", stack=" + d.stackLimit + ")");
                    break;
                case "weapon":
                    foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading.Where(t => t.IsWeapon && t.BaseMarketValue > 0f))
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + (d.IsRangedWeapon ? ", ranged" : ", melee") + ", mv=" + (int)d.BaseMarketValue + ")");
                    break;
                case "apparel":
                    foreach (var d in DefDatabase<ThingDef>.AllDefsListForReading.Where(t => t.IsApparel))
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ", mv=" + (int)d.BaseMarketValue + ")");
                    break;
                case "pawn_kind":
                    foreach (var d in DefDatabase<PawnKindDef>.AllDefsListForReading.Where(k => k.RaceProps != null && k.RaceProps.Humanlike))
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "xenotype":
                    foreach (var d in DefDatabase<XenotypeDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "gene":
                    foreach (var d in DefDatabase<GeneDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "weather":
                    foreach (var d in DefDatabase<WeatherDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "game_condition":
                    foreach (var d in DefDatabase<GameConditionDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")" + SafetyTag(CheatSafety.IsGameOverCondition(d), CheatSafety.IsHarmlessCondition(d)));
                    break;
                case "disease":
                    // Illnesses and conditions only (no injuries, lost body parts or implants — those need a specific body part).
                    foreach (var d in DefDatabase<HediffDef>.AllDefsListForReading.Where(hd => hd.isBad && (hd.makesSickThought || hd.chronic || hd.lethalSeverity > 0f) && CheatCommon.CanInflictAsCondition(hd)))
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "mental_state":
                    foreach (var d in DefDatabase<MentalStateDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + (string.IsNullOrEmpty(d.label) ? "" : " (" + d.label + ")"));
                    break;
                case "inspiration":
                    foreach (var d in DefDatabase<InspirationDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "trait":
                    foreach (var d in DefDatabase<TraitDef>.AllDefsListForReading)
                        if (M(d) && F(d.defName)) res.Add(d.defName);
                    break;
                case "skill":
                    foreach (var d in DefDatabase<SkillDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label))) res.Add(d.defName + " (" + d.label + ")");
                    break;
                case "factor":
                    var diff = Find.Storyteller?.difficulty;
                    if (diff != null)
                        foreach (var fi in typeof(Difficulty).GetFields(BindingFlags.Instance | BindingFlags.Public))
                            if ((fi.FieldType == typeof(float) || fi.FieldType == typeof(bool) || fi.FieldType == typeof(int)) && F(fi.Name))
                                res.Add(fi.Name + " = " + fi.GetValue(diff));
                    break;
                case "faction":
                    // Find.FactionManager => Find.World.factionManager, which is null in the true main menu
                    // (no world yet) — that's a normal state for this Scope=Any tool, not an error.
                    if (Find.World == null) { res.Add("(unavailable — no world loaded yet; start or load a game first)"); break; }
                    foreach (var f in Find.FactionManager.AllFactions.Where(f => !f.IsPlayer && !f.Hidden))
                        if (M(f.def) && (F(f.def?.defName) || F(f.Name)))
                            res.Add((f.def?.defName ?? "?") + " (\"" + f.Name + "\"" + (f.HostileTo(Faction.OfPlayer) ? ", hostile" : ", goodwill=" + f.PlayerGoodwill) + (f.defeated ? ", defeated" : "") + ")");
                    break;
                case "research":
                    // Find.ResearchManager => Current.Game.researchManager, unguarded — null in the main menu.
                    if (Current.Game == null) { res.Add("(unavailable — no game loaded yet; start or load a game first)"); break; }
                    foreach (var d in DefDatabase<ResearchProjectDef>.AllDefsListForReading)
                        if (M(d) && (F(d.defName) || F(d.label)))
#if RW15_OR_NEWER
                            res.Add(d.defName + " (" + d.label + (d.IsFinished ? ", DONE" : ", " + (int)d.ProgressReal + "/" + (int)d.Cost) + ")");
#else
                            res.Add(d.defName + " (" + d.label + (d.IsFinished ? ", DONE" : ", " + (int)d.ProgressReal + "/" + (int)d.baseCost) + ")");
#endif
                    break;
            }
            return res;
        }
    }
}
