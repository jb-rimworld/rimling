using System;
using System.Collections.Generic;
using Rimling.Core;
using RimWorld;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // ICreatureService implementation and per-frame glue: skin + size, UI occupancy -> free spots,
    // motion, mind, bubble, window management (both scenes) and the two windows' OnGUI callbacks.
    // Everything runs on the main thread; public service calls from other threads are marshalled.
    public sealed partial class CreatureController : ICreatureService
    {
        public static CreatureController Instance { get; private set; }

        public readonly CreatureMotion Motion;
        public readonly CreatureMind Mind;
        public readonly CreatureAnimator Anim = new CreatureAnimator();
        public readonly EmoteSet Emotes = new EmoteSet();
        public readonly SpeechBubble Bubble = new SpeechBubble();
        readonly SpotFinder spots = new SpotFinder();

        public SkinAssets Skin { get; private set; }
        string loadedSkin;
        public BodyMetrics Metrics;

        int spotsVersion = -1, spotsSw, spotsSh;
        bool spotsInGame;
        BodyMetrics spotsMetrics;
        FootprintExtent spotsFootprint;

        Window_RimlingCreature bodyWindow;
        Window_RimlingBubble bubbleWindow;
        WindowStack stack;
        bool sessionHidden, shown, hovered, chipVisible, pendingGiveUp, wasPlanPending, modalOverBody;
        string planHintShown;     // the hint text last put into the bubble (avoids re-sanitizing it every frame)
        LoadedLanguage assetsLang;  // language the cached skin/emote textures were loaded under
        float lastUpdate = -1f;
        public Rect BodyWindowRect = new Rect(0f, 0f, 1f, 1f);
        public Rect BubbleWindowRect = new Rect(0f, 0f, 1f, 1f);
        public Rect ChipRect;
        public Rect BodyRectNow;

        Vector2 chipSize = new Vector2(52f, 22f);
        bool chipMeasured;
        readonly Dictionary<string, float> sfxLast = new Dictionary<string, float>();

        // cached translations (refreshed when the language changes)
        LoadedLanguage textLang;
        string txtTooltip, txtStop, txtStopTip, txtPlanHint;

        public CreatureController()
        {
            Motion = new CreatureMotion(this);
            Mind = new CreatureMind(this);
            Instance = this;
        }

        static float Now => Time.realtimeSinceStartup;

        // ================= ICreatureService =================
        public bool Visible
        {
            get => shown && !modalOverBody;
            set
            {
                if (!RimlingMainThread.IsMainThread) { bool v = value; RimlingMainThread.Enqueue(() => Visible = v); return; }
                if (value)
                {
                    sessionHidden = false;
                    var s = RimlingMod.Settings;
                    if (s != null && !s.creatureVisible) { s.creatureVisible = true; RimlingMod.SaveSettings(); }
                }
                else sessionHidden = true;
            }
        }

        public Rect ScreenRect => BodyRectNow;

        // Hidden via the menu's "Hide until next start" (the setting creatureVisible stays on).
        // Setting Visible = true brings the creature back.
        public bool HiddenForSession => sessionHidden;

        public void React(CreatureMood mood, float seconds = 3f)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => React(mood, seconds)); return; }
            try { Mind.React(mood, seconds, Now); } catch (Exception e) { CreatureLog.Error("React", e); }
        }

        public void Emote(string emoteId, float seconds = 2.5f)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => Emote(emoteId, seconds)); return; }
            try { if (Emotes.Add(emoteId, seconds, Now)) Sfx("pop"); } catch (Exception e) { CreatureLog.Error("Emote", e); }
        }

        public void ShowBubble(string text, float seconds = -1f)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => ShowBubble(text, seconds)); return; }
            try
            {
                float now = Now;
                if (Mind.Sleeping) Mind.WakeUp(now, false);
                Bubble.Show(text, seconds, now);
                Mind.LastInteraction = now;
            }
            catch (Exception e) { CreatureLog.Error("ShowBubble", e); }
        }

        public void SetActivity(CreatureActivity activity)
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(() => SetActivity(activity)); return; }
            try
            {
                float now = Now;
                var before = Mind.ExplicitActivity;
                Mind.ExplicitActivity = activity;
                if (activity == CreatureActivity.Sleeping) Mind.FallAsleep(now, true);
                else if (before == CreatureActivity.Sleeping && Mind.Sleeping) Mind.WakeUp(now, true);
            }
            catch (Exception e) { CreatureLog.Error("SetActivity", e); }
        }

        public void WakeUp()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(WakeUp); return; }
            try
            {
                if (Mind.ExplicitActivity == CreatureActivity.Sleeping) Mind.ExplicitActivity = CreatureActivity.Idle;
                Mind.WakeUp(Now, true);
            }
            catch (Exception e) { CreatureLog.Error("WakeUp", e); }
        }

        public void ReloadSkin()
        {
            if (!RimlingMainThread.IsMainThread) { RimlingMainThread.Enqueue(ReloadSkin); return; }
            if (Skin?.Def != null) SkinAssets.Invalidate(Skin.Def.defName);
            Skin = null;
            loadedSkin = null;
            chipMeasured = false;
        }

        // ================= per frame (RimlingRuntime.OnUpdate) =================
        public void Update()
        {
            float now = Now;
            if (lastUpdate < 0f) Mind.LastInteraction = now;      // boredom counts from startup, not from 0
            float dt = lastUpdate < 0f ? 0f : Mathf.Clamp(now - lastUpdate, 0f, 0.1f);
            lastUpdate = now;
            var s = RimlingMod.Settings;
            if (s == null) return;

            DropCachesAfterReload();
            SyncSkin(s);
            int sw = Verse.UI.screenWidth, sh = Verse.UI.screenHeight;
            bool ready = Skin != null && Skin.Valid && sw >= 200 && sh >= 200;
            if (ready) UpdateMetrics(s);

            Mind.Tick(now);
            Emotes.Tick(now);
            Bubble.Tick(now);
            UpdatePlanIndicator(now);

            bool show = ready && ShouldShow(s);
            if (show)
            {
                UiOccupancy.Compute();
                bool inGame = IsInGame();
                var footprint = CurrentFootprint();
                bool resized = sw != spotsSw || sh != spotsSh || !Metrics.SameAs(spotsMetrics);
                bool changed = resized || UiOccupancy.Version != spotsVersion || inGame != spotsInGame || !footprint.SameAs(spotsFootprint);
                if (changed)
                {
                    spots.Rebuild(Metrics, footprint, sw, sh, inGame);
                    spotsVersion = UiOccupancy.Version; spotsMetrics = Metrics; spotsSw = sw; spotsSh = sh; spotsInGame = inGame;
                    spotsFootprint = footprint;
                    if (resized) Motion.OnScreenResized(spots);
                }
                Motion.Tick(now, dt, spots, changed, sw, sh);
                UpdateHover();
                ComputeRects(sw, sh);
            }
            else
            {
                Motion.CancelPress();
                hovered = false;
            }
            shown = show;
            SyncWindows(show, now);
        }

        // A language switch (Options) reloads every def and destroys every texture the mods loaded
        // (PlayDataLoader.ClearAllPlayData -> ModContentHolder.ClearDestroy). The cached skin and emote textures
        // would then be dead and the creature would stay invisible for the rest of the session, so all of them
        // are dropped once the reload has finished. A destroyed skin texture is caught the same way.
        void DropCachesAfterReload()
        {
            if (LongEventHandler.AnyEventNowOrWaiting) return;   // defs and textures may be reloading right now
            var lang = LanguageDatabase.activeLanguage;
            bool reload = false;
            if (lang != null && !ReferenceEquals(lang, assetsLang))
            {
                reload = assetsLang != null;   // the first language seen is the one the caches were built with
                assetsLang = lang;
            }
            if (!reload && Skin != null && Skin.Destroyed) reload = true;
            if (!reload) return;
            SkinAssets.ClearAll();
            CreatureTextures.DropLoadedTextures();
            Emotes.Clear();
            Skin = null;
            loadedSkin = null;
            chipMeasured = false;
            Bubble.Remeasure();
            CreatureLog.Debug("defs reloaded: creature textures loaded again");
        }

        void SyncSkin(RimlingSettings s)
        {
            if (Skin != null && loadedSkin == s.skin) return;
            if (Skin == null && loadedSkin != null && loadedSkin == s.skin) return;   // known missing
            loadedSkin = s.skin;
            var def = DefDatabase<CompanionSkinDef>.GetNamedSilentFail(s.skin ?? "");
            if (def == null)
            {
                var all = DefDatabase<CompanionSkinDef>.AllDefsListForReading;
                def = all.Count > 0 ? all[0] : null;
                if (def != null) CreatureLog.Warn("skin-missing-" + s.skin, "creature '" + s.skin + "' not found, using " + def.defName + ".");
            }
            Skin = def != null ? SkinAssets.Get(def) : null;
            if (Skin == null) CreatureLog.Warn("no-skins", "no CompanionSkinDef available; the creature stays hidden.");
            chipMeasured = false;
        }

        void UpdateMetrics(RimlingSettings s)
        {
            float scale = Skin.Def != null ? Skin.Def.scale : 1f;
            Metrics = new BodyMetrics
            {
                // Size grows with the screen (high-res/Retina at UI scale 1 would otherwise make it tiny).
                S = Mathf.Clamp(s.creatureSize * (scale > 0.05f ? scale : 1f) * Mathf.Clamp(Verse.UI.screenHeight / 1080f, 1f, 2.2f), 40f, 420f),
                BodyN = Skin.BodyN,
                FootN = Skin.FootN
            };
        }

        static bool IsInGame()
        {
            try { return Current.ProgramState == ProgramState.Playing && Find.UIRoot is UIRoot_Play; }
            catch { return false; }
        }

        bool ShouldShow(RimlingSettings s)
        {
            if (!s.creatureVisible || sessionHidden) return false;
            try
            {
                var root = Find.UIRoot;
                if (root == null || root.windows == null) return false;
                var ps = Current.ProgramState;
                if (ps == ProgramState.MapInitializing) return false;
                if (ps == ProgramState.Entry && !s.showInMainMenu) return false;
                if (LongEventHandler.AnyEventNowOrWaiting) return false;
                if (root.screenshotMode != null && root.screenshotMode.Active) return false;
                return true;
            }
            catch { return false; }
        }

        void UpdatePlanIndicator(float now)
        {
            bool pending = Mind.PlanPending;
            if (pending)
            {
                if (!wasPlanPending)
                {
                    if (Mind.Sleeping) Mind.WakeUp(now, true);
                    Anim.TriggerJump(now, 0.4f, 0.3f);
                    Sfx("pop");
                }
                // the hint points to the chat; while the chat is open the plan card is already visible there
                if (Mind.ChatOpen) { if (Bubble.IsHint) Bubble.Dismiss(); }
                else
                {
                    string hint = Tr().planHint;
                    // only when it isn't showing yet (or its text changed with the language): Show sanitizes the text
                    if (!Bubble.Active || (Bubble.IsHint && !ReferenceEquals(hint, planHintShown)))
                    {
                        Bubble.Show(hint, -1f, now, true);
                        planHintShown = hint;
                    }
                }
            }
            else if (Bubble.IsHint) Bubble.Dismiss();
            wasPlanPending = pending;
        }

        void UpdateHover()
        {
            hovered = false;
            if (Motion.Dragging || Motion.MouseSpeed > 400f || bodyWindow == null) return;
            if (!RectUtil.Expanded(BodyRectNow, 6f).Contains(Motion.Mouse)) return;
            try { hovered = Find.WindowStack?.GetWindowAt(Motion.Mouse) == bodyWindow; } catch { hovered = false; }
        }

        // Live window rect: everything drawn this frame. At rest it always lies inside the footprint the
        // spot search reserved (CreatureFootprint.Extent), because both are built from the same geometry.
        void ComputeRects(int sw, int sh)
        {
            float S = Metrics.S;
            bool hasPose = Anim.HasPose;
            Vector2 animOff = hasPose ? Anim.Pose.Offset : Vector2.zero;
            float scaleX = hasPose ? Anim.Pose.ScaleX : 1f, scaleY = hasPose ? Anim.Pose.ScaleY : 1f;
            float scaleMax = Mathf.Max(1f, Mathf.Max(scaleX, scaleY));
            Vector2 posed = Motion.Feet + new Vector2(0f, -Motion.Air) + animOff;
            Rect body = Metrics.BodyAt(posed);
            BodyRectNow = body;

            // body + margin for breathing/squash/tilt/glow; only a small margin below the feet so the
            // window never reaches over the main-buttons bar the creature stands on
            float margin = CreatureFootprint.PoseMargin(S, scaleMax);
            Rect win = Rect.MinMaxRect(body.xMin - margin, body.yMin - margin, body.xMax + margin,
                                       body.yMax + CreatureFootprint.BelowMargin(S, scaleMax));
            // ground shadow
            win = RectUtil.Union(win, CreatureFootprint.ShadowRect(Metrics, new Vector2(Motion.Feet.x + animOff.x, Motion.Feet.y), 1f));
            // listening ring (largest pulse)
            if (Mind.Listening) win = RectUtil.Union(win, CreatureFootprint.RingRect(Metrics, Motion.Feet, 1f));
            // emotes and looping indicators above the head
            float headTop = body.yMin;
            bool loops = Mind.Sleeping || Mind.Thinking || Mind.Working || Mind.PlanPending;
            if (loops || Emotes.Any)
            {
                Rect area = CreatureFootprint.EmoteArea(Metrics, EmoteAnchorN, posed, scaleX, scaleY, Emotes.Count,
                                                        Mind.Thinking || Mind.Working || Mind.PlanPending, Mind.Sleeping);
                win = RectUtil.Union(win, area);
                headTop = Mathf.Min(headTop, area.yMin);
            }
            // autopilot STOP chip beside the body
            chipVisible = Mind.AutopilotChip;
            if (chipVisible)
            {
                ChipRect = CreatureFootprint.ChipRect(body, chipSize, sw);
                win = RectUtil.Union(win, ChipRect);
            }
            BodyWindowRect = win;

            Bubble.Layout(body, headTop, sw, sh);
            BubbleWindowRect = Bubble.Visible ? Bubble.WindowRect : new Rect(0f, 0f, 1f, 1f);
        }

        Vector2 EmoteAnchorN => Skin?.Def != null ? Skin.Def.emoteAnchor : new Vector2(0.5f, 0.12f);

        // Worst-case resting window extent reserved by the spot search (STOP chip only while shown).
        FootprintExtent CurrentFootprint()
        {
            bool floats = Skin?.Def != null && Skin.Def.floats;
            return CreatureFootprint.Extent(Metrics, EmoteAnchorN, floats, Mind.AutopilotChip ? chipSize : Vector2.zero);
        }

        void SyncWindows(bool show, float now)
        {
            WindowStack ws = null;
            try { ws = Find.WindowStack; } catch { ws = null; }
            if (!ReferenceEquals(ws, stack))
            {
                // new scene (main menu <-> game): the old stack and our windows are gone
                stack = ws;
                bodyWindow = null;
                bubbleWindow = null;
                if (ws != null && show && Motion.Placed) OnAppeared();
            }
            if (ws == null) return;
            try
            {
                // Our windows sit on the Super layer, above dialogs and right-click menus. A modal dialog under
                // the creature would lose its clicks to it, so the creature steps back while one overlaps it
                // (a slightly larger rect before it comes back, so breathing at the edge doesn't flicker).
                if (show && !Motion.Dragging)
                    modalOverBody = ModalOverlaps(ws, modalOverBody ? RectUtil.Expanded(BodyWindowRect, 12f) : BodyWindowRect);
                else modalOverBody = false;
                bool wantBody = show && !modalOverBody;
                bool menuOpen = ws.FloatMenu != null;

                bool bodyOpen = bodyWindow != null && ws.IsOpen(bodyWindow);
                if (wantBody && !bodyOpen)
                {
                    // Adding puts the window above everything open on its layer: wait until an open
                    // right-click menu is gone, so the creature never lands on top of it.
                    if (!menuOpen)
                    {
                        bodyWindow = new Window_RimlingCreature(this);
                        ws.Add(bodyWindow);
                    }
                }
                else if (!wantBody && bodyOpen) ws.TryRemove(bodyWindow, false);

                // No bubble over an open right-click menu or a modal dialog: it would take their clicks.
                bool wantBubble = wantBody && Bubble.Visible && !menuOpen && !ModalOverlaps(ws, BubbleWindowRect);
                bool bubbleOpen = bubbleWindow != null && ws.IsOpen(bubbleWindow);
                if (wantBubble && !bubbleOpen)
                {
                    bubbleWindow = new Window_RimlingBubble(this);
                    ws.Add(bubbleWindow);
                }
                else if (!wantBubble && bubbleOpen) ws.TryRemove(bubbleWindow, false);

                if (bodyWindow != null) bodyWindow.windowRect = BodyWindowRect;
                if (bubbleWindow != null) bubbleWindow.windowRect = BubbleWindowRect;
            }
            catch (Exception e) { CreatureLog.Error("window sync", e); }
        }

        // A window that absorbs input around itself (a modal dialog) overlaps r.
        static bool ModalOverlaps(WindowStack ws, Rect r)
        {
            if (r.width <= 1f || r.height <= 1f) return false;
            for (int i = 0; i < ws.Count; i++)
            {
                var w = ws[i];
                if (w == null || !w.absorbInputAroundWindow || w is Window_RimlingCreature || w is Window_RimlingBubble) continue;
                if (w.windowRect.Overlaps(r)) return true;
            }
            return false;
        }

        public void RemoveWindows()
        {
            try
            {
                var ws = Find.WindowStack;
                if (ws == null) return;
                if (bodyWindow != null) ws.TryRemove(bodyWindow, false);
                if (bubbleWindow != null) ws.TryRemove(bubbleWindow, false);
            }
            catch { }
            bodyWindow = null;
            bubbleWindow = null;
        }

        // ================= OnGUI =================
        public void OnBodyWindowGUI(Rect win)
        {
            if (Skin == null || !Skin.Valid) return;
            float now = Now;
            var ev = Event.current;
            Vector2 origin = win.position;
            Bubble.MeasureIfNeeded();
            MeasureChip();

            if (ev.type == EventType.Repaint)
            {
                var inp = BuildAnimInput(now);
                Anim.Advance(now, ref inp);
                var pose = Anim.Pose;
                CreatureRenderer.DrawCreature(origin, pose, Motion.Feet, Skin, Metrics, Mind.Listening, now);
                float E = CreatureRenderer.EmoteSize(Metrics);
                Vector2 anchor = CreatureRenderer.EmoteAnchor(pose, Skin, Metrics, origin);
                bool gear = Mind.Thinking || Mind.Working;
                CreatureRenderer.DrawIndicators(anchor, E, now, pose.Alpha, Metrics, Mind.Sleeping, gear, Mind.Working, Mind.PlanPending);
                Emotes.Draw(anchor, E, now, pose.Alpha, gear || Mind.PlanPending ? E : 0f);
                if (chipVisible)
                {
                    Rect chip = new Rect(ChipRect.x - origin.x, ChipRect.y - origin.y, ChipRect.width, ChipRect.height);
                    CreatureRenderer.DrawChip(chip, Tr().stop, Mouse.IsOver(chip), pose.Alpha);
                }
            }

            if (ev.type == EventType.MouseDown)
            {
                Vector2 abs = ev.mousePosition + origin;
                if (ev.button == 0 && chipVisible && ChipRect.Contains(abs)) StopAutopilot();
                else if (ev.button == 0) Motion.BeginPress(abs);
                else if (ev.button == 1) CreatureMenu.Open(this);
                ev.Use();
            }

            if (!Motion.Dragging)
            {
                var t = Tr();
                Rect bodyLocal = new Rect(BodyRectNow.x - origin.x, BodyRectNow.y - origin.y, BodyRectNow.width, BodyRectNow.height);
                TooltipHandler.TipRegion(bodyLocal, t.tooltip);
                if (chipVisible) TooltipHandler.TipRegion(new Rect(ChipRect.x - origin.x, ChipRect.y - origin.y, ChipRect.width, ChipRect.height), t.stopTip);
            }
        }

        public void OnBubbleWindowGUI(Rect win)
        {
            var ev = Event.current;
            if (ev.type == EventType.Repaint)
            {
                Color tint = Skin?.Def != null ? Skin.Def.bubbleTint : new Color(0.12f, 0.12f, 0.14f, 0.92f);
                Bubble.Draw(win.position, Now, tint);
            }
            if (ev.type == EventType.MouseDown)
            {
                if (ev.button == 0) OnBubbleClicked();
                else Bubble.Dismiss();
                ev.Use();
            }
        }

        AnimInput BuildAnimInput(float now)
        {
            var def = Skin.Def;
            bool shake = Mind.ShakeNow(now, out float amp);
            return new AnimInput
            {
                Feet = Motion.Feet + new Vector2(0f, -Motion.Air),
                Air = Motion.Air,
                S = Metrics.S,
                Moving = Motion.State == MotionState.Walking,
                Hopping = Motion.State == MotionState.Hopping,
                WalkDistance = Motion.WalkDistance,
                Facing = Motion.Facing,
                Floats = def != null && def.floats,
                HopHeight = def != null ? def.hopHeight : 6f,
                GlowTalk = def != null && def.talkStyle == "glow",
                Sleeping = Mind.Sleeping,
                Dragged = Motion.Dragging,
                Docked = Motion.Docked,
                Shake = shake,
                ShakeAmp = amp,
                Droop = Mind.Droop(now),
                TiltTarget = Mind.TiltTarget(now, hovered, Motion.Mouse, BodyRectNow),
                Talking = Mind.Talking(now),
                TalkLevel = Mind.SpeakingLevel,
                Alpha = Motion.Alpha,
                ScaleMul = Motion.ScaleMul
            };
        }

        void MeasureChip()
        {
            if (chipMeasured) return;
            chipMeasured = true;
            var oldFont = Text.Font;
            Text.Font = GameFont.Tiny;
            Vector2 sz = Text.CalcSize(Tr().stop);
            Text.Font = oldFont;
            chipSize = new Vector2(Mathf.Max(46f, sz.x + 18f), Mathf.Max(20f, sz.y + 6f));
        }
    }
}
