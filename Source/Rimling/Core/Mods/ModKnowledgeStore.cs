using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Verse;

namespace Rimling.Core.Mods
{
    // One curated note about a mod (<Rimling root>/ModKnowledge/<packageid>.json). Every field except PackageId is
    // optional; missing text fields are null, missing lists are empty.
    public sealed class ModKnowledgeEntry
    {
        public int Schema = 1;
        public string PackageId;
        public string Name;
        public string WorkshopId;
        public List<string> Aliases = new List<string>();
        public string KnowledgeDate;        // YYYY-MM-DD: when the note was written
        public string ModUpdated;           // YYYY-MM-DD: the mod version the note describes
        public List<string> GameVersions = new List<string>();
        public string Category;             // overhaul|framework|library|content|qol|ui|performance|faction|race|storyteller|translation|textures|other
        public string Size;                 // small|medium|large
        public string Summary;
        public string Guide;                // how to play with it
        public string Rimling;              // tips for Rimling's own tools
        public List<string> KeyDefs = new List<string>();
        public List<string> Tabs = new List<string>();
        public string Settings;
        public string CompatStatus;         // ok|minor|issues|incompatible|untested
        public string CompatTested;
        public string CompatNotes;
        public string SourceFile;
        public List<JsonValue> Recipes = new List<JsonValue>();

        public bool HasGuide => !string.IsNullOrWhiteSpace(Guide);
        public DateTime? ModUpdatedDate => ModKnowledgeStore.ParseDate(ModUpdated);
        public DateTime? KnowledgeDateParsed => ModKnowledgeStore.ParseDate(KnowledgeDate);
    }

    // Loads the curated mod notes lazily: the folder is indexed once (file names only), and a file is parsed the first
    // time a running mod with that package id asks for it. Never throws; broken files are skipped with one warning.
    public static class ModKnowledgeStore
    {
        public const string FolderName = "ModKnowledge";
        public static readonly string[] Categories = { "overhaul", "framework", "library", "content", "qol", "ui", "performance", "faction", "race", "storyteller", "translation", "textures", "other" };
        public static readonly string[] Sizes = { "small", "medium", "large" };
        public static readonly string[] CompatStates = { "ok", "minor", "issues", "incompatible", "untested" };

        static readonly object gate = new object();
        static Dictionary<string, string> fileIndex;                    // normalized package id -> file path
        static readonly Dictionary<string, ModKnowledgeEntry> parsed = new Dictionary<string, ModKnowledgeEntry>();   // null value = broken file
        static string folder;

        // <Rimling mod root>/ModKnowledge (null when the mod root is unknown).
        public static string Folder
        {
            get
            {
                if (folder != null) return folder;
                try
                {
                    string root = RimlingMod.Content?.RootDir;
                    if (string.IsNullOrEmpty(root))
                    {
                        var asm = typeof(ModKnowledgeStore).Assembly;
                        foreach (var p in LoadedModManager.RunningModsListForReading)
                            if (p?.assemblies?.loadedAssemblies != null && p.assemblies.loadedAssemblies.Contains(asm)) { root = p.RootDir; break; }
                    }
                    if (!string.IsNullOrEmpty(root)) folder = Path.Combine(root, FolderName);
                }
                catch (Exception e) { RLog.Exception("mod knowledge folder", e); }
                return folder;
            }
        }

        // Forget everything (files are read again on the next use).
        public static void Invalidate()
        {
            lock (gate) { fileIndex = null; parsed.Clear(); }
        }

        // Number of note files in the folder (not all of them belong to running mods).
        public static int FileCount { get { lock (gate) { EnsureIndex(); return fileIndex.Count; } } }

