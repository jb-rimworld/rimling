using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace Rimling.Core.Mods
{
    // What Rimling knows about one running mod: metadata, local update date, content facts from its defs, the curated
    // note (if any) and - computed on first request - facts about its code.
    public sealed class ModInfo
    {
        public ModContentPack Pack;
        public int Index;                        // load order position (0 = first)
        public string Name = "?";
        public string PackageId = "";            // as the game uses it (lower case, may end in "_steam")
        public string PackageIdPlayerFacing = "";
        public string Author;
        public string WorkshopId;
        public string RootDir;
        public List<string> SupportedVersions = new List<string>();
        public bool Official;                    // base game or DLC
        public bool IsCore;

        public DateTime? Updated;                // local "mod updated" date (UTC)
        public string UpdatedSource;             // "steam" (workshop manifest) | "files" (newest file time) | null
        public bool UpdatedFromSteam => UpdatedSource == "steam";

        // ---- content facts (auto-generated blueprints/frames/corpses/meat are not counted) ----
        public int DefCount;
        public int GeneratedSkipped;
        public List<KeyValuePair<string, int>> DefTypes = new List<KeyValuePair<string, int>>();   // by def class, biggest first
        public int Items, Weapons, Apparel, Plants, Creatures, Floors, Recipes, Jobs, Genes, Memes, Precepts,
                   Incidents, PawnKinds, Hediffs, Traits, OtherBuildings;
        public readonly List<ThingDef> BuildingDefs = new List<ThingDef>();          // in the Architect menu
        public readonly List<ThingDef> HumanlikeRaces = new List<ThingDef>();
        public readonly List<ResearchProjectDef> ResearchDefs = new List<ResearchProjectDef>();
        public readonly List<string> ResearchTabs = new List<string>();
        public readonly List<MainButtonDef> MainTabs = new List<MainButtonDef>();
        public readonly List<DesignationCategoryDef> ArchitectTabs = new List<DesignationCategoryDef>();
        public readonly List<WorkTypeDef> WorkTypes = new List<WorkTypeDef>();
        public readonly List<XenotypeDef> Xenotypes = new List<XenotypeDef>();
        public readonly List<FactionDef> Factions = new List<FactionDef>();
        public readonly List<StorytellerDef> Storytellers = new List<StorytellerDef>();
        public int PatchFiles;

        public readonly List<Mod> Handles = new List<Mod>();
        public string SettingsLabel;             // Mod.SettingsCategory(): the entry in Options > Mod settings
        public bool HasSettings => !string.IsNullOrEmpty(SettingsLabel);

        public ModKnowledgeEntry Knowledge;
        public bool Outdated;
        public string OutdatedNote;

        public string LiveSize = "small";
        public string Size => Knowledge?.Size ?? LiveSize;
        public string KnowledgeCategory => Knowledge?.Category;
        public int Buildings => BuildingDefs.Count;
        public int Research => ResearchDefs.Count;

        CodeFacts code;
        public CodeFacts Code => code ?? (code = CodeFacts.Scan(this));

        // Content, UI or gameplay mod whose content is worth looking up before use (not a library/translation/texture pack).
        public bool IsBigContent
        {
            get
            {
                if (Official || Size != "large") return false;
                var c = KnowledgeCategory;
                return c != "library" && c != "framework" && c != "translation" && c != "textures" && c != "performance";
            }
        }

        // "38 buildings, 12 recipes, 4 research, tab 'Factory', settings" (English, for the model).
        public string ShortFacts(int maxParts = 7)
        {
            var parts = new List<string>();
            void Add(int n, string one, string many) { if (n > 0) parts.Add(n + " " + (n == 1 ? one : many)); }
            Add(Buildings, "building", "buildings");
            Add(Floors, "floor", "floors");
            Add(Items, "item", "items");
            Add(Weapons, "weapon", "weapons");
            Add(Apparel, "apparel", "apparel");
            Add(Recipes, "recipe", "recipes");
            Add(Research, "research", "research");
            if (HumanlikeRaces.Count > 0) Add(HumanlikeRaces.Count, "race", "races");
            Add(Creatures - HumanlikeRaces.Count, "creature", "creatures");
            Add(Plants, "plant", "plants");
            Add(Genes, "gene", "genes");
            Add(Xenotypes.Count, "xenotype", "xenotypes");
            Add(Memes, "meme", "memes");
            Add(Precepts, "precept", "precepts");
            Add(Factions.Count, "faction", "factions");
            Add(Storytellers.Count, "storyteller", "storytellers");
            Add(Incidents, "event", "events");
            Add(Hediffs, "hediff", "hediffs");
            Add(Traits, "trait", "traits");
            var shown = parts.Take(maxParts).ToList();
            if (parts.Count > maxParts) shown.Add("...");
            foreach (var t in MainTabs.Take(2)) shown.Add("tab '" + DefLabel(t) + "'");
            foreach (var t in ArchitectTabs.Take(2)) shown.Add("architect '" + DefLabel(t) + "'");
            if (HasSettings) shown.Add("settings");
            if (shown.Count == 0)
            {
                if (DefCount > 0) shown.Add(DefCount + " defs");
                else if (PatchFiles > 0) shown.Add("patches only (" + PatchFiles + " files)");
                else shown.Add(Pack?.assemblies?.loadedAssemblies?.Count > 0 ? "code only" : "no content");
            }
            return string.Join(", ", shown);
        }

        public static string DefLabel(Def d)
        {
            if (d == null) return "?";
            string l = d.label;
            if (string.IsNullOrEmpty(l)) return d.defName;
            return char.ToUpperInvariant(l[0]) + l.Substring(1);
        }
    }

    // Facts from a mod's own assemblies (reflection, computed once per mod on first request).
    public sealed class CodeFacts
    {
        public sealed class Kind { public string Label; public int Count; public List<string> Names = new List<string>(); }

        public int Assemblies;
        public int Types;
        public List<string> AssemblyNames = new List<string>();
        public bool UsesHarmony;
        public int PatchedGameMethods;           // methods this mod's code patches with Harmony (any owner id)
        public List<string> ModClasses = new List<string>();
        public string SettingsType;
        public List<Kind> Kinds = new List<Kind>();

        static readonly KeyValuePair<Type, string>[] KindTypes =
        {
            new KeyValuePair<Type, string>(typeof(MainTabWindow), "main tab windows"),
            new KeyValuePair<Type, string>(typeof(ITab), "inspector tabs"),
            new KeyValuePair<Type, string>(typeof(Designator), "designators (architect tools)"),
            new KeyValuePair<Type, string>(typeof(Gizmo), "gizmos/commands (buttons)"),
            new KeyValuePair<Type, string>(typeof(ThingComp), "thing comps"),
            new KeyValuePair<Type, string>(typeof(HediffComp), "hediff comps"),
            new KeyValuePair<Type, string>(typeof(WorkGiver), "work givers"),
            new KeyValuePair<Type, string>(typeof(GameComponent), "game components"),
            new KeyValuePair<Type, string>(typeof(WorldComponent), "world components"),
            new KeyValuePair<Type, string>(typeof(MapComponent), "map components"),
            new KeyValuePair<Type, string>(typeof(ModSettings), "settings classes"),
        };

        internal static CodeFacts Scan(ModInfo m)
        {
            var f = new CodeFacts();
            var kinds = KindTypes.Select(k => new Kind { Label = k.Value }).ToArray();
            try
            {
                var asms = m.Pack?.assemblies?.loadedAssemblies;
                if (asms != null)
                {
                    foreach (var asm in asms)
                    {
                        if (asm == null) continue;
                        f.Assemblies++;
                        try { f.AssemblyNames.Add(asm.GetName().Name); } catch { }
                        try { if (asm.GetReferencedAssemblies().Any(n => n.Name == "0Harmony")) f.UsesHarmony = true; } catch { }
                        foreach (var t in SafeTypes(asm))
                        {
                            f.Types++;
                            try
                            {
                                if (!t.IsClass || t.IsAbstract || t.IsGenericTypeDefinition) continue;
                                for (int i = 0; i < KindTypes.Length; i++)
                                {
                                    if (!KindTypes[i].Key.IsAssignableFrom(t)) continue;
                                    kinds[i].Count++;
                                    if (kinds[i].Names.Count < 6) kinds[i].Names.Add(t.Name);
                                }
                            }
                            catch { }   // a type whose base type lives in a missing optional dependency
                        }
                        f.PatchedGameMethods += ModCatalog.HarmonyPatchedMethods(asm);
                    }
                }
                foreach (var h in m.Handles)
                {
                    if (h == null) continue;
                    f.ModClasses.Add(h.GetType().Name);
                    var s = ModCatalog.SettingsOf(h);
                    if (s != null && f.SettingsType == null) f.SettingsType = s.GetType().Name;
                }
            }
            catch (Exception e) { RLog.Exception("mod code facts " + m.PackageId, e); }
            f.Kinds = kinds.Where(k => k.Count > 0).ToList();
            return f;
        }

        public static IEnumerable<Type> SafeTypes(Assembly asm)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types?.Where(t => t != null).ToArray() ?? new Type[0]; }
            catch { types = new Type[0]; }
            return types;
        }
    }

    // Live, lazily built picture of every running mod. Built on first use (MAIN THREAD) and cached for the rest of the
    // program run (the running mod list cannot change without a restart); Invalidate() rebuilds it on the next use.
    public static class ModCatalog
    {
        static readonly object gate = new object();
        static List<ModInfo> mods;
        static Dictionary<ModContentPack, ModInfo> byPack;
        static Dictionary<Assembly, ModInfo> byAssembly;
        static Dictionary<Assembly, int> harmonyByAssembly;
        public static double LastBuildMs { get; private set; }

        public static List<ModInfo> All
        {
            get
            {
                lock (gate)
                {
                    if (mods == null) Build();
                    return mods;
                }
            }
        }

        public static void Invalidate()
        {
            lock (gate) { mods = null; byPack = null; byAssembly = null; harmonyByAssembly = null; }
            ModKnowledgeStore.Invalidate();
        }

        public static ModInfo ForPack(ModContentPack p)
        {
            if (p == null) return null;
            var list = All;
            lock (gate) return byPack != null && byPack.TryGetValue(p, out var m) ? m : null;
        }

        public static ModInfo ForAssembly(Assembly a)
        {
            if (a == null) return null;
            var list = All;
            lock (gate) return byAssembly != null && byAssembly.TryGetValue(a, out var m) ? m : null;
        }

        // "RimWorld" for the game's own code, the mod's name for a mod assembly, null when unknown.
        public static string CodeOwnerName(Assembly a)
        {
            if (a == null) return null;
            if (a == typeof(Thing).Assembly) return "RimWorld";
            return ForAssembly(a)?.Name;
        }

        // The ModSettings instance a Mod handle loaded (null when the mod never called GetSettings).
        static readonly FieldInfo ModSettingsField = AccessTools.Field(typeof(Mod), "modSettings");
        public static ModSettings SettingsOf(Mod handle)
        {
            if (handle == null || ModSettingsField == null) return null;
            try { return ModSettingsField.GetValue(handle) as ModSettings; } catch { return null; }
        }

        // ---------- build ----------

        static void Build()
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var list = new List<ModInfo>();
            var packMap = new Dictionary<ModContentPack, ModInfo>();
            var asmMap = new Dictionary<Assembly, ModInfo>();
            var metas = new Dictionary<string, ModMetaData>(StringComparer.OrdinalIgnoreCase);
            try { foreach (var md in ModLister.AllInstalledMods) if (md != null && !string.IsNullOrEmpty(md.PackageId) && !metas.ContainsKey(md.PackageId)) metas[md.PackageId] = md; }
            catch (Exception e) { RLog.Exception("mod catalog: installed mods", e); }
            var acf = new AcfCache();

            List<ModContentPack> running;
            try { running = LoadedModManager.RunningModsListForReading.ToList(); } catch { running = new List<ModContentPack>(); }
            for (int i = 0; i < running.Count; i++)
            {
                var p = running[i];
                if (p == null) continue;
                ModInfo m;
                try { m = BuildOne(p, i, metas, acf); }
                catch (Exception e) { RLog.Exception("mod catalog: " + SafeName(p), e); m = new ModInfo { Pack = p, Index = i, Name = SafeName(p), PackageId = p.PackageId ?? "" }; }
                list.Add(m);
                packMap[p] = m;
                try { if (p.assemblies?.loadedAssemblies != null) foreach (var a in p.assemblies.loadedAssemblies) if (a != null && !asmMap.ContainsKey(a)) asmMap[a] = m; } catch { }
            }
            try
            {
                foreach (var h in LoadedModManager.ModHandles)
                {
                    if (h?.Content == null || !packMap.TryGetValue(h.Content, out var m)) continue;
                    m.Handles.Add(h);
                    if (m.SettingsLabel == null)
                    {
                        string cat = null;
                        try { cat = h.SettingsCategory(); } catch { }
                        if (!string.IsNullOrWhiteSpace(cat)) m.SettingsLabel = cat.Trim();
                    }
                }
            }
            catch (Exception e) { RLog.Exception("mod catalog: mod handles", e); }

            mods = list;
            byPack = packMap;
            byAssembly = asmMap;
            LastBuildMs = clock.Elapsed.TotalMilliseconds;
            RLog.Debug("mod catalog: " + list.Count + " mods, " + list.Count(x => x.Knowledge != null) + " with notes, built in " + (int)LastBuildMs + " ms");
        }

        static string SafeName(ModContentPack p) { try { return p.Name ?? p.PackageId ?? "?"; } catch { return "?"; } }

        static readonly MethodInfo GetPublishedFileIdM = typeof(ModMetaData).GetMethod("GetPublishedFileId", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);

        static ModInfo BuildOne(ModContentPack p, int index, Dictionary<string, ModMetaData> metas, AcfCache acf)
        {
            var m = new ModInfo { Pack = p, Index = index };
            m.Name = SafeName(p);
            m.PackageId = p.PackageId ?? "";
            try { m.PackageIdPlayerFacing = p.PackageIdPlayerFacing ?? m.PackageId; } catch { m.PackageIdPlayerFacing = m.PackageId; }
            try { m.RootDir = p.RootDir; } catch { }
            try { m.IsCore = p.IsCoreMod; m.Official = p.IsOfficialMod || m.IsCore; } catch { }

            ModMetaData meta = null;
            if (!metas.TryGetValue(m.PackageId, out meta)) { try { meta = p.ModMetaData; } catch { meta = null; } }
            if (meta != null)
            {
                m.Author = ReadString(meta, "AuthorsString", "Author");
                try
                {
                    var vs = meta.SupportedVersionsReadOnly;
                    if (vs != null) foreach (var v in vs) if (v != null) m.SupportedVersions.Add(v.Major + "." + v.Minor);
                }
                catch { }
                try
                {
                    var pfid = GetPublishedFileIdM?.Invoke(meta, null)?.ToString();
                    if (IsWorkshopId(pfid)) m.WorkshopId = pfid;
                }
                catch { }
            }

            // workshop id + local update date
            DirectoryInfo root = null;
            try { if (!string.IsNullOrEmpty(m.RootDir)) root = new DirectoryInfo(m.RootDir); } catch { }
            if (m.WorkshopId == null && root != null)
            {
                try
                {
                    string f = Path.Combine(root.FullName, "About", "PublishedFileId.txt");
                    if (File.Exists(f)) { var s = File.ReadAllText(f).Trim(); if (IsWorkshopId(s)) m.WorkshopId = s; }
                }
                catch { }
            }
            string acfPath = WorkshopAcfPath(root, out string folderId);
            if (m.WorkshopId == null && folderId != null) m.WorkshopId = folderId;
            if (!m.Official && root != null)
            {
                if (acfPath != null)
                {
                    var t = acf.TimeUpdated(acfPath, folderId ?? m.WorkshopId);
                    if (t.HasValue) { m.Updated = t; m.UpdatedSource = "steam"; }
                }
                if (!m.Updated.HasValue)
                {
                    var t = NewestFileTime(root);
                    if (t.HasValue) { m.Updated = t; m.UpdatedSource = "files"; }
                }
            }

            ScanDefs(m, p);
            try { m.PatchFiles = CountPatchFiles(p); } catch { }
            m.LiveSize = LiveSizeOf(m);

            // curated note
            try
            {
                m.Knowledge = ModKnowledgeStore.For(m.PackageId) ?? ModKnowledgeStore.For(m.PackageIdPlayerFacing);
                if (m.Knowledge != null)
                {
                    m.Outdated = ModKnowledgeStore.IsPossiblyOutdated(m.Knowledge, m.Updated, m.UpdatedFromSteam, out var note);
                    m.OutdatedNote = note;
                }
            }
            catch (Exception e) { RLog.Exception("mod knowledge " + m.PackageId, e); }
            return m;
        }

        static string ReadString(object o, params string[] props)
        {
            foreach (var name in props)
            {
                try
                {
                    var pi = o.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
                    var v = pi?.GetValue(o, null) as string;
                    if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
                }
                catch { }
            }
            return null;
        }

        static bool IsWorkshopId(string s)
        {
            if (string.IsNullOrEmpty(s) || s == "0" || s == ulong.MaxValue.ToString(CultureInfo.InvariantCulture) || s.Length > 20) return false;
            foreach (char c in s) if (c < '0' || c > '9') return false;
            return true;
        }

        // For a mod in <steamapps>/workshop/content/294100/<id>: the path of appworkshop_294100.acf, and <id>.
        static string WorkshopAcfPath(DirectoryInfo root, out string folderId)
        {
            folderId = null;
            try
            {
                var app = root?.Parent;
                var content = app?.Parent;
                var workshop = content?.Parent;
                if (app == null || content == null || workshop == null) return null;
                if (app.Name != "294100" || !string.Equals(content.Name, "content", StringComparison.OrdinalIgnoreCase)) return null;
                if (IsWorkshopId(root.Name)) folderId = root.Name;
                string path = Path.Combine(workshop.FullName, "appworkshop_294100.acf");
                return File.Exists(path) ? path : null;
            }
            catch { return null; }
        }

        // Newest file write time in About/ (else the mod's top folder). Never throws.
        static DateTime? NewestFileTime(DirectoryInfo root)
        {
            try
            {
                DateTime? best = null;
                var about = new DirectoryInfo(Path.Combine(root.FullName, "About"));
                var dir = about.Exists ? about : root;
                if (!dir.Exists) return null;
                foreach (var f in dir.GetFiles())
                {
                    var t = f.LastWriteTimeUtc;
                    if (!best.HasValue || t > best.Value) best = t;
                }
                return best;
            }
            catch { return null; }
        }

        // Patch XML files in the mod's load folders (counted on disk: the game drops its parsed patches after loading).
        static int CountPatchFiles(ModContentPack p)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            List<string> folders = null;
            try { folders = p.foldersToLoadDescendingOrder; } catch { }
            if (folders == null || folders.Count == 0) folders = new List<string> { p.RootDir };
            foreach (var folder in folders)
            {
                try
                {
                    if (string.IsNullOrEmpty(folder)) continue;
                    string dir = Path.Combine(folder, "Patches");
                    if (!Directory.Exists(dir)) continue;
                    foreach (var f in Directory.GetFiles(dir, "*.xml", SearchOption.AllDirectories))
                        seen.Add(f.Substring(dir.Length));
                }
                catch { }
            }
            return seen.Count;
        }

        // Implied defs the game generates for every building/creature (blueprints, frames, corpses, meat, minified
        // things, stone floors): not the mod's own content. Def.generated is read by reflection so the check also
        // works on game versions without that field (then blueprint/frame/corpse flags are used).
        static readonly FieldInfo GeneratedField = typeof(Def).GetField("generated", BindingFlags.Instance | BindingFlags.Public);
        public static bool IsAutoGenerated(Def d)
        {
            if (!(d is ThingDef) && !(d is TerrainDef)) return false;
            try
            {
                if (GeneratedField != null) return (bool)GeneratedField.GetValue(d);
                return d is ThingDef td && (td.IsBlueprint || td.IsFrame || td.IsCorpse);
            }
            catch { return false; }
        }

        static void ScanDefs(ModInfo m, ModContentPack p)
        {
            var typeCounts = new Dictionary<string, int>();
            var researchTabs = new HashSet<string>();
            IEnumerable<Def> defs;
            try { defs = p.AllDefs; } catch { return; }
            if (defs == null) return;
            foreach (var d in defs)
            {
                if (d == null) continue;
                try
                {
                    if (IsAutoGenerated(d)) { m.GeneratedSkipped++; continue; }
                    m.DefCount++;
                    string tn = d.GetType().Name;
                    typeCounts.TryGetValue(tn, out int c);
                    typeCounts[tn] = c + 1;
                    switch (d)
                    {
                        case ThingDef td:
                            if (td.category == ThingCategory.Building)
                            {
                                if (td.designationCategory != null) m.BuildingDefs.Add(td);
                                else m.OtherBuildings++;
                            }
                            else if (td.category == ThingCategory.Item)
                            {
                                if (td.IsWeapon) m.Weapons++;
                                else if (td.IsApparel) m.Apparel++;
                                else m.Items++;
                            }
                            else if (td.category == ThingCategory.Plant) m.Plants++;
                            else if (td.race != null)
                            {
                                m.Creatures++;
                                if (td.race.Humanlike) m.HumanlikeRaces.Add(td);
                            }
                            break;
                        case TerrainDef ter: if (ter.designationCategory != null) m.Floors++; break;
                        case RecipeDef _: m.Recipes++; break;
                        case ResearchProjectDef rp:
                            m.ResearchDefs.Add(rp);
                            try { if (rp.tab != null) researchTabs.Add(ModInfo.DefLabel(rp.tab)); } catch { }
                            break;
                        case MainButtonDef mb: m.MainTabs.Add(mb); break;
                        case DesignationCategoryDef dc: m.ArchitectTabs.Add(dc); break;
                        case WorkTypeDef wt: m.WorkTypes.Add(wt); break;
                        case JobDef _: m.Jobs++; break;
                        case GeneDef _: m.Genes++; break;
                        case XenotypeDef xd: m.Xenotypes.Add(xd); break;
                        case MemeDef _: m.Memes++; break;
                        case PreceptDef _: m.Precepts++; break;
                        case IncidentDef _: m.Incidents++; break;
                        case PawnKindDef _: m.PawnKinds++; break;
                        case FactionDef fd: m.Factions.Add(fd); break;
                        case HediffDef _: m.Hediffs++; break;
                        case TraitDef _: m.Traits++; break;
                        case StorytellerDef sd: m.Storytellers.Add(sd); break;
                    }
                }
                catch { }
            }
            m.DefTypes = typeCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();
            m.ResearchTabs.AddRange(researchTabs.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        }

        static string LiveSizeOf(ModInfo m)
        {
            int tabs = m.MainTabs.Count + m.ArchitectTabs.Count;
            int weight = m.DefCount + 2 * m.Buildings + 40 * tabs;
            if (m.DefCount >= 300 || m.Buildings >= 40 || weight >= 400) return "large";
            if (m.DefCount >= 40 || m.Buildings >= 8 || tabs > 0) return "medium";
            return "small";
        }

        // ---------- Harmony ----------

        // How many game methods the code in this assembly patches (computed for all assemblies at once, on first use).
        internal static int HarmonyPatchedMethods(Assembly asm)
        {
            if (asm == null) return 0;
            lock (gate)
            {
                if (harmonyByAssembly == null)
                {
                    var map = new Dictionary<Assembly, int>();
                    try
                    {
                        foreach (var method in Harmony.GetAllPatchedMethods().ToList())
                        {
                            Patches info;
                            try { info = Harmony.GetPatchInfo(method); } catch { continue; }
                            if (info == null) continue;
                            var owners = new HashSet<Assembly>();
                            foreach (var list in new[] { info.Prefixes, info.Postfixes, info.Transpilers, info.Finalizers })
                            {
                                if (list == null) continue;
                                foreach (var patch in list)
                                {
                                    try { var a = patch?.PatchMethod?.DeclaringType?.Assembly; if (a != null) owners.Add(a); } catch { }
                                }
                            }
                            foreach (var a in owners) { map.TryGetValue(a, out int n); map[a] = n + 1; }
                        }
                    }
                    catch (Exception e) { RLog.Exception("mod catalog: harmony patches", e); }
                    harmonyByAssembly = map;
                }
                return harmonyByAssembly.TryGetValue(asm, out int count) ? count : 0;
            }
        }

        // ---------- prompt ----------

        public const int PromptLineMax = 300;

        // One short [CONTEXT] line: counts plus the biggest content mods. null when the catalog is empty.
        public static string PromptLine()
        {
            var all = All;
            if (all == null || all.Count == 0) return null;
            int official = all.Count(m => m.Official);
            int known = all.Count(m => m.Knowledge != null);
            int user = all.Count - official;
            if (user == 0) return "Mods: none besides the base game" + (official > 1 ? " and its DLCs" : "") + ".";
            string head = "Mods: " + user + " active (+" + official + " official), Rimling knows " + known + ".";
            var big = all.Where(m => m.IsBigContent)
                         .OrderByDescending(m => m.Knowledge?.Size == "large")
                         .ThenByDescending(m => m.DefCount + 2 * m.Buildings)
                         .ToList();
            if (big.Count == 0) return head + " Use list_mods and get_mod_info for details.";
            const string tail = " (use get_mod_info before using their content; list_mods for all).";
            var sb = new StringBuilder(head).Append(" Large mods active: ");
            int shown = 0;
            for (int i = 0; i < big.Count; i++)
            {
                string n = Short(big[i].Name, 32);
                string sep = shown > 0 ? ", " : "";
                int restNote = (big.Count - i - 1) > 0 ? 12 : 0;   // room for " +N more"
                if (shown > 0 && sb.Length + sep.Length + n.Length + restNote + tail.Length > PromptLineMax) break;
                sb.Append(sep).Append(n);
                shown++;
            }
            if (shown < big.Count) sb.Append(" +").Append(big.Count - shown).Append(" more");
            sb.Append(tail);
            return sb.ToString();
        }

        static string Short(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "?";
            s = s.Replace('\n', ' ').Replace('\r', ' ').Trim();
            try { s = System.Text.RegularExpressions.Regex.Replace(s, "<[^>]{1,40}>", ""); } catch { }
            return s.Length <= n ? s : s.Substring(0, n - 1).TrimEnd() + "…";
        }

        // ---------- Steam workshop manifest ----------

        // Reads Valve's KeyValues text format of appworkshop_294100.acf once per catalog build.
        sealed class AcfCache
        {
            readonly Dictionary<string, Dictionary<string, long>> files = new Dictionary<string, Dictionary<string, long>>(StringComparer.OrdinalIgnoreCase);

            public DateTime? TimeUpdated(string acfPath, string id)
            {
                if (string.IsNullOrEmpty(acfPath) || string.IsNullOrEmpty(id)) return null;
                if (!files.TryGetValue(acfPath, out var map))
                {
                    map = new Dictionary<string, long>();
                    try { map = Parse(File.ReadAllText(acfPath)); }
                    catch (Exception e) { RLog.Debug("mod catalog: could not read the workshop manifest: " + e.Message); }
                    files[acfPath] = map;
                }
                if (!map.TryGetValue(id, out long unix) || unix <= 0) return null;
                try { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(unix); } catch { return null; }
            }

            // item id -> timeupdated; WorkshopItemDetails wins over WorkshopItemsInstalled.
            static Dictionary<string, long> Parse(string text)
            {
                var details = new Dictionary<string, long>();
                var installed = new Dictionary<string, long>();
                var stack = new List<string>();
                string pendingKey = null;
                int i = 0;
                while (i < text.Length)
                {
                    char c = text[i];
                    if (c == '"')
                    {
                        string tok = ReadQuoted(text, ref i);
                        if (pendingKey == null) { pendingKey = tok; continue; }
                        if (string.Equals(pendingKey, "timeupdated", StringComparison.OrdinalIgnoreCase) && stack.Count >= 2)
                        {
                            string section = stack[stack.Count - 2];
                            string id = stack[stack.Count - 1];
                            if (long.TryParse(tok, NumberStyles.Integer, CultureInfo.InvariantCulture, out long t))
                            {
                                if (string.Equals(section, "WorkshopItemDetails", StringComparison.OrdinalIgnoreCase)) details[id] = t;
                                else if (string.Equals(section, "WorkshopItemsInstalled", StringComparison.OrdinalIgnoreCase)) installed[id] = t;
                            }
                        }
                        pendingKey = null;
                        continue;
                    }
                    if (c == '{') { stack.Add(pendingKey ?? ""); pendingKey = null; i++; continue; }
                    if (c == '}') { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); pendingKey = null; i++; continue; }
                    if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') { while (i < text.Length && text[i] != '\n') i++; continue; }
                    i++;
                }
                foreach (var kv in installed) if (!details.ContainsKey(kv.Key)) details[kv.Key] = kv.Value;
                return details;
            }

            static string ReadQuoted(string s, ref int i)
            {
                var sb = new StringBuilder();
                i++;   // opening quote
                while (i < s.Length)
                {
                    char c = s[i++];
                    if (c == '"') break;
                    if (c == '\\' && i < s.Length) { sb.Append(s[i++]); continue; }
                    sb.Append(c);
                }
                return sb.ToString();
            }
        }
    }
}
