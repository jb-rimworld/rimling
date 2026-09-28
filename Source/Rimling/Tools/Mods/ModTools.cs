using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Rimling.Core;
using Rimling.Core.Mods;
using Rimling.Tools.Colony;
using Rimling.Tools.Editors;
using RimWorld;
using Verse;

namespace Rimling.Tools.Mods
{
    // Finds a running mod by package id, name, alias (from Rimling's notes) or workshop id. Shared with list_defs.

    // Mod awareness: which mods run, what they add, their notes, buttons (gizmos) of modded things and mod settings.
    [RimlingToolProvider]
    public static class ModTools
    {
        const string Category = "mods";
        const int TextBudget = 10500;   // stays below ToolResult.ToModelString's cap

        static void Reg(ToolDef d)
        {
            d.Category = Category;
            if (d.Preview != null)
            {
                var inner = d.Preview; var name = d.Name;
                d.Preview = (ctx, a) =>
                {
                    try { return inner(ctx, a); }
                    catch (Exception e) { RLog.Debug("preview " + name + ": " + e.Message); return Kit.T("Rimling.Mods.Preview.Generic"); }
                };
            }
            if (d.Execute != null)
            {
                var run = d.Execute; var name = d.Name;
                d.Execute = (ctx, a) =>
                {
                    try { return run(ctx, a ?? JsonValue.NewObject()); }
                    catch (Exception e) { RLog.Exception("tool " + name, e); return ToolResult.Fail("failed", name + " failed: " + e.Message); }
                };
            }
            ToolRegistry.Register(d);
        }

        public static void Register()
        {
            Reg(new ToolDef
            {
                Name = "list_mods",
                Description = "List the running mods (load order) with what each adds in numbers (buildings, recipes, research, new tabs, settings) and whether Rimling has curated notes " +
                              "on it. Use it to find out which mods the player uses before advising or acting on modded content; then get_mod_info for one mod. " +
                              "Pages with offset/limit (players may run 1000 mods).",
                ParametersSchema = Schema.Object()
                    .Prop("filter", Schema.String("Case-insensitive text in the name, packageId, author, alias or category."))
                    .Prop("only", Schema.Enum("known = Rimling has notes; unknown = no notes (official content excluded); large = big mods; outdated = notes older than the installed mod version.",
                        "known", "unknown", "large", "outdated"))
                    .Prop("limit", Schema.Integer("Lines per page, default 60, max 80.", 1, 80))
                    .Prop("offset", Schema.Integer("Skip this many matches (paging).", 0))
                    .Prop("refresh", Schema.Boolean("Rebuild the mod catalog and re-read the notes first (rarely needed)."))
                    .ToJson(),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = (ctx, a) => ListMods(a)
            });
            Reg(new ToolDef
            {
                Name = "get_mod_info",
                Description = "Everything Rimling knows about one running mod: its curated notes (summary, play guide, tips for your tools, key defs, compatibility; with a warning " +
                              "when the notes are older than the installed version) plus live facts read from the game (content counts, Architect buildings with defNames, research, " +
                              "new tabs, settings, code features). Use it before explaining or using a mod's content. section=guide or facts saves tokens; " +
                              "section=defs lists the mod's defs (filter by def_type, paging); section=code only the code facts.",
                ParametersSchema = Schema.Object()
                    .Prop("mod", Schema.String("packageId (preferred), name, alias or workshop id."), true)
                    .Prop("section", Schema.Enum("What to return (default all).", "all", "guide", "facts", "defs", "code"))
                    .Prop("def_type", Schema.String("For section=defs: def class, e.g. ThingDef, RecipeDef, ResearchProjectDef, HediffDef."))
                    .Prop("filter", Schema.String("For section=defs: text in defName or label."))
                    .Prop("limit", Schema.Integer("For section=defs: default 60, max 150.", 1, 150))
                    .Prop("offset", Schema.Integer("For section=defs: paging offset.", 0))
                    .ToJson(),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = (ctx, a) => GetModInfo(a)
            });
            Reg(new ToolDef
            {
                Name = "list_gizmos",
                Description = "List the buttons (gizmos) the game shows for one thing or pawn when it is selected - including buttons added by mods - with index, label, " +
                              "kind (action / toggle with its state / other = opens a menu or needs a target / display), disabled reason and the mod that added it. " +
                              "Use it to learn how to operate modded buildings; press action/toggle buttons with use_gizmo.",
                ParametersSchema = Schema.Object()
                    .Prop("target", Schema.Ref("Thing, building or pawn"), true)
                    .ToJson(),
                Tier = ToolTier.Observe, Scope = ToolScope.InGame, Mutates = false,
                Execute = (ctx, a) => ListGizmos(ctx, a)
            });
            Reg(new ToolDef
            {
                Name = "use_gizmo",
                Description = "Press a button (gizmo) of a colony thing or pawn, like the player clicking it: an action button runs; a toggle is switched (toggle_to=true/false " +
                              "sets a state, omitted = flip). Pick the button by label (preferred) or by index from list_gizmos. Only things of the colony (or unowned items). " +
                              "Disabled buttons and buttons that open a menu or need a target are refused. This cannot be undone automatically: set confirm=true for buttons " +
                              "that destroy, release, launch, detonate or are otherwise hard to take back.",
                ParametersSchema = Schema.Object()
                    .Prop("target", Schema.Ref("Thing, building or pawn"), true)
                    .Prop("label", Schema.String("Button label as list_gizmos shows it (case-insensitive; a unique part is enough)."))
                    .Prop("index", Schema.Integer("Button index from list_gizmos (used when no label is given, or to pick between equal labels).", 0))
                    .Prop("toggle_to", Schema.Boolean("For toggles: the wanted state (true = on). Omit to flip."))
                    .ToJson(),
                Tier = ToolTier.Help, Scope = ToolScope.InGame, Mutates = true,
                Preview = (ctx, a) => PreviewUseGizmo(a),
                Execute = (ctx, a) => UseGizmo(ctx, a)
            });
            Reg(new ToolDef
            {
                Name = "get_mod_settings",
                Description = "Read a mod's settings (the values behind Options > Mod settings > <mod>): simple fields (on/off, numbers, text, choices) with their current values. " +
                              "Lists, dictionaries and nested objects are not shown. Secret-looking fields (keys, tokens, passwords) are hidden.",
                ParametersSchema = Schema.Object()
                    .Prop("mod", Schema.String("packageId (preferred), name, alias or workshop id."), true)
                    .Prop("filter", Schema.String("Only fields whose name contains this text."))
                    .ToJson(),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = (ctx, a) => GetModSettings(a)
            });
            Reg(new ToolDef
            {
                Name = "set_mod_setting",
                Description = "Change one simple mod setting (bool, whole number, decimal number, text or choice) found with get_mod_settings, and save the mod's settings file. " +
                              "The value is checked against the field's type. Some mods only apply a changed setting after a restart or when their settings page closes. " +
                              "Undo restores the old value.",
                ParametersSchema = Schema.Object()
                    .Prop("mod", Schema.String("packageId (preferred), name, alias or workshop id."), true)
                    .Prop("field", Schema.String("Field name exactly as get_mod_settings shows it."), true)
                    .Prop("value", Schema.String("New value: true/false, a number (dot as decimal separator), text, or a choice name."), true)
                    .ToJson(),
                Tier = ToolTier.Help, Scope = ToolScope.Any, Mutates = true,
                Preview = (ctx, a) => PreviewSetSetting(a),
                Execute = (ctx, a) => SetSetting(a)
            });
        }

        // =====================================================================================================
        // list_mods
        // =====================================================================================================

        static readonly string[] OnlyValues = { "known", "unknown", "large", "outdated" };

