using System;
using System.Collections.Generic;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // The chat window: header (portrait, name, mode, speaker, busy + cancel), tabs Chat | What Rimling did,
    // plan card above the input, text input with Send and hold-to-talk mic, cost footer.
    public class Window_RimlingChat : Window
    {
        public const string InputName = "RimlingChatInput";
        static bool focusRequested;
        static int inputFocusFrame = -100;
        static Vector2 lastSize = new Vector2(460f, 560f);

        enum ChatTab { Chat, Actions }
        ChatTab tab = ChatTab.Chat;
        string input = "";
        bool inputFocused;
        bool holdingMic;
        string status;
        float statusUntil;
        IBrainService subscribedBrain;
        bool actionsDirty;

        readonly ChatTranscriptDrawer transcript = new ChatTranscriptDrawer();
        readonly ActionLogDrawer actions = new ActionLogDrawer();
        readonly List<TabRecord> tabs = new List<TabRecord>();
        TabRecord actionsTab;
        int actionsTabCount = -1;

        // cost line cache (avoid rebuilding the string every frame)
        string costLine;
        double costSession = -1, costToday = -1;
        BillingPath costPath;
        CliKind costCli;
        string modeTip, speakerTip, modeLabel, speakerLabel;
        CompanionMode modeTipFor;
        VoiceOutput speakerTipFor;
        LoadedLanguage textsLang;   // cached texts above belong to this language

        // True while the chat input had keyboard focus in the last drawn frame (used by the chat hotkey).
        public static bool InputHasLiveFocus => Time.frameCount - inputFocusFrame <= 1;

        public override Vector2 InitialSize => lastSize;
        protected override float Margin => 12f;

        public static void RequestFocus() { focusRequested = true; }
        static bool chatTabRequested;
        public static void ShowChatTab() { chatTabRequested = true; }

        public Window_RimlingChat()
        {
            layer = WindowLayer.GameUI;
            doCloseX = true;
            draggable = true;
            resizeable = true;
            closeOnClickedOutside = false;
            absorbInputAroundWindow = false;
            preventCameraMotion = false;
            closeOnAccept = false;
            closeOnCancel = true;
            forceCatchAcceptAndCancelEventEvenIfUnfocused = true;
            onlyOneOfTypeAllowed = true;
            soundAppear = null;
            tabs.Add(new TabRecord(T("Rimling.UI.Chat.TabChat"), () => tab = ChatTab.Chat, () => tab == ChatTab.Chat));
            actionsTab = new TabRecord(T("Rimling.UI.Chat.TabActions"), () => { tab = ChatTab.Actions; actions.MarkDirty(); }, () => tab == ChatTab.Actions);
            tabs.Add(actionsTab);
        }

        protected override void SetInitialSizeAndPosition()
        {
            var size = InitialSize;
            size.x = Mathf.Clamp(size.x, 360f, Mathf.Max(360f, Verse.UI.screenWidth - 20f));
            size.y = Mathf.Clamp(size.y, 380f, Mathf.Max(380f, Verse.UI.screenHeight - 60f));
            Rect cr = default(Rect);
            try { if (RimlingServices.Creature != null) cr = RimlingServices.Creature.ScreenRect; } catch (Exception e) { UiLog.Warn("creature rect", e); }
            float x, y;
            if (cr.width > 1f && cr.height > 1f)
            {
                bool creatureOnRight = cr.center.x > Verse.UI.screenWidth / 2f;
                x = creatureOnRight ? cr.xMin - size.x - 12f : cr.xMax + 12f;
                y = cr.yMax - size.y;
                if (x < 8f || x + size.x > Verse.UI.screenWidth - 8f) { x = cr.center.x - size.x / 2f; y = cr.yMin - size.y - 12f; }
            }
            else
            {
                x = Verse.UI.screenWidth - size.x - 24f;
                y = Verse.UI.screenHeight - size.y - 90f;
            }
            x = Mathf.Clamp(x, 8f, Mathf.Max(8f, Verse.UI.screenWidth - size.x - 8f));
            y = Mathf.Clamp(y, 8f, Mathf.Max(8f, Verse.UI.screenHeight - size.y - 40f));
            windowRect = new Rect(x, y, size.x, size.y).Rounded();
        }

        // Chat windows that were opened and not cleaned up yet. Going between the main menu and a game replaces the
        // whole window stack without closing its windows (PreClose never runs), so UiModule asks CleanupOrphans()
        // regularly to release windows that are no longer part of the current stack.
        static readonly List<Window_RimlingChat> live = new List<Window_RimlingChat>();
        bool cleanedUp;

        public override void PostOpen()
        {
            base.PostOpen();
            cleanedUp = false;
            if (!live.Contains(this)) live.Add(this);
            try { RimlingServices.Voice?.PlaySfx("pop"); } catch { }
            Subscribe();
            ActionLog.Changed -= OnActionsChanged;
            ActionLog.Changed += OnActionsChanged;
            transcript.ScrollToBottom();
        }

        public override void PreClose()
        {
            base.PreClose();
            Cleanup(false);
        }

        // Idempotent. Releases the static event subscriptions, the microphone and the text focus.
        void Cleanup(bool orphaned)
        {
            live.Remove(this);
            if (cleanedUp) return;
            cleanedUp = true;
            lastSize = new Vector2(windowRect.width, windowRect.height);
            if (holdingMic)
            {
                holdingMic = false;
                try { RimlingServices.Voice?.CancelListening(); } catch (Exception e) { UiLog.Warn("mic cancel", e); }
            }
            Unsubscribe();
            ActionLog.Changed -= OnActionsChanged;
            SettingsApplier.Flush(true);
            // An orphan must not steal the text focus of a chat window already open in the new scene.
            if (inputFocused && (!orphaned || live.Count == 0))
            {
                // RimWorld keeps keyboard focus on a closed window's text field; drop it so key bindings
                // that check for typing (e.g. push-to-talk) keep working after the chat is closed.
                inputFocusFrame = -100;
                try { GUIUtility.keyboardControl = 0; } catch { }
            }
            inputFocused = false;
        }

        // MAIN THREAD (UiModule, ~every 0.5 s). Cleans up chat windows left behind by a scene change.
        public static void CleanupOrphans()
        {
            if (live.Count == 0) return;
            WindowStack stack;
            try { stack = Find.WindowStack; } catch { stack = null; }
            if (stack == null) return;
            for (int i = live.Count - 1; i >= 0; i--)
            {
                var w = live[i];
                bool inStack;
                try { inStack = stack.Windows.Contains(w); } catch { inStack = true; }
                if (inStack) continue;
                try { w.Cleanup(true); } catch (Exception e) { UiLog.Warn("chat orphan cleanup", e); live.Remove(w); }
            }
        }

        void Subscribe()
        {
            var b = RimlingServices.Brain;
            if (ReferenceEquals(b, subscribedBrain)) return;
            Unsubscribe();
            subscribedBrain = b;
            if (b != null) b.Changed += OnBrainChanged;
        }

        void Unsubscribe()
        {
            if (subscribedBrain != null) { try { subscribedBrain.Changed -= OnBrainChanged; } catch { } }
            subscribedBrain = null;
        }

        void OnBrainChanged() { transcript.MarkDirty(); }
        void OnActionsChanged() { actionsDirty = true; }

        void SetStatus(string s) { status = s; statusUntil = Time.realtimeSinceStartup + 6f; }

        public override void WindowUpdate()
        {
            base.WindowUpdate();
            if (windowRect.width < 360f) windowRect.width = 360f;
            if (windowRect.height < 380f) windowRect.height = 380f;
            // While typing, the window absorbs input around it so key presses never reach game hotkeys. A mouse
            // press is different: it must reach the window it lands on (inspect pane, architect ...) on the first
            // click instead of being swallowed while the typing focus is dropped. WindowUpdate runs before this
            // frame's GUI events, so the press is let through; the click outside then ends the typing focus.
            if (absorbInputAroundWindow && (Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1) || Input.GetMouseButtonDown(2)))
                absorbInputAroundWindow = false;
            if (holdingMic && !Input.GetMouseButton(0))
            {
                holdingMic = false;
                try { RimlingServices.Voice?.StopListeningAndSubmit(); } catch (Exception e) { UiLog.Warn("mic stop", e); }
                transcript.ScrollToBottom();
            }
        }

        public override void Notify_ClickOutsideWindow()
        {
            base.Notify_ClickOutsideWindow();
            if (inputFocused)
            {
                inputFocused = false;
                inputFocusFrame = -100;
                absorbInputAroundWindow = false;
                preventCameraMotion = false;
                try { Verse.UI.UnfocusCurrentControl(); } catch { }
            }
        }

        // Enter while typing sends the message (and never closes other windows underneath).
        public override void OnAcceptKeyPressed()
        {
            if (GUI.GetNameOfFocusedControl() == InputName)
            {
                TrySend();
                Event.current.Use();
            }
        }

        bool TrySend()
        {
            string text = input?.Trim();
            if (string.IsNullOrEmpty(text)) return false;
            var brain = RimlingServices.Brain;
            if (brain == null) { SetStatus(T("Rimling.UI.Chat.NoBrain")); return false; }
            if (brain.Busy) { SetStatus(T("Rimling.UI.Chat.StillThinking")); return false; }
            try
            {
                brain.SubmitUserMessage(text, InputSource.Text);
                input = "";
                transcript.ScrollToBottom();
                return true;
            }
            catch (Exception e) { UiLog.Warn("submit", e); SetStatus(T("Rimling.UI.Chat.SendFailed")); return false; }
        }

        public override void DoWindowContents(Rect inRect)
        {
            var s = RimlingMod.Settings;
            if (s == null) return;
            Subscribe();
            RefreshTextsIfLanguageChanged();
            if (chatTabRequested) { chatTabRequested = false; tab = ChatTab.Chat; }
            if (actionsDirty) { actionsDirty = false; actions.MarkDirty(); }
            if (Event.current.type == EventType.Repaint)
            {
                inputFocused = GUI.GetNameOfFocusedControl() == InputName;
                if (inputFocused) inputFocusFrame = Time.frameCount;
                absorbInputAroundWindow = inputFocused;   // typing must not trigger game hotkeys
                preventCameraMotion = inputFocused;       // WASD goes into the text, not the camera
            }
            Text.Font = GameFont.Small;
            GUI.color = Color.white;

            DrawHeader(new Rect(0f, 0f, inRect.width, 40f), s);
            float y = 44f;
            var brain = RimlingServices.Brain;
            var voice = RimlingServices.Voice;
            bool busy = false, listening = false;
            try { busy = brain != null && brain.Busy; listening = voice != null && voice.IsListening; } catch { }
            if (busy || listening || holdingMic)
            {
                DrawBusyRow(new Rect(0f, y, inRect.width, 24f), brain, busy, listening || holdingMic);
                y += 26f;
            }

            UpdateActionsTabLabel();
            float footerH = 22f;
            var body = new Rect(0f, y + 32f, inRect.width, inRect.height - y - 32f - footerH - 2f);
            Widgets.DrawMenuSection(body);
            TabDrawer.DrawTabs(body, tabs);
            var inner = body.ContractedBy(6f);
            try
            {
                if (tab == ChatTab.Actions) actions.Draw(inner, SetStatus);
                else DrawChatTab(inner, s, brain, voice, busy);
            }
            catch (Exception e) { UiLog.Warn("chat body", e); }
            DrawFooter(new Rect(0f, inRect.height - footerH, inRect.width, footerH), s, brain);
        }

        // The game language can be switched from the main menu while this window stays open; RimWorld then
        // reloads all texts, so every cached label is rebuilt once.
        void RefreshTextsIfLanguageChanged()
        {
            var lang = LanguageDatabase.activeLanguage;
            if (lang == null || ReferenceEquals(lang, textsLang) || LongEventHandler.AnyEventNowOrWaiting) return;
            bool first = textsLang == null;
            textsLang = lang;
            if (first) return;   // labels were just built in the constructor
            modeTip = null; speakerTip = null; costLine = null;
            if (tabs.Count > 0) tabs[0].label = T("Rimling.UI.Chat.TabChat");
            actionsTabCount = -1;
            actions.ClearTextCache();
            transcript.MarkDirty();
        }

        void UpdateActionsTabLabel()
        {
            int n = ActionLog.Entries.Count;
            if (n == actionsTabCount) return;
            actionsTabCount = n;
            actionsTab.label = n > 0 ? T("Rimling.UI.Chat.TabActions") + " (" + n + ")" : T("Rimling.UI.Chat.TabActions");
        }

        // ---------------- header ----------------
        void DrawHeader(Rect r, RimlingSettings s)
        {
            var tex = SkinUtil.Portrait(s);
            var pr = new Rect(r.x, r.y, 40f, 40f);
            if (tex != null) GUI.DrawTexture(pr, tex, ScaleMode.ScaleToFit);
            float x = pr.xMax + 6f;
            float right = r.xMax - 22f;   // keep clear of the close X
            float speakerW = 104f, modeW = 132f;
            float nameW = Mathf.Max(40f, right - x - speakerW - modeW - 12f);
            Text.Font = GameFont.Medium;
            Text.Anchor = TextAnchor.MiddleLeft;
            Text.WordWrap = false;
            Widgets.Label(new Rect(x, r.y, nameW, 40f), SkinUtil.CreatureName(s));
            Text.WordWrap = true;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;

            var modeRect = new Rect(right - speakerW - modeW - 6f, r.y + 7f, modeW, 26f);
            if (modeTip == null || modeTipFor != s.mode) { modeTipFor = s.mode; modeTip = T("Rimling.UI.Chat.ModeTip") + "\n\n" + ModeDesc(s.mode); modeLabel = ModeLabel(s.mode); }
            TooltipHandler.TipRegion(modeRect, modeTip);
            if (Widgets.ButtonText(modeRect, modeLabel)) OpenModeMenu(s);

            var spRect = new Rect(right - speakerW, r.y + 7f, speakerW, 26f);
            if (speakerTip == null || speakerTipFor != s.voiceOutput) { speakerTipFor = s.voiceOutput; speakerTip = T("Rimling.UI.Chat.SpeakerTip") + "\n\n" + T("Rimling.UI.VoiceOut." + s.voiceOutput + ".Desc"); speakerLabel = T("Rimling.UI.Chat.Speaker." + s.voiceOutput); }
            TooltipHandler.TipRegion(spRect, speakerTip);
            if (Widgets.ButtonText(spRect, speakerLabel))
            {
                s.voiceOutput = s.voiceOutput == VoiceOutput.Off ? VoiceOutput.Babble : s.voiceOutput == VoiceOutput.Babble ? VoiceOutput.Speech : VoiceOutput.Off;
                if (s.voiceOutput == VoiceOutput.Off) { try { RimlingServices.Voice?.StopSpeaking(); } catch { } }
                SettingsApplier.MarkSave();
            }
        }

        static void OpenModeMenu(RimlingSettings s)
        {
            var opts = new List<FloatMenuOption>();
            foreach (CompanionMode m in Enum.GetValues(typeof(CompanionMode)))
            {
                var mm = m;
                // Same path as the creature's menu: Autopilot asks first, leaving it stops a running autopilot turn.
                var o = new FloatMenuOption((s.mode == m ? "> " : "") + ModeLabel(m) + ": " + ModeDesc(m), () => RequestMode(s, mm));
                opts.Add(o);
            }
            Find.WindowStack.Add(new FloatMenu(opts));
        }

        static readonly string[] Dots = { "", ".", "..", "..." };

        void DrawBusyRow(Rect r, IBrainService brain, bool busy, bool listening)
        {
            string dots = Dots[(int)(Time.realtimeSinceStartup * 2.5f) % 4];
            string label;
            if (listening) label = T("Rimling.UI.Chat.Listening");
            else
            {
                string bl = null;
                try { bl = brain?.BusyLabel; } catch { }
                label = string.IsNullOrEmpty(bl) ? T("Rimling.UI.Chat.Thinking") : bl;
            }
            Text.Anchor = TextAnchor.MiddleLeft;
            var lr = new Rect(r.x + 4f, r.y, r.width - 100f, r.height);
            LabelColored(lr, label, Accent);
            if (!listening)
            {
                float lw = Mathf.Min(Text.CalcSize(label).x, lr.width - 24f);
                LabelColored(new Rect(lr.x + lw, r.y, 24f, r.height), dots, Accent);
            }
            Text.Anchor = TextAnchor.UpperLeft;
            if (busy && brain != null && Widgets.ButtonText(new Rect(r.xMax - 92f, r.y, 92f, r.height), T("Rimling.UI.Cancel")))
            {
                try { brain.Cancel(); } catch (Exception e) { UiLog.Warn("cancel", e); }
            }
        }

        // ---------------- chat tab ----------------
        void DrawChatTab(Rect r, RimlingSettings s, IBrainService brain, IVoiceService voice, bool busy)
        {
            const float inputH = 32f;
            var plan = PlanBroker.Current;
            float planH = PlanCardDrawer.IsPending(plan) ? PlanCardDrawer.Height(plan, r.width, r.height * 0.55f) : 0f;
            bool ready = brain != null && s.HasChatBackendConfigured();
            float bottom = (ready ? inputH + 6f : 0f) + (planH > 0f ? planH + 6f : 0f);
            var top = new Rect(r.x, r.y, r.width, r.height - bottom);
            if (ready)
            {
                IReadOnlyList<ChatEntry> entries = null;
                try { entries = brain.Entries; } catch (Exception e) { UiLog.Warn("entries", e); }
                transcript.Draw(top, entries, SetStatus);
            }
            else DrawEmptyState(top, s, brain == null);
            // Plans can also come from outside agents over MCP, so the card shows even without a chat backend.
            if (planH > 0f) PlanCardDrawer.Draw(new Rect(r.x, top.yMax + 6f, r.width, planH), plan);
            if (ready) DrawInput(new Rect(r.x, r.yMax - inputH, r.width, inputH), s, voice, busy);
        }

        void DrawEmptyState(Rect r, RimlingSettings s, bool noBrain)
        {
            var tex = SkinUtil.Portrait(s);
            float y = r.y + 20f;
            if (tex != null) { GUI.DrawTexture(new Rect(r.center.x - 48f, y, 96f, 96f), tex, ScaleMode.ScaleToFit); y += 104f; }
            string text = noBrain ? T("Rimling.UI.Chat.NoBrainLong")
                : s.firstRunDone && s.billingPath == BillingPath.None ? T("Rimling.UI.Chat.PetMode")
                : T("Rimling.UI.Chat.NotSetUp");
            Text.Anchor = TextAnchor.UpperCenter;
            float th = Text.CalcHeight(text, r.width - 40f);
            Widgets.Label(new Rect(r.x + 20f, y, r.width - 40f, th), text);
            Text.Anchor = TextAnchor.UpperLeft;
            y += th + 14f;
            if (!noBrain && Widgets.ButtonText(new Rect(r.center.x - 90f, y, 180f, 36f), T("Rimling.UI.Chat.SetMeUp")))
                Find.WindowStack.Add(new Dialog_RimlingSetup());
        }

        void DrawInput(Rect r, RimlingSettings s, IVoiceService voice, bool busy)
        {
            const float sendW = 72f, micW = 104f;
            var fieldRect = new Rect(r.x, r.y, r.width - sendW - micW - 8f, r.height);
            var sendRect = new Rect(fieldRect.xMax + 4f, r.y, sendW, r.height);
            var micRect = new Rect(sendRect.xMax + 4f, r.y, micW, r.height);

            var ev = Event.current;
            if (ev.type == EventType.KeyDown && (ev.keyCode == KeyCode.Return || ev.keyCode == KeyCode.KeypadEnter) && GUI.GetNameOfFocusedControl() == InputName)
            {
                TrySend();
                ev.Use();
            }
            GUI.SetNextControlName(InputName);
            string ni = Widgets.TextField(fieldRect, input ?? "");
            input = ni.Length > 2000 ? ni.Substring(0, 2000) : ni;
            if (string.IsNullOrEmpty(input) && !inputFocused)
            {
                GUI.color = DimGrey;
                Text.Anchor = TextAnchor.MiddleLeft;
                Widgets.Label(new Rect(fieldRect.x + 6f, fieldRect.y, fieldRect.width - 8f, fieldRect.height), T("Rimling.UI.Chat.Placeholder"));
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
            }
            if (focusRequested)
            {
                focusRequested = false;
                Verse.UI.FocusControl(InputName, this);
            }

            bool canSend = !busy && !string.IsNullOrEmpty(input?.Trim());
            if (Button(sendRect, T("Rimling.UI.Chat.Send"), canSend, busy ? T("Rimling.UI.Chat.StillThinking") : null)) TrySend();
            DrawMic(micRect, s, voice);
        }

        void DrawMic(Rect r, RimlingSettings s, IVoiceService voice)
        {
            bool listening = holdingMic;
            try { listening |= voice != null && voice.IsListening; } catch { }
            if (voice == null)
            {
                Button(r, T("Rimling.UI.Chat.Mic"), false, T("Rimling.UI.Chat.MicNoVoice"));
                return;
            }
            bool needsConsent = !s.voiceInputEnabled || !s.micConsentGiven;
            string why = null;
            bool can = needsConsent;
            if (!needsConsent)
            {
                try { can = voice.CanListen(out why); } catch (Exception e) { can = false; why = e.Message; UiLog.Warn("can listen", e); }
            }
            if (!can && !listening)
            {
                Button(r, T("Rimling.UI.Chat.Mic"), false, string.IsNullOrEmpty(why) ? T("Rimling.UI.Chat.MicUnavailable") : why);
                return;
            }
            string tip = needsConsent ? T("Rimling.UI.Chat.MicEnableTip") : T("Rimling.UI.Chat.MicTip");
            TooltipHandler.TipRegion(r, tip);
            var ev = Event.current;
            if (ev.type == EventType.MouseDown && ev.button == 0 && r.Contains(ev.mousePosition) && !listening)
            {
                ev.Use();
                if (needsConsent)
                {
                    Find.WindowStack.Add(new Dialog_MicConsent(null));
                }
                else
                {
                    try { voice.StartListening(); holdingMic = true; }
                    catch (Exception e) { UiLog.Warn("mic start", e); SetStatus(T("Rimling.UI.Chat.MicUnavailable")); }
                }
            }
            if (listening)
            {
                Widgets.DrawBoxSolid(r, new Color(0.55f, 0.18f, 0.16f, 0.9f));
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(r, T("Rimling.UI.Chat.MicRelease"));
                Text.Anchor = TextAnchor.UpperLeft;
            }
            else
            {
                if (needsConsent) GUI.color = new Color(1f, 1f, 1f, 0.7f);
                Widgets.ButtonText(r, T("Rimling.UI.Chat.Mic"));
                GUI.color = Color.white;
            }
        }

        // ---------------- footer ----------------
        void DrawFooter(Rect r, RimlingSettings s, IBrainService brain)
        {
            Text.Font = GameFont.Tiny;
            if (!string.IsNullOrEmpty(status) && Time.realtimeSinceStartup < statusUntil)
            {
                Text.Anchor = TextAnchor.MiddleLeft;
                LabelColored(new Rect(r.x, r.y, r.width, r.height), status, Warn);
                Text.Anchor = TextAnchor.UpperLeft;
                Text.Font = GameFont.Small;
                return;
            }
            double session = 0, today = 0;
            try { session = brain?.SessionCostUsd ?? 0; today = RimlingServices.Llm?.SpentTodayUsd ?? 0; } catch { }
            if (costLine == null || session != costSession || today != costToday || s.billingPath != costPath || s.cliKind != costCli)
            {
                costSession = session; costToday = today; costPath = s.billingPath; costCli = s.cliKind;
                if (s.billingPath == BillingPath.Cli) costLine = T("Rimling.UI.Chat.CostCli", SubscriptionName(s.cliKind));
                else if (s.billingPath == BillingPath.None) costLine = T("Rimling.UI.Chat.CostNone");
                else costLine = T("Rimling.UI.Chat.Cost", FormatUsd(session), FormatUsd(today));
            }
            float clearW = 0f;
            if (tab == ChatTab.Chat && brain != null)
            {
                int n = 0;
                try { n = brain.Entries?.Count ?? 0; } catch { }
                if (n > 0)
                {
                    clearW = 86f;
                    if (Widgets.ButtonText(new Rect(r.xMax - clearW, r.y + 1f, clearW, r.height - 2f), T("Rimling.UI.Chat.NewChat"), false))
                    {
                        var b = brain;
                        Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(T("Rimling.UI.Chat.NewChatConfirm"), () =>
                        {
                            try { b.ClearConversation(); transcript.MarkDirty(); } catch (Exception e) { UiLog.Warn("clear chat", e); }
                        }));
                    }
                }
            }
            Text.Anchor = TextAnchor.MiddleLeft;
            LabelColored(new Rect(r.x, r.y, r.width - clearW - 4f, r.height), costLine, Grey);
            Text.Anchor = TextAnchor.UpperLeft;
            Text.Font = GameFont.Small;
        }
    }
}
