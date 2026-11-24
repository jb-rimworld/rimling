using System;
using System.Reflection;
using Rimling.Core;
using UnityEngine;
using Verse;
using static Rimling.UI.UiUtil;

namespace Rimling.UI
{
    // Settings tab "Advanced": in-game MCP server for outside agents, debug options, full reset.
    public static class AdvancedSection
    {
        static bool showToken;
        static string portBuffer;
        static string copiedMsg;
        static float copiedUntil;

        public static void Draw(Listing_Standard l, RimlingSettings s)
        {
            var mcp = RimlingServices.Mcp;
            SubHeader(l, T("Rimling.UI.Adv.McpTitle"));
            Note(l, T("Rimling.UI.Adv.McpExplain"));
            bool en = s.mcpEnabled;
            l.CheckboxLabeled(T("Rimling.UI.Adv.McpEnabled"), ref en, T("Rimling.UI.Adv.McpEnabledTip"));
            if (en != s.mcpEnabled)
            {
                s.mcpEnabled = en;
                SettingsApplier.MarkSave();
                try { if (en) mcp?.Start(); else mcp?.Stop(); } catch (Exception e) { UiLog.Warn("mcp toggle", e); }
            }

            int port = s.mcpPort;
            if (portBuffer == null) portBuffer = port.ToString();
            l.TextFieldNumericLabeled(T("Rimling.UI.Adv.McpPort"), ref port, ref portBuffer, 0f, 65535f);
            if (port != s.mcpPort) { s.mcpPort = port; SettingsApplier.MarkSave(); }
            Note(l, T("Rimling.UI.Adv.McpPortNote"));

            if (mcp == null) { Note(l, T("Rimling.UI.Adv.McpMissing"), Warn); }
            else
            {
                bool running = false; string url = null, token = null;
                try { running = mcp.Running; url = mcp.Url; token = mcp.Token; } catch (Exception e) { UiLog.Warn("mcp state", e); }
                Note(l, running ? T("Rimling.UI.Adv.McpRunning") : T("Rimling.UI.Adv.McpStopped"), running ? Good : Grey);
                if (s.mcpEnabled && Widgets.ButtonText(l.GetRect(28f).LeftPart(0.4f), T("Rimling.UI.Adv.McpRestart")))
                {
                    SettingsApplier.Flush(true);
                    try { mcp.Stop(); mcp.Start(); } catch (Exception e) { UiLog.Warn("mcp restart", e); }
                }
                if (running && !string.IsNullOrEmpty(url))
                {
                    CopyRow(l, T("Rimling.UI.Adv.McpUrl"), url, url);
                    CopyRow(l, T("Rimling.UI.Adv.McpToken"), showToken ? token : Mask(token), token, true);
                    var r = l.GetRect(28f);
                    if (Widgets.ButtonText(r.LeftPart(0.6f), T("Rimling.UI.Adv.McpCopyClaude")))
                        Copy("claude mcp add --transport http rimling " + url + " --header \"Authorization: Bearer " + token + "\"");
                    Note(l, T("Rimling.UI.Adv.McpClaudeNote"));
                }
            }
            if (!string.IsNullOrEmpty(copiedMsg) && Time.realtimeSinceStartup < copiedUntil) Note(l, copiedMsg, Good);

            // Optional file with address + token so other AI programs on this computer can connect by themselves
            // (the Mcp module writes/removes it within ~0.5 s of a change and removes it when the game stops).
            bool file = s.mcpWriteConnectionFile;
            l.CheckboxLabeled(T("Rimling.UI.Adv.McpFile"), ref file, T("Rimling.UI.Adv.McpFileTip"));
            if (file != s.mcpWriteConnectionFile) { s.mcpWriteConnectionFile = file; SettingsApplier.MarkSave(); }
            Note(l, T("Rimling.UI.Adv.McpFileNote"));

            SubHeader(l, T("Rimling.UI.Adv.DebugTitle"));
            bool dbg = s.debugLog;
            l.CheckboxLabeled(T("Rimling.UI.Adv.DebugLog"), ref dbg, T("Rimling.UI.Adv.DebugLogTip"));
            if (dbg != s.debugLog) { s.debugLog = dbg; SettingsApplier.MarkSave(); }
            bool slog = s.sessionLog;
            l.CheckboxLabeled(T("Rimling.UI.Adv.SessionLog"), ref slog, T("Rimling.UI.Adv.SessionLogTip", SessionLog.Folder ?? "?"));
            if (slog != s.sessionLog) { s.sessionLog = slog; SettingsApplier.MarkSave(); }
            Note(l, T("Rimling.UI.Adv.AuditNote", SessionLog.Folder ?? "?"));
            if (!string.IsNullOrEmpty(SessionLog.LastError)) Note(l, T("Rimling.UI.Adv.AuditError", SessionLog.LastError), Warn);
            bool tps = s.hideBridgeTpsCounter;
            l.CheckboxLabeled(T("Rimling.UI.Adv.HideTps"), ref tps, T("Rimling.UI.Adv.HideTpsTip"));
            if (tps != s.hideBridgeTpsCounter) { s.hideBridgeTpsCounter = tps; SettingsApplier.MarkSave(); }

            DiagnosticsSection.Draw(l, s);

            SubHeader(l, T("Rimling.UI.Adv.ResetTitle"));
            Note(l, T("Rimling.UI.Adv.ResetNote"));
            if (Widgets.ButtonText(l.GetRect(30f).LeftPart(0.4f), T("Rimling.UI.Adv.Reset")))
                Find.WindowStack.Add(Dialog_MessageBox.CreateConfirmation(T("Rimling.UI.Adv.ResetConfirm"), () => ResetAll(s), true, T("Rimling.UI.Adv.ResetTitle")));
        }