        // Lower case, trimmed, without the "_steam"/"_copy" suffixes RimWorld (or mod managers) add to duplicates.
        public static string NormalizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "";
            string s = id.Trim().ToLowerInvariant();
            if (s.EndsWith(".json", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 5);
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (var suffix in new[] { "_steam", "_copy" })
                    if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.Ordinal)) { s = s.Substring(0, s.Length - suffix.Length); changed = true; }
            }
            return s;
        }

        // The note for a package id, or null. Parses the file on first request.
        public static ModKnowledgeEntry For(string packageId)
        {
            string key = NormalizeId(packageId);
            if (key.Length == 0) return null;
            lock (gate)
            {
                if (parsed.TryGetValue(key, out var hit)) return hit;
                EnsureIndex();
                ModKnowledgeEntry entry = null;
                if (fileIndex.TryGetValue(key, out var path))
                {
                    try
                    {
                        entry = Parse(File.ReadAllText(path), out var error);
                        if (entry == null) RLog.Warn("mod knowledge: skipped " + Path.GetFileName(path) + ": " + error);
                        else
                        {
                            entry.SourceFile = path;
                            if (NormalizeId(entry.PackageId) != key)
                                RLog.Debug("mod knowledge: " + Path.GetFileName(path) + " names packageId '" + entry.PackageId + "'; used for '" + key + "' by its file name");
                        }
                    }
                    catch (Exception e) { RLog.Warn("mod knowledge: could not read " + Path.GetFileName(path) + ": " + e.Message); entry = null; }
                }
                parsed[key] = entry;
                return entry;
            }
        }

        static void EnsureIndex()
        {
            if (fileIndex != null) return;
            var idx = new Dictionary<string, string>();
            try
            {
                string dir = Folder;
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    foreach (var f in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
                    {
                        string key = NormalizeId(Path.GetFileNameWithoutExtension(f));
                        if (key.Length > 0 && !idx.ContainsKey(key)) idx[key] = f;
                    }
                }
            }
            catch (Exception e) { RLog.Warn("mod knowledge: could not list the folder: " + e.Message); }
            fileIndex = idx;
        }

        // Parses one note (schema 1). null + error when it is not a JSON object or has no packageId.
        public static ModKnowledgeEntry Parse(string json, out string error)
        {
            error = null;
            JsonValue o;
            try { o = JsonValue.Parse(json); } catch (Exception e) { error = e.Message; return null; }
            if (o == null || !o.IsObject) { error = "not a JSON object"; return null; }
            string id = Text(o, "packageId");
            if (string.IsNullOrWhiteSpace(id)) { error = "packageId is missing"; return null; }
            var e2 = new ModKnowledgeEntry
            {
                Schema = o.GetInt("schema", 1),
                PackageId = id.Trim(),
                Name = Text(o, "name"),
                WorkshopId = Text(o, "workshopId"),
                Aliases = List(o, "aliases"),
                KnowledgeDate = Text(o, "knowledgeDate"),
                ModUpdated = Text(o, "modUpdated"),
                GameVersions = List(o, "gameVersions"),
                Category = OneOf(Text(o, "category"), Categories),
                Size = OneOf(Text(o, "size"), Sizes),
                Summary = Text(o, "summary"),
                Guide = Text(o, "guide"),
                Rimling = Text(o, "rimling"),
                KeyDefs = List(o, "keyDefs"),
                Tabs = List(o, "tabs"),
                Settings = Text(o, "settings"),
            };
            if (o["recipes"]?.IsArray == true) foreach (var recipe in o["recipes"].Arr) if (recipe?.IsObject == true) e2.Recipes.Add(recipe);
            var compat = o["compat"];
            if (compat != null && compat.IsObject)
            {
                e2.CompatStatus = OneOf(Text(compat, "status"), CompatStates);
                e2.CompatTested = Text(compat, "tested");
                e2.CompatNotes = Text(compat, "notes");
            }
            return e2;
        }

        static string Text(JsonValue o, string key)
        {
            var v = o?[key];
            if (v == null || v.IsNull) return null;
            if (v.IsArray) return string.Join("\n", v.Arr.Where(x => x != null && !x.IsNull).Select(x => x.AsString("")).Where(s => s.Length > 0));   // tolerate text given as lines
            var s = v.AsString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        static List<string> List(JsonValue o, string key)
        {
            var res = new List<string>();
            foreach (var s in o.GetStringList(key)) { var t = s?.Trim(); if (!string.IsNullOrEmpty(t) && !res.Contains(t)) res.Add(t); }
            return res;
        }

        static string OneOf(string value, string[] allowed)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string v = value.Trim().ToLowerInvariant();
            return Array.IndexOf(allowed, v) >= 0 ? v : null;
        }

        // "YYYY-MM-DD" (a longer ISO timestamp is cut to its date) -> UTC date, or null.
        public static DateTime? ParseDate(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            string t = s.Trim();
            if (t.Length > 10) t = t.Substring(0, 10);
            if (DateTime.TryParseExact(t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d))
                return DateTime.SpecifyKind(d.Date, DateTimeKind.Utc);
            return null;
        }

        public static string FormatDate(DateTime? d) => d.HasValue ? d.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "?";

        // Extra days a file-time date must be newer than the note before it counts: file times are download/copy
        // times (always a bit after the real update), Steam's own update time is exact.
        public const int FileDateToleranceDays = 3;

        // Staleness: the note describes the mod version of entry.ModUpdated (or, without it, the state at
        // entry.KnowledgeDate). If the mod on this computer was updated on a later day, the note may be outdated.
        // localFromSteam = the local date comes from Steam's workshop manifest (exact) rather than file times.
        public static bool IsPossiblyOutdated(ModKnowledgeEntry e, DateTime? localUpdated, bool localFromSteam, out string note)
        {
            note = null;
            if (e == null || !localUpdated.HasValue) return false;
            var reference = e.ModUpdatedDate ?? e.KnowledgeDateParsed;
            if (!reference.HasValue) return false;
            var local = localUpdated.Value.ToUniversalTime().Date;
            int tolerance = localFromSteam ? 0 : FileDateToleranceDays;
            if (local <= reference.Value.Date.AddDays(tolerance)) return false;
            note = "Rimling's notes are from " + (string.IsNullOrEmpty(e.KnowledgeDate) ? "an unknown date" : e.KnowledgeDate) +
                   " for the version of " + (string.IsNullOrEmpty(e.ModUpdated) ? FormatDate(reference) : e.ModUpdated) +
                   "; this mod was updated on " + FormatDate(local) + " - check the live facts.";
            return true;
        }
    }
}
