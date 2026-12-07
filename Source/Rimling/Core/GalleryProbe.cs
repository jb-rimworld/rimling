#if RIMLING_PROBE && RW17
// Rimling gallery scenes (Workshop v3, 07.12.2026). TEST ONLY, compiled with -p:RimlingProbe=true, never in a release build.
// Builds a small colony in a fresh test game, scripts the chat (injected text, no model call: the turn launchers are patched out),
// runs real tools for the action lines and takes the Workshop screenshots and a frame sequence for the clip.
//   steps: gallery  = the still shots (RIMLING_PROBE_SHOTS/NN_name.png)
//          clip     = frame sequence (RIMLING_PROBE_SHOTS/clip/f_<ms>.png)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Rimling.Brain;
using Rimling.Core;
using Rimling.UI;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Probe
{
    public sealed partial class Driver
    {
        static bool fakeBusy;
        static string fakeBusyLabel = "";
        static bool galleryPatched;

        // ---- patches: no turn is ever launched, no hover, optional fake "busy" ----
        static bool BlockTurn() => false;
        static void BusyPost(ref bool __result) { if (fakeBusy) __result = true; }
        static void BusyLabelPost(ref string __result) { if (fakeBusy) __result = fakeBusyLabel; }
        static bool NoHover(ref bool __result) { __result = false; return false; }

        void PatchGallery()
        {
            if (galleryPatched) return;
            galleryPatched = true;
            var h = new Harmony("rimling.galleryprobe");
            var bs = typeof(BrainService);
            foreach (var n in new[] { "Launch", "StartChat", "StartWake" })
            {
                var m = AccessTools.Method(bs, n);
                if (m == null) { Note("gallery: BrainService." + n + " not found"); continue; }
                h.Patch(m, prefix: new HarmonyMethod(typeof(Driver), nameof(BlockTurn)));
            }
            h.Patch(AccessTools.PropertyGetter(bs, "Busy"), postfix: new HarmonyMethod(typeof(Driver), nameof(BusyPost)));
            h.Patch(AccessTools.PropertyGetter(bs, "BusyLabel"), postfix: new HarmonyMethod(typeof(Driver), nameof(BusyLabelPost)));
            var over = AccessTools.Method(typeof(Mouse), "IsOver", new[] { typeof(Rect) });
            if (over != null) h.Patch(over, prefix: new HarmonyMethod(typeof(Driver), nameof(NoHover)));
            else Note("gallery: Mouse.IsOver not found");
        }

        // ------------------------------------------------------------------------------------------------ the colony
        sealed class Scene
        {
            public Map map;
            public IntVec3 o;                    // origin (south-west corner of the building block)
            public List<Pawn> pawns = new List<Pawn>();
            public IntVec3 free1, free2, free3;  // cells for the three beds Rimling will place
            public IntVec3 center;
            public int meals = 24, silver = 480, steel = 120, wood = 400, herbal = 12;
        }
        Scene sc;

        static ThingDef D(string n) => DefDatabase<ThingDef>.GetNamedSilentFail(n);

        Thing Put(Map map, ThingDef def, IntVec3 c, Rot4 rot, bool player = true)
        {
            if (def == null) { Note("gallery: missing def"); return null; }
            ThingDef stuff = def.MadeFromStuff ? ThingDefOf.WoodLog : null;
            var t = ThingMaker.MakeThing(def, stuff);
            if (player && t.def.CanHaveFaction) t.SetFaction(Faction.OfPlayer);
            return GenSpawn.Spawn(t, c, map, rot, WipeMode.VanishOrMoveAside);
        }

        void Clear(Map map, CellRect r)
        {
            foreach (var c in r.Cells)
            {
                if (!c.InBounds(map)) continue;
                foreach (var t in c.GetThingList(map).ToList())
                    if (!(t is Pawn) && t.def.category != ThingCategory.Mote) t.Destroy();
                var terr = c.GetTerrain(map);
                if (terr.passability == Traversability.Impassable || terr.IsWater) { }
            }
        }

        bool AreaOk(Map map, CellRect r)
        {
            foreach (var c in r.Cells)
            {
                if (!c.InBounds(map)) return false;
                var t = c.GetTerrain(map);
                if (t.passability == Traversability.Impassable || t.IsWater || !t.affordances.Contains(TerrainAffordanceDefOf.Light)) return false;
                var roof = c.GetRoof(map);
                if (roof != null && roof.isNatural) return false;
                foreach (var th in c.GetThingList(map)) if (!(th is Pawn) && th.def.category != ThingCategory.Mote && !th.def.destroyable) return false;   // geysers and the like stay
            }
            return true;
        }

        // no stray letters (the mail icon and its tooltip) in the frame
        static void ClearLetters()
        {
            try { foreach (var l in Find.LetterStack.LettersListForReading.ToList()) Find.LetterStack.RemoveLetter(l); } catch { }
        }

        void BuildScene()
        {
            var map = Find.CurrentMap;
            var colonists = map.mapPawns.FreeColonistsSpawned.ToList();
            var cen = IntVec3.Zero;
            foreach (var p in colonists) cen += p.Position;
            cen = new IntVec3(cen.x / Math.Max(1, colonists.Count), 0, cen.z / Math.Max(1, colonists.Count));
            // find a free rectangle near the colonists
            IntVec3 best = IntVec3.Invalid;
            for (int ring = 0; ring < 40 && !best.IsValid; ring += 2)
                for (int dx = -ring; dx <= ring && !best.IsValid; dx += 2)
                    for (int dz = -ring; dz <= ring && !best.IsValid; dz += 2)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring) continue;
                        var o = new IntVec3(cen.x + dx - 19, 0, cen.z + dz - 8);
                        if (AreaOk(map, new CellRect(o.x - 1, o.z - 1, 42, 20))) best = o;
                    }
            if (!best.IsValid) { Note("gallery: no free area, using the colonists' position"); best = new IntVec3(cen.x - 19, 0, cen.z - 8); }
            var s = new Scene { map = map, o = best };
            sc = s;
            int ox = best.x, oz = best.z;
            IntVec3 P(int x, int z) => new IntVec3(ox + x, 0, oz + z);
            Clear(map, new CellRect(ox - 1, oz - 1, 42, 20));

            var wall = ThingDefOf.Wall; var door = ThingDefOf.Door;
            var floor = TerrainDef.Named("WoodPlankFloor");
            var soil = TerrainDefOf.Soil;
            var roofDef = RoofDefOf.RoofConstructed;
            // floors + roof for two blocks
            foreach (var blk in new[] { new CellRect(ox, oz, 25, 8), new CellRect(ox, oz + 9, 25, 8) })
                foreach (var c in blk.Cells)
                {
                    map.terrainGrid.SetTerrain(c, floor);
                    map.roofGrid.SetRoof(c, roofDef);
                }
            // walls: outer rectangles + dividers
            void Wall(int x, int z) { Put(map, wall, P(x, z), Rot4.North); }
            for (int x = 0; x <= 24; x++) { Wall(x, 0); Wall(x, 7); Wall(x, 9); Wall(x, 16); }
            for (int z = 0; z <= 7; z++) { Wall(0, z); Wall(24, z); Wall(8, z); Wall(16, z); }
            for (int z = 9; z <= 16; z++) { Wall(0, z); Wall(24, z); Wall(12, z); }
            // doors (replace walls)
            foreach (var d in new[] { P(4, 7), P(12, 7), P(20, 7), P(6, 9), P(18, 9) }) Put(map, door, d, Rot4.North);
            // corridor between the blocks is open on both ends (row z=8): leave floor, roof off
            foreach (var c in new CellRect(ox, oz + 8, 25, 1).Cells) { map.terrainGrid.SetTerrain(c, floor); map.roofGrid.SetRoof(c, null); }

            var bed = ThingDefOf.Bed;
            Put(map, bed, P(2, 2), Rot4.North); Put(map, bed, P(6, 2), Rot4.North);     // room 1: two beds
            Put(map, bed, P(11, 2), Rot4.North);                                         // room 2: one bed
            Put(map, D("TorchLamp"), P(1, 6), Rot4.North); Put(map, D("TorchLamp"), P(9, 6), Rot4.North);
            Put(map, D("TorchLamp"), P(23, 6), Rot4.North);
            // dormitory (room 3): empty, beds are placed there by Rimling
            s.free1 = P(18, 2); s.free2 = P(20, 2); s.free3 = P(22, 2);
            // kitchen
            Put(map, D("FueledStove") ?? D("ElectricStove"), P(2, 14), Rot4.South);
            Put(map, D("Table2x2c") ?? D("TableShort"), P(6, 12), Rot4.North);
            Put(map, D("DiningChair"), P(5, 12), Rot4.East); Put(map, D("DiningChair"), P(8, 12), Rot4.West);
            Put(map, D("DiningChair"), P(6, 14), Rot4.South); Put(map, D("DiningChair"), P(7, 11), Rot4.North);
            Put(map, D("TorchLamp"), P(10, 15), Rot4.North); Put(map, D("TorchLamp"), P(1, 11), Rot4.North);
            // research room
            Put(map, D("SimpleResearchBench"), P(18, 14), Rot4.North);
            Put(map, D("Stool"), P(18, 13), Rot4.North);
            Put(map, D("TorchLamp"), P(14, 15), Rot4.North); Put(map, D("TorchLamp"), P(22, 11), Rot4.North);

            // stockpile (east of block 1) with stock
            var sp = new Zone_Stockpile(StorageSettingsPreset.DefaultStockpile, map.zoneManager);
            map.zoneManager.RegisterZone(sp);
            foreach (var c in new CellRect(ox + 27, oz + 1, 6, 4).Cells) { sp.AddCell(c); map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil); }
            void Stock(ThingDef def, int n, IntVec3 at)
            {
                if (def == null) return;
                var t = ThingMaker.MakeThing(def); t.stackCount = Math.Min(n, def.stackLimit);
                GenPlace.TryPlaceThing(t, at, map, ThingPlaceMode.Near);
                int left = n - t.stackCount;
                while (left > 0) { var t2 = ThingMaker.MakeThing(def); t2.stackCount = Math.Min(left, def.stackLimit); GenPlace.TryPlaceThing(t2, at, map, ThingPlaceMode.Near); left -= t2.stackCount; }
            }
            Stock(ThingDefOf.MealSurvivalPack, s.meals, P(27, 1)); Stock(ThingDefOf.Silver, s.silver, P(28, 1));
            Stock(ThingDefOf.Steel, s.steel, P(29, 1)); Stock(ThingDefOf.WoodLog, s.wood, P(30, 1));
            Stock(ThingDefOf.MedicineHerbal, s.herbal, P(31, 1));
            // rice field (east of block 2)
            var gz = new Zone_Growing(map.zoneManager);
            map.zoneManager.RegisterZone(gz);
            gz.SetPlantDefToGrow(D("Plant_Rice"));
            foreach (var c in new CellRect(ox + 27, oz + 8, 11, 8).Cells)
            {
                map.terrainGrid.SetTerrain(c, TerrainDefOf.Soil);
                gz.AddCell(c);
                var pl = (Plant)ThingMaker.MakeThing(D("Plant_Rice"));
                pl.Growth = 0.55f;
                GenSpawn.Spawn(pl, c, map);
            }
            // home area
            foreach (var c in new CellRect(ox - 3, oz - 3, 46, 23).Cells) if (c.InBounds(map)) map.areaManager.Home[c] = true;

            // colonists: plausible names, stand in rooms
            string[] nicks = { "Mara", "Jonas", "Ilse", "Bram", "Tess", "Odo" };
            string[] last = { "Quill", "Hartmann", "Voss", "Pell", "Marsh", "Weaver" };
            while (colonists.Count < 6)
            {
                var np = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                GenSpawn.Spawn(np, P(5, 8), map);
                colonists.Add(np);
            }
            var spots = new[] { P(4, 4), P(15, 12), P(30, 12), P(10, 8), P(26, 3), P(7, 13) };
            for (int i = 0; i < colonists.Count && i < 6; i++)
            {
                var p = colonists[i];
                p.Name = new NameTriple(nicks[i], nicks[i], last[i]);
                p.DeSpawn();
                GenSpawn.Spawn(p, spots[i], map);
                s.pawns.Add(p);
            }
            try { Find.ColonistBar.MarkColonistsDirty(); } catch { }
            try { var cur = Find.ResearchManager.GetProject(); if (cur != null) Find.ResearchManager.StopProject(cur); } catch (Exception e) { Note("stop project: " + e.Message); }
            // the old drop-pod wreckage lies somewhere else; keep it. camera:
            s.center = P(19, 8);
        }

        void Camera(IntVec3 c, float size)
        {
            try
            {
                var cd = Find.CameraDriver;
                cd.JumpToCurrentMapLoc(c);
                var f = typeof(CameraDriver).GetField("rootSize", BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) f.SetValue(cd, size);
                var d = typeof(CameraDriver).GetField("desiredSize", BindingFlags.NonPublic | BindingFlags.Instance);
                if (d != null) d.SetValue(cd, size);
                var sz = typeof(CameraDriver).GetField("desiredSizeTarget", BindingFlags.NonPublic | BindingFlags.Instance);
                if (sz != null) sz.SetValue(cd, size);
            }
            catch (Exception e) { Note("camera: " + e.Message); }
        }

        void GalleryConfig()
        {
            PatchGallery();
            var s = S;
            s.firstRunDone = true; s.wizardDismissed = true;
            s.billingPath = BillingPath.Cli; s.cliKind = CliKind.ClaudeCode;
            s.SetCliModel(CliKind.ClaudeCode, "sonnet"); s.SetCliEffort(CliKind.ClaudeCode, "high");
            s.mode = CompanionMode.OnDemand; s.approvalMode = ApprovalMode.Auto;
            s.voiceOutput = VoiceOutput.Off;
            s.researchAutoPick = false;
            s.homeX = 0.955f; s.homeY = 0.50f;   // settles right of the chat window, well above the caption strip
            s.personality = RimlingSettings.DefaultPersonality;
            // the subscription program counts as found and signed in: nothing is spawned, nothing is asked
            CliHealth.Set(new CliStatus { Kind = CliKind.ClaudeCode, Found = true, LoggedIn = true, Path = "claude", Version = "", Message = "Ready" });
        }

        // ---- chat helpers ----
        BrainService Brn => (BrainService)RimlingServices.Brain;
        void Say(string role, string text, string detail = null, int logId = -1)
            => Brn.Store.AddEntry(new ChatEntry { Role = role, Text = text, Detail = detail, ActionLogId = logId });
        Window_RimlingChat ChatWin => Find.WindowStack.WindowOfType<Window_RimlingChat>();

        // put the creature on a spot (fractions of the screen) with a poof, instead of waiting for it to wander there
        void Place(float fx, float fy)
        {
            var c = Rimling.Creature.CreatureController.Instance; if (c == null) return;
            c.Motion.PoofTo(new Vector2(fx * Verse.UI.screenWidth, fy * Verse.UI.screenHeight), Rimling.Creature.MotionState.Idle, Time.realtimeSinceStartup);
        }

        void ChatAt(float x, float y, float w, float h)
        {
            var cw = ChatWin; if (cw == null) return;
            cw.windowRect = new Rect(x, y, w, h);
        }

        void SetInput(string t)
        {
            var cw = ChatWin; if (cw == null) return;
            var f = typeof(Window_RimlingChat).GetField("input", BindingFlags.NonPublic | BindingFlags.Instance);
            f?.SetValue(cw, t);
        }

        void ShowTab(bool actions)
        {
            var cw = ChatWin; if (cw == null) return;
            var f = typeof(Window_RimlingChat).GetField("tab", BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null) f.SetValue(cw, Enum.ToObject(f.FieldType, actions ? 1 : 0));
        }

        string ColonyBrief() => "";

        // text of the dialogue (numbers come from the scene)
        string AnswerOne() =>
            "Beep. The short version:\n\n" +
            "- Beds: 3 beds for 6 colonists. Ilse, Bram and Odo sleep on the floor.\n" +
            "- Food: " + sc.meals + " packaged survival meals and a rice field at about 55 %. Enough for a few days, but the rice is not ready yet.\n" +
            "- Research: the bench is built, but nothing is being researched.\n" +
            "- Defence: no turrets and no cover. The raiders will like that.\n\n" +
            "The good news: there are " + sc.silver + " silver and " + sc.steel + " steel in stock.\n\n" +
            "Want me to start with the beds?";

        JsonValue BedItems()
        {
            var arr = JsonValue.NewArray();
            foreach (var c in new[] { sc.free1, sc.free2, sc.free3 })
                arr.Add(JsonValue.NewObject().Set("def", "Bed").Set("stuff", "WoodLog").Set("x", c.x).Set("z", c.z).Set("rot", "north"));
            return JsonValue.NewObject().Set("items", arr);
        }

        JsonValue ResearchArgs() => JsonValue.NewObject().Set("project", ResProj[0]).Set("queue", JsonValue.ArrayOf(ResProj.Skip(1).ToArray()));
        static string[] ResProj = { "Smithing", "Pemmican", "Hydroponics", "Batteries", "SolarPanels" };

        string DryPreview(string tool, JsonValue args)
        {
            try
            {
                var r = ToolRegistry.Invoke(tool, args, new ToolContext { Caller = ToolCaller.Brain, DryRun = true });
                Note("preview " + tool + " ok=" + r.Ok + ": " + (r.Text ?? "").Replace("\n", " | "));
                return r.Text;
            }
            catch (Exception e) { Note("preview " + tool + " threw " + e.Message); return tool; }
        }

        ToolResult RunTool(string tool, JsonValue args)
        {
            var r = ToolRegistry.Invoke(tool, args, new ToolContext { Caller = ToolCaller.Brain, Confirmed = true });
            Note("tool " + tool + " ok=" + r.Ok + " changed=" + r.Changed + " id=" + r.ActionLogId + ": " + (r.Text ?? "").Replace("\n", " | "));
            return r;
        }

        // ------------------------------------------------------------------------------------------------ stills
        IEnumerable<float> StepGallery()
        {
            Write("== gallery");
            GalleryConfig();
            Prefs.UIScale = 1.0f;
            foreach (var w in Frames(4)) yield return w;
            Note("screen " + Verse.UI.screenWidth + "x" + Verse.UI.screenHeight);
            BuildScene(); ClearLetters();
            Camera(sc.center + new IntVec3(-1, 0, 0), 14.5f);
            foreach (var w in Seconds(2f)) yield return w;
            // fresh log of research: print what is startable
            Note("startable: " + string.Join(", ", DefDatabase<ResearchProjectDef>.AllDefsListForReading.Where(r => r.CanStartNow).Select(r => r.defName + "=" + r.LabelCap).ToArray()));
            DryPreview("set_research", ResearchArgs());
            var gr = ToolRegistry.Invoke("get_research", JsonValue.NewObject().Set("limit", 12), new ToolContext { Caller = ToolCaller.Brain, InternalCall = true });
            Note("get_research: " + (gr.Text ?? "").Replace("\n", " | "));

            // ---- 03 colony with Rimling, chat closed ----
            foreach (var w in Seconds(1f)) yield return w;
            Place(0.93f, 0.55f);   // above the caption strip, beside the colony
            foreach (var w in Seconds(1.5f)) yield return w;
            try { RimlingServices.Creature.ShowBubble("Your cook still has no stove. Just saying.", 30f); } catch { }
            foreach (var w in Seconds(2f)) yield return w;
            Shot("09_colony"); foreach (var w in Frames(3)) yield return w;
            try { RimlingServices.Creature.ShowBubble("", 0.1f); } catch { }

            // ---- 01 chat ----
            RimlingServices.Chat.Open();
            foreach (var w in Seconds(1f)) yield return w;
            ChatAt(1240f, 70f, 480f, 700f);
            foreach (var w in Frames(3)) yield return w;
            Say("user", "Is the colony in good shape? Anything I should fix before the first raid?");
            Say("assistant", AnswerOne(), "Claude Code · sonnet");
            foreach (var w in Seconds(1f)) yield return w;
            Shot("03_chat"); foreach (var w in Frames(3)) yield return w;

            // ---- 02 approval card ----
            Say("user", "Yes, build the beds. And start research on Smithing, then queue a few more.");
            var calls = new List<PlannedCall>
            {
                new PlannedCall { Tool = "place_blueprints", Args = BedItems(), Preview = DryPreview("place_blueprints", BedItems()), Tier = ToolTier.Help },
                new PlannedCall { Tool = "set_research", Args = ResearchArgs(), Preview = DryPreview("set_research", ResearchArgs()), Tier = ToolTier.Help },
            };
            var plan = PlanBroker.Propose(calls, ToolCaller.Brain, "I'd like to make 2 changes:", p => { });
            Say("plan", BrainPresenter.PlanText(plan, "I'd like to make 2 changes:"));
            try { Brn.Presenter.PlanProposed(); } catch (Exception e) { Note("plan bubble: " + e.Message); }
            foreach (var w in Seconds(2f)) yield return w;
            Shot("04_plan_card"); foreach (var w in Frames(3)) yield return w;

            // ---- 05 done, with undo ----
            PlanBroker.Resolve(true);
            var r1 = RunTool("place_blueprints", BedItems());
            var r2 = RunTool("set_research", ResearchArgs());
            Say("action", string.Join("\n", r1.Changes ?? new List<string> { "Beds placed" }), "place_blueprints", r1.ActionLogId);
            Say("action", string.Join("\n", r2.Changes ?? new List<string> { "Research queued" }), "set_research", r2.ActionLogId);
            try { RimlingServices.Creature.ShowBubble("Beep. All done!", 8f); } catch { }
            Say("assistant", "Done. Three wooden beds are marked in the empty room on the right, and Mara and the others will build them as soon as the game runs. Smithing is researching now; Pemmican, Hydroponics, Battery and Solar panel are queued behind it.\n\nI left the turrets alone. That is a bigger decision, and it is yours.", "Claude Code · sonnet");
            foreach (var w in Seconds(2f)) yield return w;
            Shot("05_undo"); foreach (var w in Frames(3)) yield return w;
            ShowTab(true);
            foreach (var w in Seconds(1f)) yield return w;
            Shot("05b_what_rimling_did"); foreach (var w in Frames(3)) yield return w;
            ShowTab(false);
            RimlingServices.Chat.Close();
            foreach (var w in Seconds(1f)) yield return w;

            // ---- 06 research queue ----
            S.creatureVisible = false;   // the research window covers the screen: no half-hidden creature behind the caption strip
            Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Research, false);
            foreach (var w in Seconds(2f)) yield return w;
            var rw = Find.WindowStack.WindowOfType<MainTabWindow_Research>();
            if (rw != null) { var r = rw.windowRect; rw.windowRect = new Rect(r.x, 90f, r.width, Mathf.Min(r.height, 800f)); }
            foreach (var w in Seconds(1f)) yield return w;
            Shot("06_research"); foreach (var w in Frames(3)) yield return w;
            Find.MainTabsRoot.SetCurrentTab(MainButtonDefOf.Research, false);
            Find.MainTabsRoot.EscapeCurrentTab(false);
            S.creatureVisible = true; S.homeX = 0.955f; S.homeY = 0.50f;
            foreach (var w in Seconds(1f)) yield return w;

            // ---- 07 autopilot ----
            S.mode = CompanionMode.Autopilot;
            fakeBusy = true; fakeBusyLabel = "working on it";
            RimlingServices.Chat.Open();
            foreach (var w in Seconds(1.5f)) yield return w;
            ChatAt(1190f, 70f, 480f, 700f);   // a little left: the STOP chip needs room beside the creature
            S.homeX = 0.935f; S.homeY = 0.50f; Place(0.935f, 0.50f);
            foreach (var w in Seconds(1.5f)) yield return w;
            // two real priority changes, picked so that they really change something on this map's colonists
            var wtCook = DefDatabase<WorkTypeDef>.GetNamed("Cooking"); var wtRes = DefDatabase<WorkTypeDef>.GetNamed("Research");
            var cooks = Find.CurrentMap.mapPawns.FreeColonists.ToList();
            Pawn pCook = cooks.FirstOrDefault(p => !p.WorkTypeIsDisabled(wtCook) && p.workSettings.GetPriority(wtCook) != 1);
            Pawn pRes = cooks.FirstOrDefault(p => p != pCook && !p.WorkTypeIsDisabled(wtRes) && p.workSettings.GetPriority(wtRes) != 1);
            Note("autopilot pawns: cook=" + (pCook?.LabelShort ?? "-") + " research=" + (pRes?.LabelShort ?? "-"));
            var wa = JsonValue.NewArray();
            if (pCook != null) wa.Add(JsonValue.NewObject().Set("pawn", pCook.LabelShort).Set("work", "Cooking").Set("priority", 1));
            if (pRes != null) wa.Add(JsonValue.NewObject().Set("pawn", pRes.LabelShort).Set("work", "Research").Set("priority", 1));
            var r3 = RunTool("set_work_priorities", JsonValue.NewObject().Set("changes", wa));
            string chg = string.Join("\n", r3.Changes ?? new List<string>());
            Note("autopilot log id " + r3.ActionLogId);
            Say("action", "Autopilot: Beep, two small things this round. Nobody was on cooking and the stove stood idle, so " + (pCook?.LabelShort ?? "Mara") + " cooks now. " + (pRes?.LabelShort ?? "Jonas") + " takes over research at the bench.", chg, r3.ActionLogId);
            foreach (var w in Seconds(2f)) yield return w;
            Shot("07_autopilot"); foreach (var w in Frames(3)) yield return w;
            fakeBusy = false; S.mode = CompanionMode.OnDemand;
            S.homeX = 0.955f; S.homeY = 0.50f;
            RimlingServices.Chat.Close();
            foreach (var w in Seconds(1f)) yield return w;

            // ---- 08 settings, you stay in charge ----
            var dlg = OpenSettings();
            for (int i = 0; i < TabNames.Length; i++) if (TabNames[i] == "Behaviour") SelectTab(i);
            foreach (var w in Seconds(2f)) yield return w;
            try
            {
                var scrolls = (System.Collections.IDictionary)SettingsUiType.GetField("scrolls", AnyStatic).GetValue(null);
                foreach (System.Collections.DictionaryEntry kv in scrolls)
                    if (kv.Key.ToString() == "Behaviour") ((ScrollListing)kv.Value).Position = new Vector2(0f, 330f);
            }
            catch (Exception e) { Note("scroll: " + e.Message); }
            foreach (var w in Seconds(1f)) yield return w;
            Shot("08_settings"); foreach (var w in Frames(3)) yield return w;
            dlg.Close();
            SelectTab(0);
            Write("RESULT gallery done");
        }

        // ------------------------------------------------------------------------------------------------ clip
        string clipDir; int clipN; float clipStart; float clipLast = -1f; readonly List<string> clipLog = new List<string>();

        void ClipFrame()
        {
            ClearLetters();
            float now = Time.realtimeSinceStartup;
            int ms = (int)((now - clipStart) * 1000f);
            string name = "f_" + (clipN++).ToString("D5") + "_" + ms + ".png";
            try { ScreenCapture.CaptureScreenshot(Path.Combine(clipDir, name)); } catch (Exception e) { Note("clip frame: " + e.Message); }
            clipLog.Add(name);
        }

        IEnumerable<float> Rec(float seconds)
        {
            float end = Time.realtimeSinceStartup + seconds;
            while (Time.realtimeSinceStartup < end) { ClipFrame(); yield return 0.05f; }
        }

        IEnumerable<float> Type(string text, float seconds)
        {
            int n = text.Length;
            float t0 = Time.realtimeSinceStartup;
            int shown = 0;
            while (shown < n)
            {
                float k = (Time.realtimeSinceStartup - t0) / seconds;
                int want = Mathf.Clamp((int)(k * n) + 1, 1, n);
                if (want != shown) { shown = want; SetInput(text.Substring(0, shown)); }
                ClipFrame();
                yield return 0.05f;
            }
        }

        IEnumerable<float> StepClip()
        {
            Write("== clip");
            GalleryConfig();
            Prefs.UIScale = 1.0f;
            foreach (var w in Frames(4)) yield return w;
            BuildScene(); ClearLetters();
            Camera(sc.center + new IntVec3(-1, 0, 0), 14.5f);
            clipDir = Path.Combine(shotDir ?? Path.GetTempPath(), "clip");
            Directory.CreateDirectory(clipDir);
            foreach (var w in Seconds(2f)) yield return w;
            RimlingServices.Chat.Open();
            foreach (var w in Seconds(1f)) yield return w;
            ChatAt(1240f, 70f, 480f, 700f);
            foreach (var w in Frames(3)) yield return w;
            Say("user", "Is the colony in good shape? Anything I should fix before the first raid?");
            Say("assistant", AnswerOne(), "Claude Code · sonnet");
            foreach (var w in Seconds(1f)) yield return w;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Normal;
            ClearLetters();
            clipStart = Time.realtimeSinceStartup;
            foreach (var w in Rec(2.2f)) yield return w;
            const string q = "Yes, build the beds. And start research on Smithing, then queue a few more.";
            foreach (var w in Type(q, 3.0f)) yield return w;
            foreach (var w in Rec(0.5f)) yield return w;
            SetInput("");
            Say("user", q);
            fakeBusy = true; fakeBusyLabel = "thinking";
            foreach (var w in Rec(2.0f)) yield return w;
            fakeBusy = false;
            var calls = new List<PlannedCall>
            {
                new PlannedCall { Tool = "place_blueprints", Args = BedItems(), Preview = DryPreview("place_blueprints", BedItems()), Tier = ToolTier.Help },
                new PlannedCall { Tool = "set_research", Args = ResearchArgs(), Preview = DryPreview("set_research", ResearchArgs()), Tier = ToolTier.Help },
            };
            var plan = PlanBroker.Propose(calls, ToolCaller.Brain, "I'd like to make 2 changes:", p => { });
            Say("plan", BrainPresenter.PlanText(plan, "I'd like to make 2 changes:"));
            try { Brn.Presenter.PlanProposed(); } catch (Exception e) { Note("plan bubble: " + e.Message); }
            foreach (var w in Rec(3.5f)) yield return w;
            PlanBroker.Resolve(true);
            var r1 = RunTool("place_blueprints", BedItems());
            var r2 = RunTool("set_research", ResearchArgs());
            Say("action", string.Join("\n", r1.Changes ?? new List<string> { "Beds placed" }), "place_blueprints", r1.ActionLogId);
            Say("action", string.Join("\n", r2.Changes ?? new List<string> { "Research queued" }), "set_research", r2.ActionLogId);
            try { RimlingServices.Creature.ShowBubble("Beep. All done!", 8f); } catch { }
            foreach (var w in Rec(1.2f)) yield return w;
            Say("assistant", "Done. Three wooden beds are marked in the empty room on the right. Smithing is researching now; Pemmican, Hydroponics, Battery and Solar panel are queued behind it.", "Claude Code · sonnet");
            foreach (var w in Rec(4.0f)) yield return w;
            // the player takes the research back with one click
            var e2 = ActionLog.Get(r1.ActionLogId);
            if (e2 != null) { ActionLog.UndoEntry(e2.Id, out _); }
            foreach (var w in Rec(3.0f)) yield return w;
            Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            File.WriteAllLines(Path.Combine(clipDir, "frames.txt"), clipLog.ToArray());
            Write("RESULT clip done, " + clipN + " frames");
        }
    }
}
#endif
