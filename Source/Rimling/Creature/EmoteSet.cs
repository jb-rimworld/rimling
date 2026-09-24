using System.Collections.Generic;
using UnityEngine;

namespace Rimling.Creature
{
    // Short-lived emote icons above the creature's head: pop in (0 -> 1.15 -> 1), drift up and fade.
    public sealed class EmoteSet
    {
        sealed class Active
        {
            public string Id;
            public Texture2D Tex;
            public float Start, Duration;
        }

        public const int MaxActive = 2;
        readonly List<Active> active = new List<Active>(MaxActive + 1);

        public bool Any => active.Count > 0;
        public int Count => active.Count;

        // Returns false for unknown emote ids.
        public bool Add(string id, float seconds, float now)
        {
            var tex = CreatureTextures.Emote(id);
            if (tex == null) return false;
            for (int i = active.Count - 1; i >= 0; i--) if (active[i].Id == id) active.RemoveAt(i);
            if (active.Count >= MaxActive) active.RemoveAt(0);
            active.Add(new Active { Id = id, Tex = tex, Start = now, Duration = Mathf.Clamp(seconds, 0.8f, 30f) });
            return true;
        }

        public void Tick(float now)
        {
            for (int i = active.Count - 1; i >= 0; i--)
                if (now > active[i].Start + active[i].Duration) active.RemoveAt(i);
        }

        public void Clear() => active.Clear();

        // anchor: bottom-centre point above the head (local coords); size: icon edge length.
        // firstSlotOffset shifts the icons right when a looping indicator occupies the anchor.
        public void Draw(Vector2 anchor, float size, float now, float alphaMul, float firstSlotOffset)
        {
            int n = active.Count;
            for (int i = 0; i < n; i++)
            {
                var e = active[i];
                float age = now - e.Start;
                if (age < 0f) continue;
                float scale;
                if (age < 0.12f) scale = Mathf.Lerp(0f, 1.15f, age / 0.12f);
                else if (age < 0.25f) scale = Mathf.Lerp(1.15f, 1f, (age - 0.12f) / 0.13f);
                else scale = 1f;
                float rise = Mathf.Clamp01(age / e.Duration) * 10f;
                float remain = e.Duration - age;
                float alpha = Mathf.Clamp01(remain / 0.35f) * alphaMul;
                float slot = firstSlotOffset + (i - (n - 1) * 0.5f) * size * 0.95f;
                float s = size * scale;
                var r = new Rect(anchor.x + slot - s * 0.5f, anchor.y - rise - s, s, s);
                CreatureRenderer.DrawTex(r, e.Tex, alpha);
            }
        }
    }
}
