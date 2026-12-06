using System;
using System.Linq;
using System.Text;
using Verse;

namespace Rimling.Core
{
    // The text behind "Copy support report". It is meant to be pasted into a bug report, so it holds NO key (not even
    // part of one), no file path with the player's name, no chat or conversation text, no colony data. Everything
    // else that helps (versions, which parts started, which patches were skipped, what is set up in yes/no terms,
    // the last connection test as a word) is in. The finished text goes through Redact once more as a safety net.
    public static class SupportReport
    {
        public static string Build()
        {
            var sb = new StringBuilder();
            try { Header(sb); } catch (Exception e) { sb.AppendLine("(header failed: " + e.GetType().Name + ")"); }
            try { Setup(sb); } catch (Exception e) { sb.AppendLine("(setup section failed: " + e.GetType().Name + ")"); }
            try { Startup(sb); } catch (Exception e) { sb.AppendLine("(start-up section failed: " + e.GetType().Name + ")"); }
            try { Optional(sb); } catch (Exception e) { sb.AppendLine("(optional parts section failed: " + e.GetType().Name + ")"); }
            return Redact(sb.ToString());
        }

        static void Header(StringBuilder sb)
        {
            sb.AppendLine("Rimling support report (no keys, no chat text, no personal paths)");
            sb.AppendLine("Rimling: " + typeof(SupportReport).Assembly.GetName().Version);
            sb.AppendLine("Game: " + SafeGet(() => RimWorld.VersionControl.CurrentVersionString) + ", build for RimWorld " + Compat.GameCompat.GameVersion);
            sb.AppendLine("System: " + Environment.OSVersion.Platform + " " + Environment.OSVersion.Version);
            sb.AppendLine("Harmony: " + typeof(HarmonyLib.Harmony).Assembly.GetName().Version);
            sb.AppendLine("Active mods: " + SafeGet(() => ModsConfig.ActiveModsInLoadOrder.Count().ToString()));
            sb.AppendLine("Game language: " + SafeGet(() => LanguageDatabase.activeLanguage?.FriendlyNameEnglish ?? "?"));
        }

