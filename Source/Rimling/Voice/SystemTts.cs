using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Voice
{
    // Free, offline text-to-speech using the operating system's own voice. Each chunk runs one short process
    // that writes a WAV to the temp folder, which we then decode.
    //   macOS:   /usr/bin/say -v <voice> -o x.wav --data-format=LEI16@22050 -f x.txt
    //            (verified on macOS 27: WAV with a JUNK chunk before "fmt ", ~1.7 s per sentence; voice list
    //            via `say -v ?`, names may carry a localized suffix like "Anna (Deutsch (Deutschland))" — the
    //            short name "Anna" works for -v)
    //   Windows: PowerShell + System.Speech.Synthesis.SpeechSynthesizer.SetOutputToWaveFile (script passed as
    //            -EncodedCommand; ~1 s start-up per chunk)
    //   Linux:   espeak-ng / espeak -w x.wav -f x.txt when installed, otherwise unavailable.
    // Text goes through a temp file so no quoting of user text is ever needed.
    public sealed class SystemTts : TtsEngineBase
    {
        public enum HostOs { Unknown, Mac, Windows, Linux }
        public static HostOs Os { get; private set; } = HostOs.Unknown;

        sealed class MacVoice { public string Name, Short, Locale; }
        static List<MacVoice> macVoices;                      // lazy, filled on a worker
        static readonly object macLock = new object();
        static readonly Dictionary<string, string> chosenByLocale = new Dictionary<string, string>();
        static readonly Regex macLine = new Regex(@"^(?<name>.+?)\s+(?<loc>[a-z]{2,3}_[A-Za-z0-9]{2,4})\s+#", RegexOptions.Compiled);

        static readonly Dictionary<string, string[]> macPreferred = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "de_DE", new[] { "Anna", "Petra", "Helena", "Markus", "Yannick" } },
            { "en_US", new[] { "Samantha", "Ava", "Allison", "Susan", "Alex", "Tom" } },
            { "en_GB", new[] { "Daniel", "Kate", "Serena" } },
            { "fr_FR", new[] { "Thomas", "Amélie", "Audrey", "Aurélie" } },
            { "es_ES", new[] { "Mónica", "Monica", "Jorge" } }, { "es_MX", new[] { "Paulina", "Juan" } },
            { "it_IT", new[] { "Alice", "Federica", "Luca" } }, { "pt_BR", new[] { "Luciana", "Felipe" } }, { "pt_PT", new[] { "Joana" } },
            { "nl_NL", new[] { "Xander", "Claire" } }, { "pl_PL", new[] { "Zosia" } }, { "ru_RU", new[] { "Milena", "Yuri" } },
            { "ja_JP", new[] { "Kyoko", "Otoya" } }, { "ko_KR", new[] { "Yuna" } }, { "zh_CN", new[] { "Tingting", "Ting-Ting" } },
            { "zh_TW", new[] { "Meijia", "Mei-Jia" } }, { "sv_SE", new[] { "Alva" } }, { "nb_NO", new[] { "Nora" } },
            { "da_DK", new[] { "Sara" } }, { "fi_FI", new[] { "Satu" } }, { "tr_TR", new[] { "Yelda" } }, { "cs_CZ", new[] { "Zuzana" } },
            { "hu_HU", new[] { "Mariska" } }, { "ro_RO", new[] { "Ioana" } }, { "sk_SK", new[] { "Laura" } }, { "uk_UA", new[] { "Lesya" } },
            { "el_GR", new[] { "Melina" } }, { "ca_ES", new[] { "Montse" } }, { "vi_VN", new[] { "Linh" } },
        };

        // Novelty/joke voices shipped with macOS: never auto-selected.
        static readonly HashSet<string> macNovelty = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Albert", "Bad News", "Bahh", "Bells", "Boing", "Bubbles", "Cellos", "Deranged", "Good News", "Hysterical", "Jester",
            "Organ", "Pipe Organ", "Superstar", "Trinoids", "Whisper", "Wobble", "Zarvox", "Fred", "Junior", "Kathy", "Ralph",
            "Grandma", "Grandpa", "Rocko",
        };

        readonly string locale;
        public override string Id => "system";
        public override string LogName => "computer voice (" + Os + ", " + locale + ")";

        SystemTts(string locale) { this.locale = string.IsNullOrEmpty(locale) ? "en_US" : locale; }

        // MAIN THREAD (Application.platform); called once from VoiceModule.Init.
        public static void DetectPlatform()
        {
            try
            {
                switch (Application.platform)
                {
                    case RuntimePlatform.OSXPlayer: case RuntimePlatform.OSXEditor: Os = HostOs.Mac; break;
                    case RuntimePlatform.WindowsPlayer: case RuntimePlatform.WindowsEditor: Os = HostOs.Windows; break;
                    case RuntimePlatform.LinuxPlayer: case RuntimePlatform.LinuxEditor: Os = HostOs.Linux; break;
                    default: Os = HostOs.Unknown; break;
                }
            }
            catch { Os = HostOs.Unknown; }
        }

        // MAIN THREAD
        public static SystemTts Create(string locale)
        {
            var e = new SystemTts(locale);
            e.DisplayName = "Rimling.Voice.Engine.System".Translate();
            return e;
        }

        public static bool Available() => ExecutablePath() != null;

        // The program does not come and go while the game runs; cached after the first successful lookup
        // (a failed lookup is retried at most every 30 s, e.g. after the player installed espeak-ng).
        static string exeCache;
        static DateTime exeMissUntil = DateTime.MinValue;

        static string ExecutablePath()
        {
            if (exeCache != null) return exeCache;
            var now = DateTime.UtcNow;
            if (now < exeMissUntil) return null;
            string p = FindExecutable();
            if (p != null) exeCache = p;
            else exeMissUntil = now.AddSeconds(30);
            return p;
        }

        static string FindExecutable()
        {
            switch (Os)
            {
                case HostOs.Mac: return File.Exists("/usr/bin/say") ? "/usr/bin/say" : null;
                case HostOs.Windows:
                {
                    try
                    {
                        string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                        if (File.Exists(p)) return p;
                    }
                    catch { }
                    return null;
                }
                case HostOs.Linux: return FindOnPath("espeak-ng") ?? FindOnPath("espeak");
                default: return null;
            }
        }

        static string FindOnPath(string exe)
        {
            var dirs = new List<string> { "/usr/bin", "/usr/local/bin", "/bin" };
            try { var path = Environment.GetEnvironmentVariable("PATH"); if (!string.IsNullOrEmpty(path)) dirs.AddRange(path.Split(':')); } catch { }
            foreach (var d in dirs)
            {
                try { var p = Path.Combine(d, exe); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }

        public override bool IsReady(out string whyNot)
        {
            if (Available()) { whyNot = null; return true; }
            whyNot = (Os == HostOs.Linux ? "Rimling.Voice.Tts.NoSystemVoiceLinux" : "Rimling.Voice.Tts.NoSystemVoice").Translate();
            return false;
        }

        public override TtsAudio Synthesize(string text, string voice, string languageCode)
        {
            ClearError();
            string exe = ExecutablePath();
            if (exe == null) return Fail(VoiceErrorKind.NotConfigured, "no system voice program");
            if (string.IsNullOrWhiteSpace(text)) return Fail(VoiceErrorKind.NoAudio, "empty text");
            string loc = !string.IsNullOrEmpty(languageCode) && languageCode.Contains("_") ? languageCode : locale;

            string dir = Path.Combine(Path.GetTempPath(), "Rimling");
            string id = Guid.NewGuid().ToString("N");
            string txt = Path.Combine(dir, id + ".txt");
            string wav = Path.Combine(dir, id + ".wav");
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(txt, text, new UTF8Encoding(false));
                string args;
                switch (Os)
                {
                    case HostOs.Mac:
                    {
                        string v = ChooseMacVoice(loc, voice);
                        args = (v != null ? "-v " + ProcessRunner.Quote(v) + " " : "") + "-o " + ProcessRunner.Quote(wav) + " --data-format=LEI16@22050 -f " + ProcessRunner.Quote(txt);
                        break;
                    }
                    case HostOs.Windows:
                        args = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(WindowsScript(txt, wav, LanguageCodes.IsoOfLocale(loc), voice)));
                        break;
                    default:
                        args = "-v " + EspeakVoice(loc) + " -w " + ProcessRunner.Quote(wav) + " -f " + ProcessRunner.Quote(txt);
                        break;
                }
                var r = ProcessRunner.Run(exe, args, 30000, Cancel);
                if (r.Cancelled) return Fail(VoiceErrorKind.Cancelled, "cancelled");
                if (r.TimedOut) return Fail(VoiceErrorKind.Timeout, "system voice took longer than 30 s");
                if (r.Error != null || r.ExitCode != 0 || !File.Exists(wav))
                    return Fail(VoiceErrorKind.Process, r.Error ?? FirstLine(r.StdErr) ?? ("exit code " + r.ExitCode));
                var bytes = File.ReadAllBytes(wav);
                if (!AudioUtil.TryDecodeWav(bytes, out var samples, out int rate, out int ch, out var err))
                    return Fail(VoiceErrorKind.Unsupported, "system voice WAV: " + err);
                if (samples.Length == 0) return Fail(VoiceErrorKind.NoAudio, "system voice produced no audio");
                return new TtsAudio { Samples = samples, SampleRate = rate, Channels = ch, CostUsd = 0 };
            }
            catch (Exception e) { return Fail(VoiceErrorKind.Process, e.Message); }
            finally
            {
                try { if (File.Exists(txt)) File.Delete(txt); } catch { }
                try { if (File.Exists(wav)) File.Delete(wav); } catch { }
            }
        }

        static string FirstLine(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            var line = s.Trim().Split('\n')[0].Trim();
            return line.Length > 160 ? line.Substring(0, 160) : line;
        }

        // ---------- macOS ----------

        // WORKER: lists installed voices once (`say -v ?`).
        static List<MacVoice> MacVoices()
        {
            lock (macLock)
            {
                if (macVoices != null) return macVoices;
                var list = new List<MacVoice>();
                var r = ProcessRunner.Run("/usr/bin/say", "-v ?", 10000, default(System.Threading.CancellationToken));
                if (r.Ok)
                {
                    foreach (var raw in r.StdOut.Split('\n'))
                    {
                        var m = macLine.Match(raw.TrimEnd());
                        if (!m.Success) continue;
                        string name = m.Groups["name"].Value.Trim();
                        int p = name.IndexOf(" (", StringComparison.Ordinal);
                        list.Add(new MacVoice { Name = name, Short = p > 0 ? name.Substring(0, p) : name, Locale = m.Groups["loc"].Value });
                    }
                }
                else VoiceLog.Warn("say-list", "could not list macOS voices: " + (r.Error ?? FirstLine(r.StdErr) ?? "exit " + r.ExitCode));
                macVoices = list;
                return list;
            }
        }

        // WORKER: warms the voice list so the first sentence is not delayed by `say -v ?`.
        public static void Prefetch()
        {
            if (Os == HostOs.Mac) { try { MacVoices(); } catch { } }
        }

        static string ChooseMacVoice(string locale, string requested)
        {
            var voices = MacVoices();
            if (!string.IsNullOrWhiteSpace(requested))
            {
                foreach (var v in voices)
                    if (string.Equals(v.Short, requested, StringComparison.OrdinalIgnoreCase) || string.Equals(v.Name, requested, StringComparison.OrdinalIgnoreCase))
                        return v.Short;
            }
            lock (chosenByLocale)
            {
                if (chosenByLocale.TryGetValue(locale, out var cached)) return cached;
            }
            string pick = null;
            if (macPreferred.TryGetValue(locale, out var prefs))
                foreach (var name in prefs)
                {
                    foreach (var v in voices) if (v.Locale == locale && string.Equals(v.Short, name, StringComparison.OrdinalIgnoreCase)) { pick = v.Short; break; }
                    if (pick != null) break;
                }
            if (pick == null)
                foreach (var v in voices) if (v.Locale == locale && !macNovelty.Contains(v.Short)) { pick = v.Short; break; }
            if (pick == null)
            {
                string iso = LanguageCodes.IsoOfLocale(locale);
                foreach (var v in voices) if (LanguageCodes.IsoOfLocale(v.Locale) == iso && !macNovelty.Contains(v.Short)) { pick = v.Short; break; }
            }
            // null → let `say` use the system default voice
            lock (chosenByLocale) chosenByLocale[locale] = pick;
            VoiceLog.Debug("macOS voice for " + locale + ": " + (pick ?? "(system default)"));
            return pick;
        }

        // ---------- Windows ----------

        static string PsQuote(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        static string WindowsScript(string txt, string wav, string iso, string voice)
        {
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("Add-Type -AssemblyName System.Speech");
            sb.AppendLine("$s = New-Object System.Speech.Synthesis.SpeechSynthesizer");
            sb.AppendLine("$want = " + PsQuote(voice));
            sb.AppendLine("$lang = " + PsQuote(iso));
            sb.AppendLine("$vs = @($s.GetInstalledVoices() | Where-Object { $_.Enabled })");
            sb.AppendLine("$pick = $null");
            sb.AppendLine("if ($want) { $pick = $vs | Where-Object { $_.VoiceInfo.Name -eq $want } | Select-Object -First 1 }");
            sb.AppendLine("if (-not $pick) { $pick = $vs | Where-Object { $_.VoiceInfo.Culture.Name -like ($lang + '*') } | Select-Object -First 1 }");
            sb.AppendLine("if ($pick) { $s.SelectVoice($pick.VoiceInfo.Name) }");
            sb.AppendLine("$fmt = New-Object System.Speech.AudioFormat.SpeechAudioFormatInfo(22050, [System.Speech.AudioFormat.AudioBitsPerSample]::Sixteen, [System.Speech.AudioFormat.AudioChannel]::Mono)");
            sb.AppendLine("$s.SetOutputToWaveFile(" + PsQuote(wav) + ", $fmt)");
            sb.AppendLine("$t = [System.IO.File]::ReadAllText(" + PsQuote(txt) + ", [System.Text.Encoding]::UTF8)");
            sb.AppendLine("$s.Speak($t)");
            sb.AppendLine("$s.SetOutputToNull()");
            sb.AppendLine("$s.Dispose()");
            return sb.ToString();
        }

        // ---------- Linux ----------

        static string EspeakVoice(string locale)
        {
            string iso = LanguageCodes.IsoOfLocale(locale);
            switch (locale)
            {
                case "en_US": return "en-us";
                case "en_GB": return "en-gb";
                case "pt_BR": return "pt-br";
                case "es_MX": return "es-419";
                case "zh_CN": return "cmn";
                case "zh_TW": return "cmn";
            }
            return Regex.IsMatch(iso, "^[a-z]{2,3}$") ? iso : "en";
        }
    }
}
