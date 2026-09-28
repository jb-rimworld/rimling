using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using RimWorld;
using Verse;

namespace Rimling.Core
{
    // Stable, small front door for both API and MCP clients. The full typed registry remains the
    // execution authority. Discovery is not permission: invoke resolves before approval/policy checks.
    [RimlingToolProvider]
    public static class ToolCatalog
    {
        public const string InvokeName = "invoke_tool";
        static readonly HashSet<string> FrontDoor = new HashSet<string> {
            "discover_tools", "describe_tool", InvokeName, "get_tool_result", "get_overview", "get_screen",
            "list_maps", "notebook", "schedule_wakeup", "colony_tasks", "stop_temporary_autopilot"
        };
        public static List<ToolDef> Compact(IEnumerable<ToolDef> available) => available.Where(d => FrontDoor.Contains(d.Name)).ToList();
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef { Name = "discover_tools", Category = "meta", Description = "Search available game actions by goal or domain. Returns compact names and availability. Read describe_tool before an unfamiliar action, then invoke_tool. All normal tools remain reachable, including installed mod content.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"query\":{\"type\":\"string\"},\"domain\":{\"type\":\"string\"},\"offset\":{\"type\":\"integer\",\"minimum\":0},\"limit\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":40}}}", Execute = Search });
            ToolRegistry.Register(new ToolDef { Name = "describe_tool", Category = "meta", Description = "Get the exact argument schema, permissions and availability of one named action before invoking it.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"}},\"required\":[\"tool\"]}", Execute = Describe });
            ToolRegistry.Register(new ToolDef { Name = InvokeName, Category = "meta", Description = "Execute a discovered action with its exact arguments. The action's ordinary permissions, confirmation, map, cancellation and outcome checks apply. discover_tools and describe_tool provide names/schemas; do not invent them.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"},\"confirm\":{\"type\":\"boolean\"},\"map_id\":{\"type\":\"integer\"}},\"required\":[\"tool\",\"args\"]}",
                Execute = (ctx,a) => ToolResult.Fail("invalid_args", "Invocation must resolve to one concrete tool.") });
            ToolRegistry.Register(new ToolDef { Name = "get_tool_result", Category = "meta", Description = "Read a page or nested JSON pointer from a large previous result. Keeps complete data accessible when a transport response was compacted.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"result_id\":{\"type\":\"string\"},\"path\":{\"type\":\"string\"},\"offset\":{\"type\":\"integer\",\"minimum\":0},\"limit\":{\"type\":\"integer\",\"minimum\":1,\"maximum\":100}},\"required\":[\"result_id\"]}", Execute = (ctx,a) => ToolResultPages.Read(a) });
            ToolRegistry.Register(new ToolDef { Name = "list_maps", Category = "observe", Scope = ToolScope.InGame, Description = "List loaded maps and their stable map_id. Supply map_id to game tools to act there without changing the player's camera. Includes pocket maps and expedition maps.",
                Execute = (ctx,a) => { var rows = JsonValue.NewArray(); foreach (var map in Find.Maps) rows.Add(JsonValue.NewObject().Set("map_id", map.uniqueID).Set("name", map.Parent?.Label ?? "map").Set("width", map.Size.x).Set("height", map.Size.z).Set("visible", map == Find.CurrentMap).Set("colonists", map.mapPawns.FreeColonistsSpawnedCount)); return ToolResult.NoChange("Loaded maps.", rows); } });
        }
        public static ToolResult Resolve(ref string name, ref JsonValue args)
        {
            var d = ToolRegistry.Get(name);
            if (d?.Name != InvokeName)
            {
                // Checks compare names: a CLI alias (mcp__rimling__x) always becomes the canonical name.
                if (d != null) name = d.Name;
                if (d?.Name == "apply_actions" && args?.IsObject == true)
                {
                    // A single item object is read as a one-element batch (as NormalizeArgs would), so unwrap it first.
                    if (args["actions"]?.IsObject == true) { var one = JsonValue.NewArray(); one.Add(args["actions"]); args["actions"] = one; }
                    if (args["actions"]?.IsArray == true)
                        foreach (var item in args["actions"].Arr)
                        {
                            if (item?.IsObject != true) continue;
                            string innerName = item.GetString("tool"); var innerArgs = item["args"] ?? JsonValue.NewObject();
                            var innerDef = ToolRegistry.Get(innerName);
                            if (innerDef == null) continue;
                            if (innerDef.Name != InvokeName) { item.Set("tool", innerDef.Name); continue; }
                            var error = Resolve(ref innerName, ref innerArgs); if (error != null) return error;
                            item.Set("tool", innerName); item["args"] = innerArgs;
                        }
                }
                return null;
            }
            string target = args?.GetString("tool");
            var inner = args?["args"];
            if (string.IsNullOrWhiteSpace(target) || inner?.IsObject != true) return ToolResult.Fail("invalid_args", "invoke_tool requires tool and an args object. Use describe_tool for its schema.");
            var found = ToolRegistry.Get(target);
            if (found == null || found.Name == InvokeName) return ToolResult.Fail("not_found", "Unknown or recursive tool '" + target + "'. Use discover_tools.");
            // A wrapper's request for approval must never be weakened by an inner false.
            if (args.Has("confirm")) inner.Set("confirm",args.GetBool("confirm") || inner.GetBool("confirm"));
            foreach (string key in new[] { "map_id", "expected_generation", "expected_map", "expected_revision" })
                if (args.Has(key))
                {
                    if (inner.Has(key) && inner[key].ToJson() != args[key].ToJson()) return ToolResult.Fail("invalid_args","Conflicting outer/inner " + key + "; supply one unambiguous target and freshness guard.");
                    inner[key] = args[key];
                }
            name = found.Name; args = inner;
            // A facade may wrap the batch itself. Unwrap nested actions before the approval
            // planner sees it, so a mutating action can never masquerade as an Observe facade.
            return Resolve(ref name, ref args);
        }
        // Safety net for approval classification: after Resolve no batch item may still name the facade.
        public static bool HasUnresolvedItem(JsonValue args)
        {
            var list = args?["actions"];
            if (list?.IsArray != true) return false;
            foreach (var item in list.Arr)
                if (item?.IsObject == true && ToolRegistry.Get(item.GetString("tool"))?.Name == InvokeName) return true;
            return false;
        }
        public const string UnresolvedItemText = "A batch item still names invoke_tool; give each item its concrete tool and args.";
        static string Blocked(ToolDef d, ToolContext ctx)
        {
            if ((d.Scope & ToolRegistry.CurrentScope()) == 0) return "wrong_scope";
            if (!ToolRegistry.TierAllowed(d.Tier, out string why)) return why;
            if (ctx.Turn?.TierCap != null && d.Tier > ctx.Turn.TierCap.Value) return "outside turn permission";
            if (ToolRegistry.IsFairAutopilot(ctx) && (d.Name == "ui_click" || d.Name == "set_mod_setting" || d.Tier > ToolTier.Help)) return "not verified for fair autopilot";
            return null;
        }
        static readonly HashSet<string> StopWords = new HashSet<string> {
            "the", "and", "for", "with", "from", "into", "onto", "that", "this", "these", "those", "all", "any", "some",
            "how", "what", "which", "who", "can", "could", "should", "would", "you", "your", "our", "are", "was", "were",
            "has", "have", "not", "but", "its", "their", "them", "please", "want", "need"
        };
        static ToolResult Search(ToolContext ctx, JsonValue a)
        {
            string query = a.GetString("query", "").ToLowerInvariant(), domain = a.GetString("domain", "").ToLowerInvariant();
            var raw = query.Split(new[] { ' ', ',', '-', '_', '.', '?', '/' }, StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
            // Short and filler words match inside almost every name; a query of only such words still filters by them.
            var words = raw.Where(w => w.Length >= 3 && !StopWords.Contains(w)).ToArray();
            if (words.Length == 0) words = raw;
            var candidates = ToolRegistry.All.Where(d => !FrontDoor.Contains(d.Name) || d.Name == "colony_tasks")
                .Where(d => domain.Length == 0 || (d.Category ?? "").ToLowerInvariant().Contains(domain) || d.Name.Contains(domain))
                .Select(d => new { Def = d, Score = words.Sum(w => Array.IndexOf(d.Name.Split('_'), w) >= 0 ? 6 : d.Name.Contains(w) ? 3 : (d.Description ?? "").ToLowerInvariant().Contains(w) ? 1 : 0) })
                .Where(x => words.Length == 0 || x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Def.Name).ToList();
            int offset = Math.Max(0, a.GetInt("offset")), limit = Math.Max(1, Math.Min(40, a.GetInt("limit", 12)));
            var rows = JsonValue.NewArray();
            foreach (var x in candidates.Skip(offset).Take(limit))
            { var d = x.Def; var row = JsonValue.NewObject().Set("tool", d.Name).Set("domain", d.Category).Set("mutates", d.Mutates).Set("tier", d.Tier.ToString()).Set("summary", FirstSentence(d.Description)); string blocked = Blocked(d, ctx); row.Set("available", blocked == null); if (blocked != null) row.Set("blocked_reason", blocked); rows.Add(row); }
            var data = JsonValue.NewObject().Set("total", candidates.Count).Set("offset", offset); data["tools"] = rows;
            if (offset + rows.Count < candidates.Count) data.Set("next_offset", offset + rows.Count);
            return ToolResult.NoChange("Describe a matching tool to obtain its arguments, then invoke it. Availability is rechecked on execution.", data);
        }
        static ToolResult Describe(ToolContext ctx, JsonValue a)
        {
            var d = ToolRegistry.Get(a.GetString("tool"));
            if (d == null) return ToolResult.Fail("not_found", "Unknown action; use discover_tools.");
            var data = JsonValue.NewObject().Set("tool", d.Name).Set("description", d.Description).Set("mutates", d.Mutates).Set("tier", d.Tier.ToString());
            data["inputSchema"] = JsonValue.ParseOrNull(ToolRegistry.SchemaWithReserved(d));
            string blocked = Blocked(d, ctx); data.Set("available", blocked == null); if (blocked != null) data.Set("blocked_reason", blocked);
            return ToolResult.NoChange("Action contract.", data);
        }
        static string FirstSentence(string s) { if (string.IsNullOrEmpty(s)) return ""; int end = s.IndexOf(". ", StringComparison.Ordinal); if (end < 0) end = s.Length; return s.Substring(0, Math.Min(end, 200)); }
        public static string PromptSummary(Map map)
        {
            var b = new StringBuilder("Use discover_tools by current goal; describe_tool gives exact schemas; invoke_tool reaches the complete action registry. ");
            b.Append("Normal gameplay: manage_storage list/inspect/configure/copy/link; pawn_abilities list/cast; manage_mechs list/mode/assign/recharge; manage_rituals list/plan/start; get_gameplay_context for ideology, roles, rituals, DLC state. ");
            b.Append("Use list_maps and map_id for other loaded maps. Opaque mod UI/settings are not automatically validated gameplay. ");
            var dlc = LoadedModManager.RunningModsListForReading.Where(m => m.IsOfficialMod).Select(m => m.Name);
            b.Append("Active official content: ").Append(string.Join(", ", dlc)).Append('.');
            return b.AppendLine().ToString();
        }
    }
}
