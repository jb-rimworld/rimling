using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rimling.Core;
using Rimling.Core.Compat;
using RimWorld;
using Verse;
using Verse.AI;
using static Rimling.Tools.Adventure.AdvUtil;

namespace Rimling.Tools.Adventure
{
    // Tactical combat help: get_combat_state, draft_all, undraft_all, move_to, attack, take_cover, retreat_to,
    // set_fire_at_will. Orders use the same vanilla paths as the player's right-click menu on drafted pawns
    // (FloatMenuOptionProvider_DraftedMove.PawnGotoAction, FloatMenuUtility.GetRangedAttackAction/GetMeleeAttackAction,
    // Pawn_DraftController.Drafted/FireAtWill). Movement orders draft undrafted pawns first; undo releases those again.
    [RimlingToolProvider]
    public static class CombatTools
    {
        const string PawnsDesc = "Your colonists or mechs";

        public static void Register()
        {
            ToolRegistry.Register(new ToolDef
            {
                Name = "get_combat_state",
                Category = ReadCategory,
                Description = "Tactical picture of the current map for fights: visible active enemies (id, position, weapon and range, health, distance to your nearest " +
                              "pawn) and your colonists/mechs (id, position, drafted, fire at will, health, bleeding, pain, weapon and range, cover against the nearest " +
                              "enemy in %, can fight). Use it at the start of and during a raid or fight, before giving combat orders.",
                ParametersSchema = AdvSchema.Object().ToJson(),
                Tier = ToolTier.Observe,
                Scope = ToolScope.InGame,
                Mutates = false,
                Execute = (ctx, a) => State()
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "draft_all",
                Category = Category,
                Description = "Draft every colonist on the current map who can fight or be ordered (not downed, no mental break), like pressing Draft on all of them. " +
                              "Use it when a raid or fight starts and the player wants everyone ready. Drafted pawns stop working, eating and sleeping until released " +
                              "(undraft_all). include_mechs=true also drafts controlled mechs. Can be undone.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("include_mechs", AdvSchema.Boolean("Also draft your controlled mechs (default false)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanDraftAll(a, out var list); return PreviewOrProblem(err, () => Tx("PreviewDraftAll", JoinLimited(list.Select(p => Label(p)).ToList(), 6))); },
                Execute = (ctx, a) => DraftAll(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "undraft_all",
                Category = Category,
                Description = "Release every drafted colonist and mech on the current map from the draft so they go back to work, eat and sleep. Use it when the fight " +
                              "is over or the danger has passed. Can be undone.",
                ParametersSchema = AdvSchema.Object().ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanUndraftAll(out var list); return PreviewOrProblem(err, () => Tx("PreviewUndraftAll", JoinLimited(list.Select(p => Label(p)).ToList(), 6))); },
                Execute = (ctx, a) => UndraftAll(ctx)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "move_to",
                Category = Category,
                Description = "Tactical move: send colonists/mechs to a map cell (like right-click 'Go here' with drafted pawns); undrafted pawns are drafted first and " +
                              "several pawns get neighbouring cells. Use it to position fighters (chokepoints, behind walls, towards a downed friend). Cells near the " +
                              "map edge are moved inwards so nobody leaves the map. Undo releases the pawns this drafted.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawns", AdvSchema.Pawns(PawnsDesc), true)
                    .Prop("x", AdvSchema.Integer("Target cell x."), true)
                    .Prop("z", AdvSchema.Integer("Target cell z."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanMove(a, false, out var plan); return PreviewOrProblem(err, () => MovePreview(plan, "PreviewMoveTo")); },
                Execute = (ctx, a) => Move(ctx, a, false)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "attack",
                Category = Category,
                Description = "Order colonists/mechs to attack one target (an enemy pawn, turret or building; id from get_combat_state), like right-click 'Attack'. " +
                              "mode auto (default: shoot with a ranged weapon, otherwise melee), ranged or melee. Shooters that can't hit the target from where they " +
                              "stand first walk to a firing position with cover. Undrafted pawns are drafted first. Attacking someone who is not hostile (a visitor, " +
                              "trader, tame animal, own colonist in a mental break) needs acknowledge_risk=true. Undo releases the pawns this drafted.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawns", AdvSchema.Pawns(PawnsDesc), true)
                    .Prop("target", AdvSchema.Ref("Target"), true)
                    .Prop("mode", AdvSchema.Enum("auto (default) | ranged | melee", "auto", "ranged", "melee"))
                    .Prop("acknowledge_risk", AdvSchema.Boolean("Required to attack a target that is not hostile."))
                    .Prop("max_approach", AdvSchema.Integer("Maximum walk from current position; autopilot default 12 cells.", 0, 80))
                    .Prop("min_health_pct", AdvSchema.Integer("Abort a tracked attack and pause below this health percentage (autopilot default 60).", 1, 100))
                    .Prop("hold_x", AdvSchema.Integer("Optional centre of allowed combat area x."))
                    .Prop("hold_z", AdvSchema.Integer("Optional centre z (requires hold_x)."))
                    .Prop("hold_radius", AdvSchema.Integer("Radius of allowed combat area, default 12.", 1, 80))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanAttack(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewAttack", JoinLimited(plan.squad.pawns.Select(p => Label(p)).ToList(), 5), Label(plan.target))); },
                Execute = (ctx, a) => Attack(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "take_cover",
                Category = Category,
                Description = "Move colonists/mechs to the nearby cell with the best cover against the enemies (walls, sandbags, rocks, trees block shots coming from " +
                              "the enemy's direction), preferring short walks and cells from which shooters can still reach the enemy. Use it when your pawns stand in " +
                              "the open during a firefight. Threat = the nearest visible enemies, or give from_x/from_z. Undrafted pawns are drafted first. Undo releases " +
                              "the pawns this drafted.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawns", AdvSchema.Pawns(PawnsDesc), true)
                    .Prop("radius", AdvSchema.Integer("How far to look for cover (cells, default 8).", 3, 15))
                    .Prop("from_x", AdvSchema.Integer("Optional threat position x (default: nearest enemy)."))
                    .Prop("from_z", AdvSchema.Integer("Optional threat position z."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanCover(a, out var plan); return PreviewOrProblem(err, () => Tx("PreviewTakeCover", JoinLimited(plan.moves.Select(m => Label(m.pawn)).ToList(), 5))); },
                Execute = (ctx, a) => Cover(ctx, a)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "retreat_to",
                Category = Category,
                Description = "Pull colonists/mechs back: to a cell (x,z) or with home=true into the base (a roofed cell of the home area near its centre, away from " +
                              "the enemies). Undrafted pawns are drafted first; they stay drafted there. Use it when a fight goes badly, to regroup, or to get " +
                              "wounded pawns out of the line of fire. Undo releases the pawns this drafted.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawns", AdvSchema.Pawns(PawnsDesc), true)
                    .Prop("home", AdvSchema.Boolean("Retreat into the base instead of to x,z."))
                    .Prop("x", AdvSchema.Integer("Target cell x (when not home)."))
                    .Prop("z", AdvSchema.Integer("Target cell z (when not home)."))
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanMove(a, true, out var plan); return PreviewOrProblem(err, () => MovePreview(plan, plan.home ? "PreviewRetreatHome" : "PreviewRetreat")); },
                Execute = (ctx, a) => Move(ctx, a, true)
            });

