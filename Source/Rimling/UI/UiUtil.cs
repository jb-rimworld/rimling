using System;
using System.Collections.Generic;
using System.Globalization;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.UI
{
    // Small shared helpers for every Rimling window: cached translations, colors, money formatting,
    // masked key fields, headers/notes for Listing_Standard, rate-limited logging.
    public static class UiUtil
    {
        // ---------------- translations (cached per language, no per-frame allocations) ----------------
        static readonly Dictionary<string, string> cache = new Dictionary<string, string>();
        static LoadedLanguage cachedLang;

        public static string T(string key)
        {
            var lang = LanguageDatabase.activeLanguage;
            if (!ReferenceEquals(lang, cachedLang)) { cache.Clear(); cachedLang = lang; }
            if (cache.TryGetValue(key, out var v)) return v;
            v = key.Translate().Resolve();
            cache[key] = v;
            return v;
        }

        public static string T(string key, NamedArgument a) => key.Translate(a).Resolve();
        public static string T(string key, NamedArgument a, NamedArgument b) => key.Translate(a, b).Resolve();
        public static string T(string key, NamedArgument a, NamedArgument b, NamedArgument c) => key.Translate(a, b, c).Resolve();

        // ---------------- colors ----------------
        public static readonly Color Grey = new Color(0.68f, 0.68f, 0.68f);
        public static readonly Color DimGrey = new Color(0.5f, 0.5f, 0.52f);
        public static readonly Color Good = new Color(0.55f, 0.9f, 0.55f);
        public static readonly Color Bad = new Color(1f, 0.45f, 0.4f);
        public static readonly Color Warn = new Color(1f, 0.85f, 0.35f);
        public static readonly Color Accent = new Color(0.6f, 0.85f, 1f);
        public static readonly Color CheatYellow = new Color(1f, 0.85f, 0.3f);
        public static readonly Color DestructiveRed = new Color(1f, 0.4f, 0.35f);

        public static Color TierColor(ToolTier t)
        {
            switch (t)
            {
                case ToolTier.Cheat: return CheatYellow;
                case ToolTier.Destructive: return DestructiveRed;
                default: return Color.white;
            }
        }

        // ---------------- money ----------------
        static string Dec(string invariantNumber)
        {
            var sep = T("Rimling.UI.DecimalSeparator");
            return sep == "." ? invariantNumber : invariantNumber.Replace(".", sep);
        }

        // "0.3 cents", "1.2 cents", "$1.25"; zero shows a friendly "nothing yet".
        public static string FormatUsd(double usd)
        {
            if (usd <= 0.0000001) return T("Rimling.UI.Cost.Zero");
            if (usd < 1.0)
            {
                double cents = usd * 100.0;
                string num;
                if (cents < 0.001) return T("Rimling.UI.Cost.Tiny");
                if (cents < 0.1) num = cents.ToString("0.###", CultureInfo.InvariantCulture);
                else if (cents < 10) num = cents.ToString("0.#", CultureInfo.InvariantCulture);
                else num = cents.ToString("0", CultureInfo.InvariantCulture);
                return T("Rimling.UI.Cost.Cents", Dec(num));
            }
            return T("Rimling.UI.Cost.Dollars", Dec(usd.ToString("0.00", CultureInfo.InvariantCulture)));
        }

        public static string FormatDollars(double usd) => T("Rimling.UI.Cost.Dollars", Dec(Math.Max(0, usd).ToString("0.00", CultureInfo.InvariantCulture)));

        public static string SubscriptionName(CliKind k)
        {
            switch (k)
            {
                case CliKind.Codex: return T("Rimling.UI.Cli.SubChatGpt");
                case CliKind.Antigravity: return T("Rimling.UI.Cli.SubGoogle");
                case CliKind.QwenCode: return T("Rimling.UI.S2.Cli.SubQwen");
                case CliKind.ClaudeCompatible:
                    var s = RimlingMod.Settings;
                    return CompatPresetLabel(s != null ? s.cliCompatPreset : null);
                default: return T("Rimling.UI.Cli.SubClaude");
            }
        }

        // Same names as the Cli module's status lines and errors (Rimling.Cli.Name.*), so a card title and the
        // status line below it never name the program differently. The UI keeps its own names for the round-2 kinds
        // in case the Cli module's language file doesn't have them.
        public static string CliProgramName(CliKind k)
        {
            string key = "Rimling.Cli.Name." + k;
            if (key.CanTranslate()) return T(key);
            string own = "Rimling.UI.S2.Cli.Name." + k;
            return own.CanTranslate() ? T(own) : k.ToString();
        }

        // Display name of a CliCompatPresets id ("minimax" -> "MiniMax"); unknown ids are shown as they are.
        public static string CompatPresetLabel(string id)
        {
            if (string.IsNullOrEmpty(id)) id = CliCompatPresets.Custom;
            string key = "Rimling.UI.S2.Compat.Preset." + id;
            return key.CanTranslate() ? T(key) : SafeText(id);
        }

        // Effort ids come from the CLI ("low", "medium", "high", ...). Known ones get a plain-language name.
        public static string EffortLabel(string effort)
        {
            if (string.IsNullOrEmpty(effort)) return "";
            string key = "Rimling.UI.S2.Effort." + effort.Trim().ToLowerInvariant();
            return key.CanTranslate() ? T(key) : SafeText(effort);
        }

        // Personality presets (RimlingSettings.PersonalityIds): label and one-line effect.
        public static string PersonalityLabel(string id) => T("Rimling.UI.Personality." + id);
        public static string PersonalityDesc(string id) => T("Rimling.UI.Personality." + id + ".Desc");

        // Round 2: no microphone on macOS. Everything about the microphone is hidden when this is false.
        public static bool MicSupported
        {
            get
            {
                try
                {
                    var v = RimlingServices.Voice;
                    if (v != null) return v.MicrophoneSupportedOnThisPlatform;
#if RW17
                    return false;
#else
                    return Application.platform != RuntimePlatform.OSXPlayer && Application.platform != RuntimePlatform.OSXEditor;
#endif
                }
                catch { return false; }
            }
        }

        // "3 min" / "under a minute" for countdowns (trust, temporary autopilot).
        public static string MinutesLeft(double seconds)
        {
            if (seconds < 60.0) return T("Rimling.UI.S2.TimeUnderMinute");
            return T("Rimling.UI.S2.TimeMinutes", Mathf.CeilToInt((float)(seconds / 60.0)));
        }

        public static string ModeLabel(CompanionMode m) => T("Rimling.UI.Mode." + m);
        public static string ModeDesc(CompanionMode m) => T("Rimling.UI.Mode." + m + ".Desc");

        // ---------------- mode changes (MAIN THREAD) ----------------
        // Every UI place that changes the mode goes through here (chat header, settings, setup assistant), like the
        // creature's own menu: Autopilot lets Rimling act on its own and can cost money, so it is only turned on
        // after the same plain-language confirmation. Leaving Autopilot stops the autopilot turn that may still run.
        public static void RequestMode(RimlingSettings s, CompanionMode mode)
        {
            if (s == null || s.mode == mode) return;
            if (mode == CompanionMode.Autopilot)
            {
                try
                {
                    Find.WindowStack?.Add(Dialog_MessageBox.CreateConfirmation(T("Rimling.Creature.AutopilotConfirm"),
                        () => ApplyMode(s, CompanionMode.Autopilot)));
                }
                catch (Exception e) { UiLog.Warn("autopilot confirm", e); }
                return;
            }
            ApplyMode(s, mode);
        }

        static void ApplyMode(RimlingSettings s, CompanionMode mode)
        {
            try
            {
                var before = s.mode;
                if (before == mode) return;
                s.mode = mode;
                SettingsApplier.MarkSave();
                SettingsApplier.Flush(true);
                if (before == CompanionMode.Autopilot)
                {
                    try { RimlingServices.Brain?.Cancel(); } catch (Exception e) { UiLog.Warn("brain cancel", e); }
                }
                var cr = RimlingServices.Creature;
                if (cr != null)
                {
                    cr.React(CreatureMood.Happy, 1.5f);
                    cr.ShowBubble(T("Rimling.Creature.ModeSet" + mode), 6f);
                }
            }
            catch (Exception e) { UiLog.Warn("set mode", e); }
        }

        // ---------------- display safety ----------------
        // RimWorld labels interpret Unity rich text. Text from the model, tools or the player (pawn/colony names)
        // must not be able to resize, recolour or hide parts of the window, so known tags are removed and any
        // remaining angle brackets are shown as look-alike characters. Call when caching, not every frame.
        static readonly System.Text.RegularExpressions.Regex RichTagRx = new System.Text.RegularExpressions.Regex(
            "</?(color|b|i|size|material|quad|sprite|font|mark|u|s|sup|sub)(=[^>]*)?>",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public static string SafeText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw ?? "";
            if (raw.IndexOf('<') < 0 && raw.IndexOf('>') < 0) return raw;
            string s = RichTagRx.Replace(raw, "");
            return s.Replace('<', '‹').Replace('>', '›');
        }

        public static string VoiceOutputLabel(VoiceOutput v) => T("Rimling.UI.VoiceOut." + v);

        // ---------------- time ----------------
        public static string Ago(float realTime)
        {
            float d = Time.realtimeSinceStartup - realTime;
            if (d < 45f) return T("Rimling.UI.Time.JustNow");
            if (d < 3600f) return T("Rimling.UI.Time.MinutesAgo", Mathf.Max(1, Mathf.RoundToInt(d / 60f)));
            return T("Rimling.UI.Time.HoursAgo", Mathf.Max(1, Mathf.RoundToInt(d / 3600f)));
        }

        // ---------------- widgets ----------------
        public static void Header(Listing_Standard l, string text)
        {
            Text.Font = GameFont.Medium;
            var r = l.GetRect(Text.CalcHeight(text, l.ColumnWidth));
            Widgets.Label(r, text);
            Text.Font = GameFont.Small;
            l.Gap(4f);
        }

        public static void SubHeader(Listing_Standard l, string text)
        {
            l.Gap(6f);
            GUI.color = Accent;
            l.Label(text);
            GUI.color = Color.white;
        }

        // Grey helper text (Tiny font when supported).
        public static void Note(Listing_Standard l, string text, Color? color = null)
        {
            if (string.IsNullOrEmpty(text)) return;
            var old = Text.Font;
            Text.Font = GameFont.Tiny;
            GUI.color = color ?? Grey;
            var r = l.GetRect(Text.CalcHeight(text, l.ColumnWidth));
            Widgets.Label(r, text);
            GUI.color = Color.white;
            Text.Font = old;
            l.Gap(2f);
        }

        public static void LabelColored(Rect r, string text, Color c)
        {
            var old = GUI.color;
            GUI.color = c;
            Widgets.Label(r, text);
            GUI.color = old;
        }

        // Button with a greyed look when inactive. Returns true on click (only when active).
        public static bool Button(Rect r, string label, bool active = true, string tooltip = null)
        {
            if (!string.IsNullOrEmpty(tooltip)) TooltipHandler.TipRegion(r, tooltip);
            if (!active)
            {
                var old = GUI.color;
                GUI.color = new Color(1f, 1f, 1f, 0.45f);
                Widgets.ButtonText(r, label, true, false, false);
                GUI.color = old;
                return false;
            }
            return Widgets.ButtonText(r, label);
        }

        // One-line field with a caption to the left, returns the new value.
        public static string TextRow(Listing_Standard l, string caption, string value, float captionPct = 0.34f, string tooltip = null)
        {
            var r = l.GetRect(28f);
            var left = r.LeftPart(captionPct);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(left, caption);
            Text.Anchor = TextAnchor.UpperLeft;
            if (!string.IsNullOrEmpty(tooltip)) TooltipHandler.TipRegion(left, tooltip);
            var nv = Widgets.TextField(r.RightPart(1f - captionPct), value ?? "");
            l.Gap(2f);
            return nv;
        }

        // What the player typed, per field id. The stored setting is trimmed, but the field keeps showing the raw
        // text: trimming the field itself on every keystroke would eat every space as it is typed
        // ("C:\Program Files" would become "C:\ProgramFiles").
        static readonly Dictionary<string, string> fieldBuffers = new Dictionary<string, string>();

        // Text row whose setting is stored trimmed. Returns true when the stored value changed.
        public static bool TrimmedTextRow(Listing_Standard l, string id, string caption, ref string value, float captionPct = 0.34f, string tooltip = null)
        {
            string stored = value ?? "";
            // A value changed elsewhere (reset, another field, a tool) replaces what is shown.
            if (!fieldBuffers.TryGetValue(id, out var buf) || buf == null || buf.Trim() != stored) buf = stored;
            string nv = TextRow(l, caption, buf, captionPct, tooltip) ?? "";
            fieldBuffers[id] = nv;
            string trimmed = nv.Trim();
            if (trimmed == stored) return false;
            value = trimmed;
            return true;
        }

        // Same as TrimmedTextRow, for a field in a given rect (no caption). Returns true when the value changed.
        public static bool TrimmedTextField(Rect r, string id, ref string value)
        {
            string stored = value ?? "";
            if (!fieldBuffers.TryGetValue(id, out var buf) || buf == null || buf.Trim() != stored) buf = stored;
            string nv = Widgets.TextField(r, buf) ?? "";
            fieldBuffers[id] = nv;
            string trimmed = nv.Trim();
            if (trimmed == stored) return false;
            value = trimmed;
            return true;
        }

        public static void ClearFieldBuffers() { fieldBuffers.Clear(); }
        public static void ForgetFieldBuffer(string id) { if (id != null) fieldBuffers.Remove(id); }

        // Masked secret entry with Show/Hide + Paste. Values are trimmed (keys never contain spaces).
        public static string SecretField(Rect r, string value, ref bool show)
        {
            value = value ?? "";
            float bw = 64f;
            var field = new Rect(r.x, r.y, r.width - bw * 2f - 8f, r.height);
            string nv = show ? Widgets.TextField(field, value) : GUI.PasswordField(field, value, '*', Text.CurTextFieldStyle);
            if (Widgets.ButtonText(new Rect(field.xMax + 4f, r.y, bw, r.height), show ? T("Rimling.UI.Hide") : T("Rimling.UI.Show"))) show = !show;
            if (Widgets.ButtonText(new Rect(field.xMax + 8f + bw, r.y, bw, r.height), T("Rimling.UI.Paste")))
            {
                string clip = null;
                try { clip = GUIUtility.systemCopyBuffer; } catch { }
                if (!string.IsNullOrEmpty(clip)) nv = clip;
            }
            return (nv ?? "").Trim();
        }

        public static string SecretRow(Listing_Standard l, string caption, string value, ref bool show, float captionPct = 0.34f)
        {
            var r = l.GetRect(28f);
            Text.Anchor = TextAnchor.MiddleLeft;
            Widgets.Label(r.LeftPart(captionPct), caption);
            Text.Anchor = TextAnchor.UpperLeft;
            var nv = SecretField(r.RightPart(1f - captionPct), value, ref show);
            l.Gap(2f);
            return nv;
        }

        public static void OpenUrl(string url)
        {
            try { Application.OpenURL(url); } catch (Exception e) { UiLog.Warn("open url", e); }
        }

        // Selectable card (option background + title + wrapped description). Returns true when clicked.
        public static bool Card(Rect r, string title, string desc, bool selected, Texture2D icon = null)
        {
            Widgets.DrawOptionBackground(r, selected);
            var inner = r.ContractedBy(10f);
            if (icon != null)
            {
                var ir = new Rect(inner.x, inner.y, 48f, 48f);
                GUI.DrawTexture(ir, icon, ScaleMode.ScaleToFit);
                inner.xMin += 56f;
            }
            Text.Font = GameFont.Small;
            GUI.color = selected ? Color.white : new Color(0.95f, 0.95f, 0.95f);
            float th = Text.CalcHeight(title, inner.width);
            Widgets.Label(new Rect(inner.x, inner.y, inner.width, th), title);
            GUI.color = Grey;
            Text.Font = GameFont.Tiny;
            Widgets.Label(new Rect(inner.x, inner.y + th + 2f, inner.width, inner.height - th - 2f), desc);
            Text.Font = GameFont.Small;
            GUI.color = Color.white;
            return Widgets.ButtonInvisible(r);
        }

        public static float CardHeight(string title, string desc, float width, bool withIcon = false)
        {
            float w = width - 20f - (withIcon ? 56f : 0f);
            var old = Text.Font;
            Text.Font = GameFont.Small;
            float h = Text.CalcHeight(title, w);
            Text.Font = GameFont.Tiny;
            h += 2f + Text.CalcHeight(desc, w);
            Text.Font = old;
            return Mathf.Max(h + 20f, withIcon ? 68f : 0f);
        }

        public static string LanguageCode(RimlingSettings s)
        {
            string name = (s?.EffectiveLanguageName() ?? "English").ToLowerInvariant();
            if (name.Length == 2) return name;
            if (name.StartsWith("german") || name.StartsWith("deutsch")) return "de";
            if (name.StartsWith("french") || name.StartsWith("fran")) return "fr";
            if (name.StartsWith("spanish") || name.StartsWith("espa")) return "es";
            if (name.StartsWith("italian")) return "it";
            if (name.StartsWith("dutch")) return "nl";
            if (name.StartsWith("japanese")) return "ja";
            if (name.StartsWith("korean")) return "ko";
            if (name.StartsWith("chinese")) return "zh";
            if (name.StartsWith("polish")) return "pl";
            if (name.StartsWith("portuguese")) return "pt";
            if (name.StartsWith("russian")) return "ru";
            if (name.StartsWith("turkish")) return "tr";
            if (name.StartsWith("swedish")) return "sv";
            if (name.StartsWith("danish")) return "da";
            if (name.StartsWith("norwegian")) return "no";
            if (name.StartsWith("finnish")) return "fi";
            if (name.StartsWith("czech")) return "cs";
            if (name.StartsWith("hungarian")) return "hu";
            if (name.StartsWith("ukrainian")) return "uk";
            return "en";
        }

        // Picks a voice for the language: "<name>-de" style suffix first, then any containing the code, else the first.
        public static string PickVoice(IList<string> voices, string lang)
        {
            if (voices == null || voices.Count == 0) return "";
            string suffix = "-" + lang;
            for (int i = 0; i < voices.Count; i++) if (voices[i] != null && voices[i].EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return voices[i];
            for (int i = 0; i < voices.Count; i++) if (voices[i] != null && voices[i].IndexOf("_" + lang, StringComparison.OrdinalIgnoreCase) >= 0) return voices[i];
            if (lang == "en")
                for (int i = 0; i < voices.Count; i++)
                {
                    var v = voices[i];
                    if (v == null) continue;
                    int dash = v.LastIndexOf('-');
                    if (dash < 0 || v.Length - dash - 1 != 2) return v;   // no language suffix: usually English
                }
            return voices[0] ?? "";
        }
    }

    // Rate-limited logging for UI code: the same problem is logged at most once per minute.
    public static class UiLog
    {
        static readonly Dictionary<string, float> last = new Dictionary<string, float>();
        public static void Warn(string where, Exception e)
        {
            float now = 0f;
            try { now = Time.realtimeSinceStartup; } catch { }
            if (last.TryGetValue(where, out var t) && now - t < 60f) return;
            last[where] = now;
            RLog.Exception("ui " + where, e);
        }
    }
}