        static ToolResult ListMods(JsonValue a)
        {
            if (a.GetBool("refresh")) ModCatalog.Invalidate();
            var all = ModCatalog.All;
            string filter = (a.GetString("filter", "") ?? "").Trim();
            string only = (a.GetString("only", "") ?? "").Trim().ToLowerInvariant();
            if (only.Length > 0 && Array.IndexOf(OnlyValues, only) < 0)
                return ToolResult.Fail("invalid_args", "Unknown value for only: '" + only + "'. Valid: " + string.Join(", ", OnlyValues) + ".");
            Kit.Paging(a, 60, 80, out int offset, out int limit);

            int official = all.Count(m => m.Official);
            int known = all.Count(m => m.Knowledge != null);
            int guides = all.Count(m => m.Knowledge != null && m.Knowledge.HasGuide);
            int unknown = all.Count(m => m.Knowledge == null && !m.Official && !ModLookup.IsRimling(m));
            int outdated = all.Count(m => m.Outdated);

            var matches = all.Where(m => MatchesFilter(m, filter) && MatchesOnly(m, only)).ToList();
            var sb = new StringBuilder();
            sb.Append(all.Count).Append(" mods active (").Append(official).Append(" official/DLC); Rimling has notes on ").Append(known)
              .Append(" (").Append(guides).Append(" with a play guide), ").Append(unknown).Append(" unknown");
            if (outdated > 0) sb.Append(", ").Append(outdated).Append(" with possibly outdated notes");
            sb.Append('.');
            if (filter.Length > 0 || only.Length > 0)
                sb.Append(" Matching").Append(filter.Length > 0 ? " '" + filter + "'" : "").Append(only.Length > 0 ? " [" + only + "]" : "").Append(": ").Append(matches.Count).Append('.');
            sb.AppendLine();

            int shown = 0, i = offset;
            for (; i < matches.Count && shown < limit; i++)
            {
                string line = ModLine(matches[i]);
                if (sb.Length + line.Length > TextBudget && shown > 0) break;
                sb.AppendLine(line);
                shown++;
            }
            if (i < matches.Count) sb.AppendLine("... " + (matches.Count - i) + " more (call again with offset=" + i + ").");
            if (shown > 0) sb.Append("Details: get_mod_info mod=<packageId>.");
            var data = JsonValue.NewObject().Set("total", all.Count).Set("matched", matches.Count).Set("offset", offset).Set("returned", shown);
            return ToolResult.Success(sb.ToString().TrimEnd(), data);
        }

        static bool MatchesFilter(ModInfo m, string f)
        {
            if (string.IsNullOrEmpty(f)) return true;
            bool Has(string s) => s != null && s.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0;
            if (Has(m.Name) || Has(m.PackageIdPlayerFacing) || Has(m.Author) || Has(m.WorkshopId)) return true;
            var k = m.Knowledge;
            return k != null && (Has(k.Name) || Has(k.Category) || k.Aliases.Any(Has));
        }

        static bool MatchesOnly(ModInfo m, string only)
        {
            switch (only)
            {
                case "known": return m.Knowledge != null;
                case "unknown": return m.Knowledge == null && !m.Official && !ModLookup.IsRimling(m);
                case "large": return m.Size == "large";
                case "outdated": return m.Outdated;
                default: return true;
            }
        }

        static string ModLine(ModInfo m)
        {
            string status;
            if (m.Knowledge != null)
            {
                status = "notes" + (m.Knowledge.HasGuide ? "+guide" : "");
                if (m.Knowledge.Category != null) status += " (" + m.Knowledge.Category + ")";
                if (m.Outdated) status += ", possibly outdated";
                if (m.Official) status = "official, " + status;
            }
            else status = m.Official ? "official" : ModLookup.IsRimling(m) ? "this is Rimling itself" : "no notes";
            string line = (m.Index + 1) + ". " + Short(m.Name, 48) + " [" + m.PackageIdPlayerFacing + "]" + (m.Size == "large" ? " large" : "") +
                          " - " + m.ShortFacts(5) + " - " + status;
            return Short(line, 220);
        }

        // =====================================================================================================
        // get_mod_info
        // =====================================================================================================

        static ToolResult GetModInfo(JsonValue a)
        {
            var m = ModLookup.Find(a.GetString("mod"), out var err);
            if (m == null) return ToolResult.Fail("not_found", err);
            string section = (a.GetString("section", "all") ?? "all").Trim().ToLowerInvariant();
            if (section.Length == 0) section = "all";
            if (section != "all" && section != "guide" && section != "facts" && section != "defs" && section != "code")
                return ToolResult.Fail("invalid_args", "Unknown section '" + section + "'. Valid: all, guide, facts, defs, code.");
            if (section == "defs") return ModDefs(m, a);

            var sb = new StringBuilder();
            AppendHeader(sb, m);
            if (section == "all" || section == "guide") AppendKnowledge(sb, m, section == "guide");
            if (section == "all" || section == "facts") AppendFacts(sb, m);
            if (section == "all" || section == "code" || section == "facts") AppendCode(sb, m, section == "code");
            if (m.Knowledge == null && !m.Official && section != "code")
                sb.AppendLine("Rimling has no curated notes on this mod. Explore it: get_mod_info section=defs (all its defs), list_defs with mod=\"" + m.PackageIdPlayerFacing +
                              "\" (e.g. category item, weapon, research), list_gizmos on one of its buildings, get_mod_settings mod=\"" + m.PackageIdPlayerFacing + "\".");
            string text = sb.ToString().TrimEnd();
            if (text.Length > TextBudget + 900) text = text.Substring(0, TextBudget + 900) + "... (cut; ask for one section)";
            var data = JsonValue.NewObject().Set("packageId", m.PackageIdPlayerFacing).Set("known", m.Knowledge != null).Set("outdated", m.Outdated).Set("size", m.Size);
            if (m.Knowledge != null) data["knowledge_validation"] = ModKnowledgeLinter.Inspect(m.Knowledge);
            return ToolResult.NoChange(text, data);
        }

        static void AppendHeader(StringBuilder sb, ModInfo m)
        {
            sb.Append(m.Name).Append(" [").Append(m.PackageIdPlayerFacing).Append(']');
            if (m.Official) sb.Append(m.IsCore ? " - the base game" : " - official DLC");
            if (!string.IsNullOrEmpty(m.Author)) sb.Append(" by ").Append(Short(m.Author, 80));
            sb.AppendLine();
            var bits = new List<string>();
            int count = 0;
            try { count = ModCatalog.All.Count; } catch { }
            bits.Add("load order " + (m.Index + 1) + "/" + count);
            if (m.WorkshopId != null) bits.Add("workshop id " + m.WorkshopId);
            if (m.SupportedVersions.Count > 0) bits.Add("game versions " + string.Join(", ", m.SupportedVersions));
            if (m.Updated.HasValue) bits.Add("updated " + ModKnowledgeStore.FormatDate(m.Updated) + (m.UpdatedFromSteam ? " (Steam)" : " (file date)"));
            bits.Add("size " + m.Size);
            sb.AppendLine(string.Join("; ", bits) + ".");
        }

