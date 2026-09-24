using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.UI
{
    // Creature skins for pictures in the chat header, wizard and settings. Works even when the
    // Creature module's defs are missing (falls back to the six bundled skins by texture path).
    public static class SkinUtil
    {
        public sealed class SkinChoice
        {
            public string DefName;
            public string Label;
            public string TexPath;
            public string Personality;
            internal string frontPath;   // cached "<TexPath>/front" (drawn every frame)
        }

        static readonly Dictionary<string, Texture2D> textures = new Dictionary<string, Texture2D>();
        static List<SkinChoice> choices;
        static LoadedLanguage cacheLang;

        // A language switch reloads all defs, texts and mod textures: labels would stay in the old language
        // and cached textures would point to destroyed objects, so both caches are rebuilt once.
        static void DropCachesAfterReload()
        {
            var lang = LanguageDatabase.activeLanguage;
            if (lang == null || ReferenceEquals(lang, cacheLang) || LongEventHandler.AnyEventNowOrWaiting) return;
            bool first = cacheLang == null;
            cacheLang = lang;
            if (first) return;
            choices = null;
            textures.Clear();
        }

        public static List<SkinChoice> Choices
        {
            get
            {
                DropCachesAfterReload();
                if (choices != null) return choices;
                choices = new List<SkinChoice>();
                try
                {
                    foreach (var d in DefDatabase<CompanionSkinDef>.AllDefsListForReading)
                        choices.Add(new SkinChoice { DefName = d.defName, Label = d.LabelCap.Resolve(), TexPath = d.texPath, Personality = d.description });
                }
                catch { }
                if (choices.Count == 0)
                {
                    choices.Add(new SkinChoice { DefName = "Rimling_Pip", Label = "Pip", TexPath = "Rimling/Skins/Pip" });
                    choices.Add(new SkinChoice { DefName = "Rimling_Muffy", Label = "Muffy", TexPath = "Rimling/Skins/Muffy" });
                    choices.Add(new SkinChoice { DefName = "Rimling_Scuttle", Label = "Scuttle", TexPath = "Rimling/Skins/Scuttle" });
                    choices.Add(new SkinChoice { DefName = "Rimling_Boomy", Label = "Boomy", TexPath = "Rimling/Skins/Boomy" });
                    choices.Add(new SkinChoice { DefName = "Rimling_Blip", Label = "Blip", TexPath = "Rimling/Skins/Blip" });
                    choices.Add(new SkinChoice { DefName = "Rimling_Thrumble", Label = "Thrumble", TexPath = "Rimling/Skins/Thrumble" });
                }
                return choices;
            }
        }

        public static SkinChoice Current(RimlingSettings s)
        {
            var list = Choices;
            if (s != null)
                for (int i = 0; i < list.Count; i++) if (list[i].DefName == s.skin) return list[i];
            return list[0];
        }

        public static string CreatureName(RimlingSettings s)
        {
            var c = Current(s);
            return string.IsNullOrEmpty(c?.Label) ? "Rimling" : c.Label;
        }

        // MAIN THREAD. Returns null when the texture is missing (callers draw nothing).
        public static Texture2D Texture(SkinChoice skin, string part = "front")
        {
            if (skin == null || string.IsNullOrEmpty(skin.TexPath)) return null;
            DropCachesAfterReload();
            string path = part == "front"
                ? (skin.frontPath ?? (skin.frontPath = skin.TexPath + "/front"))
                : skin.TexPath + "/" + part;
            if (textures.TryGetValue(path, out var t)) return t;
            try { t = ContentFinder<Texture2D>.Get(path, false); } catch { t = null; }
            textures[path] = t;
            return t;
        }

        public static Texture2D Portrait(RimlingSettings s) => Texture(Current(s));
    }
}