            ToolRegistry.Register(new ToolDef
            {
                Name = "set_fire_at_will",
                Category = Category,
                Description = "Turn 'fire at will' on or off for drafted colonists/mechs. Off = they only shoot at targets you order (use it to hold fire, e.g. to " +
                              "not wake up sleeping mechanoids, not hit friendlies or to wait for an ambush); on = they shoot at enemies in range by themselves. " +
                              "Only drafted pawns have it (drafting turns it on). Can be undone.",
                ParametersSchema = AdvSchema.Object()
                    .Prop("pawns", AdvSchema.Pawns(PawnsDesc), true)
                    .Prop("on", AdvSchema.Boolean("true = fire at will, false = hold fire."), true)
                    .ToJson(),
                Tier = ToolTier.Help,
                Scope = ToolScope.InGame,
                Mutates = true,
                Preview = (ctx, a) => { var err = PlanFire(a, out var list, out bool on, out _); return PreviewOrProblem(err, () => Tx("PreviewFireAtWill", JoinLimited(list.Select(p => Label(p)).ToList(), 5), Tx(on ? "On" : "Off"))); },
                Execute = (ctx, a) => Fire(ctx, a)
            });
        }

        // ---------------- pawns ----------------
        static bool IsOurs(Pawn p, Map map) =>
            p != null && !p.Dead && p.Spawned && p.Map == map && p.Faction == Faction.OfPlayer && p.drafter != null &&
            (p.IsColonist || (p.RaceProps != null && p.RaceProps.IsMechanoid) || GameCompat.IsColonySubhuman(p));

        static bool IsAllMember(Pawn p, Map map) => IsOurs(p, map) && p.IsColonist;

        static string CantOrder(Pawn p)
        {
            if (p.drafter == null || !p.drafter.ShowDraftGizmo) return Label(p) + " can't be drafted.";
            if (p.Downed) return Label(p) + " is downed.";
            if (p.InMentalState) return Label(p) + " is having a mental break and won't take orders.";
            if (p.RaceProps.IsMechanoid && !p.IsColonyMechPlayerControlled) return Label(p) + " is not under its mechanitor's control (out of range?).";
            return null;
        }

        sealed class Squad
        {
            public readonly List<Pawn> pawns = new List<Pawn>();
            public readonly List<Pawn> toDraft = new List<Pawn>();
            public readonly List<string> skipped = new List<string>();
        }

        static ToolResult ResolveSquad(Map map, JsonValue arg, Squad squad)
        {
            if (arg == null || arg.IsNull) return Invalid("pawns is required (ids, names or \"all\").");
            var refs = new AdvRefs(map);
            bool hasAll = HasAll(arg);
            var list = new List<Pawn>();
            if (!refs.TryPawns(arg, p => IsOurs(p, map), "your colonists and mechs on this map", list, out var err, p => IsAllMember(p, map))) return NotFound(err);
            foreach (var p in list)
            {
                var why = CantOrder(p);
                if (why != null)
                {
                    if (hasAll) { squad.skipped.Add(Label(p)); continue; }
                    return Invalid(why);
                }
                squad.pawns.Add(p);
                if (!p.Drafted) squad.toDraft.Add(p);
            }
            if (squad.pawns.Count == 0) return Invalid("None of these pawns can take orders right now (downed, mental break or can't be drafted).");
            return null;
        }

        static List<Pawn> DraftNow(Squad squad, ToolResult r)
        {
            var drafted = new List<Pawn>();
            foreach (var p in squad.toDraft)
            {
                if (p.Drafted) continue;
                p.drafter.Drafted = true;
                if (p.Drafted) { drafted.Add(p); r?.WithChange(Tx("ChangeDrafted", Label(p))); }
            }
            return drafted;
        }

        static void UndoDrafted(ToolResult r, List<Pawn> drafted)
        {
            if (drafted.Count == 0) return;
            r.WithUndo(() =>
            {
                foreach (var p in drafted)
                    if (p != null && !p.Destroyed && p.Spawned && p.drafter != null && p.Drafted) p.drafter.Drafted = false;
            }, Tx("UndoUndraft"));
        }

        static bool TrackRecovery(ToolContext ctx) => ToolRegistry.IsFairAutopilot(ctx) && Rimling.Brain.CombatWatcher.AnyFight;
        static void NoteDraft(ToolContext ctx, Pawn p, bool before, bool after)
        {
            if (!TrackRecovery(ctx) || p == null || before == after) return;
            CombatRecoveryState.Note("draft:" + p.thingIDNumber, before ? "drafted" : "undrafted", after ? "drafted" : "undrafted",
                (before ? "draft" : "undraft") + " " + Label(p) + " (id " + p.thingIDNumber + ") back to its pre-fight state");
        }

        // ---------------- threats ----------------
        static List<Thing> Threats(Map map)
        {
            var res = new List<Thing>();
            try
            {
                foreach (var t in map.attackTargetsCache.TargetsHostileToColony.ToList())
                {
                    var th = t?.Thing;
                    if (th == null || !th.Spawned || th.Map != map) continue;
                    if (GenHostility.IsActiveThreatToPlayer(t)) res.Add(th);
                }
            }
            catch (Exception e) { LogOnce("threats", e); }
            return res;
        }

        static float Dist(IntVec3 a, IntVec3 b) => (a - b).LengthHorizontal;

        static Thing Nearest(IntVec3 from, List<Thing> things)
        {
            Thing best = null;
            float bd = float.MaxValue;
            foreach (var t in things)
            {
                float d = Dist(from, t.Position);
                if (d < bd) { bd = d; best = t; }
            }
            return best;
        }

        static Verb WeaponVerb(Pawn p)
        {
            try { return p.equipment?.PrimaryEq?.PrimaryVerb; } catch { return null; }
        }

        static bool HasRangedWeapon(Pawn p)
        {
            var v = WeaponVerb(p);
            return v != null && v.verbProps != null && !v.verbProps.IsMeleeAttack;
        }

        static float Range(Verb v)
        {
            if (v == null) return 0f;
#if RW15_OR_NEWER
            try { return v.EffectiveRange; } catch { return v.verbProps?.range ?? 0f; }
#else
            try { return v.verbProps.AdjustedRange(v, v.CasterPawn); } catch { return v.verbProps?.range ?? 0f; }   // EffectiveRange is protected in 1.4
#endif
        }

        static float CoverAgainst(IntVec3 cell, IntVec3 shooter, Map map)
        {
            try { return CoverUtility.CalculateOverallBlockChance(cell, shooter, map); } catch { return 0f; }
        }

        // ---------------- get_combat_state ----------------
        static ToolResult State()
        {
            if (!RequireMap(out var map, out var fail)) return fail;
            var threats = Threats(map);
            var ours = map.mapPawns.AllPawnsSpawned.Where(p => IsOurs(p, map)).ToList();
            var data = JsonValue.NewObject().Set("map_size", map.Size.x + "x" + map.Size.z)
                .Set("generation", AgentTurnContext.GameGeneration).Set("map", map.uniqueID).Set("tick", Find.TickManager.TicksGame).Set("revision", AutopilotState.DangerRevision).Set("paused", Find.TickManager.Paused);
            try { data.Set("danger", map.dangerWatcher.DangerRating.ToString()); } catch { }

            var hostiles = JsonValue.NewArray();
            int used = 0, shownH = 0;
            foreach (var t in threats.OrderBy(t => ours.Count == 0 ? 0f : ours.Min(p => Dist(p.Position, t.Position))))
            {
                var o = JsonValue.NewObject().Set("id", t.thingIDNumber).Set("name", Label(t)).Set("pos", Pos(t.Position));
                if (t is Pawn hp)
                {
                    try { if (hp.kindDef != null) o.Set("kind", Strip(hp.kindDef.LabelCap.Resolve())); } catch { }
                    if (hp.Faction != null) o.Set("faction", Strip(hp.Faction.Name));
                    var v = WeaponVerb(hp);
                    if (hp.equipment?.Primary != null) o.Set("weapon", Label(hp.equipment.Primary));
                    if (v != null && !v.verbProps.IsMeleeAttack) o.Set("range", Math.Round(Range(v), 1)); else o.Set("melee", true);
                    try { o.Set("health_pct", Pct(hp.health.summaryHealth.SummaryHealthPercent)); } catch { }
                    try { if (hp.InMentalState) o.Set("mental_state", Strip(hp.MentalStateDef.label)); } catch { }
                    try { if (hp.CurJobDef != null) o.Set("doing", hp.CurJobDef.defName); } catch { }
                }
                else
                {
                    o.Set("kind", "building");
                    if (t is Building_Turret bt) { try { o.Set("range", Math.Round(Range(bt.AttackVerb), 1)); } catch { } }
                    if (t.def.useHitPoints && t.MaxHitPoints > 0) o.Set("health_pct", Pct((float)t.HitPoints / t.MaxHitPoints));
                }
                if (ours.Count > 0)
                {
                    var n = ours.OrderBy(p => Dist(p.Position, t.Position)).First();
                    o.Set("nearest_of_yours", Label(n)).Set("distance", Math.Round(Dist(n.Position, t.Position), 1));
                }
                if (!AddWithBudget(hostiles, o, ref used, 4500)) break;
                shownH++;
            }
            data["enemies"] = hostiles;
            if (shownH < threats.Count) data.Set("enemies_truncated", "showing the " + shownH + " closest of " + threats.Count);

            var mine = JsonValue.NewArray();
            int usedM = 0;
            foreach (var p in ours.OrderBy(p => p.RaceProps.IsMechanoid).ThenBy(p => p.LabelShort))
            {
                var o = JsonValue.NewObject().Set("id", p.thingIDNumber).Set("name", Label(p)).Set("pos", Pos(p.Position)).Set("drafted", p.Drafted);
                o.Set("unarmed", p.equipment?.Primary == null).Set("violent_capable", !p.WorkTagIsDisabled(WorkTags.Violent))
                    .Set("doctor_skill", p.skills?.GetSkill(SkillDefOf.Medicine)?.Level ?? 0)
                    .Set("movement_pct", Math.Round(p.health.capacities.GetLevel(PawnCapacityDefOf.Moving) * 100));
                var ce = CombatExtendedAdapter.State(p); if (ce != null) o["combat_extended"] = ce;
                if (p.Drafted) o.Set("fire_at_will", p.drafter.FireAtWill);
                if (p.RaceProps.IsMechanoid) o.Set("mech", true);
                try { o.Set("health_pct", Pct(p.health.summaryHealth.SummaryHealthPercent)); } catch { }
                if (p.Downed) o.Set("downed", true);
                try { float bleed = p.health.hediffSet.BleedRateTotal; if (bleed > 0.001f) o.Set("bleeding_pct_per_day", Pct(bleed)); } catch { }
                try { float pain = p.health.hediffSet.PainTotal; if (pain > 0.05f) o.Set("pain_pct", Pct(pain)); } catch { }
                try { if (p.InMentalState) o.Set("mental_state", Strip(p.MentalStateDef.label)); } catch { }
                try { if (p.WorkTagIsDisabled(WorkTags.Violent)) o.Set("can_fight", false); } catch { }
                if (p.equipment?.Primary != null) o.Set("weapon", Label(p.equipment.Primary));
                var v = WeaponVerb(p);
                if (v != null && !v.verbProps.IsMeleeAttack) o.Set("range", Math.Round(Range(v), 1)); else o.Set("melee", true);
                var near = Nearest(p.Position, threats);
                if (near != null)
                {
                    o.Set("nearest_enemy", near.thingIDNumber).Set("enemy_distance", Math.Round(Dist(p.Position, near.Position), 1));
                    o.Set("cover_pct", Pct(CoverAgainst(p.Position, near.Position, map)));
                }
                try { if (p.CurJobDef != null) o.Set("doing", p.CurJobDef.defName); } catch { }
                if (!AddWithBudget(mine, o, ref usedM, 4000)) break;
            }
            data["yours"] = mine;
            int drafted = ours.Count(p => p.Drafted);
            return ToolResult.Success(threats.Count == 0 ? "No visible enemies on this map. " + ours.Count + " colonists/mechs (" + drafted + " drafted)." :
                                      threats.Count + " visible enem" + (threats.Count == 1 ? "y" : "ies") + "; " + ours.Count + " colonists/mechs (" + drafted + " drafted).", data);
        }

        // ---------------- draft_all / undraft_all ----------------
        static ToolResult PlanDraftAll(JsonValue a, out List<Pawn> list)
        {
            list = new List<Pawn>();
            if (!RequireMap(out var map, out var fail)) return fail;
            bool mechs = a.GetBool("include_mechs");
            foreach (var p in map.mapPawns.AllPawnsSpawned.ToList())
            {
                if (!IsOurs(p, map) || p.Drafted) continue;
                if (!(p.IsColonist || (mechs && p.RaceProps.IsMechanoid))) continue;
                if (CantOrder(p) != null || p.WorkTagIsDisabled(WorkTags.Violent)) continue;
                list.Add(p);
            }
            if (list.Count == 0) return ToolResult.NoChange("No eligible undrafted fighters; nothing changed.");
            return null;
        }

        static ToolResult DraftAll(ToolContext ctx, JsonValue a)
        {
            var err = PlanDraftAll(a, out var list);
            if (err != null) return err;
            var r = ToolResult.Success("");
            var done = new List<Pawn>();
            foreach (var p in list)
            {
                p.drafter.Drafted = true;
                if (p.Drafted) { done.Add(p); r.WithChange(Tx("ChangeDrafted", Label(p))); }
            }
            if (done.Count == 0) return ToolResult.Fail("failed", "Nobody could be drafted.");
            foreach (var p in done) NoteDraft(ctx, p, false, true);
            r.Text = "Drafted: " + string.Join(", ", done.Select(p => Label(p) + " (id " + p.thingIDNumber + ")")) + ". Release them with undraft_all when the danger is over.";
            r.WithUndo(() => { foreach (var p in done) if (p != null && !p.Destroyed && p.Spawned && p.drafter != null && p.Drafted) p.drafter.Drafted = false; }, Tx("UndoUndraft"));
            return r;
        }

        static ToolResult PlanUndraftAll(out List<Pawn> list)
        {
            list = new List<Pawn>();
            if (!RequireMap(out var map, out var fail)) return fail;
            list = map.mapPawns.AllPawnsSpawned.Where(p => p != null && p.Faction == Faction.OfPlayer && p.drafter != null && p.Drafted).ToList();
            if (list.Count == 0) return ToolResult.NoChange("Nobody on this map is drafted.");
            return null;
        }

        static ToolResult UndraftAll(ToolContext ctx)
        {
            var err = PlanUndraftAll(out var list);
            if (err != null) return err;
            var r = ToolResult.Success("");
            var done = new List<Pawn>();
            foreach (var p in list)
            {
                p.drafter.Drafted = false;
                if (!p.Drafted) { done.Add(p); r.WithChange(Tx("ChangeUndrafted", Label(p))); }
            }
            foreach (var p in done) NoteDraft(ctx, p, true, false);
            r.Text = "Released from the draft: " + string.Join(", ", done.Select(p => Label(p))) + ". They go back to their work.";
            r.WithUndo(() =>
            {
                foreach (var p in done)
                    if (p != null && !p.Destroyed && p.Spawned && p.drafter != null && !p.Drafted && CantOrder(p) == null) p.drafter.Drafted = true;
            }, Tx("UndoDraft"));
            return r;
        }

        // ---------------- move_to / retreat_to ----------------
        sealed class MovePlan
        {
            public Map map;
            public Squad squad = new Squad();
            public IntVec3 click, dest;
            public bool home;
            public string note;
        }

        static string MovePreview(MovePlan plan, string key)
        {
            var who = JoinLimited(plan.squad.pawns.Select(p => Label(p)).ToList(), 5);
            var s = plan.home ? Tx(key, who) : Tx(key, who, CellText(plan.dest));
            if (plan.squad.toDraft.Count > 0) s += " " + Tx("PreviewMoveDraft");
            return s;
        }

        static ToolResult PlanMove(JsonValue a, bool retreat, out MovePlan plan)
        {
            plan = new MovePlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            var serr = ResolveSquad(map, a["pawns"], plan.squad);
            if (serr != null) return serr;

            IntVec3 cell;
            if (retreat && a.GetBool("home"))
            {
                plan.home = true;
                if (!TryHomeCell(map, Threats(map), out cell)) return Invalid("There is no home area to retreat into. Give x and z instead.");
            }
            else
            {
                if (!TryReadCell(a, map, out cell, out var cerr)) return Invalid(retreat ? cerr + " (or set home=true)" : cerr);
            }
            var inner = CellRect.WholeMap(map).ContractedBy(3);
            if (!inner.Contains(cell))
            {
                cell = new IntVec3(Math.Max(inner.minX, Math.Min(inner.maxX, cell.x)), 0, Math.Max(inner.minZ, Math.Min(inner.maxZ, cell.z)));
                plan.note = "Target moved away from the map edge to " + CellText(cell) + ".";
            }
            if (cell.Fogged(map)) return Invalid(CellText(cell) + " is unexplored (fogged); pick a visible cell.");
            var dest = CellFinder.StandableCellNear(cell, map, 2.9f);
            if (!dest.IsValid) return Invalid("There is no walkable cell near " + CellText(cell) + ".");
            plan.click = cell;
            plan.dest = dest;
            foreach (var p in plan.squad.pawns)
            {
                var rep = FloatMenuOptionProvider_DraftedMove.PawnCanGoto(p, dest);
                if (!rep.Accepted) return Invalid(Label(p) + " can't go to " + CellText(dest) + ": " + Strip(rep.Reason) + ".");
            }
            return null;
        }

        // A roofed, walkable home-area cell near the middle of the home area, preferring cells far from the enemies.
        static bool TryHomeCell(Map map, List<Thing> threats, out IntVec3 cell)
        {
            cell = IntVec3.Invalid;
            var home = map.areaManager?.Home;
            if (home == null || home.TrueCount == 0) return false;
            var all = home.ActiveCells.ToList();
            float cx = 0f, cz = 0f;
            foreach (var c in all) { cx += c.x; cz += c.z; }
            var centre = new IntVec3((int)(cx / all.Count), 0, (int)(cz / all.Count));
            var candidates = all.Where(c => c.Standable(map) && !c.Fogged(map) && map.roofGrid.Roofed(c)).ToList();
            if (candidates.Count == 0) candidates = all.Where(c => c.Standable(map) && !c.Fogged(map)).ToList();
            if (candidates.Count == 0) return false;
            if (candidates.Count > 4000) candidates = candidates.Where((c, i) => i % (candidates.Count / 4000 + 1) == 0).ToList();
            float best = float.MinValue;
            foreach (var c in candidates)
            {
                float score = -Dist(c, centre);
                if (threats.Count > 0) score += 0.5f * Math.Min(40f, threats.Min(t => Dist(c, t.Position)));
                if (score > best) { best = score; cell = c; }
            }
            return cell.IsValid;
        }

        static ToolResult Move(ToolContext ctx, JsonValue a, bool retreat)
        {
            var err = PlanMove(a, retreat, out var plan);
            if (err != null) return err;
            var r = ToolResult.Success("");
            var drafted = DraftNow(plan.squad, r);
            var used = new HashSet<IntVec3>();
            var moved = new List<string>();
            var failed = new List<string>();
            foreach (var p in plan.squad.pawns)
            {
                if (!p.Drafted) { failed.Add(Label(p)); continue; }
                IntVec3 go = RCellFinder.BestOrderedGotoDestNear(plan.dest, p, c => !used.Contains(c));
                if (!go.IsValid) { failed.Add(Label(p)); continue; }
                used.Add(go);
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(plan.click, p, go);
                moved.Add(Label(p) + " -> " + CellText(go));
                r.WithChange(Tx("ChangeMove", Label(p), CellText(go)));
            }
            if (moved.Count == 0)
            {
                foreach (var p in drafted) if (!p.Destroyed && p.drafter != null) p.drafter.Drafted = false;
                return ToolResult.Fail("failed", "Nobody could be sent to " + CellText(plan.dest) + ".");
            }
            r.Text = (retreat ? "Retreating" + (plan.home ? " into the base" : "") + ": " : "Moving: ") + string.Join(", ", moved) + "." +
                     (failed.Count > 0 ? " Could not move: " + string.Join(", ", failed) + "." : "") +
                     (plan.squad.skipped.Count > 0 ? " Skipped (downed or mental break): " + string.Join(", ", plan.squad.skipped) + "." : "") +
                     (plan.note != null ? " " + plan.note : "") +
                     (drafted.Count > 0 ? " Drafted first: " + string.Join(", ", drafted.Select(p => Label(p))) + " (they stay drafted until released)." : "");
            foreach (var p in drafted.Where(p => p.Drafted)) NoteDraft(ctx, p, false, true);
            UndoDrafted(r, drafted);
            return r;
        }

        // ---------------- attack ----------------
        sealed class AttackPlan
        {
            public Map map;
            public Squad squad = new Squad();
            public Thing target;
            public string mode = "auto";
            public bool friendly;
        }

        static ToolResult PlanAttack(JsonValue a, out AttackPlan plan)
        {
            plan = new AttackPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            var serr = ResolveSquad(map, a["pawns"], plan.squad);
            if (serr != null) return serr;
            var refs = new AdvRefs(map);
            if (!refs.TryTarget(a["target"], p => p.HostileTo(Faction.OfPlayer), out plan.target, out var terr)) return NotFound(terr + " (names only match visible enemies; use the id from get_combat_state for anything else).");
            if (plan.squad.pawns.Contains(plan.target as Pawn)) return Invalid("A pawn can't attack itself.");
            plan.mode = (a.GetString("mode", "auto") ?? "auto").Trim().ToLowerInvariant();
            if (plan.mode != "auto" && plan.mode != "ranged" && plan.mode != "melee") return Invalid("mode must be auto, ranged or melee.");
            plan.friendly = !(plan.target is Pawn tp ? tp.HostileTo(Faction.OfPlayer) : (plan.target.Faction != null && plan.target.Faction.HostileTo(Faction.OfPlayer)));
            if (plan.target is Pawn dead && dead.Dead) return Invalid(Label(plan.target) + " is already dead.");
            return null;
        }

        static ToolResult Attack(ToolContext ctx, JsonValue a)
        {
            var err = PlanAttack(a, out var plan);
            if (err != null) return err;
            if (plan.friendly && !ctx.Confirmed && !a.GetBool("acknowledge_risk"))
                return Invalid(Label(plan.target) + " is not hostile. Attacking can anger its faction or hurt your own people. Only do it if the player clearly wants it, then call again with acknowledge_risk=true.");
            var r = ToolResult.Success("");
            var target = plan.target;
            bool autopilot = ctx.IsAutopilot;
            int maxApproach = a.GetInt("max_approach", autopilot ? 12 : 80);
            float healthFloor = a.GetInt("min_health_pct", autopilot ? 60 : 1) / 100f;
            if (maxApproach < 0 || maxApproach > 80 || healthFloor <= 0 || healthFloor > 1)
                return Invalid("max_approach must be 0..80; min_health_pct must be 1..100.");
            if (a.Has("hold_x") != a.Has("hold_z")) return Invalid("hold_x and hold_z must be supplied together.");
            IntVec3 hold = a.Has("hold_x") ? new IntVec3(a.GetInt("hold_x"), 0, a.GetInt("hold_z")) : IntVec3.Invalid;
            int radius = a.GetInt("hold_radius", 12);
            if (radius < 1 || radius > 80 || (hold.IsValid && !hold.InBounds(plan.map))) return Invalid("Invalid hold area.");
            var drafted = DraftNow(plan.squad, r);
            var ordered = new HashSet<Pawn>();
            var ok = new List<string>();
            var approach = new List<string>();
            var failed = new List<string>();
            var unchanged = new List<string>();
            foreach (var p in plan.squad.pawns)
            {
                if (!p.Drafted) { failed.Add(Label(p) + ": not drafted"); continue; }
                if (p.health.summaryHealth.SummaryHealthPercent < healthFloor) { failed.Add(Label(p) + ": health below abort threshold; retreat/tend first"); continue; }
                if (autopilot && p.equipment?.Primary == null && p.Position.DistanceTo(target.Position) > 1.5f)
                { failed.Add(Label(p) + ": unarmed; equip or protect this pawn instead of charging"); continue; }
                if (plan.mode != "melee" && HasRangedWeapon(p) && !CombatExtendedAdapter.Ready(p))
                { failed.Add(Label(p) + ": weapon not ready; inspect ammunition and reload"); continue; }
                bool ranged = plan.mode == "ranged" || (plan.mode == "auto" && HasRangedWeapon(p));
                if (!ranged && (p.Position.DistanceTo(target.Position) > maxApproach || (hold.IsValid && target.Position.DistanceTo(hold) > radius)))
                { failed.Add(Label(p) + ": melee target exceeds the approach/hold boundary"); continue; }
                if (IsAttacking(p.CurJob, target) || (p.jobs.jobQueue?.Any(q => IsAttacking(q.job, target)) ?? false))
                { ordered.Add(p); unchanged.Add(Label(p)); if (autopilot) CombatOrderGuard.Track(p, target, healthFloor, hold, radius); continue; }
                string failStr = null;
                Action act = null;
                try
                {
                    if (ranged)
                    {
                        if (!HasRangedWeapon(p)) failStr = "has no ranged weapon";
                        else act = FloatMenuUtility.GetRangedAttackAction(p, target, out failStr);
                    }
                    else act = FloatMenuUtility.GetMeleeAttackAction(p, target, out failStr);
                }
                catch (Exception e) { LogOnce("attack action", e); failStr = e.Message; }

                // At contact distance auto may use the native melee action. Explicit ranged stays strict.
                if (act == null && ranged && plan.mode == "auto" && p.Position.DistanceTo(target.Position) <= 1.5f && IsTooClose(failStr))
                    act = FloatMenuUtility.GetMeleeAttackAction(p, target, out failStr);
                if (act != null)
                {
                    try
                    {
                        act();
                        if (!IsAttacking(p.CurJob, target) && !(p.jobs.jobQueue?.Any(q => IsAttacking(q.job, target)) ?? false))
                        { failed.Add(Label(p) + ": native attack job was refused or ended immediately"); continue; }
                        ordered.Add(p);
                        if (autopilot || a.Has("min_health_pct") || hold.IsValid) CombatOrderGuard.Track(p, target, healthFloor, hold, radius);
                        ok.Add(Label(p)); r.WithChange(Tx("ChangeAttack", Label(p), Label(target)));
                    }
                    catch (Exception e) { LogOnce("attack order", e); failed.Add(Label(p) + ": " + e.Message); }
                    continue;
                }
                // A shooter that can't hit from here (out of range / no line of sight): walk to a firing position (with cover)
                // and then attack, like a player would. Any other refusal (pacifist, ideoligion, same faction…) stands.
                if (ranged && HasRangedWeapon(p) && (IsRangeProblem(failStr) || (plan.mode == "auto" && IsTooClose(failStr))) && TryApproach(p, target, maxApproach, hold, radius))
                {
                    ordered.Add(p);
                    if (autopilot || a.Has("min_health_pct") || hold.IsValid) CombatOrderGuard.Track(p, target, healthFloor, hold, radius);
                    approach.Add(Label(p));
                    r.WithChange(Tx("ChangeApproach", Label(p), Label(target)));
                    continue;
                }
                failed.Add(Label(p) + ": " + (string.IsNullOrEmpty(failStr) ? "can't attack that" : Strip(failStr)));
            }
            foreach (var p in drafted.Where(p => !ordered.Contains(p))) if (p.drafter != null) p.drafter.Drafted = false;
            if (ok.Count == 0 && approach.Count == 0)
            {
                if (unchanged.Count > 0) return ToolResult.NoChange("Attack already active for " + string.Join(", ", unchanged) + "." + (failed.Count > 0 ? " Blocked: " + string.Join("; ", failed) : ""));
                foreach (var p in drafted) if (!p.Destroyed && p.drafter != null) p.drafter.Drafted = false;
                return ToolResult.Fail("blocked", "Nobody could attack " + Describe(target) + ": " + string.Join("; ", failed) + ".")
                    .WithData(JsonValue.NewObject().Set("reasons", JsonValue.ArrayOf(failed)).Set("mode", plan.mode).Set("max_approach", maxApproach)
                        .Set("next", "Check ammunition and actual distance. Auto permits native melee only at contact or a bounded reposition; explicit ranged never falls back to melee. Retreat/take_cover or use another ready shooter if blocked."));
            }
            r.Status = "accepted";
            r.Text = "Attack orders accepted for " + Describe(target) + ": " + (ok.Count > 0 ? string.Join(", ", ok) : "") +
                     (approach.Count > 0 ? (ok.Count > 0 ? "; " : "") + "moving into firing position first: " + string.Join(", ", approach) : "") + "." +
                     (failed.Count > 0 ? " Could not: " + string.Join("; ", failed) + "." : "") +
                     (plan.squad.skipped.Count > 0 ? " Skipped: " + string.Join(", ", plan.squad.skipped) + "." : "");
            foreach (var p in drafted.Where(p => p.Drafted)) NoteDraft(ctx, p, false, true);
            UndoDrafted(r, drafted);
            return r;
        }

        // FloatMenuUtility.GetRangedAttackAction reports these (capitalized) when only range or line of sight is the problem.
        static bool IsAttacking(Job job, Thing target) => job != null && job.targetA.Thing == target &&
            (job.def == JobDefOf.AttackStatic || job.def == JobDefOf.AttackMelee);
        static bool IsTooClose(string failStr) => failStr == ((string)"TooClose".Translate()).CapitalizeFirst();

        static bool IsRangeProblem(string failStr)
        {
            if (string.IsNullOrEmpty(failStr)) return false;
            try
            {
                return failStr == ((string)"OutOfRange".Translate()).CapitalizeFirst() ||
                       failStr == ((string)"CannotHitTarget".Translate()).CapitalizeFirst();
            }
            catch { return false; }
        }

        // The vanilla checks GetRangedAttackAction only makes after the range check (so they were skipped): the ordered
        // AttackStatic job after the walk must not get around them.
        static bool MayAttackAfterApproach(Pawn p, Thing target)
        {
            if (p.WorkTagIsDisabled(WorkTags.Violent) || !p.Drafted || p == target) return false;
            if (!p.IsColonistPlayerControlled && !p.IsColonyMech && !GameCompat.IsColonySubhumanPlayerControlled(p)) return false;
            if (target is Pawn victim)
            {
                try
                {
                    if (p.InSameExtraFaction(victim, ExtraFactionType.HomeFaction) || p.InSameExtraFaction(victim, ExtraFactionType.MiniFaction)) return false;
                    if (HistoryEventUtility.IsKillingInnocentAnimal(p, victim) &&
                        !new HistoryEvent(HistoryEventDefOf.KilledInnocentAnimal, p.Named(HistoryEventArgsNames.Doer)).DoerWillingToDo()) return false;
                    if (p.Ideo != null && p.Ideo.IsVeneratedAnimal(victim) &&
                        !new HistoryEvent(HistoryEventDefOf.HuntedVeneratedAnimal, p.Named(HistoryEventArgsNames.Doer)).DoerWillingToDo()) return false;
                }
                catch (Exception e) { LogOnce("approach checks", e); return false; }
            }
            return true;
        }

        static bool TryApproach(Pawn p, Thing target, int maxApproach, IntVec3 hold, int radius)
        {
            try
            {
                if (!MayAttackAfterApproach(p, target)) return false;
                var verb = WeaponVerb(p);
                if (verb == null) return false;
                var req = new CastPositionRequest
                {
                    caster = p,
                    target = target,
                    verb = verb,
                    maxRangeFromCaster = maxApproach,
                    maxRangeFromTarget = Math.Max(1.5f, Range(verb) * 0.95f),
                    wantCoverFromTarget = true
                };
                if (!CastPositionFinder.TryFindCastPosition(req, out var dest) || !dest.IsValid) return false;
                if (p.Position.DistanceTo(dest) > maxApproach || (hold.IsValid && dest.DistanceTo(hold) > radius)) return false;
                if (!FloatMenuOptionProvider_DraftedMove.PawnCanGoto(p, dest).Accepted) return false;   // reachable, mechs: in command range
                if (!CombatOrderGuard.SafeRoute(p, p.Position, dest, PathEndMode.OnCell, maxApproach)) return false;
                if (dest != p.Position)
                {
                    var go = JobMaker.MakeJob(JobDefOf.Goto, dest);
                    if (!p.jobs.TryTakeOrderedJob(go, JobTag.Misc)) return false;
                    return p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.AttackStatic, target), JobTag.Misc, requestQueueing: true);
                }
                return p.jobs.TryTakeOrderedJob(JobMaker.MakeJob(JobDefOf.AttackStatic, target), JobTag.Misc);
            }
            catch (Exception e) { LogOnce("approach", e); return false; }
        }

        // ---------------- take_cover ----------------
        sealed class CoverMove { public Pawn pawn; public IntVec3 cell; public float before, after; public bool stay; }

        sealed class CoverPlan
        {
            public Map map;
            public Squad squad = new Squad();
            public List<CoverMove> moves = new List<CoverMove>();
            public List<string> notes = new List<string>();
        }

        static ToolResult PlanCover(JsonValue a, out CoverPlan plan)
        {
            plan = new CoverPlan();
            if (!RequireMap(out var map, out var fail)) return fail;
            plan.map = map;
            var serr = ResolveSquad(map, a["pawns"], plan.squad);
            if (serr != null) return serr;
            int radius = Math.Max(3, Math.Min(15, a.GetInt("radius", 8)));
            IntVec3? fixedThreat = null;
            if (TryGetInt(a, "from_x", out int fx) && TryGetInt(a, "from_z", out int fz))
            {
                var c = new IntVec3(fx, 0, fz);
                if (!c.InBounds(map)) return Invalid("from_x/from_z is outside the map.");
                fixedThreat = c;
            }
            var threats = Threats(map);
            if (fixedThreat == null && threats.Count == 0) return Invalid("There are no visible enemies. Give from_x/from_z to say where the danger comes from.");
            var inner = CellRect.WholeMap(map).ContractedBy(2);
            var used = new HashSet<IntVec3>();
            foreach (var p in plan.squad.pawns)
            {
                // the (up to) 3 closest threats to this pawn, or the given position
                var shooters = fixedThreat.HasValue ? new List<IntVec3> { fixedThreat.Value }
                    : threats.OrderBy(t => Dist(p.Position, t.Position)).Take(3).Select(t => t.Position).ToList();
                var main = shooters[0];
                float range = HasRangedWeapon(p) ? Range(WeaponVerb(p)) : 0f;
                float Score(IntVec3 c, out float cover)
                {
                    cover = shooters.Average(s => CoverAgainst(c, s, map));
                    float s = cover * 100f - Dist(c, p.Position) * 2f;
                    float dThreat = Dist(c, main);
                    if (range > 0f && dThreat > range) s -= 25f;
                    if (dThreat < 4f) s -= 30f;
                    return s;
                }
                float nowScore = Score(p.Position, out float nowCover);
                var cands = new List<(IntVec3 c, float s, float cover)>();
                foreach (var c in GenRadial.RadialCellsAround(p.Position, radius, true))
                {
                    if (!c.InBounds(map) || !inner.Contains(c) || used.Contains(c) || c.Fogged(map) || !c.Standable(map)) continue;
                    var other = c.GetFirstPawn(map);
                    if (other != null && other != p) continue;
                    float s = Score(c, out float cover);
                    if (cover <= 0.01f) continue;
                    cands.Add((c, s, cover));
                }
                var move = new CoverMove { pawn = p, before = nowCover, cell = p.Position, after = nowCover, stay = true };
                int checkedCount = 0;
                foreach (var cand in cands.OrderByDescending(x => x.s))
                {
                    if (cand.s <= nowScore + 5f) break;
                    if (++checkedCount > 15) break;
                    if (!FloatMenuOptionProvider_DraftedMove.PawnCanGoto(p, cand.c).Accepted) continue;
                    move = new CoverMove { pawn = p, before = nowCover, cell = cand.c, after = cand.cover, stay = cand.c == p.Position };
                    break;
                }
                used.Add(move.cell);
                plan.moves.Add(move);
            }
            return null;
        }

        static ToolResult Cover(ToolContext ctx, JsonValue a)
        {
            var err = PlanCover(a, out var plan);
            if (err != null) return err;
            var r = ToolResult.Success("");
            var drafted = DraftNow(plan.squad, r);
            var lines = new List<string>();
            foreach (var m in plan.moves)
            {
                var p = m.pawn;
                if (!p.Drafted) { lines.Add(Label(p) + ": not drafted"); continue; }
                if (m.stay)
                {
                    lines.Add(Label(p) + " stays (" + Pct(m.before) + "% cover, nothing better within reach)");
                    continue;
                }
                FloatMenuOptionProvider_DraftedMove.PawnGotoAction(m.cell, p, m.cell);
                lines.Add(Label(p) + " -> " + CellText(m.cell) + " (" + Pct(m.before) + "% -> " + Pct(m.after) + "% cover)");
                r.WithChange(Tx("ChangeCover", Label(p), CellText(m.cell), Pct(m.after).ToString(CultureInfo.InvariantCulture)));
            }
            r.Text = "Taking cover: " + string.Join("; ", lines) + "." +
                     (plan.squad.skipped.Count > 0 ? " Skipped: " + string.Join(", ", plan.squad.skipped) + "." : "") +
                     (drafted.Count > 0 ? " Drafted first: " + string.Join(", ", drafted.Select(p => Label(p))) + "." : "");
            foreach (var p in drafted.Where(p => p.Drafted)) NoteDraft(ctx, p, false, true);
            UndoDrafted(r, drafted);
            return r;
        }

        // ---------------- set_fire_at_will ----------------
        static ToolResult PlanFire(JsonValue a, out List<Pawn> list, out bool on, out List<string> notDrafted)
        {
            list = new List<Pawn>();
            notDrafted = new List<string>();
            on = true;
            if (!RequireMap(out var map, out var fail)) return fail;
            if (!a.Has("on")) return Invalid("on (true/false) is required.");
            on = a.GetBool("on");
            var refs = new AdvRefs(map);
            var all = new List<Pawn>();
            if (!refs.TryPawns(a["pawns"], p => IsOurs(p, map), "your colonists and mechs on this map", all, out var err, p => IsAllMember(p, map) && p.Drafted)) return NotFound(err);
            foreach (var p in all)
            {
                if (!p.Drafted) { notDrafted.Add(Label(p)); continue; }
                if (p.drafter.FireAtWill == on) continue;
                list.Add(p);
            }
            if (list.Count == 0)
                return notDrafted.Count > 0 ? Invalid("Fire at will only exists for drafted pawns; not drafted: " + string.Join(", ", notDrafted) + ". Draft them first (drafting turns it on).")
                                            : ToolResult.NoChange("Fire at will is already " + (on ? "on" : "off") + " for all of them.");
            return null;
        }

        static ToolResult Fire(ToolContext ctx, JsonValue a)
        {
            var err = PlanFire(a, out var list, out bool on, out var notDrafted);
            if (err != null) return err;
            var r = ToolResult.Success("");
            var changed = new List<Pawn>();
            foreach (var p in list)
            {
                bool before = p.drafter.FireAtWill;
                p.drafter.FireAtWill = on;
                changed.Add(p);
                if (TrackRecovery(ctx))
                    CombatRecoveryState.Note("fire:" + p.thingIDNumber, before ? "on" : "off", on ? "on" : "off",
                        "set fire at will " + (before ? "on" : "off") + " for " + Label(p) + " (id " + p.thingIDNumber + ")");
                r.WithChange(Tx("ChangeFireAtWill", Label(p), Tx(on ? "On" : "Off")));
            }
            r.Text = "Fire at will " + (on ? "on" : "off (they only shoot when ordered)") + " for: " + string.Join(", ", changed.Select(p => Label(p))) + "." +
                     (notDrafted.Count > 0 ? " Not drafted (no effect): " + string.Join(", ", notDrafted) + "." : "");
            r.WithUndo(() =>
            {
                foreach (var p in changed)
                    if (p != null && !p.Destroyed && p.drafter != null && p.Drafted) p.drafter.FireAtWill = !on;
            }, Tx("UndoFireAtWill"));
            return r;
        }
    }
}