        static void AppendKnowledge(StringBuilder sb, ModInfo m, bool full)
        {
            var k = m.Knowledge;
            if (k == null) return;
            sb.Append("RIMLING'S NOTES");
            var meta = new List<string>();
            if (!string.IsNullOrEmpty(k.KnowledgeDate)) meta.Add("written " + k.KnowledgeDate);
            if (!string.IsNullOrEmpty(k.ModUpdated)) meta.Add("for the mod version of " + k.ModUpdated);
            if (k.GameVersions.Count > 0) meta.Add("game " + string.Join("/", k.GameVersions));
            if (k.Category != null) meta.Add(k.Category);
            if (meta.Count > 0) sb.Append(" (").Append(string.Join(", ", meta)).Append(')');
            sb.AppendLine(":");
            if (m.Outdated && m.OutdatedNote != null) sb.AppendLine("WARNING: " + m.OutdatedNote);
            sb.AppendLine("Knowledge and load compatibility are not proof that gameplay actions work. Validate exact tools via describe_tool and live native contracts. Fair autopilot cannot use opaque UI/settings callbacks; typed storage, abilities, ritual and mech tools expose their actual runtime support.");
            if (k.Summary != null) sb.AppendLine("Summary: " + k.Summary);
            if (k.Guide != null) sb.AppendLine("Guide: " + (full ? Short(k.Guide, 9000) : Short(k.Guide, 4500) + (k.Guide.Length > 4500 ? " (more with section=guide)" : "")));
            if (k.Rimling != null) sb.AppendLine("Tips for your tools: " + k.Rimling);
            if (k.KeyDefs.Count > 0) sb.AppendLine("Key defs: " + string.Join(", ", k.KeyDefs.Take(40)));
            if (k.Tabs.Count > 0) sb.AppendLine("Tabs/menus: " + string.Join(", ", k.Tabs.Take(20)));
            if (k.Settings != null) sb.AppendLine("Settings: " + k.Settings);
            if (k.CompatStatus != null || k.CompatNotes != null)
                sb.AppendLine("Compatibility: " + (k.CompatStatus ?? "?") + (k.CompatTested != null ? " (tested: " + k.CompatTested + ")" : "") + (k.CompatNotes != null ? ": " + k.CompatNotes : ""));
        }

        static void AppendFacts(StringBuilder sb, ModInfo m)
        {
            sb.Append("LIVE FACTS: ").Append(m.DefCount).Append(" defs");
            if (m.GeneratedSkipped > 0) sb.Append(" (+").Append(m.GeneratedSkipped).Append(" auto-generated)");
            if (m.DefTypes.Count > 0) sb.Append("; by type: ").Append(string.Join(", ", m.DefTypes.Take(10).Select(kv => kv.Key + " " + kv.Value)));
            sb.AppendLine(".");
            sb.AppendLine("Adds: " + m.ShortFacts(20) + (m.OtherBuildings > 0 ? ", " + m.OtherBuildings + " non-buildable structures" : "") +
                          (m.Jobs > 0 ? ", " + m.Jobs + " jobs" : "") + (m.PawnKinds > 0 ? ", " + m.PawnKinds + " pawn kinds" : "") + ".");
            if (m.BuildingDefs.Count > 0)
            {
                const int max = 40;
                var parts = new List<string>();
                int n = 0;
                foreach (var g in m.BuildingDefs.GroupBy(b => b.designationCategory).OrderBy(g => g.Key?.order ?? 0))
                {
                    var names = new List<string>();
                    foreach (var b in g) { if (n >= max) break; names.Add(ModInfo.DefLabel(b) + " [" + b.defName + "]"); n++; }
                    if (names.Count > 0) parts.Add(ModInfo.DefLabel(g.Key) + ": " + string.Join(", ", names));
                    if (n >= max) break;
                }
                sb.Append("Buildings (Architect menu > tab): ").Append(string.Join("; ", parts));
                if (m.BuildingDefs.Count > max) sb.Append("; +").Append(m.BuildingDefs.Count - max).Append(" more (section=defs def_type=ThingDef)");
                sb.AppendLine(".");
            }
            if (m.ResearchDefs.Count > 0)
            {
                sb.Append("Research");
                if (m.ResearchTabs.Count > 0) sb.Append(" (tab ").Append(string.Join(", ", m.ResearchTabs)).Append(')');
                sb.Append(": ").Append(string.Join(", ", m.ResearchDefs.Take(15).Select(r => ModInfo.DefLabel(r) + " [" + r.defName + "]")));
                if (m.ResearchDefs.Count > 15) sb.Append(", +").Append(m.ResearchDefs.Count - 15).Append(" more");
                sb.AppendLine(".");
            }
            if (m.MainTabs.Count > 0) sb.AppendLine("New main tabs (bottom bar): " + DefList(m.MainTabs, 10) + ".");
            if (m.ArchitectTabs.Count > 0) sb.AppendLine("New Architect tabs: " + DefList(m.ArchitectTabs, 10) + ".");
            if (m.WorkTypes.Count > 0) sb.AppendLine("New work types (Work tab columns): " + DefList(m.WorkTypes, 10) + ".");
            if (m.HumanlikeRaces.Count > 0) sb.AppendLine("Humanlike races: " + DefList(m.HumanlikeRaces, 10) + ".");
            if (m.Xenotypes.Count > 0) sb.AppendLine("Xenotypes: " + DefList(m.Xenotypes, 12) + ".");
            if (m.Factions.Count > 0) sb.AppendLine("Factions: " + DefList(m.Factions, 12) + ".");
            if (m.Storytellers.Count > 0) sb.AppendLine("Storytellers: " + DefList(m.Storytellers, 6) + ".");
            if (m.PatchFiles > 0) sb.AppendLine("XML patch files: " + m.PatchFiles + " (it changes existing game or mod content).");
            if (m.HasSettings) sb.AppendLine("Settings: yes - Options > Mod settings > '" + Short(m.SettingsLabel, 60) + "' (read them with get_mod_settings).");
            else sb.AppendLine("Settings: none.");
        }

        static string DefList<T>(List<T> defs, int max) where T : Def
        {
            var s = string.Join(", ", defs.Take(max).Select(d => ModInfo.DefLabel(d) + " [" + d.defName + "]"));
            if (defs.Count > max) s += ", +" + (defs.Count - max) + " more";
            return s;
        }

        static void AppendCode(StringBuilder sb, ModInfo m, bool detailed)
        {
            CodeFacts c;
            try { c = m.Code; } catch (Exception e) { sb.AppendLine("Code: could not be read (" + e.Message + ")."); return; }
            if (c == null || c.Assemblies == 0) { sb.AppendLine("Code: none (XML only)."); return; }
            sb.Append("Code: ").Append(c.Assemblies).Append(c.Assemblies == 1 ? " assembly (" : " assemblies (").Append(string.Join(", ", c.AssemblyNames.Take(6))).Append("), ")
              .Append(c.Types).Append(" types");
            if (c.UsesHarmony) sb.Append(", Harmony patches on ").Append(c.PatchedGameMethods).Append(" game methods");
            if (c.ModClasses.Count > 0) sb.Append(", mod class ").Append(string.Join("/", c.ModClasses));
            if (c.SettingsType != null) sb.Append(", settings class ").Append(c.SettingsType);
            sb.AppendLine(".");
            if (c.Kinds.Count > 0)
                sb.AppendLine("Code features: " + string.Join("; ", c.Kinds.Select(k => k.Count + " " + k.Label + (detailed || k.Count <= 3 ? " (" + string.Join(", ", k.Names) + (k.Count > k.Names.Count ? ", ..." : "") + ")" : ""))) + ".");
        }

