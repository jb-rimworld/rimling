using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    // set_time_speed (help), camera_focus and highlight (harmless visual helpers, Observe tier).
    [RimlingToolProvider]
    public static class ViewTools
    {
        public static void Register()
        {
            HighlightService.EnsureHooked();

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_time_speed",
                Category = Category,
                Description = "Pause the game or change game speed (paused, normal, fast, superfast), like the speed buttons. Undo restores the previous speed.",
                ParametersSchema = Schema.Object()
                    .Prop("speed", Schema.Enum("New speed.", "paused", "normal", "fast", "superfast"), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanSpeed(a, out var s); return PreviewOrProblem(err, () => Tx("PreviewSpeed", SpeedLabel(s))); },
                Execute = (ctx, a) => SetSpeed(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "camera_focus",
                Category = ReadCategory,
                Description = "Move the player's camera to a pawn, a thing or a cell (x, z) so they can see what you are talking about. Only do this when the player " +
                              "asked to be shown something ('show me', 'where is'). select=true also selects the pawn/thing.",
                ParametersSchema = Schema.Object()
                    .Prop("target", Schema.Ref("Pawn or thing to look at"))
                    .Prop("x", Schema.Integer("Cell x (instead of target)."))
                    .Prop("z", Schema.Integer("Cell z (instead of target)."))
                    .Prop("select", Schema.Boolean("Also select the target (default false)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Focus(a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "highlight",
                Category = ReadCategory,
                Description = "Make things easy to spot for a few seconds: pawns/things get an arrow and a circle (and flash in the colonist bar), cells or rectangles get an outline. " +
                              "Use it while explaining ('this wall here', 'those three muffalo'). Does not change the game. jump=true also moves the camera to the first target.",
                ParametersSchema = Schema.Object()
                    .Prop("targets", Schema.Array(Schema.String("A pawn/thing id or name, or a cell \"x,z\", or a rectangle \"x1,z1,x2,z2\"."),
                        "What to highlight (max 20). Objects {\"x\":..,\"z\":..} or {\"x1\":..,\"z1\":..,\"x2\":..,\"z2\":..} are accepted too.", 20), true)
                    .Prop("seconds", Schema.Integer("How long (default 6).", 1, 30))
                    .Prop("jump", Schema.Boolean("Move the camera to the first target (default false)."))
                    .ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => Highlight(a)
            });
        }

        // ---------------- time speed ----------------
        static string SpeedLabel(TimeSpeed s)
        {
            switch (s)
            {
                case TimeSpeed.Paused: return Tx("SpeedPaused");
                case TimeSpeed.Normal: return Tx("SpeedNormal");
                case TimeSpeed.Fast: return Tx("SpeedFast");
                default: return Tx("SpeedSuperfast");
            }
        }

        static ToolResult PlanSpeed(JsonValue a, out TimeSpeed speed)
        {
            speed = TimeSpeed.Normal;
            if (!RequireMap(out _, out var fail)) return fail;
            switch ((a.GetString("speed") ?? "").Trim().ToLowerInvariant())
            {
                case "paused": case "pause": case "0": speed = TimeSpeed.Paused; break;
                case "normal": case "1": speed = TimeSpeed.Normal; break;
                case "fast": case "2": speed = TimeSpeed.Fast; break;
                case "superfast": case "super fast": case "3": speed = TimeSpeed.Superfast; break;
                default: return Invalid("speed must be paused, normal, fast or superfast.");
            }
            return null;
        }

        static ToolResult SetSpeed(ToolContext ctx, JsonValue a)
        {
            var err = PlanSpeed(a, out var speed);
            if (err != null) return err;
            AutopilotTelemetry.NoteRequestedSpeed(speed, ctx.IsAutopilot ? "autopilot_tool" : "tool");
            string combatWarning = "";
            // The autopilot's own danger pause ends as soon as someone (the model) chooses a running speed.
            if (speed != TimeSpeed.Paused)
            {
                if (ctx.IsAutopilot && AutopilotState.PlayerPaused) return ToolResult.Fail("blocked", "The player paused using the time controls. Leave it paused until the player resumes or restarts autopilot.");
                if (ctx.IsAutopilot && Rimling.Brain.CombatWatcher.AnyFight)
                {
                    if (ctx.Turn != null && ctx.Turn.DangerRevision != AutopilotState.DangerRevision)
                        return ToolResult.Fail("stale_state", "A newer danger owns the pause. Recheck combat next turn.");
                    // Advisory only: the autopilot decides (a hard refusal froze whole fights in test series I2).
                    if (!CombatOrderGuard.CanAdvance(Find.CurrentMap, out string why)) combatWarning = " Warning: " + why + " - you chose to continue anyway.";
                    speed = TimeSpeed.Normal;
                    if (AutopilotState.DangerPauseHold && !AutopilotState.ResumeWindow(ctx.Turn?.DangerRevision ?? AutopilotState.DangerRevision,
                        Find.TickManager?.TicksGame ?? 0, "model_resumed"))
                        return ToolResult.Fail("blocked", "This combat pause is not owned by the autopilot or belongs to a newer danger. Leave a player pause intact and recheck the current revision.");
                }
                else if (ctx.IsAutopilot && AutopilotState.DangerPauseHold)
                {
                    if (!AutopilotState.ResumeWindow(ctx.Turn?.DangerRevision ?? AutopilotState.DangerRevision,
                        Find.TickManager?.TicksGame ?? 0, "model_resumed"))
                        return ToolResult.Fail("blocked", "This pause is not owned by the autopilot. Leave it paused for the player.");
                }
                else AutopilotState.ReleaseDangerPause();
            }
            var tm = Find.TickManager;
            var old = tm.CurTimeSpeed;
            if (old == speed)
            {
                var same = ToolResult.NoChange("The game speed already is " + ScreenTools.SpeedName(speed) + ".");
                if (GameCompat.ForcePaused(tm) && speed != TimeSpeed.Paused) same.Text += " Note: an open window is keeping the game paused.";
                return same;
            }
            tm.CurTimeSpeed = speed;
            if (tm.CurTimeSpeed != speed) return ToolResult.Fail("unavailable", "The game does not allow changing the speed right now (e.g. during a cutscene or landing).");
            if (ctx.IsAutopilot && speed != TimeSpeed.Paused) AutopilotState.ModelSpeedAt = PlanBroker.RealtimeApprox();
            var r = ToolResult.Success("Game speed: " + ScreenTools.SpeedName(old) + " -> " + ScreenTools.SpeedName(speed) + "." + combatWarning);
            if (GameCompat.ForcePaused(tm) && speed != TimeSpeed.Paused) r.Text += " Note: an open window is still keeping the game paused.";
            r.WithChange(Tx("ChangeSpeed", SpeedLabel(old), SpeedLabel(speed)));
            r.WithUndo(() => { var t = Find.TickManager; if (t != null) t.CurTimeSpeed = old; }, Tx("UndoRestore"));
            return r;
        }

        // ---------------- camera ----------------
        static ToolResult Focus(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var refs = new Refs(map);
            var t = a["target"] ?? a["pawn"] ?? a["thing"];
            if (t != null && !t.IsNull)
            {
                if (!refs.TryThing(t, out var thing, out var err))
                {
                    if (!refs.TryPawn(t, out var pawn, out _, onMapOnly: false)) return NotFound(err);
                    thing = pawn;
                }
                if (thing.MapHeld == null) return Invalid(Label(thing) + " is not on any map right now (caravan or travelling).");
                if (thing.PositionHeld.Fogged(thing.MapHeld)) return Invalid("That spot is still unexplored.");
                CameraJumper.TryJump(new GlobalTargetInfo(thing), CameraJumper.MovementMode.Pan);
                if (a.GetBool("select") && thing.Spawned)
                {
                    try { Find.Selector.ClearSelection(); Find.Selector.Select(thing); } catch (Exception e) { LogOnce("select", e); }
                }
                return ToolResult.Success("Camera moved to " + Refs.Describe(thing) + (thing.MapHeld != map ? " (switched map)" : "") + ".");
            }
            if (!TryReadCell(a, map, out var cell, out var cerr)) return Invalid("Give target (id/name) or x and z. " + cerr);
            CameraJumper.TryJump(cell, map, CameraJumper.MovementMode.Pan);
            return ToolResult.Success("Camera moved to " + CellText(cell) + ".");
        }

        // ---------------- highlight ----------------
        static bool TryParseCellsFromString(string s, Map map, out List<IntVec3> cells, out IntVec3 center)
        {
            cells = null;
            center = IntVec3.Invalid;
            if (string.IsNullOrEmpty(s) || s.IndexOf(',') < 0) return false;
            var parts = s.Trim().Trim('(', ')', '[', ']').Split(',');
            var nums = new List<int>();
            foreach (var p in parts)
            {
                if (!int.TryParse(p.Trim(), out int n)) return false;
                nums.Add(n);
            }
            if (nums.Count == 2)
            {
                center = new IntVec3(nums[0], 0, nums[1]);
                if (!center.InBounds(map)) return false;
                cells = new List<IntVec3> { center };
                return true;
            }
            if (nums.Count == 4)
            {
                var r = CellRect.FromLimits(Math.Min(nums[0], nums[2]), Math.Min(nums[1], nums[3]), Math.Max(nums[0], nums[2]), Math.Max(nums[1], nums[3]));
                if (!r.Overlaps(CellRect.WholeMap(map))) return false;
                r.ClipInsideMap(map);
                cells = r.Cells.ToList();
                center = r.CenterCell;
                return true;
            }
            return false;
        }

        static ToolResult Highlight(JsonValue a)
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var items = Items(a["targets"] ?? a["target"]);
            if (items.Count == 0) return Invalid("targets must list at least one pawn/thing id, cell or rectangle.");
            float seconds = Mathf.Clamp(a.GetInt("seconds", 6), 1, 30);
            var refs = new Refs(map);
            var done = new List<string>();
            var problems = new List<string>();
            GlobalTargetInfo first = GlobalTargetInfo.Invalid;
            foreach (var it in items.Take(20))
            {
                List<IntVec3> cells = null;
                IntVec3 center = IntVec3.Invalid;
                if (it.IsObject)
                {
                    if (it.Has("x1") && TryReadRect(it, map, out var rect, out _)) { cells = rect.Cells.ToList(); center = rect.CenterCell; }
                    else if (TryReadCell(it, map, out var c, out _)) { cells = new List<IntVec3> { c }; center = c; }
                    else { problems.Add("unreadable target " + it.ToJson()); continue; }
                }
                else if (it.IsString && TryParseCellsFromString(it.Str, map, out cells, out center)) { }
                if (cells != null)
                {
                    if (cells.Count > 2500) cells = cells.Take(2500).ToList();
                    var gt = new GlobalTargetInfo(center, map);
                    HighlightService.Add(gt, cells, map, seconds);
                    if (!first.IsValid) first = gt;
                    done.Add(cells.Count == 1 ? CellText(center) : cells.Count + " cells around " + CellText(center));
                    continue;
                }
                if (refs.TryThing(it, out var thing, out var err))
                {
                    if (!thing.Spawned && thing.MapHeld == null) { problems.Add(Label(thing) + " is not on a map"); continue; }
                    var gt = new GlobalTargetInfo(thing);
                    HighlightService.Add(gt, null, thing.MapHeld, seconds);
                    if (!first.IsValid) first = gt;
                    done.Add(Refs.Describe(thing));
                }
                else problems.Add(err);
            }
            if (done.Count == 0) return NotFound("Nothing could be highlighted: " + string.Join(" | ", problems));
            if (a.GetBool("jump") && first.IsValid) CameraJumper.TryJump(first, CameraJumper.MovementMode.Pan);
            string text = "Highlighted for " + (int)seconds + " s: " + string.Join("; ", done) + "." + (problems.Count > 0 ? " Problems: " + string.Join(" | ", problems) : "");
            bool offMap = false;
            try { offMap = GameCompat.WorldSelected; } catch { }
            if (offMap) text += " Note: the player is on the world map, so highlights show once they open the colony map.";
            return ToolResult.Success(text);
        }
    }
}
