using System;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Creature look and manners. Shared by wizard step 5 (skin choice) and the settings tab "Creature".
    public static class CreatureSection
    {
        public static void DrawSkins(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Creature.SkinTitle"));
            var list = SkinUtil.Choices;
            // Tiles wrap into rows (at most 4 per row, at least ~110 px wide) so more skins never get squeezed.
            float gap = 10f;
            int perRow = Mathf.Clamp(Mathf.FloorToInt((l.ColumnWidth + gap) / (110f + gap)), 1, 4);
            perRow = Mathf.Min(perRow, Mathf.Max(1, list.Count));
            float w = (l.ColumnWidth - gap * (perRow - 1)) / perRow;
            float h = Mathf.Min(170f, w + 28f);
            int rows = Mathf.Max(1, (list.Count + perRow - 1) / perRow);
            var area = l.GetRect(rows * h + (rows - 1) * gap);
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                int col = i % perRow, rowIdx = i / perRow;
                var r = new Rect(area.x + col * (w + gap), area.y + rowIdx * (h + gap), w, h);
                bool sel = c.DefName == s.skin;
                Widgets.DrawOptionBackground(r, sel);
                var tex = SkinUtil.Texture(c);
                var pic = new Rect(r.x + 6f, r.y + 6f, r.width - 12f, r.height - 36f);
                if (tex != null) GUI.DrawTexture(pic, tex, ScaleMode.ScaleToFit);
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(new Rect(r.x, r.yMax - 28f, r.width, 24f), c.Label);
                Text.Anchor = TextAnchor.UpperLeft;
                if (!string.IsNullOrEmpty(c.Personality)) TooltipHandler.TipRegion(r, c.Personality);
                if (Widgets.ButtonInvisible(r) && !sel)
                {
                    s.skin = c.DefName;
                    SettingsApplier.MarkSave();
                    try
                    {
                        var cr = RimlingServices.Creature;
                        cr?.ReloadSkin();
                        cr?.React(CreatureMood.Happy, 2f);
                    }
                    catch (Exception e) { UiLog.Warn("reload skin", e); }
                }
            }
            l.Gap(6f);
        }

        // Settings only.
        public static void DrawManners(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.Creature.MannersTitle"));
            float size = l.SliderLabeled(T("Rimling.UI.Creature.Size", Mathf.RoundToInt(s.creatureSize)), s.creatureSize, 60f, 220f, 0.5f);
            size = Mathf.Round(size / 2f) * 2f;
            if (Math.Abs(size - s.creatureSize) > 0.5f) { s.creatureSize = size; SettingsApplier.MarkSave(); }
            float speed = l.SliderLabeled(T("Rimling.UI.Creature.Speed", Mathf.RoundToInt(s.walkSpeed * 100f)), s.walkSpeed, 0.3f, 2.5f, 0.5f);
            speed = Mathf.Round(speed * 20f) / 20f;
            if (Math.Abs(speed - s.walkSpeed) > 0.01f) { s.walkSpeed = speed; SettingsApplier.MarkSave(); }

            // "Hide until next start" (creature menu) only hides it for this session; the tick shows what the player
            // really sees, so ticking it again brings the creature back right away.
            bool shownNow = s.creatureVisible && !HiddenForSession(s);
            bool visible = shownNow;
            l.CheckboxLabeled(T("Rimling.UI.Creature.Visible"), ref visible, T("Rimling.UI.Creature.VisibleTip"));
            if (visible != shownNow)
            {
                s.creatureVisible = visible;
                SettingsApplier.MarkSave();
                try { if (RimlingServices.Creature != null) RimlingServices.Creature.Visible = visible; } catch (Exception e) { UiLog.Warn("creature visible", e); }
            }
            Toggle(l, T("Rimling.UI.Creature.MainMenu"), ref s.showInMainMenu, null);
            Toggle(l, T("Rimling.UI.Creature.Flee"), ref s.fleeFromMouse, T("Rimling.UI.Creature.FleeTip"));
            Toggle(l, T("Rimling.UI.Creature.Sleep"), ref s.sleepWhenBored, T("Rimling.UI.Creature.SleepTip"));
            Toggle(l, T("Rimling.UI.Creature.React"), ref s.reactToEvents, T("Rimling.UI.Creature.ReactTip"));

            var r = l.GetRect(30f);
            bool hasHome = s.homeX >= 0f && s.homeY >= 0f;
            if (Button(r.LeftPart(0.45f), T("Rimling.UI.Creature.ForgetHome"), hasHome, T("Rimling.UI.Creature.ForgetHomeTip")))
            {
                s.homeX = -1f; s.homeY = -1f;
                SettingsApplier.MarkSave();
            }
            Note(l, T("Rimling.UI.Creature.HomeNote"));
        }

        // The creature is switched on but not drawn although nothing else hides it (main menu without it, loading,
        // screenshot mode): it was hidden from its own menu until the next start.
        static bool HiddenForSession(RimlingSettings s)
        {
            try
            {
                var cr = RimlingServices.Creature;
                if (cr == null || cr.Visible) return false;
                var ps = Current.ProgramState;
                if (ps == ProgramState.MapInitializing || LongEventHandler.AnyEventNowOrWaiting) return false;
                if (ps == ProgramState.Entry && !s.showInMainMenu) return false;
                var root = Find.UIRoot;
                if (root == null || (root.screenshotMode != null && root.screenshotMode.Active)) return false;
                return true;
            }
            catch { return false; }
        }

        static void Toggle(Listing_Standard l, string label, ref bool value, string tip)
        {
            bool v = value;
            l.CheckboxLabeled(label, ref v, tip);
            if (v != value) { value = v; SettingsApplier.MarkSave(); }
        }
    }
}