        static ToolResult ModDefs(ModInfo m, JsonValue a)
        {
            string type = (a.GetString("def_type", "") ?? "").Trim();
            string filter = (a.GetString("filter", "") ?? "").Trim();
            Kit.Paging(a, 60, 150, out int offset, out int limit);
            var defs = new List<Def>();
            try
            {
                foreach (var d in m.Pack.AllDefs)
                {
                    if (d == null || ModCatalog.IsAutoGenerated(d)) continue;
                    if (type.Length > 0 && !TypeMatches(d.GetType(), type)) continue;
                    if (filter.Length > 0 && !CheatsMatch(filter, d.defName) && !CheatsMatch(filter, d.label)) continue;
                    defs.Add(d);
                }
            }
            catch (Exception e) { return ToolResult.Fail("failed", "Could not read the defs of " + m.Name + ": " + e.Message); }
            defs = defs.OrderBy(d => d.GetType().Name, StringComparer.Ordinal).ThenBy(d => d.defName, StringComparer.OrdinalIgnoreCase).ToList();
            var sb = new StringBuilder();
            sb.Append("Defs of ").Append(ModLookup.Display(m)).Append(": ").Append(defs.Count);
            if (type.Length > 0) sb.Append(" of type ").Append(type);
            if (filter.Length > 0) sb.Append(" matching '").Append(filter).Append('\'');
            sb.AppendLine(" (auto-generated blueprints/frames/corpses not listed).");
            int i = offset, shown = 0;
            for (; i < defs.Count && shown < limit; i++)
            {
                var d = defs[i];
                string line = d.GetType().Name + " " + d.defName + (string.IsNullOrEmpty(d.label) ? "" : " (" + Short(d.label, 50) + ")") + DefHint(d);
                if (sb.Length + line.Length > TextBudget && shown > 0) break;
                sb.AppendLine(line);
                shown++;
            }
            if (i < defs.Count) sb.AppendLine("... " + (defs.Count - i) + " more (offset=" + i + ").");
            if (defs.Count == 0 && m.DefTypes.Count > 0) sb.AppendLine("Def types of this mod: " + string.Join(", ", m.DefTypes.Take(20).Select(kv => kv.Key + " " + kv.Value)) + ".");
            return ToolResult.Success(sb.ToString().TrimEnd(), JsonValue.NewObject().Set("total", defs.Count).Set("offset", offset).Set("returned", shown));
        }

        static bool CheatsMatch(string filter, string s) => s != null && s.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

        static bool TypeMatches(Type t, string q)
        {
            for (var x = t; x != null && x != typeof(object); x = x.BaseType)
            {
                if (string.Equals(x.Name, q, StringComparison.OrdinalIgnoreCase)) return true;
                if (x == typeof(Def)) break;
            }
            return t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string DefHint(Def d)
        {
            try
            {
                if (d is ThingDef td)
                {
                    if (td.category == ThingCategory.Building) return td.designationCategory != null ? " - building, Architect > " + ModInfo.DefLabel(td.designationCategory) : " - structure";
                    if (td.IsWeapon) return " - weapon";
                    if (td.IsApparel) return " - apparel";
                    if (td.race != null) return td.race.Humanlike ? " - humanlike race" : " - creature";
                    if (td.category == ThingCategory.Item) return " - item";
                    if (td.category == ThingCategory.Plant) return " - plant";
                }
                if (d is ResearchProjectDef rp && rp.tab != null) return " - research tab " + ModInfo.DefLabel(rp.tab);
            }
            catch { }
            return "";
        }

        // =====================================================================================================
        // gizmos
        // =====================================================================================================

        sealed class GizmoEntry
        {
            public int Index;
            public Gizmo G;
            public string Label;
            public string Kind;          // action | toggle | other | display
            public bool? State;          // toggles
            public bool Disabled;
            public string Reason;
            public string Source;        // mod that added the button (null = the game)
            public string Desc;
        }

        static readonly PropertyInfo DisabledProp = typeof(Gizmo).GetProperty("Disabled", BindingFlags.Instance | BindingFlags.Public);
        static readonly FieldInfo DisabledField = typeof(Gizmo).GetField("disabled", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        static readonly Dictionary<Type, string> kindCache = new Dictionary<Type, string>();

        static bool IsDisabled(Gizmo g)
        {
            try
            {
                if (DisabledProp != null) return (bool)DisabledProp.GetValue(g, null);
                if (DisabledField != null) return (bool)DisabledField.GetValue(g);
            }
            catch { }
            return false;
        }

        // Command_Action / Command_Toggle whose click does exactly "run the delegate"; subclasses that override
        // ProcessInput (targeting, float menus) count as "other".
        static string KindOf(Gizmo g)
        {
            var t = g.GetType();
            lock (kindCache)
            {
                if (kindCache.TryGetValue(t, out var k)) return k;
                string kind;
                if (g is Command_Toggle) kind = ProcessInputDeclaredBy(t, typeof(Command_Toggle)) ? "toggle" : "other";
                else if (g is Command_Action) kind = ProcessInputDeclaredBy(t, typeof(Command_Action)) ? "action" : "other";
                else if (g is Command) kind = "other";
                else kind = "display";
                kindCache[t] = kind;
                return kind;
            }
        }

        static bool ProcessInputDeclaredBy(Type t, Type expected)
        {
            try
            {
                var mi = t.GetMethod("ProcessInput", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(UnityEngine.Event) }, null);
                return mi == null || mi.DeclaringType == expected || (mi.DeclaringType != null && mi.DeclaringType.IsAssignableFrom(expected));
            }
            catch { return false; }
        }

        static List<GizmoEntry> CollectGizmos(Thing thing, out string warning)
        {
            warning = null;
            var res = new List<GizmoEntry>();
            try
            {
                foreach (var g in thing.GetGizmos())
                {
                    if (g == null || g is Command_Ability devAbility && AbilityTools.IsDeveloperGizmo(devAbility)) continue;
                    bool visible = true;
                    try { visible = g.Visible; } catch { }
                    if (!visible) continue;
                    var d = Describe(g, res.Count);
                    // Developer-mode buttons ("DEV: Fill", "Debug: …") are cheats: never offered or pressed.
                    string lab = (d.Label ?? "").TrimStart();
                    if (lab.StartsWith("DEV", StringComparison.OrdinalIgnoreCase) || lab.StartsWith("Debug", StringComparison.OrdinalIgnoreCase)) continue;
                    res.Add(d);
                    if (res.Count >= 60) break;
                }
            }
            catch (Exception e) { warning = "Some buttons could not be read (" + e.GetType().Name + ": " + e.Message + ")."; }
            return res;
        }

        static GizmoEntry Describe(Gizmo g, int index)
        {
            var e = new GizmoEntry { Index = index, G = g, Kind = KindOf(g) };
            try
            {
                if (g is Command c)
                {
                    string l = null;
                    try { l = c.LabelCap; } catch { }
                    if (string.IsNullOrWhiteSpace(l)) l = c.defaultLabel;
                    e.Label = Clean(l);
                    try { e.Desc = Clean(c.Desc); } catch { e.Desc = Clean(c.defaultDesc); }
                }
            }
            catch { }
            if (string.IsNullOrWhiteSpace(e.Label)) e.Label = g.GetType().Name;
            e.Disabled = IsDisabled(g);
            if (e.Disabled) e.Reason = Clean(g.disabledReason);
            Assembly asm = null;
            try
            {
                if (g is Command_Toggle ct)
                {
                    try { e.State = ct.isActive?.Invoke(); } catch { }
                    asm = ct.toggleAction?.Method?.DeclaringType?.Assembly;
                }
                else if (g is Command_Action ca) asm = ca.action?.Method?.DeclaringType?.Assembly;
                if (asm == null || asm == typeof(Command).Assembly) asm = g.GetType().Assembly;
                string owner = ModCatalog.CodeOwnerName(asm);
                if (owner != null && owner != "RimWorld") e.Source = owner;
            }
            catch { }
            return e;
        }

        static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            return Kit.OneLine(s, 200);
        }

