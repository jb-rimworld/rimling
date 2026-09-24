using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Creature
{
    // Stateless IMGUI drawing of the creature. All rects are local to the window being drawn.
    // Call only on EventType.Repaint. No allocations.
    public static class CreatureRenderer
    {
        static readonly Rect UvNormal = new Rect(0f, 0f, 1f, 1f);
        static readonly Rect UvFlipped = new Rect(1f, 0f, -1f, 1f);

        public static void DrawTex(Rect r, Texture2D tex, float alpha)
        {
            if (tex == null || alpha <= 0.003f) return;
            Color old = GUI.color;
            GUI.color = new Color(old.r, old.g, old.b, old.a * alpha);
            GUI.DrawTexture(r, tex);
            GUI.color = old;
        }

        static void DrawLayer(Rect r, Texture2D tex, bool flip, Color color)
        {
            if (tex == null || color.a <= 0.003f) return;
            Color old = GUI.color;
            GUI.color = color;
            GUI.DrawTextureWithTexCoords(r, tex, flip ? UvFlipped : UvNormal, true);
            GUI.color = old;
        }

        public static void DrawRounded(Rect r, Color color)
        {
            if (color.a <= 0.003f || r.width < 2f || r.height < 2f) return;
            Color old = GUI.color;
            GUI.color = color;
            Widgets.DrawAtlas(r, CreatureTextures.Rounded);
            GUI.color = old;
        }

        // A square rotated by 45 degrees (used as bubble tail).
        public static void DrawDiamond(Vector2 center, float halfSize, Color color)
        {
            if (color.a <= 0.003f) return;
            Matrix4x4 saved = GUI.matrix;
            Color old = GUI.color;
            Verse.UI.RotateAroundPivot(45f, center);
            GUI.color = color;
            GUI.DrawTexture(new Rect(center.x - halfSize, center.y - halfSize, halfSize * 2f, halfSize * 2f), BaseContent.WhiteTex);
            GUI.matrix = saved;
            GUI.color = old;
        }

        public static void DrawRotated(Rect r, Texture2D tex, float angle, float alpha)
        {
            if (tex == null || alpha <= 0.003f) return;
            if (Mathf.Abs(angle) < 0.01f) { DrawTex(r, tex, alpha); return; }
            Matrix4x4 saved = GUI.matrix;
            Verse.UI.RotateAroundPivot(angle, r.center);
            DrawTex(r, tex, alpha);
            GUI.matrix = saved;
        }

        // Ground shadow + optional listening ring + glow/body/blink/talk layers.
        public static void DrawCreature(Vector2 origin, in CreaturePose pose, Vector2 groundFeet, SkinAssets skin, BodyMetrics m,
                                        bool listening, float now)
        {
            if (skin == null || !skin.Valid) return;
            float S = m.S;
            Vector2 ground = groundFeet - origin;
            float alpha = pose.Alpha;

            // listening: pulsing ring on the ground
            if (listening)
            {
                var ring = CreatureFootprint.RingRect(m, ground, Mathf.Sin(now * Mathf.PI * 2f * 1.2f));
                var c = new Color(0.55f, 0.9f, 1f, (0.5f + 0.3f * Mathf.Sin(now * 7.5f)) * alpha);
                Color old = GUI.color; GUI.color = c;
                GUI.DrawTexture(ring, CreatureTextures.Ring);
                GUI.color = old;
            }

            // ground shadow (shrinks and fades while in the air)
            var shadowTex = CreatureTextures.Shadow;
            if (shadowTex != null)
            {
                float ss = pose.ShadowScale;
                var sr = CreatureFootprint.ShadowRect(m, new Vector2(ground.x + pose.Offset.x, ground.y), ss);
                DrawTex(sr, shadowTex, 0.75f * alpha * Mathf.Lerp(0.4f, 1f, ss));
            }

            // body canvas, scaled around the feet
            Vector2 feet = pose.Feet - origin;
            float w = S * pose.ScaleX, h = S * pose.ScaleY;
            var canvas = new Rect(feet.x - w * 0.5f, feet.y - m.FootN * h, w, h);

            Matrix4x4 saved = GUI.matrix;
            bool rotated = Mathf.Abs(pose.Tilt) > 0.05f;
            if (rotated) Verse.UI.RotateAroundPivot(pose.Tilt, new Vector2(feet.x, feet.y - h * 0.45f));

            Texture2D body = pose.Side ? skin.Side : skin.Front;
            Texture2D glow = pose.Side ? skin.SideGlow : skin.FrontGlow;
            Texture2D blink = pose.Side ? skin.SideBlink : skin.FrontBlink;
            int wf = pose.WalkFrame;
            if (pose.Side && wf >= 0 && wf < skin.WalkFrameCount)
            {
                // walk cycle frame; the blink overlay only matches the static side sprite
                body = skin.Walk[wf];
                glow = skin.WalkGlow[wf];
                blink = null;
            }
            bool flip = pose.Flip;

            Color g = skin.Def != null ? skin.Def.glowColor : new Color(1f, 1f, 1f, 0.55f);
            DrawLayer(canvas, glow, flip, new Color(g.r, g.g, g.b, Mathf.Clamp01(g.a * pose.GlowPulse) * alpha));
            DrawLayer(canvas, body, flip, new Color(1f, 1f, 1f, alpha));
            if (pose.EyesClosed) DrawLayer(canvas, blink, flip, new Color(1f, 1f, 1f, alpha));
            bool glowTalk = skin.Def != null && skin.Def.talkStyle == "glow";   // glowing eye goes dark while blinking
            if (!pose.Side && pose.TalkAlpha > 0.01f && !(glowTalk && pose.EyesClosed))
                DrawLayer(canvas, skin.FrontTalk, false, new Color(1f, 1f, 1f, Mathf.Clamp01(pose.TalkAlpha) * alpha));

            if (rotated) GUI.matrix = saved;
        }

        // Bottom-centre point above the head where emotes sit (local coords).
        public static Vector2 EmoteAnchor(in CreaturePose pose, SkinAssets skin, BodyMetrics m, Vector2 origin)
        {
            Vector2 a = skin?.Def != null ? skin.Def.emoteAnchor : new Vector2(0.5f, 0.12f);
            return CreatureFootprint.EmoteAnchorAt(m, a, pose.Feet - origin, pose.ScaleX, pose.ScaleY);
        }

        public static float EmoteSize(BodyMetrics m) => Mathf.Clamp(0.34f * m.S, 26f, 84f);

        // Looping indicators: zzz (sleeping), gear (thinking/working), exclaim (plan waiting).
        public static void DrawIndicators(Vector2 anchor, float size, float now, float alpha, BodyMetrics m,
                                          bool zzz, bool gear, bool gearFast, bool exclaim)
        {
            if (exclaim)
            {
                var tex = CreatureTextures.Emote("exclaim");
                float bounce = Mathf.Abs(Mathf.Sin(now * 4f)) * 6f;
                DrawTex(new Rect(anchor.x - size * 0.5f, anchor.y - size - bounce, size, size), tex, alpha);
            }
            else if (gear)
            {
                var tex = CreatureTextures.Emote("gear");
                float s = size * 0.85f;
                float bob = Mathf.Sin(now * 2.2f) * 2f;
                DrawRotated(new Rect(anchor.x - s * 0.5f, anchor.y - s - 2f + bob, s, s), tex, now * (gearFast ? 140f : 60f), alpha);
            }
            if (zzz)
            {
                var tex = CreatureTextures.Emote("zzz");
                const float cycle = 2.4f;
                float u = (now % cycle) / cycle;
                float s = size * Mathf.Lerp(0.7f, 1f, u);
                float a = Mathf.Clamp01(u / 0.15f) * Mathf.Clamp01((1f - u) / 0.3f) * alpha;
                float x = anchor.x + m.S * 0.22f;
                DrawTex(new Rect(x - s * 0.5f, anchor.y - s - u * 18f, s, s), tex, a);
            }
        }

        // Red STOP chip for autopilot.
        public static void DrawChip(Rect r, string label, bool hovered, float alpha)
        {
            Color fill = hovered ? new Color(0.92f, 0.22f, 0.2f, 0.97f * alpha) : new Color(0.78f, 0.13f, 0.12f, 0.95f * alpha);
            DrawRounded(RectUtil.Expanded(r, 1f), new Color(1f, 1f, 1f, 0.35f * alpha));
            DrawRounded(r, fill);
            var oldFont = Text.Font;
            var oldAnchor = Text.Anchor;
            Color oldColor = GUI.color;
            Text.Font = GameFont.Tiny;
            Text.Anchor = TextAnchor.MiddleCenter;
            GUI.color = new Color(1f, 1f, 1f, alpha);
            Widgets.Label(r, label);
            GUI.color = oldColor;
            Text.Anchor = oldAnchor;
            Text.Font = oldFont;
        }
    }
}
