using System.Collections.Generic;
using UnityEngine;
using Verse;

namespace Rimling.Core
{
    // A swappable creature body. Textures live under Textures/<texPath>/ with fixed part names:
    // front, front_glow, front_blink, front_talk, side, side_glow, side_blink (all 256x256, same canvas/pivot).
    // Other mods can add skins by defining more CompanionSkinDefs.
    public class CompanionSkinDef : Def
    {
        public string texPath;                  // e.g. "Rimling/Skins/Pip"
        public float scale = 1f;                // relative to Settings.creatureSize
        public Color glowColor = new Color(1f, 1f, 1f, 0.55f);
        public Color bubbleTint = new Color(0.12f, 0.12f, 0.14f, 0.92f);
        public float babblePitch = 1f;          // procedural voice pitch multiplier
        public string defaultVoiceHint = "";    // e.g. "bright, small, curious"
        [MustTranslate] public string personality = "";   // persona text for the model (English)
        public float walkSpeed = 1f;
        public float hopHeight = 6f;            // px bounce while walking
        public bool floats = false;             // hovers (Pip) instead of stepping
        public string talkStyle = "mouth";      // mouth | glow
        public Vector2 emoteAnchor = new Vector2(0.5f, 0.12f);   // normalized (0..1) in the 256 canvas
        public List<string> quirks = new List<string>();          // e.g. "hover_bob", "claw_snap", "fluff_shake"
    }
}