        // Colonists, colony animals/mechs and buildings, and unowned items on the map (e.g. "forbid").
        static bool PlayerControls(Thing t, out string why)
        {
            why = null;
            try
            {
                if (t is Pawn p)
                {
                    if (p.Faction == Faction.OfPlayer) return true;
                    why = ColonyUtil.Label(t) + " is not controlled by the colony" + (p.IsPrisonerOfColony ? " (a prisoner)" : p.IsSlaveOfColony ? " (a slave)" : "") + ".";
                    return false;
                }
                if (t.Faction == Faction.OfPlayer) return true;
                if (t.Faction == null && t.def != null && t.def.category == ThingCategory.Item) return true;
                why = ColonyUtil.Label(t) + " does not belong to the colony.";
            }
            catch { why = "Could not check who owns this thing."; }
            return false;
        }

        static string ThingSource(Thing t)
        {
            try
            {
                var pack = t.def?.modContentPack;
                if (pack == null || pack.IsCoreMod) return null;
                return pack.Name;
            }
            catch { return null; }
        }

        static ToolResult ListGizmos(ToolContext ctx, JsonValue a)
        {
            if (!ColonyUtil.RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            if (!refs.TryThing(a["target"], out var thing, out var err)) return ToolResult.Fail("not_found", err);
            var list = CollectGizmos(thing, out var warn);
            bool ours = PlayerControls(thing, out var why);
            var sb = new StringBuilder();
            sb.Append("Buttons of ").Append(Refs.Describe(thing));
            if (thing.def != null) sb.Append(", ").Append(ModInfo.DefLabel(thing.def)).Append(" [").Append(thing.def.defName).Append(']');
            string src = ThingSource(thing);
            if (src != null) sb.Append(", from mod ").Append(src);
            sb.Append(": ").Append(list.Count).AppendLine(list.Count == 1 ? " button." : " buttons.");
            foreach (var e in list)
            {
                string kind = e.Kind == "toggle" ? "toggle: " + (e.State.HasValue ? (e.State.Value ? "ON" : "OFF") : "?") : e.Kind == "other" ? "other: " + e.G.GetType().Name : e.Kind;
                var line = new StringBuilder();
                line.Append(e.Index).Append(". [").Append(kind).Append("] ").Append(Short(e.Label, 60));
                if (e.Disabled) line.Append(" (disabled").Append(e.Reason != null ? ": " + Short(e.Reason, 100) : "").Append(')');
                if (e.Source != null) line.Append(" {from ").Append(Short(e.Source, 40)).Append('}');
                if (e.Desc != null) line.Append(" - ").Append(Short(e.Desc, 110));
                if (sb.Length + line.Length > TextBudget) { sb.AppendLine("... (more buttons cut)"); break; }
                sb.AppendLine(line.ToString());
            }
            if (warn != null) sb.AppendLine(warn);
            if (!ours) sb.AppendLine(why + " Rimling can't press these buttons.");
            else if (list.Count > 0) sb.AppendLine("Use the typed adapter shown below when available. use_gizmo permits only validated ordinary toggles in fair autopilot. Other menu/target commands need their own adapter; UI/settings access is not a gameplay bypass.");
            var data = JsonValue.NewObject().Set("id", thing.thingIDNumber).Set("count", list.Count).Set("controllable", ours);
            var rows = JsonValue.NewArray();
            foreach (var e in list)
            {
                var row = JsonValue.NewObject().Set("index",e.Index).Set("label",e.Label).Set("kind",e.Kind).Set("disabled",e.Disabled).Set("reason",e.Reason ?? "");
                string adapter = null;
                if (e.G is Command_Ability ability && !AbilityTools.IsDeveloperGizmo(ability))
                { adapter = "pawn_abilities"; row.Set("ability",ability.Ability?.Id ?? -1); }
                else if (e.G is Command_Ritual) adapter = "manage_rituals";
                else if (e.G is MechanitorControlGroupGizmo) adapter = "manage_mechs";
                else if (FairNativeToggle(e)) adapter = "use_gizmo";
                row.Set("status",!ours || e.Disabled ? "blocked" : adapter != null ? "available_via_adapter" : "unsupported_in_fair_autopilot");
                if (adapter != null) row.Set("tool",adapter);
                rows.Add(row);
            }
            data["gizmos"] = rows;
            if (thing is IStoreSettingsParent) data.Set("storage_tool","manage_storage");
            return ToolResult.NoChange(sb.ToString().TrimEnd(), data);
        }

        sealed class GizmoPlan
        {
            public Thing Thing;
            public GizmoEntry Entry;
            public bool? ToggleTo;
        }

        static ToolResult PlanGizmo(JsonValue a, out GizmoPlan plan)
        {
            plan = new GizmoPlan();
            if (!ColonyUtil.RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            if (!refs.TryThing(a["target"], out var thing, out var err)) return ToolResult.Fail("not_found", err);
            if (!PlayerControls(thing, out var why)) return ToolResult.Fail("forbidden", why + " Rimling only presses buttons of the colony's own things.");
            plan.Thing = thing;
            var list = CollectGizmos(thing, out _);
            if (list.Count == 0) return ToolResult.Fail("not_found", ColonyUtil.Label(thing) + " shows no buttons right now.");

            string label = (a.GetString("label", "") ?? "").Trim();
            bool hasIndex = Kit.TryInt(a, "index", out int index);
            GizmoEntry pick = null;
            if (label.Length > 0)
            {
                var exact = list.Where(e => string.Equals(e.Label, label, StringComparison.OrdinalIgnoreCase)).ToList();
                var pool = exact.Count > 0 ? exact : list.Where(e => e.Label != null && e.Label.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (pool.Count > 1 && hasIndex) pool = pool.Where(e => e.Index == index).ToList();
                if (pool.Count == 1) pick = pool[0];
                else if (pool.Count > 1)
                    return ToolResult.Fail("invalid_args", "Several buttons match '" + label + "': " + string.Join("; ", pool.Take(8).Select(e => e.Index + " = " + e.Label)) + ". Give the index too.");
                else
                    return ToolResult.Fail("not_found", "No button '" + label + "' on " + ColonyUtil.Label(thing) + ". Buttons: " + string.Join("; ", list.Take(20).Select(e => e.Index + " = " + e.Label)) + ".");
            }
            else if (hasIndex)
            {
                if (index < 0 || index >= list.Count) return ToolResult.Fail("invalid_args", "index must be 0.." + (list.Count - 1) + " (see list_gizmos).");
                pick = list[index];
            }
            else return ToolResult.Fail("invalid_args", "Give the button's label (preferred) or its index from list_gizmos.");

            if (pick.Disabled) return ToolResult.Fail("unavailable", "The button '" + pick.Label + "' is disabled" + (pick.Reason != null ? ": " + pick.Reason : "") + ".");
            if (pick.Kind != "action" && pick.Kind != "toggle")
                return ToolResult.Fail("unavailable", "The button '" + pick.Label + "' is not a simple button: this button opens a menu or needs a target (or only shows information); ask the player or use the UI tools.");
            if (pick.Kind == "action" && (pick.G as Command_Action)?.action == null) return ToolResult.Fail("unavailable", "The button '" + pick.Label + "' has no action.");
            if (pick.Kind == "toggle" && (pick.G as Command_Toggle)?.toggleAction == null) return ToolResult.Fail("unavailable", "The switch '" + pick.Label + "' has no action.");
            var tt = a["toggle_to"];
            if (tt != null && !tt.IsNull)
            {
                if (pick.Kind != "toggle") return ToolResult.Fail("invalid_args", "toggle_to only works for toggle buttons; '" + pick.Label + "' is an action button.");
                plan.ToggleTo = tt.AsBool();
            }
            plan.Entry = pick;
            return null;
        }

        static string PreviewUseGizmo(JsonValue a)
        {
            var err = PlanGizmo(a, out var plan);
            if (err != null) return Kit.Blocked(err.Text);
            string thing = ColonyUtil.Label(plan.Thing), label = plan.Entry.Label;
            string line;
            if (plan.Entry.Kind == "toggle")
            {
                bool? want = plan.ToggleTo ?? (plan.Entry.State.HasValue ? !plan.Entry.State.Value : (bool?)null);
                line = want.HasValue ? Kit.T(want.Value ? "Rimling.Mods.Preview.SwitchOn" : "Rimling.Mods.Preview.SwitchOff", label, thing) : Kit.T("Rimling.Mods.Preview.Toggle", label, thing);
            }
            else line = Kit.T("Rimling.Mods.Preview.Press", label, thing);
            return line + " " + Kit.T("Rimling.Mods.Preview.NoUndo");
        }

        static bool FairNativeToggle(GizmoEntry entry)
        {
            var action = entry.G is Command_Toggle toggle ? toggle.toggleAction : (entry.G as Command_Action)?.action;
            string owner = action?.Method?.DeclaringType?.FullName ?? "";
            return action?.Method?.Module.Assembly == typeof(CompFlickable).Assembly &&
                (owner == typeof(CompFlickable).FullName || owner.StartsWith(typeof(CompFlickable).FullName + "+",StringComparison.Ordinal) ||
                 owner == typeof(Pawn_DraftController).FullName || owner.StartsWith(typeof(Pawn_DraftController).FullName + "+",StringComparison.Ordinal));
        }

        static ToolResult UseGizmo(ToolContext ctx, JsonValue a)
        {
            var err = PlanGizmo(a, out var plan);
            if (err != null)
            {
                string label = (a.GetString("label", "") ?? "").ToLowerInvariant();
                if (ToolRegistry.IsFairAutopilot(ctx) && (label.Contains("owner") || label.Contains("besitzer") || label.Contains("bett")))
                    return ToolResult.Fail("not_allowed", "Owner-selection gizmos are not available to fair autopilot. For a bed use the typed, native action set_pawn_options pawns=[<pawn id>] bed=<bed id>; it checks eligibility/occupancy and supports undo. Do not retry the gizmo.");
                return err;
            }
            var thing = plan.Thing;
            var e = plan.Entry;
            if (ToolRegistry.IsFairAutopilot(ctx))
            {
                if (!FairNativeToggle(e))
                    return ToolResult.Fail("not_allowed", "This gizmo's effects are not verified for fair autopilot. Use a typed gameplay tool or let the player operate it.");
            }
            string thingLabel = ColonyUtil.Label(thing);

            bool? before = null;
            if (e.Kind == "toggle")
            {
                try { before = (e.G as Command_Toggle).isActive?.Invoke(); } catch { }
                if (plan.ToggleTo.HasValue && before.HasValue && before.Value == plan.ToggleTo.Value)
                    return ToolResult.NoChange("'" + e.Label + "' on " + Refs.Describe(thing) + " is already " + (before.Value ? "on" : "off") + "; nothing changed.");
            }

            // Select the thing like the player's click would (some buttons act on the selection), then restore.
            var selector = Find.Selector;
            List<object> previous = null;
            bool selected = false;
            try
            {
                if (selector != null && thing.Spawned && thing.Map == Find.CurrentMap)
                {
                    previous = selector.SelectedObjects.ToList();
                    selector.ClearSelection();
                    selector.Select(thing, false, false);
                    selected = true;
                }
            }
            catch { }
            int windowsBefore = 0; bool targetingBefore = false;
            try { windowsBefore = Find.WindowStack?.Count ?? 0; targetingBefore = Find.Targeter?.IsTargeting ?? false; } catch { }

            Exception failure = null;
            try
            {
                if (e.Kind == "toggle") (e.G as Command_Toggle).toggleAction();
                else (e.G as Command_Action).action();
            }
            catch (Exception ex) { failure = ex; }

            bool targeting = false; string newWindow = null;
            try
            {
                targeting = !targetingBefore && (Find.Targeter?.IsTargeting ?? false);
                var ws = Find.WindowStack;
                if (ws != null && ws.Count > windowsBefore) newWindow = ws.Windows[ws.Count - 1]?.GetType().Name;
            }
            catch { }
            if (selected && !targeting)
            {
                try { selector.ClearSelection(); } catch { }
                foreach (var o in previous)
                {
                    try
                    {
                        if (o == null || (o is Thing pt && (pt.Destroyed || !pt.Spawned || pt.Map != Find.CurrentMap))) continue;
                        selector.Select(o, false, false);
                    }
                    catch { }
                }
            }
            if (failure != null)
            {
                var inner = (failure as TargetInvocationException)?.InnerException ?? failure;
                RLog.Exception("use_gizmo '" + e.Label + "' on " + thing.def?.defName, inner);
                return ToolResult.Fail("failed", "The button's own code failed: " + inner.GetType().Name + ": " + inner.Message + ". Something may have changed partly; look at the thing again.");
            }

            var r = ToolResult.Success("");
            var text = new StringBuilder();
            if (e.Kind == "toggle")
            {
                bool? after = null;
                try { after = (e.G as Command_Toggle).isActive?.Invoke(); } catch { }
                text.Append("Switched '").Append(e.Label).Append("' on ").Append(Refs.Describe(thing));
                if (before.HasValue && after.HasValue) text.Append(" from ").Append(before.Value ? "on" : "off").Append(" to ").Append(after.Value ? "on" : "off");
                text.Append('.');
                if (after.HasValue) r.WithChange(Kit.T(after.Value ? "Rimling.Mods.Change.SwitchedOn" : "Rimling.Mods.Change.SwitchedOff", e.Label, thingLabel));
                else r.WithChange(Kit.T("Rimling.Mods.Change.Pressed", e.Label, thingLabel));
                if (before.HasValue && after.HasValue && before.Value == after.Value) text.Append(" The state did not change (the mod may apply it later or refuse it).");
            }
            else
            {
                text.Append("Pressed '").Append(e.Label).Append("' on ").Append(Refs.Describe(thing)).Append('.');
                r.WithChange(Kit.T("Rimling.Mods.Change.Pressed", e.Label, thingLabel));
            }
            if (targeting) text.Append(" It started targeting on the map: the player must click a target (or press Escape to cancel).");
            else if (newWindow != null) text.Append(" It opened a window/menu on screen (" + newWindow + "): the player may need to finish it there.");
            text.Append(" No undo: Rimling cannot take this back automatically.");
            r.Text = text.ToString();
            return r;
        }

        // =====================================================================================================
        // mod settings
        // =====================================================================================================

        sealed class SettingMember
        {
            public string Name;
            public Type Type;
            public bool Static;
            public bool Private;
            public bool Secret;
            public FieldInfo Field;
            public PropertyInfo Prop;

            public object Get(object target) => Field != null ? Field.GetValue(Static ? null : target) : Prop.GetValue(Static ? null : target, null);
            public void Set(object target, object value)
            {
                if (Field != null) Field.SetValue(Static ? null : target, value);
                else Prop.SetValue(Static ? null : target, value, null);
            }
        }

        const int MaxSettingFields = 80;
        static readonly string[] SecretWords = { "key", "token", "secret", "password", "passwd", "auth", "credential", "cookie", "session", "bearer" };

        static bool IsSimple(Type t) =>
            t == typeof(bool) || t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) ||
            t == typeof(float) || t == typeof(double) || t == typeof(string) || (t != null && t.IsEnum);

        static bool LooksSecret(string name, Type t)
        {
            if (string.IsNullOrEmpty(name)) return false;   // any type: a numeric pin or token is as secret as a string
            string n = name.ToLowerInvariant();
            return SecretWords.Any(w => n.Contains(w));
        }

        static List<SettingMember> SettingMembers(ModSettings s)
        {
            var res = new List<SettingMember>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var types = new List<Type>();
            for (var t = s.GetType(); t != null && t != typeof(ModSettings) && t != typeof(object); t = t.BaseType) types.Add(t);
            const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static;

            foreach (var t in types)
            {
                FieldInfo[] fields;
                try { fields = t.GetFields(Declared | BindingFlags.Public | BindingFlags.NonPublic); } catch { continue; }
                foreach (var f in fields)
                {
                    try
                    {
                        if (f.IsLiteral || f.IsInitOnly || !IsSimple(f.FieldType)) continue;
                        string name = f.Name;
                        PropertyInfo auto = null;
                        if (name.StartsWith("<", StringComparison.Ordinal))
                        {
                            // auto-property backing field: show the property when it has a public getter and setter
                            int end = name.IndexOf('>');
                            if (end <= 1) continue;
                            auto = t.GetProperty(name.Substring(1, end - 1), Declared | BindingFlags.Public);
                            if (auto == null || auto.GetGetMethod() == null || auto.GetSetMethod() == null || auto.GetIndexParameters().Length > 0) continue;
                            name = auto.Name;
                        }
                        else if (!f.IsPublic) continue;
                        if (!seen.Add(name)) continue;
                        res.Add(new SettingMember
                        {
                            Name = name, Type = f.FieldType, Static = f.IsStatic, Secret = LooksSecret(name, f.FieldType),
                            Field = auto == null ? f : null, Prop = auto
                        });
                    }
                    catch { }
                }
            }
            // Settings classes that keep everything in private fields: offer those, marked as such.
            if (res.Count == 0)
            {
                foreach (var t in types)
                {
                    FieldInfo[] fields;
                    try { fields = t.GetFields(Declared | BindingFlags.NonPublic); } catch { continue; }
                    foreach (var f in fields)
                    {
                        try
                        {
                            if (f.IsLiteral || f.IsInitOnly || !IsSimple(f.FieldType) || f.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                            if (!seen.Add(f.Name)) continue;
                            res.Add(new SettingMember { Name = f.Name, Type = f.FieldType, Static = f.IsStatic, Private = true, Secret = LooksSecret(f.Name, f.FieldType), Field = f });
                        }
                        catch { }
                    }
                }
            }
            return res;
        }

        static string TypeWord(Type t)
        {
            if (t == typeof(bool)) return "bool";
            if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte)) return "whole number";
            if (t == typeof(float) || t == typeof(double)) return "number";
            if (t == typeof(string)) return "text";
            if (t.IsEnum)
            {
                var names = Enum.GetNames(t);
                return "choice: " + string.Join("|", names.Take(10)) + (names.Length > 10 ? "|..." : "");
            }
            return t.Name;
        }

        static string ShowValue(object v)
        {
            if (v == null) return "(empty)";
            switch (v)
            {
                case bool b: return b ? "true" : "false";
                case float f: return f.ToString("0.#####", CultureInfo.InvariantCulture);
                case double d: return d.ToString("0.#####", CultureInfo.InvariantCulture);
                case string s: return "\"" + Short(RLog.Redact(s), 120) + "\"";
                case IFormattable fm: return fm.ToString(null, CultureInfo.InvariantCulture);
                default: return v.ToString();
            }
        }

        // The mod's loaded ModSettings object and its Mod handle.
        static bool ResolveSettings(ModInfo m, out Mod handle, out ModSettings settings, out ToolResult fail)
        {
            handle = null; settings = null; fail = null;
            if (ModLookup.IsRimling(m))
            {
                fail = ToolResult.Fail("forbidden", "Rimling's own settings are private (they hold keys and permissions); the player changes them in Options > Mod settings > Rimling.");
                return false;
            }
            foreach (var h in m.Handles)
            {
                var s = ModCatalog.SettingsOf(h);
                if (s != null) { handle = h; settings = s; return true; }
            }
            if (m.Handles.Count == 0)
                fail = ToolResult.Fail("unavailable", ModLookup.Display(m) + " has no settings (it has no mod class).");
            else if (m.HasSettings)
                fail = ToolResult.Fail("unavailable", ModLookup.Display(m) + " has a settings page ('" + m.SettingsLabel + "') but keeps its values in its own way, not in a standard settings object. " +
                                                      "Ask the player to open Options > Mod settings > '" + m.SettingsLabel + "'.");
            else
                fail = ToolResult.Fail("unavailable", ModLookup.Display(m) + " has no settings.");
            return false;
        }

        static ToolResult GetModSettings(JsonValue a)
        {
            var m = ModLookup.Find(a.GetString("mod"), out var err);
            if (m == null) return ToolResult.Fail("not_found", err);
            if (!ResolveSettings(m, out var handle, out var settings, out var fail)) return fail;
            string filter = (a.GetString("filter", "") ?? "").Trim();
            var members = SettingMembers(settings);
            var shownList = members.Where(x => filter.Length == 0 || x.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            var sb = new StringBuilder();
            sb.Append("Settings of ").Append(ModLookup.Display(m));
            if (m.HasSettings) sb.Append(" (Options > Mod settings > '").Append(Short(m.SettingsLabel, 60)).Append("')");
            sb.Append(", class ").Append(settings.GetType().Name).Append(": ").Append(members.Count).Append(" simple fields");
            if (filter.Length > 0) sb.Append(", ").Append(shownList.Count).Append(" matching '").Append(filter).Append('\'');
            sb.AppendLine(".");
            if (members.Count > 0 && members.All(x => x.Private)) sb.AppendLine("Only private fields found: they may be internal values rather than options; change them carefully.");
            int n = 0;
            foreach (var x in shownList)
            {
                if (n >= MaxSettingFields) { sb.AppendLine("... " + (shownList.Count - n) + " more (use filter)."); break; }
                string value;
                if (x.Secret) value = "(hidden)";
                else { try { value = ShowValue(x.Get(settings)); } catch (Exception e) { value = "(unreadable: " + e.GetType().Name + ")"; } }
                string line = x.Name + " (" + TypeWord(x.Type) + (x.Static ? ", static" : "") + (x.Private ? ", private" : "") + ") = " + value;
                if (sb.Length + line.Length > TextBudget) { sb.AppendLine("... (cut; use filter)"); break; }
                sb.AppendLine(line);
                n++;
            }
            if (members.Count == 0) sb.AppendLine("No simple fields (the options may be lists or nested objects). Ask the player to use the settings page.");
            else sb.AppendLine("Change one with set_mod_setting (mod, field, value). Lists, dictionaries and nested objects are not shown.");
            return ToolResult.Success(sb.ToString().TrimEnd(), JsonValue.NewObject().Set("fields", members.Count).Set("settingsClass", settings.GetType().Name));
        }

        sealed class SettingPlan
        {
            public ModInfo Mod;
            public Mod Handle;
            public ModSettings Settings;
            public SettingMember Member;
            public object OldValue;
            public object NewValue;
        }

        static ToolResult PlanSetting(JsonValue a, out SettingPlan plan)
        {
            plan = new SettingPlan();
            var m = ModLookup.Find(a.GetString("mod"), out var err);
            if (m == null) return ToolResult.Fail("not_found", err);
            if (!ResolveSettings(m, out var handle, out var settings, out var fail)) return fail;
            string field = (a.GetString("field", "") ?? "").Trim();
            if (field.Length == 0) return ToolResult.Fail("invalid_args", "field is required (see get_mod_settings).");
            var members = SettingMembers(settings);
            var member = members.FirstOrDefault(x => x.Name == field) ?? members.FirstOrDefault(x => string.Equals(x.Name, field, StringComparison.OrdinalIgnoreCase));
            if (member == null)
            {
                var part = members.Where(x => x.Name.IndexOf(field, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
                if (part.Count == 1) member = part[0];
                else if (part.Count > 1) return ToolResult.Fail("invalid_args", "Several fields match '" + field + "': " + string.Join(", ", part.Take(10).Select(x => x.Name)) + ".");
                else return ToolResult.Fail("not_found", "No simple setting '" + field + "' in " + ModLookup.Display(m) + ". Fields: " + string.Join(", ", members.Take(25).Select(x => x.Name)) + (members.Count > 25 ? ", ..." : "") + ".");
            }
            if (member.Secret) return ToolResult.Fail("forbidden", "'" + member.Name + "' looks like a key, token or password; Rimling does not read or write those. The player can set it on the settings page.");
            if (!a.Has("value")) return ToolResult.Fail("invalid_args", "value is required.");
            if (!TryParseValue(a["value"], member.Type, out var value, out var perr)) return ToolResult.Fail("invalid_args", "Bad value for " + member.Name + " (" + TypeWord(member.Type) + "): " + perr);
            object old;
            try { old = member.Get(settings); } catch (Exception e) { return ToolResult.Fail("failed", "Could not read " + member.Name + ": " + e.Message); }
            plan.Mod = m; plan.Handle = handle; plan.Settings = settings; plan.Member = member; plan.OldValue = old; plan.NewValue = value;
            return null;
        }

        static bool TryParseValue(JsonValue v, Type t, out object result, out string error)
        {
            result = null; error = null;
            if (v == null || v.IsNull) { error = "no value given."; return false; }
            string s = v.AsString() ?? "";
            string st = s.Trim();
            try
            {
                if (t == typeof(bool))
                {
                    if (v.IsBool) { result = v.Bool; return true; }
                    switch (st.ToLowerInvariant())
                    {
                        case "true": case "yes": case "on": case "1": result = true; return true;
                        case "false": case "no": case "off": case "0": result = false; return true;
                    }
                    error = "use true or false."; return false;
                }
                if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte))
                {
                    long l;
                    if (v.IsNumber)
                    {
                        if (double.IsNaN(v.Number) || Math.Abs(v.Number - Math.Round(v.Number)) > 1e-9) { error = "a whole number is needed."; return false; }
                        if (Math.Abs(v.Number) > 9e18) { error = "the number is too big."; return false; }
                        l = (long)Math.Round(v.Number);
                    }
                    else if (!long.TryParse(st, NumberStyles.Integer, CultureInfo.InvariantCulture, out l)) { error = "a whole number is needed."; return false; }
                    try { result = Convert.ChangeType(l, t, CultureInfo.InvariantCulture); return true; }
                    catch (OverflowException) { error = "the number is out of range for this field."; return false; }
                }
                if (t == typeof(float) || t == typeof(double))
                {
                    double d;
                    if (v.IsNumber) d = v.Number;
                    else if (!double.TryParse(st, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) { error = "a number is needed (dot as decimal separator)."; return false; }
                    if (double.IsNaN(d) || double.IsInfinity(d)) { error = "a finite number is needed."; return false; }
                    if (t == typeof(float))
                    {
                        if (Math.Abs(d) > float.MaxValue) { error = "the number is too big."; return false; }
                        result = (float)d;
                    }
                    else result = d;
                    return true;
                }
                if (t == typeof(string))
                {
                    if (s.Length > 1000) { error = "the text is too long (max 1000 characters)."; return false; }
                    result = s;
                    return true;
                }
                if (t.IsEnum)
                {
                    var names = Enum.GetNames(t);
                    string hit = names.FirstOrDefault(n => n == st) ?? names.FirstOrDefault(n => string.Equals(n, st, StringComparison.OrdinalIgnoreCase));
                    if (hit != null) { result = Enum.Parse(t, hit); return true; }
                    bool flags = t.GetCustomAttributes(typeof(FlagsAttribute), false).Length > 0;
                    if (flags && st.IndexOf(',') >= 0)
                    {
                        try { result = Enum.Parse(t, st, true); return true; } catch { }
                    }
                    if (long.TryParse(st, NumberStyles.Integer, CultureInfo.InvariantCulture, out long num))
                    {
                        var ev = Enum.ToObject(t, num);
                        if (Enum.IsDefined(t, ev)) { result = ev; return true; }
                    }
                    error = "choose one of " + string.Join(", ", names.Take(20)) + (names.Length > 20 ? ", ..." : "") + ".";
                    return false;
                }
            }
            catch (Exception e) { error = e.Message; return false; }
            error = "unsupported field type " + t.Name + ".";
            return false;
        }

        static string PreviewSetSetting(JsonValue a)
        {
            var err = PlanSetting(a, out var plan);
            if (err != null) return Kit.Blocked(err.Text);
            return Kit.T("Rimling.Mods.Preview.Setting", plan.Mod.Name, plan.Member.Name, ShowValue(plan.NewValue), ShowValue(plan.OldValue));
        }

        static bool ScribeIdle()
        {
            try { return Scribe.mode == LoadSaveMode.Inactive; } catch { return false; }
        }

        static ToolResult SetSetting(JsonValue a)
        {
            var err = PlanSetting(a, out var plan);
            if (err != null) return err;
            if (!ScribeIdle()) return ToolResult.Fail("unavailable", "The game is saving or loading right now; nothing was changed. Try again in a moment.");
            if (Equals(plan.OldValue, plan.NewValue))
                return ToolResult.Success(plan.Member.Name + " of " + plan.Mod.Name + " is already " + ShowValue(plan.NewValue) + "; nothing changed.");
            var member = plan.Member; var settings = plan.Settings; var handle = plan.Handle;
            object oldValue = plan.OldValue, newValue = plan.NewValue;
            try { member.Set(settings, newValue); }
            catch (Exception e) { return ToolResult.Fail("failed", "Could not set " + member.Name + ": " + ((e as TargetInvocationException)?.InnerException ?? e).Message); }
            try { handle.WriteSettings(); }
            catch (Exception e)
            {
                try { member.Set(settings, oldValue); } catch { }
                RLog.Exception("set_mod_setting write " + plan.Mod.PackageId, e);
                return ToolResult.Fail("failed", "The mod could not save its settings (" + e.Message + "); the old value was restored.");
            }
            object now = newValue;
            try { now = member.Get(settings); } catch { }
            string modName = plan.Mod.Name;
            var r = ToolResult.Success("Set " + member.Name + " of " + modName + " from " + ShowValue(oldValue) + " to " + ShowValue(now) + " and saved the mod's settings. " +
                                       "Some mods only apply a changed setting after a restart or when their settings page is opened and closed; tell the player if nothing seems to change.");
            r.WithChange(Kit.T("Rimling.Mods.Change.Setting", modName, member.Name, ShowValue(now), ShowValue(oldValue)));
            r.WithUndo(() =>
            {
                try
                {
                    member.Set(settings, oldValue);
                    if (ScribeIdle()) handle.WriteSettings();
                }
                catch (Exception e) { RLog.Exception("undo set_mod_setting " + modName, e); }
            }, Kit.T("Rimling.Mods.Undo.Setting"));
            return r;
        }

        // =====================================================================================================

        static string Short(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return s ?? "";
            s = s.Replace('\n', ' ').Replace('\r', ' ');
            return s.Length <= n ? s : s.Substring(0, Math.Max(1, n - 1)) + "…";
        }
    }
}