        static string Mask(string token)
        {
            if (string.IsNullOrEmpty(token)) return "";
            return token.Length <= 6 ? "******" : token.Substring(0, 4) + new string('*', Math.Min(20, token.Length - 4));
        }

        static void CopyRow(Listing_Standard l, string caption, string shown, string copyValue, bool secret = false)
        {
            var r = l.GetRect(26f);
            Widgets.Label(r.LeftPart(0.2f), caption);
            var vr = new Rect(r.x + r.width * 0.2f, r.y, r.width * 0.8f - (secret ? 170f : 86f), r.height);
            Text.WordWrap = false;
            Widgets.Label(vr, shown ?? "");
            Text.WordWrap = true;
            if (secret && Widgets.ButtonText(new Rect(r.xMax - 168f, r.y, 80f, 24f), showToken ? T("Rimling.UI.Hide") : T("Rimling.UI.Show"))) showToken = !showToken;
            if (Widgets.ButtonText(new Rect(r.xMax - 84f, r.y, 84f, 24f), T("Rimling.UI.Copy"))) Copy(copyValue);
        }

        static void Copy(string text)
        {
            try
            {
                GUIUtility.systemCopyBuffer = text ?? "";
                copiedMsg = T("Rimling.UI.Adv.Copied");
                copiedUntil = Time.realtimeSinceStartup + 4f;
            }
            catch (Exception e) { UiLog.Warn("copy", e); }
        }

        // Puts every setting back to its default value (keys included) and opens the setup assistant.
        public static void ResetAll(RimlingSettings s)
        {
            try
            {
                var fresh = new RimlingSettings();
                foreach (var f in typeof(RimlingSettings).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (f.IsInitOnly || f.IsLiteral) continue;
                    f.SetValue(s, f.GetValue(fresh));
                }
                portBuffer = null;
                BehaviourSection.ResetBuffers();
                ClearFieldBuffers();
                SettingsApplier.MarkApi();
                SettingsApplier.MarkCli();
                SettingsApplier.Flush(true);
                try { RimlingServices.Creature?.ReloadSkin(); } catch { }
                try { if (s.mcpEnabled) { RimlingServices.Mcp?.Stop(); RimlingServices.Mcp?.Start(); } } catch { }
                Find.WindowStack.Add(new Dialog_RimlingSetup());
            }
            catch (Exception e) { UiLog.Warn("reset settings", e); }
        }
    }
}
