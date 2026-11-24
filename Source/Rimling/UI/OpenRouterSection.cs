using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // "One key for everything": connect/paste the OpenRouter key, check credit, pick quality and models.
    // Shared by the setup wizard (step 3a) and the settings tab "Connection".
    public static class OpenRouterSection
    {
        public const string CreditsUrl = "https://openrouter.ai/settings/credits";
        public const string KeysUrl = "https://openrouter.ai/settings/keys";

        static bool showKey;
        static string connectMsg;
        static bool connectOk;
        static string balanceMsg;
        static bool balanceOk;
        static bool checking;
        static string findMsg;
        static bool findOk;
        static string appliedMsg;

        static readonly ModelSuggestion[] sug = new ModelSuggestion[3];
        static long sugLoadedAt = -1;
        static ModelTier sugTier;
        static bool sugZdr, sugFree;

        static bool HasKey(RimlingSettings s) => !string.IsNullOrEmpty(s.openRouterKey);

        // Thinking runs through a subscription (CLI) or the player's own provider: OpenRouter then only serves the
        // voice (and listening), so its thinking-model choices are shown greyed out and can't be changed.
        public static bool ThinkingLocked(RimlingSettings s) => s != null && (s.billingPath == BillingPath.Cli || s.billingPath == BillingPath.Custom);

        // One line explaining the lock (null when not locked).
        public static string ThinkingLockedText(RimlingSettings s)
        {
            if (!ThinkingLocked(s)) return null;
            string who = s.billingPath == BillingPath.Cli
                ? (s.cliKind == CliKind.ClaudeCompatible ? T("Rimling.UI.S2.Sum.ThinkCompat", CompatPresetLabel(s.cliCompatPreset)) : CliProgramName(s.cliKind))
                : T("Rimling.UI.S2.OwnProvider");
            return T(MicSupported ? "Rimling.UI.S2.OrThinkLocked" : "Rimling.UI.S2.OrThinkLockedNoMic", who);
        }

        // ---------------- key ----------------
        public static void DrawKey(Listing_Standard l, RimlingSettings s)
        {
            var auth = RimlingServices.OpenRouterAuth;
            var r = l.GetRect(38f);
            if (auth != null && auth.InProgress)
            {
                Text.Anchor = TextAnchor.MiddleLeft;
                LabelColored(r.LeftPart(0.64f), T("Rimling.UI.OR.Waiting"), Warn);
                Text.Anchor = TextAnchor.UpperLeft;
                if (Widgets.ButtonText(r.RightPart(0.34f), T("Rimling.UI.Cancel"))) { try { auth.Cancel(); } catch (Exception e) { UiLog.Warn("or cancel", e); } }
            }
            else
            {
                string label = HasKey(s) ? T("Rimling.UI.OR.Reconnect") : T("Rimling.UI.OR.Connect");
                string tip = auth == null ? T("Rimling.UI.OR.NoAuth") : T("Rimling.UI.OR.ConnectTip");
                if (Button(r.LeftPart(0.64f), label, auth != null, tip)) StartConnect(s);
                if (HasKey(s))
                {
                    Text.Anchor = TextAnchor.MiddleLeft;
                    LabelColored(r.RightPart(0.34f), "  " + T("Rimling.UI.OR.KeySaved"), Good);
                    Text.Anchor = TextAnchor.UpperLeft;
                }
            }
            if (!string.IsNullOrEmpty(connectMsg)) Note(l, connectMsg, connectOk ? Good : Bad);

            l.Gap(4f);
            l.Label(T("Rimling.UI.OR.OrPaste"));
            string nk = SecretRow(l, T("Rimling.UI.OR.Key"), s.openRouterKey, ref showKey, 0.22f);
            if (nk != (s.openRouterKey ?? ""))
            {
                s.openRouterKey = nk;
                balanceMsg = null;
                SettingsApplier.MarkApi();
            }
            if (Widgets.ButtonText(l.GetRect(26f).LeftPart(0.5f), T("Rimling.UI.OR.GetKeyPage"), false)) OpenUrl(KeysUrl);

            l.Gap(6f);
            var r2 = l.GetRect(30f);
            if (Widgets.ButtonText(r2.LeftPart(0.49f), T("Rimling.UI.OR.AddCredit"))) OpenUrl(CreditsUrl);
            if (Button(r2.RightPart(0.49f), checking ? T("Rimling.UI.OR.Checking") : T("Rimling.UI.OR.CheckCredit"), !checking && HasKey(s) && auth != null)) CheckBalance(s);
            Note(l, T("Rimling.UI.OR.CreditExplain"));
            if (!string.IsNullOrEmpty(balanceMsg)) Note(l, balanceMsg, balanceOk ? Good : Bad);
            ConnectionTest.DrawRow(l, s, BillingPath.OpenRouter);
        }

        static void StartConnect(RimlingSettings s)
        {
            var auth = RimlingServices.OpenRouterAuth;
            if (auth == null) return;
            connectMsg = null;
            try
            {
                auth.StartConnect((ok, keyOrError) =>
                {
                    try
                    {
                        if (ok && !string.IsNullOrEmpty(keyOrError))
                        {
                            s.openRouterKey = keyOrError.Trim();
                            if (s.billingPath == BillingPath.None) s.billingPath = BillingPath.OpenRouter;
                            SettingsApplier.MarkApi();
                            SettingsApplier.Flush(true);
                            connectOk = true;
                            connectMsg = T("Rimling.UI.OR.Connected");
                            CheckBalance(s);
                            AutoFindModels(s);
                        }
                        else
                        {
                            // The login service reports complete sentences ("Connecting to OpenRouter failed: …",
                            // "Connection cancelled.") – shown as they are, not wrapped a second time.
                            connectOk = false;
                            connectMsg = !string.IsNullOrEmpty(keyOrError) ? keyOrError : T("Rimling.UI.OR.ConnectFailed", "?");
                        }
                    }
                    catch (Exception e) { UiLog.Warn("or connect cb", e); }
                });
            }
            catch (Exception e) { connectOk = false; connectMsg = T("Rimling.UI.OR.ConnectFailed", e.Message); UiLog.Warn("or connect", e); }
        }

        // Right after a successful connect: loads the model list (free: no live model tests, those stay behind the
        // "Find models" button) and, when no model is chosen yet, takes the suggestion, so the player ends the
        // connect step with a working setup and one line saying which model and what an answer costs.
        static void AutoFindModels(RimlingSettings s)
        {
            var cat = RimlingServices.Catalog;
            if (cat == null || cat.Loading) return;
            findMsg = null; appliedMsg = null;
            try
            {
                cat.Refresh(false, ok =>
                {
                    try
                    {
                        findOk = ok;
                        if (!ok) { findMsg = T("Rimling.UI.OR.FindFailed"); return; }
                        RefreshSuggestions(s, true);
                        if (string.IsNullOrEmpty(s.orTextModel) && HasSuggestions) ApplySuggestions(s);
                        var main = sug[0]?.Main;
                        string model = !string.IsNullOrEmpty(s.orTextModel) ? s.orTextModel : main?.Id;
                        if (string.IsNullOrEmpty(model)) { findMsg = T("Rimling.UI.OR.FindDone"); return; }
                        var info = cat.Find(model) ?? main;
                        findMsg = T("Rimling.Up.OR.Ready", SafeText(string.IsNullOrEmpty(info?.Name) ? model : info.Name), info == null ? "?" : CostPerUse(info, ModelKind.Text));
                    }
                    catch (Exception e) { UiLog.Warn("auto find models", e); }
                });
            }
            catch (Exception e) { findOk = false; findMsg = T("Rimling.UI.OR.FindFailed"); UiLog.Warn("auto catalog refresh", e); }
        }

        public static void CheckBalance(RimlingSettings s)
        {
            var auth = RimlingServices.OpenRouterAuth;
            if (auth == null || !HasKey(s) || checking) return;
            checking = true;
            balanceMsg = null;
            try
            {
                auth.CheckKey(s.openRouterKey, (ok, usage, remaining, msg) =>
                {
                    checking = false;
                    balanceOk = ok;
                    if (ok)
                        balanceMsg = remaining >= 0
                            ? T("Rimling.UI.OR.BalanceLeft", FormatDollars(remaining), FormatDollars(usage))
                            : T("Rimling.UI.OR.BalanceUsed", FormatDollars(usage));
                    else
                        // CheckKey tells "key rejected" apart from "couldn't check the key (offline, server trouble)"
                        // in its own complete sentence; only the first one means the key is bad.
                        balanceMsg = !string.IsNullOrEmpty(msg) ? msg : T("Rimling.UI.OR.KeyBad", "?");
                });
            }
            catch (Exception e) { checking = false; balanceOk = false; balanceMsg = T("Rimling.UI.OR.KeyBad", e.Message); UiLog.Warn("check key", e); }
        }

        // ---------------- quality ----------------
        public static void DrawQuality(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.OR.QualityTitle"));
            foreach (ModelTier t in Enum.GetValues(typeof(ModelTier)))
            {
                if (l.RadioButton(T("Rimling.UI.Tier." + t), s.modelTier == t, 8f) && s.modelTier != t)
                {
                    s.modelTier = t;
                    appliedMsg = null;
                    SettingsApplier.MarkSave();
                }
                Note(l, "      " + T("Rimling.UI.Tier." + t + ".Desc"));
            }
        }

        // ---------------- model suggestions ----------------
        static void RefreshSuggestions(RimlingSettings s, bool force)
        {
            var cat = RimlingServices.Catalog;
            if (cat == null || cat.Loading) return;
            if (!force && sugLoadedAt == cat.LoadedAtUnix && sugTier == s.modelTier && sugZdr == s.privacyZdr && sugFree == s.allowFreeModels) return;
            sugLoadedAt = cat.LoadedAtUnix; sugTier = s.modelTier; sugZdr = s.privacyZdr; sugFree = s.allowFreeModels;
            for (int i = 0; i < 3; i++)
            {
                sug[i] = null;
                var kind = (ModelKind)i;
                try
                {
                    var models = cat.Models(kind);
                    if (models != null && models.Count > 0) sug[i] = cat.Suggest(kind, s.modelTier);
                }
                catch (Exception e) { UiLog.Warn("suggest " + kind, e); }
            }
        }

        public static bool HasSuggestions => sug[0] != null && sug[0].Main != null;

        public static void DrawModels(Listing_Standard l, RimlingSettings s)
        {
            var cat = RimlingServices.Catalog;
            RefreshSuggestions(s, false);
            var r = l.GetRect(34f);
            bool loading = cat != null && cat.Loading;
            string tip = cat == null ? T("Rimling.UI.OR.NoCatalog") : !HasKey(s) ? T("Rimling.UI.OR.NeedKeyFirst") : T("Rimling.UI.OR.FindModelsTip");
            if (Button(r.LeftPart(0.55f), loading ? T("Rimling.UI.OR.Finding") : T("Rimling.UI.OR.FindModels"), cat != null && HasKey(s) && !loading, tip)) FindModels(s);
            if (Button(r.RightPart(0.43f), T("Rimling.UI.OR.ChooseManually"), true)) ShowManualMenu(s);
            if (cat != null && (loading || !string.IsNullOrEmpty(cat.Status))) Note(l, cat.Status);
            if (!string.IsNullOrEmpty(findMsg)) Note(l, findMsg, findOk ? Good : Bad);

            if (!HasSuggestions) return;
            l.Gap(4f);
            bool locked = ThinkingLocked(s);
            if (locked) GUI.color = new Color(1f, 1f, 1f, 0.45f);
            DrawSuggestion(l, T("Rimling.UI.Kind.Text"), sug[0], ModelKind.Text);
            GUI.color = Color.white;
            if (locked) Note(l, "   " + ThinkingLockedText(s), Warn);
            else Note(l, "   " + T("Rimling.UI.OR.StepsNote"));
            if (MicSupported) DrawSuggestion(l, T("Rimling.UI.Kind.Stt"), sug[1], ModelKind.Stt);
            DrawSuggestion(l, T("Rimling.UI.Kind.Tts"), sug[2], ModelKind.Tts);
            var ur = l.GetRect(32f);
            if (Widgets.ButtonText(ur.LeftPart(0.55f), T("Rimling.UI.OR.UseThese"))) ApplySuggestions(s);
            if (!string.IsNullOrEmpty(appliedMsg)) Note(l, appliedMsg, Good);
        }

        static void DrawSuggestion(Listing_Standard l, string title, ModelSuggestion g, ModelKind kind)
        {
            if (g == null || g.Main == null) { Note(l, T("Rimling.UI.OR.NoSuggestion", title), Warn); return; }
            // Keeps a dimmed colour set by the caller (thinking locked) for the whole block.
            var tint = GUI.color;
            l.Label(title + ": " + (string.IsNullOrEmpty(g.Main.Name) ? g.Main.Id : g.Main.Name));
            string backup = g.Fallback != null ? (string.IsNullOrEmpty(g.Fallback.Name) ? g.Fallback.Id : g.Fallback.Name) : T("Rimling.UI.None");
            Note(l, "   " + T("Rimling.UI.OR.Backup", backup) + "  ·  " + CostPerUse(g.Main, kind), Grey * tint);
            if (!string.IsNullOrEmpty(g.Explanation)) Note(l, "   " + g.Explanation, Grey * tint);
            GUI.color = tint;
        }

        // CostPerUse is the price of ONE standard use: one thinking step (an answer can take several), 8 seconds of
        // speech heard, 300 characters spoken. The unit texts say exactly that (same meaning as Rimling.Llm.Unit.*).
        public static string CostPerUse(ModelInfo m, ModelKind kind)
        {
            if (m == null) return "";
            if (m.IsFree) return T("Rimling.UI.Cost.Free");
            return T("Rimling.UI.OR.CostPerUse", FormatUsd(m.CostPerUse), T("Rimling.UI.Unit." + kind));
        }

        public static void FindModels(RimlingSettings s)
        {
            var cat = RimlingServices.Catalog;
            if (cat == null || cat.Loading) return;
            SettingsApplier.Flush(true);
            findMsg = null; appliedMsg = null;
            try
            {
                cat.Refresh(true, ok =>
                {
                    findOk = ok;
                    findMsg = ok ? T("Rimling.UI.OR.FindDone") : T("Rimling.UI.OR.FindFailed");
                    RefreshSuggestions(s, true);
                });
            }
            catch (Exception e) { findOk = false; findMsg = T("Rimling.UI.OR.FindFailed"); UiLog.Warn("catalog refresh", e); }
        }

        // Stores the suggested models (+ a voice matching the language). Returns false when nothing to apply.
        public static bool ApplySuggestions(RimlingSettings s)
        {
            RefreshSuggestions(s, false);
            if (!HasSuggestions) return false;
            var t = sug[0]; var h = sug[1]; var v = sug[2];
            // Thinking locked (subscription / own provider): only the voice models are taken over.
            if (!ThinkingLocked(s)) { s.orTextModel = t.Main.Id ?? ""; s.orTextFallback = t.Fallback?.Id ?? ""; }
            if (h?.Main != null) { s.orSttModel = h.Main.Id ?? ""; s.orSttFallback = h.Fallback?.Id ?? ""; }
            if (v?.Main != null)
            {
                s.orTtsModel = v.Main.Id ?? ""; s.orTtsFallback = v.Fallback?.Id ?? "";
                s.orTtsVoice = PickVoice(v.Main.Voices, LanguageCode(s));
            }
            if (s.billingPath == BillingPath.None) s.billingPath = BillingPath.OpenRouter;
            SettingsApplier.MarkApi();
            SettingsApplier.Flush(true);
            appliedMsg = T("Rimling.UI.OR.Applied");
            return true;
        }

        // ---------------- manual choice ----------------
        public static void ShowManualMenu(RimlingSettings s)
        {
            bool locked = ThinkingLocked(s);
            string backupSuffix = " (" + T("Rimling.UI.OR.BackupShort") + ")";
            var opts = new List<FloatMenuOption>();
            // A null action shows the entry greyed out (thinking runs elsewhere).
            opts.Add(new FloatMenuOption(T("Rimling.UI.Kind.Text"), locked ? (Action)null : () => OpenPicker(s, ModelKind.Text, false)));
            opts.Add(new FloatMenuOption(T("Rimling.UI.Kind.Text") + backupSuffix, locked ? (Action)null : () => OpenPicker(s, ModelKind.Text, true)));
            if (MicSupported)
            {
                opts.Add(new FloatMenuOption(T("Rimling.UI.Kind.Stt"), () => OpenPicker(s, ModelKind.Stt, false)));
                opts.Add(new FloatMenuOption(T("Rimling.UI.Kind.Stt") + backupSuffix, () => OpenPicker(s, ModelKind.Stt, true)));
            }
            opts.Add(new FloatMenuOption(T("Rimling.UI.Kind.Tts"), () => OpenPicker(s, ModelKind.Tts, false)));
            opts.Add(new FloatMenuOption(T("Rimling.UI.Kind.Tts") + backupSuffix, () => OpenPicker(s, ModelKind.Tts, true)));
            opts.Add(new FloatMenuOption(T("Rimling.UI.OR.VoiceName"), () => OpenVoicePicker(s)));
            Find.WindowStack.Add(new FloatMenu(opts));
        }

        static string Get(RimlingSettings s, ModelKind k, bool fb)
        {
            switch (k)
            {
                case ModelKind.Stt: return fb ? s.orSttFallback : s.orSttModel;
                case ModelKind.Tts: return fb ? s.orTtsFallback : s.orTtsModel;
                default: return fb ? s.orTextFallback : s.orTextModel;
            }
        }

        static void Set(RimlingSettings s, ModelKind k, bool fb, string v)
        {
            v = (v ?? "").Trim();
            string before = Get(s, k, fb) ?? "";
            switch (k)
            {
                case ModelKind.Stt: if (fb) s.orSttFallback = v; else s.orSttModel = v; break;
                case ModelKind.Tts:
                    if (fb) s.orTtsFallback = v;
                    else
                    {
                        s.orTtsModel = v;
                        var m = RimlingServices.Catalog?.Find(v);
                        if (m != null && m.Voices.Count > 0 && !m.Voices.Contains(s.orTtsVoice)) s.orTtsVoice = PickVoice(m.Voices, LanguageCode(s));
                    }
                    break;
                default: if (fb) s.orTextFallback = v; else s.orTextModel = v; break;
            }
            // Listening/speaking models are voice-only: the chat backend (and a running conversation) stays.
            if (k == ModelKind.Text) { if (v != before) SettingsApplier.MarkApi(); }
            else SettingsApplier.MarkVoice();
        }

        public static void OpenPicker(RimlingSettings s, ModelKind kind, bool fallback)
        {
            string title = T("Rimling.UI.Kind." + kind) + (fallback ? " (" + T("Rimling.UI.OR.BackupShort") + ")" : "");
            Find.WindowStack.Add(Dialog_ModelPicker.ForModels(title, kind, Get(s, kind, fallback), id => Set(s, kind, fallback, id)));
        }

        public static void OpenVoicePicker(RimlingSettings s)
        {
            List<string> voices = null;
            try { voices = RimlingServices.Catalog?.Find(s.orTtsModel)?.Voices; } catch { }
            if ((voices == null || voices.Count == 0) && sug[2]?.Main != null) voices = sug[2].Main.Voices;
            Find.WindowStack.Add(Dialog_ModelPicker.ForVoices(T("Rimling.UI.OR.VoiceName"), voices, s.orTtsVoice, v => { s.orTtsVoice = (v ?? "").Trim(); SettingsApplier.MarkVoice(); }));
        }

        // Settings only: the currently stored models with Change/Clear buttons.
        public static void DrawCurrentModels(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.OR.CurrentModels"));
            bool locked = ThinkingLocked(s);
            ModelRow(l, s, ModelKind.Text, false, locked);
            ModelRow(l, s, ModelKind.Text, true, locked);
            if (locked) Note(l, "   " + ThinkingLockedText(s), Warn);
            if (MicSupported)
            {
                ModelRow(l, s, ModelKind.Stt, false);
                ModelRow(l, s, ModelKind.Stt, true);
            }
            ModelRow(l, s, ModelKind.Tts, false);
            ModelRow(l, s, ModelKind.Tts, true);
            var r = l.GetRect(26f);
            Widgets.Label(r.LeftPart(0.34f), T("Rimling.UI.OR.VoiceName"));
            Widgets.Label(new Rect(r.x + r.width * 0.34f, r.y, r.width * 0.42f, r.height), string.IsNullOrEmpty(s.orTtsVoice) ? T("Rimling.UI.Automatic") : s.orTtsVoice);
            if (Widgets.ButtonText(new Rect(r.xMax - 150f, r.y, 72f, 24f), T("Rimling.UI.Change"))) OpenVoicePicker(s);
            if (Widgets.ButtonText(new Rect(r.xMax - 74f, r.y, 72f, 24f), T("Rimling.UI.Clear"))) { s.orTtsVoice = ""; SettingsApplier.MarkVoice(); }
            Note(l, T("Rimling.UI.OR.AutomaticNote"));
        }

        static void ModelRow(Listing_Standard l, RimlingSettings s, ModelKind kind, bool fb, bool locked = false)
        {
            var r = l.GetRect(26f);
            string cap = T("Rimling.UI.Kind." + kind) + (fb ? " (" + T("Rimling.UI.OR.BackupShort") + ")" : "");
            var old = GUI.color;
            if (locked) GUI.color = new Color(1f, 1f, 1f, 0.45f);
            Widgets.Label(r.LeftPart(0.34f), cap);
            string v = Get(s, kind, fb);
            var vr = new Rect(r.x + r.width * 0.34f, r.y, r.width * 0.66f - 154f, r.height);
            Text.WordWrap = false;
            Widgets.Label(vr, string.IsNullOrEmpty(v) ? T("Rimling.UI.Automatic") : v);
            Text.WordWrap = true;
            GUI.color = old;
            string lockTip = locked ? ThinkingLockedText(s) : null;
            if (locked) TooltipHandler.TipRegion(r, lockTip);
            else if (!string.IsNullOrEmpty(v)) TooltipHandler.TipRegion(vr, v);
            if (Button(new Rect(r.xMax - 150f, r.y, 72f, 24f), T("Rimling.UI.Change"), !locked)) OpenPicker(s, kind, fb);
            if (Button(new Rect(r.xMax - 74f, r.y, 72f, 24f), T("Rimling.UI.Clear"), !locked)) Set(s, kind, fb, "");
        }

        // Settings only: privacy, free models and spending caps.
        public static void DrawMoney(Listing_Standard l, RimlingSettings s)
        {
            SubHeader(l, T("Rimling.UI.OR.PrivacyTitle"));
            bool zdr = s.privacyZdr;
            l.CheckboxLabeled(T("Rimling.UI.OR.Zdr"), ref zdr);
            if (zdr != s.privacyZdr) { s.privacyZdr = zdr; SettingsApplier.MarkApi(); }
            Note(l, T("Rimling.UI.OR.ZdrNote"));
            bool free = s.allowFreeModels;
            l.CheckboxLabeled(T("Rimling.UI.OR.FreeModels"), ref free);
            if (free != s.allowFreeModels) { s.allowFreeModels = free; SettingsApplier.MarkApi(); }
            Note(l, T("Rimling.UI.OR.FreeModelsNote"));

            SubHeader(l, T("Rimling.UI.OR.CapsTitle"));
            float h = l.SliderLabeled(T("Rimling.UI.OR.CapHour", FormatDollars(s.capUsdPerHour)), s.capUsdPerHour, 0.05f, 5f, 0.5f);
            h = Mathf.Round(h * 20f) / 20f;
            if (Math.Abs(h - s.capUsdPerHour) > 0.001f) { s.capUsdPerHour = Mathf.Max(0.05f, h); SettingsApplier.MarkSave(); }
            float d = l.SliderLabeled(T("Rimling.UI.OR.CapDay", FormatDollars(s.capUsdPerDay)), s.capUsdPerDay, 0.1f, 20f, 0.5f);
            d = Mathf.Round(d * 10f) / 10f;
            if (Math.Abs(d - s.capUsdPerDay) > 0.001f) { s.capUsdPerDay = Mathf.Max(0.1f, d); SettingsApplier.MarkSave(); }
            Note(l, T("Rimling.UI.OR.CapsNote"));
            var llm = RimlingServices.Llm;
            if (llm != null)
            {
                double hour = 0, day = 0;
                try { hour = llm.SpentLastHourUsd; day = llm.SpentTodayUsd; } catch { }
                Note(l, T("Rimling.UI.OR.SpentNow", FormatUsd(hour), FormatUsd(day)), Accent);
            }
        }
    }
}
