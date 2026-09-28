using System;
using System.Collections.Generic;
using System.Linq;
using Rimling.Core;
using RimWorld;
using Verse;
using Verse.AI.Group;
using static Rimling.Tools.Colony.ColonyUtil;

namespace Rimling.Tools.Colony
{
    [RimlingToolProvider]
    public static class RitualTools
    {
        public static void Register()
        {
            ToolRegistry.Register(new ToolDef { Name = "manage_rituals", Category = "ideology", Scope = ToolScope.InGame, Tier = ToolTier.Help, Mutates = true,
                ReadActions = new HashSet<string> { "list", "plan" },
                Description = "List colony rituals and obligations; plan a native Ideology ritual at a visible target with real role candidates, participant assignments, blocking issues, predicted quality and consequences; start the reviewed plan by plan_id. Plans bind participants/target/quality and expire when the game or relevant state changes. Ordinary RimWorld 1.6 ritual dialogs are supported; custom dialogs and older-version execution are reported unsupported. This starts ordinary gameplay, never grants a ritual outcome.",
                ParametersSchema = Schema.Object().Prop("action",Schema.Enum("Operation","list","plan","start"),true)
                    .Prop("ritual",Schema.String("Stable ritual id from list, or unique exact ritual defName."))
                    .Prop("target",Schema.Ref("Visible ritual building/thing/pawn target."))
                    .Prop("x",Schema.Integer("Ritual cell x if no target.")).Prop("z",Schema.Integer("Ritual cell z if no target."))
                    .Prop("assignments",Schema.Array(Schema.Object().Prop("role",Schema.String("Role id from plan"),true).Prop("pawn",Schema.Ref("Pawn id"),true).Build(),"Optional explicit role assignments replacing native defaults for those roles."))
                    .Prop("spectators",Schema.Array(Schema.Ref("Spectator"),"Optional exact spectator pawn ids; omitted keeps native default spectators."))
                    .Prop("plan_id",Schema.String("Unmodified id from a successful plan; required for start."))
                    .Prop("accept_warning",Schema.Boolean("Accept the listed ritual consequences after reading the plan."))
                    .ToJson(), Preview = (ctx,a) => "Start the reviewed native ritual plan " + a.GetString("plan_id"), Execute = Execute });
        }
        static List<Precept_Ritual> Rituals(Map map) => map.mapPawns.FreeColonistsSpawned.Select(p => p.Ideo).Where(i => i != null).Distinct()
            .SelectMany(i => i.PreceptsListForReading.OfType<Precept_Ritual>()).ToList();
        static string Unsupported(Precept_Ritual ritual)
        {
#if RW16
            if (ritual.GetType().GetMethod("GetRitualBeginWindow")?.DeclaringType != typeof(Precept_Ritual)) return "Custom ritual dialog needs a dedicated adapter.";
            if (ritual.behavior.def.roles.Any(r => r is RitualRoleIdeoRoleChanger)) return "Role-change ritual selection needs a dedicated adapter; set_pawn_options supports direct normal role assignment.";
            return null;
#else
            return "Native ritual planning/execution adapter currently supports RimWorld 1.6; obligations and roles remain readable.";
#endif
        }
        static JsonValue Brief(Precept_Ritual ritual)
        {
            var reason = Unsupported(ritual);
            var row = JsonValue.NewObject().Set("id",ritual.GetUniqueLoadID()).Set("def",ritual.def.defName).Set("label",ritual.Label)
                .Set("ideology",ritual.ideo.name).Set("anytime",ritual.isAnytime).Set("obligations",ritual.activeObligations?.Count ?? 0)
                .Set("cooldown_until_tick",ritual.abilityOnCooldownUntilTick).Set("repeat_penalty",ritual.RepeatQualityPenalty)
                .Set("status",reason == null ? "requires_target_plan" : "unsupported");
            if (reason != null) row.Set("reason",reason); return row;
        }
        static ToolResult Execute(ToolContext ctx, JsonValue args)
        {
            if (!ModsConfig.IdeologyActive) return ToolResult.Fail("unavailable","Ideology is not active.");
            if (!RequireMap(out var map,out var error)) return error;
            var rituals = Rituals(map);
            if (args.GetString("action") == "list") { var rows = JsonValue.NewArray(); foreach(var ritual in rituals) rows.Add(Brief(ritual)); return ToolResult.NoChange("Rituals from colonist ideologies. Plan at the intended target to check actual availability.",rows); }
#if RW16
            if (args.GetString("action") == "start") return Start(map,args);
            if (args.GetString("action") != "plan") return Invalid("Unknown ritual action.");
            var plan = BuildPlan(map,args,out error); if (error != null) return error;
            var data = plan.Data;
            if (plan.Blockers.Count == 0)
            {
                string id = Guid.NewGuid().ToString("N"); plan.Id=id; plan.Generation=AgentTurnContext.GameGeneration; plan.MapId=map.uniqueID; plan.Tick=Find.TickManager.TicksGame;
                plan.Args=StrictJson.Parse(args.ToJson()); plan.Signature=Signature(plan); plan.MinQuality=data["quality"]?.GetDouble("min") ?? 0;
                foreach (var key in plans.Where(kv => kv.Value.Generation != plan.Generation || plan.Tick-kv.Value.Tick>2500).Select(kv => kv.Key).ToList()) plans.Remove(key);
                while(plans.Count>=64) plans.Remove(plans.OrderBy(kv => kv.Value.Tick).First().Key);
                plans[id]=plan; data.Set("plan_id",id).Set("expires_after_ticks",2500);
            }
            return ToolResult.NoChange(plan.Blockers.Count>0 ? "Ritual is blocked; inspect native reasons." : "Review participants, quality and consequences, then start this plan with accept_warning=true.",data);
#else
            return ToolResult.Fail("unavailable","Ritual execution currently requires the RimWorld 1.6 native adapter.");
#endif
        }
#if RW16
        // Exposes the game's own participant/quality/blocker logic through a typed subclass. No
        // reflection activation, private method invocation, UI clicks, or direct ritual outcomes.
        sealed class NativePlan : Dialog_BeginRitual
        {
            public NativePlan(Precept_Ritual ritual, TargetInfo target, RitualObligation obligation, PawnFilter filter)
                : base(ritual.Label,ritual,target,target.Map,null,null,obligation,filter) { assignments.FillPawns(filter,target); }
            public RitualRoleAssignments Assignments => assignments;
            public List<string> Issues() => BlockingIssues().ToList();
            public JsonValue Quality()
            {
                var factors=PopulateQualityFactors(out var range); var rows=JsonValue.NewArray();
                foreach(var f in factors) rows.Add(JsonValue.NewObject().Set("label",f.label).Set("quality",f.quality).Set("change",f.qualityChange));
                var data=JsonValue.NewObject().Set("min",range.min).Set("max",range.max); data["factors"]=rows; return data;
            }
        }
        sealed class RitualPlan
        {
            public string Id,Signature; public int Generation,MapId,Tick; public double MinQuality; public JsonValue Args,Data;
            public Precept_Ritual Ritual; public TargetInfo Target; public RitualObligation Obligation; public NativePlan Native; public List<string> Blockers;
        }
        static readonly Dictionary<string,RitualPlan> plans = new Dictionary<string,RitualPlan>();
        // Only stable, decision-relevant state: ritual, target, obligation, who takes part and blockers. repeat_penalty
        // and the quality floats drift every tick; predicted quality is compared with a tolerance in Start instead.
        static string Signature(RitualPlan plan)
        {
            var d=plan.Data; var sig=JsonValue.NewObject().Set("ritual",d.GetString("id")).Set("target",d.GetString("target"))
                .Set("map_id",d.GetInt("map_id")).Set("obligation",plan.Obligation?.ID ?? -1);
            string Ids(JsonValue list) => string.Join(",",(list?.Arr ?? new List<JsonValue>()).Select(x => x.AsString()).OrderBy(x => x,StringComparer.Ordinal));
            foreach(var role in d["roles"]?.Arr ?? new List<JsonValue>()) sig.Set("role:" + role.GetString("id"),Ids(role["assigned"]));
            sig.Set("spectators",Ids(d["spectators"])); sig["blockers"]=d["blockers"];
            return ObservationFingerprint.Content(sig.ToJson());
        }
        static RitualPlan BuildPlan(Map map,JsonValue args,out ToolResult error)
        {
            error=null; var matches=Rituals(map).Where(r => r.GetUniqueLoadID()==args.GetString("ritual") || r.def.defName==args.GetString("ritual")).ToList();
            if(matches.Count!=1) { error=Invalid("Choose one unambiguous ritual id from list."); return null; }
            var ritual=matches[0]; string unsupported=Unsupported(ritual);
            if(unsupported!=null) { error=ToolResult.Fail("unavailable",unsupported); return null; }
            TargetInfo target;
            if(args.Has("target"))
            {
                if(!new Refs(map).TryThing(args["target"],out var thing,out var reason)) { error=NotFound(reason); return null; }
                if(!thing.Spawned || thing.Map!=map || thing.Position.Fogged(map)) { error=Invalid("Ritual target must be visible here."); return null; }
                target=new TargetInfo(thing);
            }
            else if(args.Has("x") && args.Has("z"))
            { var cell=new IntVec3(args.GetInt("x"),0,args.GetInt("z")); if(!cell.InBounds(map) || cell.Fogged(map)) { error=Invalid("Ritual cell must be visible here."); return null; } target=new TargetInfo(cell,map); }
            else { error=Invalid("Planning requires target or x/z."); return null; }
            var obligation=ritual.activeObligations?.FirstOrDefault(o => o.StillValid && ritual.CanUseTarget(target,o).canUse);
            var blockers=new List<string>();
            if(!ritual.isAnytime && obligation==null) blockers.Add("No valid ritual obligation at this target; scheduled/event rituals cannot be started early.");
            if(ritual.abilityOnCooldownUntilTick>Find.TickManager.TicksGame) blockers.Add("Ritual ability is still on cooldown.");
            var use=ritual.CanUseTarget(target,obligation); if(!use.canUse) blockers.Add(use.failReason ?? "Native ritual target rejected.");
            string start=ritual.behavior.CanStartRitualNow(target,ritual); if(!string.IsNullOrEmpty(start)) blockers.Add(start);
            if(!ritual.behavior.CanExecuteOn(target,obligation)) blockers.Add("Native ritual behavior cannot execute at this target.");
            Dialog_BeginRitual.PawnFilter filter=(pawn,voluntary,allowOtherIdeos) => pawn.GetLord()==null && !pawn.IsSubhuman &&
                (!pawn.RaceProps.Animal || ritual.behavior.def.roles.Any(r => r.AppliesToPawn(pawn,out var _,target,null,null,null,true))) &&
                (!ritual.ritualOnlyForIdeoMembers || ritual.def.allowSpectatorsFromOtherIdeos || pawn.Ideo==ritual.ideo || !voluntary || allowOtherIdeos || pawn.IsPrisonerOfColony || pawn.RaceProps.Animal);
            var native=new NativePlan(ritual,target,obligation,filter); var assignments=native.Assignments;
            var seenRoles=new HashSet<string>(); var seenPawns=new HashSet<int>();
            foreach(var row in args["assignments"]?.Arr ?? new List<JsonValue>())
            {
                var role=assignments.GetRole(row.GetString("role"));
                if(role==null) { error=Invalid("Unknown ritual role id; plan first to see candidates."); return null; }
                if(!new Refs(map).TryPawn(row["pawn"],out var pawn,out var why)) { error=NotFound(why); return null; }
                if(!seenPawns.Add(pawn.thingIDNumber)) { error=Invalid("A pawn may appear only once in explicit ritual roles."); return null; }
                if(seenRoles.Add(role.id)) foreach(var old in assignments.AssignedPawns(role).ToList()) assignments.RemoveParticipant(old);
                if(!assignments.AllCandidatePawns.Contains(pawn) || !filter(pawn,!(role is RitualRoleForced),role.allowOtherIdeos) || !assignments.TryAssign(pawn,role,out var _))
                { error=ToolResult.Fail("blocked",assignments.PawnNotAssignableReason(pawn,role) ?? "Native role assignment rejected this pawn."); return null; }
            }
            if(args["spectators"]?.IsArray==true)
            {
                foreach(var old in assignments.SpectatorsForReading.ToList()) assignments.RemoveParticipant(old);
                foreach(var id in args["spectators"].Arr)
                {
                    if(!new Refs(map).TryPawn(id,out var pawn,out var why)) { error=NotFound(why); return null; }
                    if(assignments.RoleForPawn(pawn)!=null || !assignments.AllCandidatePawns.Contains(pawn) || !filter(pawn,true,false) || !assignments.TryAssignSpectate(pawn))
                    { error=ToolResult.Fail("blocked","Native spectator assignment rejected " + pawn.LabelShort + "."); return null; }
                }
            }
            blockers.AddRange(native.Issues());
            var data=Brief(ritual).Set("target",target.HasThing ? target.Thing.thingIDNumber.ToString() : target.Cell.ToString())
                .Set("map_id",map.uniqueID).Set("status",blockers.Count==0 ? "available" : "blocked");
            data["blockers"]=JsonValue.ArrayOf(blockers.Distinct()); data["quality"]=native.Quality();
            var roles=JsonValue.NewArray();
            foreach(var role in assignments.AllRolesForReading)
            {
                var row=JsonValue.NewObject().Set("id",role.id).Set("label",role.Label.ToString()).Set("required",role.required).Set("max",role.maxCount);
                row["assigned"]=JsonValue.ArrayOf(assignments.AssignedPawns(role).Select(p => p.thingIDNumber.ToString()));
                var candidates=JsonValue.NewArray(); foreach(var pawn in assignments.AllCandidatePawns)
                { var why=assignments.PawnNotAssignableReason(pawn,role); candidates.Add(JsonValue.NewObject().Set("pawn",pawn.thingIDNumber).Set("name",pawn.LabelShort).Set("eligible",why==null && role.AppliesToPawn(pawn,out var _,target,null,assignments,ritual)).Set("reason",why ?? "")); }
                row["candidates"]=candidates; roles.Add(row);
            }
            data["roles"]=roles; data["spectators"]=JsonValue.ArrayOf(assignments.SpectatorsForReading.Select(p => p.thingIDNumber.ToString()));
            var consequences=JsonValue.NewArray(); consequences.Add(JsonValue.Of(ritual.Description));
            if(ritual.outcomeEffect?.def.extraInfoLines!=null) foreach(var line in ritual.outcomeEffect.def.extraInfoLines) consequences.Add(JsonValue.Of(line));
            if(ritual.outcomeEffect?.def.extraPredictedOutcomeDescriptions!=null) foreach(var line in ritual.outcomeEffect.def.extraPredictedOutcomeDescriptions) consequences.Add(JsonValue.Of(line.Formatted(ritual.shortDescOverride ?? ritual.def.label).ToString()));
            if(ritual.attachableOutcomeEffect!=null) consequences.Add(JsonValue.Of(ritual.attachableOutcomeEffect.DescriptionForRitualValidated(ritual,map)));
            consequences.Add(JsonValue.Of(native.ExtraExplanationLabel.ToString())); consequences.Add(JsonValue.Of(native.SleepingWarning));
            data["consequences"]=consequences;
            data.Set("execution","Normal ritual Lord/jobs; participants stop their current work. Ritual success and outcome are not guaranteed.");
            return new RitualPlan { Ritual=ritual,Target=target,Obligation=obligation,Native=native,Blockers=blockers,Data=data };
        }
        static ToolResult Start(Map map,JsonValue args)
        {
            if(!plans.TryGetValue(args.GetString("plan_id",""),out var prior) || prior.Generation!=AgentTurnContext.GameGeneration || prior.MapId!=map.uniqueID || Find.TickManager.TicksGame-prior.Tick>2500)
                return ToolResult.Fail("stale_state","Ritual plan missing, expired or from another map/game. Plan again.");
            if(!args.GetBool("accept_warning")) return ToolResult.Fail("blocked","Read plan participants, quality and consequences, then set accept_warning=true.");
            var current=BuildPlan(map,prior.Args,out var error); if(error!=null) return error;
            if(current.Blockers.Count>0) return ToolResult.Fail("blocked",string.Join("; ",current.Blockers)).WithData(current.Data);
            if(Signature(current)!=prior.Signature) return ToolResult.Fail("stale_state","Participants, target or ritual obligation changed; plan and review again.").WithData(current.Data);
            if((current.Data["quality"]?.GetDouble("min") ?? 0)<prior.MinQuality-0.05) return ToolResult.Fail("stale_state","Predicted ritual quality dropped since the plan; plan and review again.").WithData(current.Data);
            plans.Remove(prior.Id);
            int before=Find.IdeoManager.GetActiveRituals(map).Count();
            current.Ritual.behavior.TryExecuteOn(current.Target,null,current.Ritual,current.Obligation,current.Native.Assignments,true);
            // The native start refuses silently (e.g. forced-role checks the plan could not run): no ritual, no change.
            if(Find.IdeoManager.GetActiveRituals(map).Count()<=before) return ToolResult.Fail("blocked","Native ritual start did not create a ritual; plan again and check roles and blockers.").WithData(current.Data);
            var result=ToolResult.Success("Native ritual started. Track participants and eventual outcome; do not claim completion yet.",current.Data).WithChange("Issued normal ritual start: " + current.Ritual.Label);
            result.Status="in_progress"; return result;
        }
#endif
    }
}
