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
        public static ToolDef Get(string name)
        {
            if (name == null) return null;
            // CLIs expose our tools as mcp__rimling__<name>; models sometimes reuse that full name (e.g. inside apply_actions).
            if (name.StartsWith("mcp__", StringComparison.Ordinal)) { int i = name.LastIndexOf("__", StringComparison.Ordinal); if (i > 4) name = name.Substring(i + 2); }
            lock (toolsGate) return tools.TryGetValue(name, out var d) ? d : null;
        }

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

        // The permission a concrete call really needs (Cheat tools can step up to Destructive for harmful arguments).
        // Set by the Cheats module (CheatSafety.EffectiveTier); null = only the static ToolDef.Tier is known.
        public delegate ToolTier? EffectiveTierFn(string tool, JsonValue args, out string error);
        public static EffectiveTierFn EffectiveTierOf;

        public static bool TierAllowed(ToolTier tier, out string why)
        {
            var s = RimlingMod.Settings;
            why = null;
            var cap = ambientCap;
            if (cap.HasValue && (int)tier > (int)cap.Value)
            {
                why = "Not in this moment: the player did not ask for it, so Rimling may only use tools up to the '" + cap.Value + "' level right now.";
                return false;
            }
            if (s == null) return tier == ToolTier.Observe;
            if (tier == ToolTier.Destructive && !s.allowDestructive) { why = "Destructive powers are disabled in Rimling's settings (Behaviour → Permissions)."; return false; }
            if ((int)tier > (int)s.maxTier && tier != ToolTier.Destructive) { why = "This needs the '" + tier + "' permission, but Rimling is limited to '" + s.maxTier + "' (settings → Permissions)."; return false; }
            if (tier == ToolTier.Destructive && (int)s.maxTier < (int)ToolTier.Cheat) { why = "Destructive powers require the 'Cheat' permission level."; return false; }
            return true;
        }

        // ---------- per-turn tier cap ----------

        // While a call of an agent turn with a TierCap runs (Invoke, on the main thread), every TierAllowed check -
        // also the ones inside the tools (e.g. "a harmful incident needs Destructive") - treats higher tiers as locked.
        // Nested Invokes (apply_actions items, a tool that runs another tool) keep the stricter cap.
        [ThreadStatic] static ToolTier? ambientCap;

        static ToolTier? Stricter(ToolTier? a, ToolTier? b)
        {
            if (!a.HasValue) return b;
            if (!b.HasValue) return a;
            return (int)a.Value <= (int)b.Value ? a : b;
        }

        // Any thread: TierAllowed plus the call's own turn cap (for code paths that do not run inside Invoke).
        static bool TierAllowedFor(ToolTier tier, ToolContext ctx, out string why)
        {
            var prev = ambientCap;
            ambientCap = Stricter(prev, ctx?.Turn?.TierCap);
            try { return TierAllowed(tier, out why); }
            finally { ambientCap = prev; }
        }

        // ---------- reserved arguments ----------

        // Reserved argument every mutating tool accepts (added to its schema by SchemaWithReserved): the model sets
        // "confirm": true when it is not sure the player explicitly wants this change (approvalMode Auto → the call
        // waits for the player's OK). Never reaches a tool's Execute/Preview: Invoke strips it.
        public const string ConfirmArg = "confirm";
        public const string ConfirmArgDescription =
            "Reserved. Set true when the player did not clearly ask for exactly this change, or when it is risky, costly or hard to undo: " +
            "the call then waits for the player's approval in-game. Leave it out for changes the player clearly asked for.";

        // Any thread. Removes the reserved arguments from args IN PLACE and reports whether the model asked for the
        // player's approval. For apply_actions it also strips "confirm" from every item and from every item's args;
        // any of them set → confirmRequested. Safe to call repeatedly (a second call finds nothing).
        public static JsonValue StripReserved(JsonValue args, out bool confirmRequested)
        {
            confirmRequested = false;
            if (args == null || !args.IsObject) return args;
            confirmRequested |= TakeFlag(args, ConfirmArg);
            var list = args["actions"];
            if (list != null && list.IsArray && list.Arr != null)
            {
                foreach (var item in list.Arr)
                {
                    if (item == null || !item.IsObject) continue;
                    confirmRequested |= TakeFlag(item, ConfirmArg);
                    var inner = item["args"];
                    if (inner != null && inner.IsObject) confirmRequested |= TakeFlag(inner, ConfirmArg);
                }
            }
            return args;
        }

        static bool TakeFlag(JsonValue obj, string key)
        {
            var v = obj[key];
            if (v == null) return false;
            bool on = !v.IsNull && v.AsBool(false);
            obj.Remove(key);
            return on;
        }

        // The tool's JSON schema as sent to the model: for mutating tools (and apply_actions) with the reserved
        // "confirm" property added. Returns a JSON string; the original def.ParametersSchema is not changed.
        public static string SchemaWithReserved(ToolDef def)
        {
            if (def == null) return "{\"type\":\"object\",\"properties\":{}}";
            var schema = JsonValue.ParseOrNull(def.ParametersSchema);
            if (schema == null || !schema.IsObject) schema = JsonValue.NewObject().Set("type", "object");
            if (def.Mutates) AddReservedToSchema(schema);
            else if (schema["properties"] == null || !schema["properties"].IsObject) schema["properties"] = JsonValue.NewObject();
            if ((def.Scope & ToolScope.InGame) != 0)
                schema["properties"]["map_id"] = JsonValue.NewObject().Set("type", "integer").Set("description", "Loaded map id from list_maps; omit to inherit the current action map.");
            return schema.ToJson();
        }

        // Adds the reserved "confirm" property to an object schema in place (no-op when present).
        public static JsonValue AddReservedToSchema(JsonValue schema)
        {
            if (schema == null || !schema.IsObject) return schema;
            if (!schema.Has("type")) schema.Set("type", "object");
            var props = schema["properties"];
            if (props == null || !props.IsObject) { props = JsonValue.NewObject(); schema["properties"] = props; }
            if (props[ConfirmArg] == null)
                props[ConfirmArg] = JsonValue.NewObject().Set("type", "boolean").Set("description", ConfirmArgDescription);
            foreach (string key in new[] { "expected_generation", "expected_map", "expected_revision" })
                props[key] = JsonValue.NewObject().Set("type", "integer").Set("description", "Optional observation stamp: reject if it changed before execution.");
            return schema;
        }

        public const string GameBusyText = "The game is busy loading, saving or generating a map/world right now. Nothing was done; " +
                                           "try again in a moment (wait_until_ready waits until the game is ready).";

        // MAIN THREAD. True while RimWorld runs or has queued a long event (loading a save, settling with a caravan,
        // generating a map, saving). Asynchronous long events build game state on another thread, and vanilla skips
        // all game and UI updates meanwhile, so no tool may read or change the game then.
        public static bool GameBusy()
        {
            try { return LongEventHandler.AnyEventNowOrWaiting; } catch { return false; }
        }

        static ToolResult BusyResult() => ToolResult.Fail("unavailable", GameBusyText);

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
            var clock = System.Diagnostics.Stopwatch.StartNew();
            ToolResult r = null;
            try
            {
                if (ctx.OriginalTool == null) { ctx.OriginalTool = name; ctx.OriginalArgs = StrictJson.Parse(args?.ToJson()) ?? args; }
                r = ToolCatalog.Resolve(ref name, ref args);
                EnsureStarted(name, args, ctx);
                if (r != null) return r;
                args = NormalizeArgs(Get(name), args);
                if (args != null && args.Has("map_id")) ctx.MapId = args.GetInt("map_id");
                string schemaError = Get(name) == null ? null : name == "apply_actions" && ToolCatalog.HasUnresolvedItem(args) ? ToolCatalog.UnresolvedItemText : ToolArguments.Validate(Get(name), args);
                if (schemaError != null) return r = ToolResult.Fail("invalid_args", schemaError);
                using (MapContext.Enter(args, ctx, out var mapError))
                {
                    if (mapError != null) return r = mapError;
                    if (MapContext.Current != Find.CurrentMap && (name == "camera_focus" || name == "highlight" || name == "use_gizmo"))
                        return r = ToolResult.Fail("wrong_scope", "This selection/UI action requires the visible map. Use typed map-native gameplay actions for other maps.");
                    return r = InvokeResolved(name, args, ctx);
                }
            }
            catch (Exception e) { return r = ToolResult.Fail("failed", name + " failed: " + e.Message); }
            finally { if (r != null) LogCall(name, args?.ToJson(), r, ctx, clock.ElapsedMilliseconds); }
        }

        static ToolResult InvokeResolved(string name, JsonValue args, ToolContext ctx)
        {
            ctx?.Turn?.NoteActivity();   // liveness of the calling turn only (CLI turn watchdog)
            ctx = ctx ?? new ToolContext();
            var prevCap = ambientCap;
            ambientCap = Stricter(prevCap, ctx.Turn?.TierCap);
            if (IsFairAutopilot(ctx)) ambientCap = Stricter(ambientCap, ToolTier.Help);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                args = NormalizeArgs(Get(name), args);
                var result = FairBlock(name, args, ctx) ?? FreshnessBlock(args, ctx) ?? InvokeCore(name, args, ctx);
                if (ctx.DryRun || !(Get(name)?.ForCall(args)?.Mutates ?? false)) result.Changed = false;
                if (ctx.Turn != null)
                {
                    var called = Get(name)?.ForCall(args);
                    if (called != null && !called.Mutates && result.Ok) ctx.Turn.NoteRead();
                    if (!result.Ok)
                    {
                        ctx.Turn.FailedCalls++;
                        if (ctx.IsAutopilot && (result.Error == "not_allowed" || result.Error == "forbidden"))
                        {
                            string limitation = name + "|" + (args?.ToJson() ?? "{}");
                            result.Text += AutopilotState.RememberKnownLimitation(limitation)
                                ? " Known limitation: this identical capability was already refused in this run; do not retry it."
                                : " This capability limitation is recorded for this run; do not retry the identical request.";
                        }
                        if (ctx.Turn.FailedCalls >= 2 && ctx.IsAutopilot)
                            result.Text += " Outcome check: inspect the affected state once; change approach or record the blocker. Do not repeat unchanged failures or add unrelated tasks.";
                    }
                    if (!result.Ok || !result.Changed) ctx.Turn.NoProgressCalls++;
                    AppendPendingTurnHint(result, ctx.Turn);
                }
                LogCall(name, args?.ToJson(), result, ctx, clock.ElapsedMilliseconds);
                return result;
            }
            finally { ambientCap = prevCap; }
        }

        static ToolResult InvokeCore(string name, JsonValue args, ToolContext ctx)
        {
            args = args ?? JsonValue.NewObject();
            StripReserved(args, out _);   // approval was decided by the caller; tools never see reserved arguments
            var def = Get(name)?.ForCall(args);
            if (def == null) return ToolResult.Fail("not_found", "Unknown tool '" + name + "'.");
            if (!TierAllowed(def.Tier, out var why)) return ToolResult.Fail("forbidden", why);
            if (GameBusy()) return BusyResult();   // also every apply_actions item and every preview
            var sc = CurrentScope();
            if ((def.Scope & sc) == 0) return ToolResult.Fail("wrong_scope", "Tool '" + name + "' is not available on the current screen (" + sc + ").");
            if (ctx.Turn != null && !ctx.DryRun && !def.Mutates)
            {
                var block = ctx.Turn.PolicyBlock(def);   // reads are free, except lasting notes in automatic moments
                if (block != null) return block;
            }

            if (ctx.DryRun && def.Mutates)
            {
                string preview = null;
                try { preview = def.Preview != null ? def.Preview(ctx, args) : DefaultPreview(def, args); }
                catch (Exception e) { preview = DefaultPreview(def, args) + " (preview error: " + e.Message + ")"; }
                return ToolResult.Success(preview);
            }

            if (def.Execute == null) return ToolResult.Fail("unavailable", "Tool '" + name + "' must be called off the main thread (use InvokeFromWorker).");
            bool realMutation = def.Mutates && !ctx.DryRun;
            if (realMutation)
            {
                var stop = CheckBeforeMutation(def, ctx);
                if (stop != null) return stop;
            }
            ToolResult r;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string argText = SessionLog.Enabled ? args.ToJson() : null;
            try { r = def.Execute(ctx, args) ?? ToolResult.Fail("failed", "Tool returned nothing."); }
            catch (Exception e)
            {
                RLog.Exception("tool " + name, e);
                r = ToolResult.Fail("failed", name + " failed: " + e.Message);
            }
            if (r.Ok && r.Changed && (name == "place_blueprints" || name == "build_room" || name == "build_pen" || name == "plan_rooms" || name == "designate" || name == "move_to" || name == "take_cover" || name == "retreat_to"))
                r.Status = "accepted"; // blueprint/designation exists; pawn work has not completed
            if (realMutation)
            {
                ctx.Turn?.AfterMutation(def, r);
                if (r.Ok && r.Changed) ColonyNutrition.Invalidate();
                // A change that itself started/loaded/left a game counts before its result returns, so the caller's
                // next call already captures the new generation.
                AgentTurnContext.RefreshGameGeneration();
            }
            // Batch items record themselves; secret_prank's inner tool records itself as a hidden (secret) entry.
            if (def.Mutates && r.Ok && r.Changed && def.Name != "apply_actions" && def.Name != AgentTurn.PrankTool)
            {
                var entry = ActionLog.Record(name, r, def.Tier, ctx.Caller, ctx.Turn);
                r.ActionLogId = entry.Id;
            }
            RLog.Debug("tool " + name + " -> " + (r.Ok ? "ok" : r.Error) + ": " + Trunc(r.Text, 200));
            return r;
        }

        // From a worker thread: marshals to the main thread and waits. While the game runs a long event (loading,
        // saving, generating a map) the call first waits a few seconds for it to end, then fails with 'unavailable'.
        public static ToolResult InvokeFromWorker(string name, JsonValue args, ToolContext ctx, int timeoutMs = 30000)
        {
            ctx = ctx ?? new ToolContext();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            ToolResult r = null;
            try
            {
                if (ctx.OriginalTool == null) { ctx.OriginalTool = name; ctx.OriginalArgs = StrictJson.Parse(args?.ToJson()) ?? args; }
                r = ToolCatalog.Resolve(ref name, ref args);
                EnsureStarted(name, args, ctx);
                if (r != null) return r;
                args = NormalizeArgs(Get(name), args);
                string schemaError = Get(name) == null ? null : name == "apply_actions" && ToolCatalog.HasUnresolvedItem(args) ? ToolCatalog.UnresolvedItemText : ToolArguments.Validate(Get(name), args);
                if (schemaError != null) return r = ToolResult.Fail("invalid_args", schemaError);
                if (args != null && args.Has("map_id")) ctx.MapId = args.GetInt("map_id");
                return r = InvokeFromWorkerResolved(name, args, ctx, timeoutMs);
            }
            catch (Exception e) { return r = ToolResult.Fail("failed", name + " failed: " + e.Message); }
            finally { if (r != null) LogCall(name, args?.ToJson(), r, ctx, clock.ElapsedMilliseconds); }
        }

        static ToolResult InvokeFromWorkerResolved(string name, JsonValue args, ToolContext ctx, int timeoutMs)
        {
            ctx?.Turn?.NoteActivity();
            var def = Get(name)?.ForCall(args);
            if (def != null && def.ExecuteWorker != null && !(ctx != null && ctx.DryRun && def.Mutates))
            {
                ctx = ctx ?? new ToolContext();
                args = args ?? JsonValue.NewObject();
                StripReserved(args, out _);
                var fair = FairBlock(name, args, ctx);
                if (fair != null) { LogCall(name, args.ToJson(), fair, ctx, 0); return fair; }
                if (!TierAllowedFor(def.Tier, ctx, out var why)) return ToolResult.Fail("forbidden", why);
                var wctx = ctx;
                bool realMutation = def.Mutates && !ctx.DryRun;
                // Worker tools marshal their own game access; the read-only ones (UI state, wait_until_ready) are
                // meant to work while the game loads. Changes wait for the game like every other tool.
                if (realMutation && !WaitWhileGameBusy(ctx, timeoutMs)) return BusyResult();
                ToolResult gateResult;
                try
                {
                    // Scope, and for a real mutation the game/turn/cancel checks, on the main thread right before it starts.
                    gateResult = RimlingMainThread.Run(() =>
                    {
                        if (realMutation && GameBusy()) return BusyResult();
                        if (wctx.MapId.HasValue && (MapContext.Current?.uniqueID ?? -1) != wctx.MapId.Value)
                            return ToolResult.Fail("wrong_scope", "This UI/worker action requires the visible map. Use a typed native tool for an off-screen map.");
                        var stampError = FreshnessBlock(args, wctx); if (stampError != null) return stampError;
                        var sc = CurrentScope();
                        if ((def.Scope & sc) == 0) return ToolResult.Fail("wrong_scope", "Tool '" + name + "' is not available on the current screen (" + sc + ").");
                        if (!realMutation && wctx.Turn != null && !wctx.DryRun) return wctx.Turn.PolicyBlock(def);
                        return realMutation ? CheckBeforeMutation(def, wctx) : null;
                    }, timeoutMs);
                }
                catch { return ToolResult.Fail("unavailable", "Could not check the game state (the game did not respond in time)."); }
                if (gateResult != null) return gateResult;
                ToolResult wr;
                var wsw = System.Diagnostics.Stopwatch.StartNew();
                string wargs = SessionLog.Enabled ? args.ToJson() : null;
                try { wr = def.ExecuteWorker(ctx, args) ?? ToolResult.Fail("failed", "Tool returned nothing."); }
                catch (Exception e) { RLog.Exception("tool " + name, e); wr = ToolResult.Fail("failed", name + " failed: " + e.Message); }
                if (!def.Mutates || ctx.DryRun) wr.Changed = false;
                if (!def.Mutates && wr.Ok) ctx.Turn?.NoteRead();
                AppendPendingTurnHint(wr, ctx.Turn);
                LogCall(name, wargs, wr, ctx, wsw.ElapsedMilliseconds);
                if (realMutation) ctx.Turn?.AfterMutation(def, wr);
                if (def.Mutates && wr.Ok && wr.Changed)
                {
                    var res = wr; var ca = ctx.Caller; var turn = ctx.Turn;
                    try { RimlingMainThread.Run(() => { res.ActionLogId = ActionLog.Record(name, res, def.Tier, ca, turn).Id; AgentTurnContext.RefreshGameGeneration(); return true; }, 5000); } catch { }
                }
                return wr;
            }
            if (!WaitWhileGameBusy(ctx, timeoutMs)) return BusyResult();
            try { return RimlingMainThread.Run(() => Invoke(name, args, ctx), timeoutMs); }
            catch (TimeoutException) { return ToolResult.Fail("failed", "The game did not respond in time (is it frozen or loading?)."); }
            catch (Exception e) { return ToolResult.Fail("failed", e.Message); }
        }

        static void EnsureStarted(string name, JsonValue args, ToolContext ctx)
        {
            if (ctx == null || ctx.Started) return;
            ctx.Started = true;
            if (ctx.CallId == 0) ctx.CallId = System.Threading.Interlocked.Increment(ref logSequence);
            SessionLog.Write("tool_started", o =>
            {
                o.Set("tool", name).Set("callId", ctx.CallId).Set("caller", ctx.Caller.ToString()).Set("batch", ctx.BatchId ?? "").Set("internal", ctx.InternalCall).Set("dryRun", ctx.DryRun);
                if (args != null) o["args"] = args;
                if (ctx.MapId.HasValue) o.Set("map_id",ctx.MapId.Value);
                o.Set("originalTool",ctx.OriginalTool ?? name); if (ctx.OriginalArgs != null) o["originalArgs"] = ctx.OriginalArgs;
                if (ctx.Turn != null) o.Set("turn", ctx.Turn.BrainTurnId).Set("agentTurn", ctx.Turn.TurnId).Set("round",ctx.Turn.ModelRound).Set("requestId",ctx.Turn.RequestId ?? "");
            });
        }

        // Session protocol: every tool entry, including validation, policy and worker-gate failures.
        static void LogCall(string name, string args, ToolResult r, ToolContext ctx, long ms)
        {
            if (r == null || r.Logged) return;
            ctx = ctx ?? new ToolContext();
            EnsureStarted(name, JsonValue.ParseOrNull(args), ctx);
            if (ctx.DryRun || !(Get(name)?.ForCall(JsonValue.ParseOrNull(args))?.Mutates ?? false)) r.Changed = false;
            r.Logged = true;
            if (!ctx.DryRun && name != "apply_actions") ctx.Turn?.RecordObservation(name,args,r);
            if (!SessionLog.Enabled) return;
            SessionLog.Write("tool", o =>
            {
                o.Set("tool", name).Set("caller", ctx?.Caller.ToString() ?? "?").Set("ms", ms).Set("ok", r.Ok);
                var def = Get(name)?.ForCall(JsonValue.ParseOrNull(args));
                o.Set("callId", ctx.CallId).Set("batch", ctx?.BatchId ?? "")
                    .Set("internal", ctx?.InternalCall ?? false).Set("dryRun", ctx?.DryRun ?? false)
                    .Set("mutation", def?.Mutates ?? false).Set("changed", (def?.Mutates ?? false) && r.Ok && r.Changed)
                    .Set("status", r.Status ?? (r.Ok ? "completed" : "blocked"));
                if (ctx?.Turn != null) o.Set("turnCaller", ctx.Turn.Caller.ToString()).Set("turn", ctx.Turn.BrainTurnId).Set("agentTurn", ctx.Turn.TurnId).Set("round",ctx.Turn.ModelRound).Set("requestId",ctx.Turn.RequestId ?? "");
                o.Set("originalTool",ctx.OriginalTool ?? name); if (ctx.OriginalArgs != null) o["originalArgs"] = ctx.OriginalArgs;
                if (ctx.MapId.HasValue) o.Set("map_id",ctx.MapId.Value);
                if (r.Data != null) o["data"] = r.Data;
                if (!r.Ok) o.Set("errorClass", ToolResult.ErrorClass(r.Error));
                if (!r.Ok) o.Set("error", r.Error ?? "");
                o["args"] = JsonValue.ParseOrNull(args) ?? JsonValue.Of(args ?? "");
                o.Set("result", r.Text ?? "");
                if (r.Changes != null && r.Changes.Count > 0) o["changes"] = JsonValue.ArrayOf(r.Changes);
            });
        }

        static void AppendPendingTurnHint(ToolResult result, AgentTurn turn)
        {
            if (result == null || turn == null) return;
            string hint = turn.TakeHint();
            if (string.IsNullOrEmpty(hint)) return;
            result.Text = (result.Text ?? "") + " " + hint;
            SessionLog.Write("turn_hint_delivered", o => o.Set("turn", turn.BrainTurnId).Set("hint", hint));
        }

        public static void RecordRejected(string name, JsonValue args, ToolResult result, ToolContext ctx)
            => LogCall(name, args?.ToJson(), result, ctx, 0);
        static int logSequence;
        public static bool IsFairAutopilot(ToolContext ctx) =>
            (ctx?.Caller == ToolCaller.Autopilot || ctx?.Turn?.Caller == ToolCaller.Autopilot)
            && !(RimlingMod.Settings?.autopilotAllowCheats ?? false);

        // Generic mod settings / opaque UI commands have no verified gameplay-effect contract.
        // Normal actions remain available through their typed, validated tools.
        static ToolResult FairBlock(string name, JsonValue args, ToolContext ctx)
        {
            if (!IsFairAutopilot(ctx)) return null;
            name = Get(name)?.Name ?? name;   // an alias (mcp__rimling__x) must not slip past the name check
            if (name == "set_mod_setting" || name == "ui_click")
                return ToolResult.Fail("not_allowed", "Fair autopilot cannot change mod rules or execute opaque UI commands. Use a validated gameplay tool.");
            if (Get(name)?.Tier > ToolTier.Help)
                return ToolResult.Fail("forbidden", "Fair autopilot is limited to normal player actions (Help tier).");
            return null;
        }

        static ToolResult FreshnessBlock(JsonValue a, ToolContext ctx)
        {
            if (a == null || ctx.DryRun) return null;
            if (a.Has("expected_generation") && a.GetInt("expected_generation") != AgentTurnContext.GameGeneration)
                return ToolResult.Fail("stale_state", "Game generation changed. Observe again.");
            if (a.Has("expected_map") && a.GetInt("expected_map") != (MapContext.Current?.uniqueID ?? -1))
                return ToolResult.Fail("stale_state", "Current map changed. Observe again.");
            if (a.Has("expected_revision") && a.GetInt("expected_revision") != AutopilotState.DangerRevision)
                return ToolResult.Fail("stale_state", "Combat situation changed. Observe again.");
            return null;
        }

        public static JsonValue NormalizeArgs(ToolDef def, JsonValue args) => ToolArguments.Normalize(def, args);

        const int BusyGraceMs = 6000;

        // WORKER THREAD. Gives a short long event (a save, a one-frame loading screen) a few seconds to finish.
        // True = the game is free now (the main-thread code re-checks right before it runs); false = still busy.
        static bool WaitWhileGameBusy(ToolContext ctx, int timeoutMs)
        {
            if (RimlingMainThread.IsMainThread) return true;   // Invoke checks it itself
            var clock = System.Diagnostics.Stopwatch.StartNew();
            int limit = Math.Max(0, Math.Min(BusyGraceMs, timeoutMs / 2));
            while (true)
            {
                bool busy;
                try { busy = RimlingMainThread.Run(() => GameBusy(), 3000); }
                catch { return true; }   // main thread not answering: the real call reports its own timeout
                if (!busy) return true;
                if (clock.ElapsedMilliseconds >= limit) return false;
                if (ctx != null && ctx.Cancel.IsCancellationRequested) return true;   // Invoke reports the cancellation
                System.Threading.Thread.Sleep(250);
            }
        }

        // MAIN THREAD, right before a real (non-dry-run) mutation: the call must still belong to a running request
        // and to the game it started in, and the agent turn (if any) must allow it (policy, action budget; this
        // reserves one action, AfterMutation gives it back on failure). null = go ahead.
        static ToolResult CheckBeforeMutation(ToolDef def, ToolContext ctx)
        {
            if (ctx.Cancel.IsCancellationRequested)
                return ToolResult.Fail("cancelled", "The request this call belonged to was cancelled. Nothing was changed.");
            if (ctx.GameGeneration >= 0) AgentTurnContext.RefreshGameGeneration();
            if (ctx.GameGeneration >= 0 && ctx.GameGeneration != AgentTurnContext.GameGeneration)
                return ToolResult.Fail("game_changed", "The game changed (another save was loaded, a new game started or it returned to the main menu) after this call began. Nothing was changed; look at the current state again first.");
            if (ctx.Turn != null && ctx.Turn.GameGeneration >= 0 && ctx.Turn.GameGeneration != AgentTurnContext.GameGeneration)
                return ToolResult.Fail("game_changed", "The turn belongs to another loaded game. Nothing changed; start a new turn.");
            // A call that names a loaded map (map_id) targets it on purpose; only implicit calls must stay on the turn's map.
            bool namedMap = ctx.MapId.HasValue && MapContext.Resolve(ctx.MapId.Value) != null;
            if (ctx.IsAutopilot && ctx.Turn != null && ctx.Turn.MapId >= 0 && !namedMap && ctx.Turn.MapId != (MapContext.Current?.uniqueID ?? -1))
                return ToolResult.Fail("stale_state", "The selected map changed during this autopilot turn. Replan on the current map in a new turn.");
            if (ctx.IsAutopilot && ctx.Turn != null && ctx.Turn.DangerRevision != AutopilotState.DangerRevision &&
                new[] { "attack", "move_to", "take_cover", "retreat_to", "order_pawn", "set_time_speed" }.Contains(def.Name))
                return ToolResult.Fail("stale_state", "Danger changed during this turn. Tactical orders must be replanned in the current defence turn.");
            return ctx.Turn?.BeforeMutation(def);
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
                              "Each item: {\"tool\": <name>, \"args\": {...}}. Set dry_run=true to only preview what would change. Returns one result per action. stop_on_failure=true (default for autopilot) skips remaining dependent actions after a failure.",
                ParametersSchema = "{\"type\":\"object\",\"properties\":{\"actions\":{\"type\":\"array\",\"items\":{\"type\":\"object\",\"properties\":{\"tool\":{\"type\":\"string\"},\"args\":{\"type\":\"object\"}},\"required\":[\"tool\"]}},\"stop_on_failure\":{\"type\":\"boolean\"},\"dry_run\":{\"type\":\"boolean\"}},\"required\":[\"actions\"]}",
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
                        var itemArgs = item["args"] ?? JsonValue.NewObject();
                        var resolveError = ToolCatalog.Resolve(ref tool, ref itemArgs);
                        if (resolveError != null) { lines.Add(resolveError.Text); continue; }
                        var d = Get(tool)?.ForCall(itemArgs);
                        if (d == null) { lines.Add("? unknown tool " + tool); continue; }
                        if (!d.Mutates) continue;
                        var r = Invoke(tool, itemArgs, new ToolContext { Caller = ctx.Caller, DryRun = true, BatchId = ctx.BatchId, Turn = ctx.Turn, Cancel = ctx.Cancel, Confirmed = ctx.Confirmed });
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
                    bool stopped = false, stopOnFailure = a.GetBool("stop_on_failure", ctx.IsAutopilot);
                    var agg = ToolResult.NoChange("");
                    foreach (var item in list.Arr)
                    {
                        n++;
                        var tool = item.GetString("tool");
                        var itemArgs = item["args"] ?? JsonValue.NewObject();
                        var resolveError = ToolCatalog.Resolve(ref tool, ref itemArgs);
                        if (tool == "apply_actions") { results.Add(JsonValue.NewObject().Set("tool", tool).Set("ok", false).Set("error", "nesting not allowed")); if (stopOnFailure) stopped = true; continue; }
                        // Every item goes through Invoke's own checks (tier, scope, and for changes the turn's policy,
                        // action budget and cancellation) before it runs. The game was checked once for the whole
                        // batch (it runs in one go on the main thread): an item that starts a new game must not stop
                        // the items after it.
                        var sub = new ToolContext { Caller = ctx.Caller, DryRun = dry || ctx.DryRun, BatchId = ctx.BatchId, Turn = ctx.Turn, Cancel = ctx.Cancel, Confirmed = ctx.Confirmed };
                        sub.GameGeneration = ctx.GameGeneration;
                        sub.MapId = ctx.MapId;
                        var r = stopped ? ToolResult.Fail("dependency_failed", "Skipped because an earlier action failed.")
                            : resolveError ?? Invoke(tool, itemArgs, sub);
                        if (!r.Logged) RecordRejected(tool,itemArgs,r,sub);
                        if (!r.Ok && stopOnFailure) stopped = true;
                        if (r.Ok) ok++;
                        agg.Changes.AddRange(r.Changes);
                        agg.Changed |= r.Ok && r.Changed;
                        if (r.HasImages) foreach (var img in r.Images) agg.WithImage(img);
                        var o = JsonValue.NewObject().Set("tool", tool).Set("ok", r.Ok);
                        if (!r.Ok) o.Set("error", r.Error ?? "failed");
                        if (!string.IsNullOrEmpty(r.Text)) o.Set("result", r.Text);
                        if (r.Data != null) o["data"] = r.Data;
                        o.Set("changed", r.Changed).Set("status", r.Status ?? (r.Ok ? "completed" : "blocked"));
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