        static void Setup(StringBuilder sb)
        {
            var s = RimlingMod.Settings;
            sb.AppendLine();
            sb.AppendLine("== Setup ==");
            if (s == null) { sb.AppendLine("settings not loaded"); return; }
            sb.AppendLine("connection: " + s.billingPath + (s.billingPath == BillingPath.Cli ? " (" + s.cliKind + ")" : ""));
            sb.AppendLine("setup assistant: " + (s.firstRunDone ? "finished" : s.wizardDismissed ? "dismissed" : "not finished"));
            sb.AppendLine("OpenRouter key: " + YesNo(s.HasOpenRouterKey) + ", text model: " + Model(s.orTextModel) + ", backup: " + Model(s.orTextFallback));
            sb.AppendLine("own provider: address " + YesNo(!string.IsNullOrWhiteSpace(s.customTextBaseUrl)) + " (" + DescribeUrl(s.customTextBaseUrl) + "), key " + YesNo(!string.IsNullOrWhiteSpace(s.customTextKey)) + ", model: " + Model(s.customTextModel));
            sb.AppendLine("CLI program path override: " + YesNo(!string.IsNullOrWhiteSpace(s.cliPathOverride)) + " (state: " + Cli.CliOverrideRules.Word(Cli.CliLocator.OverrideState(s.cliKind, out _)) + "), model: " + Model(s.CliModelFor(s.cliKind)));
            sb.AppendLine("Claude-compatible provider key: " + YesNo(!string.IsNullOrWhiteSpace(s.cliCompatKey)) + ", preset: " + Model(s.cliCompatPreset));
            sb.AppendLine("mode: " + s.mode + ", approval: " + s.approvalMode + ", permissions: " + s.maxTier + ", personality: " + s.personality);
            sb.AppendLine("voice output: " + s.voiceOutput + ", microphone supported here: " + YesNo(Voice.VoiceService.MicSupported));
            sb.AppendLine("spending caps (USD per hour / day): " + s.capUsdPerHour.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " / " + s.capUsdPerDay.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
            sb.AppendLine("session log: " + OnOff(s.sessionLog) + ", debug log: " + OnOff(s.debugLog) + ", MCP server: " + OnOff(s.mcpEnabled));
            var test = ConnectionTestResult.Last;
            sb.AppendLine("last connection test: " + (test == null ? "never run" : test));
            foreach (CliKind k in Enum.GetValues(typeof(CliKind)))
            {
                var st = CliHealth.Get(k);
                if (st != null) sb.AppendLine("CLI " + k + ": " + (st.Found ? "found" : "not found") + (st.Found ? ", signed in: " + (st.LoggedIn.HasValue ? YesNo(st.LoggedIn.Value) : "unknown") : "") + (string.IsNullOrEmpty(st.Version) ? "" : ", version " + st.Version));
            }
        }

        static void Startup(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("== Start-up ==");
            int pOk = StartupReport.Count(StartupReport.AreaPatch, true), pBad = StartupReport.Count(StartupReport.AreaPatch, false);
            sb.AppendLine("patch classes applied: " + pOk + " of " + (pOk + pBad) + " (" + StartupReport.PatchMethodsApplied + " methods)");
            int mOk = StartupReport.Count(StartupReport.AreaModule, true), mBad = StartupReport.Count(StartupReport.AreaModule, false);
            sb.AppendLine("modules started: " + mOk + " of " + (mOk + mBad));
            foreach (var i in StartupReport.Snapshot())
                if (!i.Ok) sb.AppendLine("FAILED [" + i.Area + "] " + i.Name + ": " + i.Detail);
        }

        static void Optional(StringBuilder sb)
        {
            sb.AppendLine();
            sb.AppendLine("== Optional parts ==");
            string root = null;
            try { root = RimlingMod.Content?.RootDir; } catch { }
            bool wiki = false, knowledge = false;
            try { if (!string.IsNullOrEmpty(root)) { wiki = System.IO.File.Exists(System.IO.Path.Combine(System.IO.Path.Combine(root, "Wiki"), "wiki.json.gz")); knowledge = System.IO.Directory.Exists(System.IO.Path.Combine(root, "ModKnowledge")); } } catch { }
            sb.AppendLine("offline wiki file: " + YesNo(wiki) + ", mod knowledge notes: " + YesNo(knowledge));
            bool bridge = false;
            try { bridge = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "RimBridgeServer"); } catch { }
            sb.AppendLine("RimBridgeServer loaded: " + YesNo(bridge));
        }

        static string SafeGet(Func<string> f) { try { return f() ?? "?"; } catch { return "?"; } }
        static string YesNo(bool b) => b ? "yes" : "no";
        static string OnOff(bool b) => b ? "on" : "off";
        static string Model(string m) => string.IsNullOrWhiteSpace(m) ? "(none)" : m.Trim();

        // "local (127.0.0.1:11434)" for addresses on this computer; anything else only says it is a remote address:
        // a pasted address can carry a name, a password or a token.
        public static string DescribeUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "none";
            try
            {
                string u = url.Trim();
                if (!u.Contains("://")) u = "http://" + u;
                var uri = new Uri(u);
                string h = uri.Host;
                bool local = h == "localhost" || h == "127.0.0.1" || h == "::1" || h == "[::1]" || h == "0.0.0.0";
                return local ? "local (" + h + ":" + uri.Port + ")" : "remote address";
            }
            catch { return "unreadable"; }
        }

        // Exact secrets and key-shaped tokens (RLog.Redact), then the player's user name and profile folder.
        public static string Redact(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            text = RLog.Redact(text);
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home) && home.Length > 3) text = ReplaceNoCase(text, home, "~");
                string user = Environment.UserName;
                if (!string.IsNullOrEmpty(user) && user.Length >= 3) text = ReplaceNoCase(text, user, "<user>");
            }
            catch { }
            return text;
        }

        static string ReplaceNoCase(string text, string find, string with)
        {
            int i = 0;
            var sb = new StringBuilder();
            while (true)
            {
                int at = text.IndexOf(find, i, StringComparison.OrdinalIgnoreCase);
                if (at < 0) { sb.Append(text, i, text.Length - i); break; }
                sb.Append(text, i, at - i).Append(with);
                i = at + find.Length;
            }
            return sb.ToString();
        }
    }

    // Last "Test connection" outcome as one plain word plus the connection kind (never the provider's message text).
    public static class ConnectionTestResult
    {
        public static volatile string Last;
    }
}
