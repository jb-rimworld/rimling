using System;
using System.IO;
using System.Text;
using Rimling.Core;
using UnityEngine;
using Verse;

namespace Rimling.Cli
{
    // Platform detection and Rimling's private folders for the CLI engines.
    // CaptureOnMainThread() runs in CliModule.Init (Unity/Verse APIs are main-thread only).
    public static class CliPaths
    {
        public static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        static string saveDataRoot;
        static bool platformKnown, isWindows, isMac;

        public static void CaptureOnMainThread()
        {
            try { saveDataRoot = GenFilePaths.SaveDataFolderPath; }
            catch (Exception e) { RLog.Exception("cli: save data path", e); }
            try
            {
                var p = Application.platform;
                isWindows = p == RuntimePlatform.WindowsPlayer || p == RuntimePlatform.WindowsEditor;
                isMac = p == RuntimePlatform.OSXPlayer || p == RuntimePlatform.OSXEditor;
                platformKnown = true;
            }
            catch (Exception) { EnsurePlatform(); }
        }

        static void EnsurePlatform()
        {
            if (platformKnown) return;
            isWindows = Path.DirectorySeparatorChar == '\\';
            isMac = !isWindows && Directory.Exists("/System/Library/CoreServices");
            platformKnown = true;
        }

        public static bool IsWindows { get { EnsurePlatform(); return isWindows; } }
        public static bool IsMac { get { EnsurePlatform(); return isMac; } }
        public static bool IsLinux { get { EnsurePlatform(); return !isWindows && !isMac; } }

        public static string SaveDataRoot
        {
            get
            {
                if (string.IsNullOrEmpty(saveDataRoot))
                {
                    try { saveDataRoot = GenFilePaths.SaveDataFolderPath; } catch (Exception) { }
                }
                return string.IsNullOrEmpty(saveDataRoot) ? Path.Combine(Path.GetTempPath(), "RimWorld") : saveDataRoot;
            }
        }

        public static string RimlingRoot => Path.Combine(SaveDataRoot, "Rimling");
        public static string CliWorkRoot => Ensure(Path.Combine(RimlingRoot, "cli-work"));
        public static string WorkDir(CliKind k) => Ensure(Path.Combine(CliWorkRoot, CliKinds.FolderName(k)));
        public static string AgyHomeDir => Path.Combine(RimlingRoot, "agy-home");

        public static string UserHome
        {
            get
            {
                string h = IsWindows ? null : Environment.GetEnvironmentVariable("HOME");
                if (string.IsNullOrEmpty(h)) h = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return h ?? "";
            }
        }

        public static string Ensure(string dir)
        {
            try { Directory.CreateDirectory(dir); }
            catch (Exception e) { RLog.Exception("cli: create folder", e); }
            return dir;
        }

        public static void WriteText(string path, string content)
        {
            File.WriteAllText(path, content ?? "", Utf8NoBom);
        }
    }
}
