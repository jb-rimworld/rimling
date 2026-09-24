using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using Verse;

namespace Rimling.Core
{
    // Single entry point for every tool call (Brain, MCP, schedules). Enforces permission tier and
    // scope, records mutations in the ActionLog. All Execute/Preview delegates run on the MAIN THREAD.
    public static class ToolRegistry
    {
        static readonly Dictionary<string, ToolDef> tools = new Dictionary<string, ToolDef>();
        public static event Action Changed;

        static readonly object toolsGate = new object();

        public static void Register(ToolDef def)
        {
            if (def == null || string.IsNullOrEmpty(def.Name) || (def.Execute == null && def.ExecuteWorker == null)) { RLog.Warn("invalid tool registration"); return; }
            lock (toolsGate)
            {
                if (tools.ContainsKey(def.Name)) RLog.Warn("tool re-registered: " + def.Name);
                tools[def.Name] = def;
            }
            Changed?.Invoke();
        }

        // Snapshot (thread-safe).
        public static IEnumerable<ToolDef> All { get { lock (toolsGate) return new List<ToolDef>(tools.Values); } }
        public static ToolDef Get(string name) { if (name == null) return null; lock (toolsGate) return tools.TryGetValue(name, out var d) ? d : null; }

        public static ToolScope CurrentScope()
        {
            try
            {
                if (Current.ProgramState == ProgramState.Playing && Current.Game != null && Find.CurrentMap != null) return ToolScope.InGame;
                if (Current.ProgramState == ProgramState.Playing) return ToolScope.InGame;
                if (Current.Game != null && Find.GameInitData != null) return ToolScope.PreGame;
                if (Find.WindowStack != null && Find.WindowStack.Windows.Any(w => w is Page)) return ToolScope.PreGame;
            }
            catch { }
            return ToolScope.MainMenu;
        }

        public static bool TierAllowed(ToolTier tier, out string why)
        {
            var s = RimlingMod.Settings;
            why = null;
            if (s == null) return tier == ToolTier.Observe;
            if (tier == ToolTier.Destructive && !s.allowDestructive) { why = "Destructive powers are disabled in Rimling's settings (Behaviour → Permissions)."; return false; }
            if ((int)tier > (int)s.maxTier && tier != ToolTier.Destructive) { why = "This needs the '" + tier + "' permission, but Rimling is limited to '" + s.maxTier + "' (settings → Permissions)."; return false; }
            if (tier == ToolTier.Destructive && (int)s.maxTier < (int)ToolTier.Cheat) { why = "Destructive powers require the 'Cheat' permission level."; return false; }
            return true;
        }

        // Tools the model may see right now.
        public static List<ToolDef> Available(ToolScope? scope = null)
        {
            var sc = scope ?? CurrentScope();
            var res = new List<ToolDef>();
            foreach (var d in All)
            {
                if ((d.Scope & sc) == 0) continue;
                if (!TierAllowed(d.Tier, out _)) continue;
                res.Add(d);
            }
            res.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            return res;
        }

        // Categories that exist but are locked by permissions (so the model can tell the player).
        public static List<string> LockedTiers()
        {
            var res = new List<string>();
            foreach (ToolTier t in Enum.GetValues(typeof(ToolTier)))
                if (!TierAllowed(t, out _) && All.Any(d => d.Tier == t)) res.Add(t.ToString());
            return res;
        }

        // MAIN THREAD.
        public static ToolResult Invoke(string name, JsonValue args, ToolContext ctx)
        {
            ctx = ctx ?? new ToolContext();
            args = args ?? JsonValue.NewObject();
            var def = Get(name);
            if (def == null) return ToolResult.Fail("not_found", "Unknown tool '" + name + "'.");
            if (!TierAllowed(def.Tier, out var why)) return ToolResult.Fail("forbidden", why);
            var sc = CurrentScope();
            if ((def.Scope & sc) == 0) return ToolResult.Fail("wrong_scope", "Tool '" + name + "' is not available on the current screen (" + sc + ").");

            if (ctx.DryRun && def.Mutates)
            {
                string preview = null;
                try { preview = def.Preview != null ? def.Preview(ctx, args) : DefaultPreview(def, args); }
                catch (Exception e) { preview = DefaultPreview(def, args) + " (preview error: " + e.Message + ")"; }
                return ToolResult.Success(preview);
            }

            if (def.Execute == null) return ToolResult.Fail("unavailable", "Tool '" + name + "' must be called off the main thread (use InvokeFromWorker).");
            ToolResult r;
            try { r = def.Execute(ctx, args) ?? ToolResult.Fail("failed", "Tool returned nothing."); }
            catch (Exception e)
            {
                RLog.Exception("tool " + name, e);
                r = ToolResult.Fail("failed", name + " failed: " + e.Message);
            }
            if (def.Mutates && r.Ok && def.Name != "apply_actions")   // batch items record themselves
            {
                var entry = ActionLog.Record(name, r, def.Tier, ctx.Caller);
                r.ActionLogId = entry.Id;
            }
            RLog.Debug("tool " + name + " -> " + (r.Ok ? "ok" : r.Error) + ": " + Trunc(r.Text, 200));
            return r;
        }

        // From a worker thread: marshals to the main thread and waits.
        public static ToolResult InvokeFromWorker(string name, JsonValue args, ToolContext ctx, int timeoutMs = 30000)
        {
            var def = Get(name);
            if (def != null && def.ExecuteWorker != null && !(ctx != null && ctx.DryRun && def.Mutates))
            {
                ctx = ctx ?? new ToolContext();
                args = args ?? JsonValue.NewObject();
                if (!TierAllowed(def.Tier, out var why)) return ToolResult.Fail("forbidden", why);
                ToolScope sc;
                try { sc = RimlingMainThread.Run(() => CurrentScope(), timeoutMs); }
                catch { return ToolResult.Fail("unavailable", "Could not check the game state (the game did not respond in time)."); }
                if ((def.Scope & sc) == 0) return ToolResult.Fail("wrong_scope", "Tool '" + name + "' is not available on the current screen (" + sc + ").");
                ToolResult wr;
                try { wr = def.ExecuteWorker(ctx, args) ?? ToolResult.Fail("failed", "Tool returned nothing."); }
                catch (Exception e) { RLog.Exception("tool " + name, e); wr = ToolResult.Fail("failed", name + " failed: " + e.Message); }
                if (def.Mutates && wr.Ok)
                {
                    var res = wr; var ca = ctx.Caller;
                    try { RimlingMainThread.Run(() => { res.ActionLogId = ActionLog.Record(name, res, def.Tier, ca).Id; return true; }, 5000); } catch { }
                }
                return wr;
            }
            try { return RimlingMainThread.Run(() => Invoke(name, args, ctx), timeoutMs); }
            catch (TimeoutException) { return ToolResult.Fail("failed", "The game did not respond in time (is it frozen or loading?)."); }
            catch (Exception e) { return ToolResult.Fail("failed", e.Message); }
        }

        public static string DefaultPreview(ToolDef def, JsonValue args)
        {
            var a = args?.ToJson() ?? "{}";
            return def.Name + " " + Trunc(a, 160);
        }

        static string Trunc(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s.Substring(0, n) + "…";

        // ---- the batching meta tool (useful for CLI/MCP clients that call tools one by one) ----
        public static void RegisterMetaTools()
        {
            Register(new ToolDef
            {
                Name = "apply_actions",
                Category = "meta",
                Description = "Run several tool calls in order as ONE batch (e.g. set priorities for 5 colonists and queue 3 bills at once). " +
                              "Each item: {\"tool\": <name>, \"args\": {...}}. Set dry_run=true to only preview what would change. Returns one result per action.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"actions\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"}},\"required\":[\"tool\"]}},\"dry_run\":{\"type\":\"boolean\"}},\"required\":[\"actions\"]}",
                Tier = ToolTier.Observe,   // each inner action is checked individually
                Scope = ToolScope.Any,
                Mutates = true,            // so Brain/MCP ask for approval; inner actions record themselves
                Preview = (ctx, a) =>
                {
                    var list = a["actions"];
                    if (list == null || !list.IsArray) return "apply_actions (no actions)";
                    var lines = new List<string>();
                    foreach (var item in list.Arr)
                    {
                        var tool = item.GetString("tool");
                        var d = Get(tool);
                        if (d == null) { lines.Add("? unknown tool " + tool); continue; }
                        if (!d.Mutates) continue;
                        var r = Invoke(tool, item["args"] ?? JsonValue.NewObject(), new ToolContext { Caller = ctx.Caller, DryRun = true, BatchId = ctx.BatchId });
                        lines.Add(r.Ok ? r.Text : ("(" + tool + ": " + r.Text + ")"));
                    }
                    return lines.Count == 0 ? "Only reads." : string.Join("\n", lines);
                },
                Execute = (ctx, a) =>
                {
                    var list = a["actions"];
                    if (list == null || !list.IsArray || list.Count == 0) return ToolResult.Fail("invalid_args", "actions must be a non-empty array.");
                    bool dry = a.GetBool("dry_run");
                    var results = JsonValue.NewArray();
                    int ok = 0, n = 0;
                    var agg = ToolResult.Success("");
                    foreach (var item in list.Arr)
                    {
                        n++;
                        var tool = item.GetString("tool");
                        if (tool == "apply_actions") { results.Add(JsonValue.NewObject().Set("tool", tool).Set("ok", false).Set("error", "nesting not allowed")); continue; }
                        var sub = new ToolContext { Caller = ctx.Caller, DryRun = dry || ctx.DryRun, BatchId = ctx.BatchId };
                        var r = Invoke(tool, item["args"] ?? JsonValue.NewObject(), sub);
                        if (r.Ok) ok++;
                        agg.Changes.AddRange(r.Changes);
                        var o = JsonValue.NewObject().Set("tool", tool).Set("ok", r.Ok);
                        if (!r.Ok) o.Set("error", r.Error ?? "failed");
                        if (!string.IsNullOrEmpty(r.Text)) o.Set("result", r.Text);
                        results.Add(o);
                    }
                    agg.Text = (dry ? "Preview of " : "") + ok + "/" + n + " actions succeeded.";
                    agg.Data = results;
                    agg.Ok = ok > 0 || n == 0;
                    if (!agg.Ok) agg.Error = "failed";
                    return agg;
                }
            });
        }
    }
}
