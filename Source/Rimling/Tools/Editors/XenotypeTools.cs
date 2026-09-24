using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    // A xenotype choice for a starting colonist: a built-in XenotypeDef, a saved custom xenotype, or "any non-archite".
    internal sealed class XenotypeChoice
    {
        public XenotypeDef Def;
        public CustomXenotype Custom;
        public bool AnyNonArchite;
        public string Label => Custom != null ? Custom.name : Def != null ? Def.label : "any non-archite";
        public string LabelLocal
        {
            get
            {
                if (Custom != null) return Custom.name;
                if (Def != null) return Def.LabelCap;
                try { return "AnyNonArchite".Translate().CapitalizeFirst(); } catch { return "any non-archite"; }
            }
        }

        // Writes the choice into a generation request exactly like the vanilla xenotype menu (CharacterCardUtility.SetupGenerationRequest).
        public PawnGenerationRequest ApplyTo(PawnGenerationRequest req)
        {
            if (AnyNonArchite)
            {
                req.ForcedXenotype = null; req.ForcedCustomXenotype = null;
                req.AllowedXenotypes = DefDatabase<XenotypeDef>.AllDefs.Where(x => !x.Archite && x != XenotypeDefOf.Baseliner).ToList();
                req.ForceBaselinerChance = 0.5f;
            }
            else
            {
                req.ForcedXenotype = Def; req.ForcedCustomXenotype = Custom; req.AllowedXenotypes = null; req.ForceBaselinerChance = 0f;
            }
            return req;
        }
    }

    // Xenotype tools (Biotech DLC): list_genes, list_xenotypes, create_xenotype, apply_xenotype.
    [RimlingToolProvider]
    public static class XenotypeTools
    {
        static readonly Regex ValidSymbol = new Regex("^[\\p{L}0-9 '\\-]*$");

        public static void Register()
        {
            if (!ModsConfig.BiotechActive) return;

            Kit.Reg(new ToolDef
            {
                Name = "list_genes",
                Description = "List genes for designing a xenotype: id, label, category, complexity (cpx), metabolism (met, negative = eats more), archite capsules (arc), exclusion tags " +
                              "(genes sharing a tag conflict unless marked random), prerequisite gene. filter accepts several keywords separated by commas (any may match; also searches descriptions). " +
                              "TIP: call ONCE with compact=true to get ALL genes as short lines (id|label|category|cpx|met|arc|excl) instead of searching many times.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'compact':{'type':'boolean','description':'One short line per gene, up to 300 genes in one call.'},'filter':{'type':'string'},'category':{'type':'string','description':'Gene category defName or label, e.g. Hair, Melee, Psychic.'}," +
                    "'include_archite':{'type':'boolean','description':'Default true. Archite genes need ignore_restrictions in create_xenotype.'},'offset':{'type':'integer'},'limit':{'type':'integer','description':'Default 40, max 100.'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = ListGenes
            });
            Kit.Reg(new ToolDef
            {
                Name = "list_xenotypes",
                Description = "List built-in xenotypes and the player's saved custom xenotypes (names usable in apply_xenotype and edit_starting_pawn xenotype).",
                ParametersSchema = Kit.J("{'type':'object','properties':{'include_genes':{'type':'boolean'}}}"),
                Tier = ToolTier.Observe, Scope = ToolScope.Any, Mutates = false,
                Execute = ListXenotypes
            });
            Kit.Reg(new ToolDef
            {
                Name = "create_xenotype",
                Description = "Design and save a custom xenotype (like the vanilla xenotype editor; it then appears in the xenotype menu). Rules: 1-40 character name, at least one gene, prerequisites present, " +
                              "no conflicting genes, metabolism total at least -5. ignore_restrictions=true allows archite genes, conflicts and extreme metabolism (the vanilla ignore restrictions checkbox). " +
                              "Use apply_xenotype afterwards to give it to a starting colonist.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'name':{'type':'string'},'genes':{'type':'array','items':{'type':'string'}}," +
                    "'inheritable':{'type':'boolean','description':'true = germline (endogenes, passed to children), false = xenogenes. Default true.'},'icon':{'type':'string','description':'XenotypeIconDef defName, optional.'}," +
                    "'ignore_restrictions':{'type':'boolean'},'overwrite':{'type':'boolean','description':'Replace an existing custom xenotype with the same name.'}},'required':['name','genes']}"),
                Tier = ToolTier.Help, Scope = ToolScope.Any, Mutates = true,
                Execute = CreateXenotype, Preview = PreviewCreate
            });
            Kit.Reg(new ToolDef
            {
                Name = "apply_xenotype",
                Description = "Give a starting colonist a xenotype on the colonist page. Like the vanilla xenotype menu, the colonist is regenerated with it (name, traits and skills change); " +
                              "the choice is kept for later rerolls. xenotype: built-in defName or label, custom xenotype name, or any_non_archite.",
                ParametersSchema = Kit.J("{'type':'object','properties':{'pawn':{'type':'integer','description':'Colonist index from get_setup_state.'},'xenotype':{'type':'string'}},'required':['pawn','xenotype']}"),
                Tier = ToolTier.Help, Scope = ToolScope.PreGame, Mutates = true,
                Execute = ApplyXenotype, Preview = PreviewApply
            });
        }

        // ---------- shared ----------
        internal static XenotypeChoice Resolve(string q, out string error)
        {
            error = null;
            if (!ModsConfig.BiotechActive) { error = "The Biotech DLC is not active, so there are no xenotypes."; return null; }
            if (string.IsNullOrWhiteSpace(q)) { error = "Missing xenotype."; return null; }
            var n = Kit.Norm(q);
            if (n == "anynonarchite" || n == "any" || n == "random") return new XenotypeChoice { AnyNonArchite = true };
            List<CustomXenotype> customs;
            try { customs = CharacterCardUtility.CustomXenotypesForReading.ToList(); } catch { customs = new List<CustomXenotype>(); }
            var custom = customs.FirstOrDefault(c => string.Equals(c.name, q.Trim(), StringComparison.OrdinalIgnoreCase)) ?? customs.FirstOrDefault(c => Kit.Norm(c.name) == n);
            var def = Kit.FindDef<XenotypeDef>(q, "xenotype", out var defErr);
            if (def != null && (custom == null || string.Equals(def.defName, q.Trim(), StringComparison.OrdinalIgnoreCase))) return new XenotypeChoice { Def = def };
            if (custom != null) return new XenotypeChoice { Custom = custom };
            error = defErr + (customs.Count > 0 ? " Custom xenotypes: " + Kit.Join(customs.Select(c => c.name)) + "." : "");
            return null;
        }

        static string Biostats(List<GeneDef> genes, out int cpx, out int met, out int arc)
        {
            cpx = met = arc = 0;
            foreach (var g in genes.NonOverriddenGenes(true).Distinct()) { cpx += g.biostatCpx; met += g.biostatMet; arc += g.biostatArc; }
            return "complexity " + cpx + ", metabolism " + met + (arc > 0 ? ", archites " + arc : "");
        }

        // ---------- list_genes ----------
        static ToolResult ListGenes(ToolContext ctx, JsonValue a)
        {
            var pool = GeneUtility.GenesInOrder.ToList();
            var catQ = a.GetString("category");
            if (!string.IsNullOrWhiteSpace(catQ))
            {
                var cats = pool.Select(g => g.displayCategory).Where(c => c != null).Distinct().ToList();
                var cat = Kit.Find(cats, catQ, c => new[] { c.defName, c.label }, c => c.defName, "gene category", out var err);
                if (cat == null) return ToolResult.Fail("not_found", err);
                pool = pool.Where(g => g.displayCategory == cat).ToList();
            }
            if (!a.GetBool("include_archite", true)) pool = pool.Where(g => g.biostatArc <= 0).ToList();
            var words = (a.GetString("filter") ?? "").Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => Kit.Norm(w)).Where(w => w.Length > 0).ToList();
            if (words.Count > 0)
                pool = pool.Where(g => words.Any(w => Kit.Norm(g.defName).Contains(w) || Kit.Norm(g.label).Contains(w) || Kit.Norm(g.description ?? "").Contains(w))).ToList();
            if (a.GetBool("compact"))
            {
                var sb = new System.Text.StringBuilder();
                foreach (var g in pool.Take(300))
                {
                    sb.Append(g.defName).Append('|').Append(g.label).Append('|').Append(g.displayCategory?.defName ?? "").Append('|')
                      .Append(g.biostatCpx).Append('|').Append(g.biostatMet).Append('|').Append(g.biostatArc > 0 ? g.biostatArc.ToString() : "")
                      .Append('|').Append(g.exclusionTags.NullOrEmpty() ? "" : string.Join(",", g.exclusionTags)).Append('\n');
                }
                var cd = JsonValue.NewObject().Set("format", "id|label|category|cpx|met|arc|excl").Set("genes", sb.ToString());
                return ToolResult.Success(Math.Min(300, pool.Count) + " of " + pool.Count + " genes (compact).", cd);
            }
            Kit.Paging(a, 40, 100, out int offset, out int limit);
            var page = pool.Skip(offset).Take(limit).ToList();
            var arr = JsonValue.NewArray();
            foreach (var g in page)
            {
                var o = JsonValue.NewObject().Set("id", g.defName).Set("label", g.label).Set("cat", g.displayCategory?.defName ?? "").Set("cpx", g.biostatCpx).Set("met", g.biostatMet);
                if (g.biostatArc > 0) o.Set("arc", g.biostatArc);
                if (!g.exclusionTags.NullOrEmpty()) o["excl"] = Kit.StrArr(g.exclusionTags);
                if (g.prerequisite != null) o.Set("needs", g.prerequisite.defName);
                if (g.RandomChosen) o.Set("random", true);
                arr.Add(o);
            }
            var data = JsonValue.NewObject();
            data["genes"] = arr;
            if (string.IsNullOrWhiteSpace(catQ) && offset == 0)
                data["categories"] = Kit.StrArr(GeneUtility.GenesInOrder.Where(g => g.displayCategory != null).GroupBy(g => g.displayCategory).Select(gr => gr.Key.defName + " (" + gr.Count() + ")"));
            string more = offset + page.Count < pool.Count ? " More: offset " + (offset + page.Count) + "." : "";
            return ToolResult.Success("Genes " + (pool.Count == 0 ? 0 : offset + 1) + "-" + (offset + page.Count) + " of " + pool.Count + "." + more, data);
        }

        // ---------- list_xenotypes ----------
        static ToolResult ListXenotypes(ToolContext ctx, JsonValue a)
        {
            bool genes = a.GetBool("include_genes");
            var builtIn = JsonValue.NewArray();
            foreach (var x in DefDatabase<XenotypeDef>.AllDefs.OrderByDescending(x => x.displayPriority))
            {
                var o = JsonValue.NewObject().Set("id", x.defName).Set("label", x.label).Set("inheritable", x.inheritable);
                if (x.Archite) o.Set("archite", true);
                if (genes) o["genes"] = Kit.StrArr(x.genes.Select(g => g.defName)); else o.Set("gene_count", x.genes.Count);
                builtIn.Add(o);
            }
            var custom = JsonValue.NewArray();
            try
            {
                foreach (var c in CharacterCardUtility.CustomXenotypesForReading)
                {
                    var o = JsonValue.NewObject().Set("name", c.name).Set("inheritable", c.inheritable);
                    if (genes) o["genes"] = Kit.StrArr(c.genes.Where(g => g != null).Select(g => g.defName)); else o.Set("gene_count", c.genes.Count);
                    custom.Add(o);
                }
            }
            catch (Exception e) { RLog.Debug("list_xenotypes custom: " + e.Message); }
            var data = JsonValue.NewObject();
            data["built_in"] = builtIn; data["custom"] = custom;
            return ToolResult.Success(builtIn.Count + " built-in and " + custom.Count + " custom xenotypes.", data);
        }

        // ---------- create_xenotype ----------
        sealed class CreatePlan { public string Name, Path; public List<GeneDef> Genes; public bool Inheritable, Exists; public XenotypeIconDef Icon; public string Stats; public int Cpx, Met; public List<string> Warnings = new List<string>(); }

        static CreatePlan ParseCreate(JsonValue a, out string error)
        {
            error = null;
            var p = new CreatePlan { Name = a.GetString("name", "").Trim(), Inheritable = a.GetBool("inheritable", true) };
            if (p.Name.Length == 0 || p.Name.Length > 40) { error = "name must be 1-40 characters."; return null; }
            if (!ValidSymbol.IsMatch(p.Name)) { error = "name may only contain letters, digits, spaces, apostrophes and dashes."; return null; }
            bool ignore = a.GetBool("ignore_restrictions");
            var palette = GeneUtility.GenesInOrder;
            var genes = new List<GeneDef>();
            foreach (var q in Kit.StrList(a, "genes"))
            {
                var g = Kit.Find(palette, q, x => new[] { x.defName, x.label }, x => x.defName + " (" + x.label + ")", "gene", out error);
                if (g == null) return null;
                if (!genes.Contains(g)) genes.Add(g);
            }
            if (genes.Count == 0) { error = "Give at least one gene (see list_genes)."; return null; }
            if (!ignore)
            {
                var arch = genes.Where(g => g.biostatArc > 0).ToList();
                if (arch.Count > 0) { error = "Archite genes (" + Kit.Join(arch.Select(g => g.defName)) + ") need ignore_restrictions=true."; return null; }
            }
            var missing = genes.FirstOrDefault(g => g.prerequisite != null && !genes.Contains(g.prerequisite));
            if (missing != null) { error = missing.defName + " needs " + missing.prerequisite.defName + " as well."; return null; }
            for (int i = 0; i < genes.Count; i++)
                for (int j = i + 1; j < genes.Count; j++)
                    if (!genes[i].RandomChosen && !genes[j].RandomChosen && genes[i].ConflictsWith(genes[j]))
                    {
                        if (!ignore) { error = genes[i].defName + " and " + genes[j].defName + " conflict; keep only one (or ignore_restrictions=true; then the gene that comes first in the game gene order stays active)."; return null; }
                        p.Warnings.Add(genes[i].defName + " and " + genes[j].defName + " conflict; only one will be active.");
                    }
            p.Stats = Biostats(genes, out p.Cpx, out int met, out int arc);
            p.Met = met;
            var range = GeneTuning.BiostatRange;
            if (met < range.TrueMin && !ignore) { error = "Metabolism would be " + met + "; the minimum is " + range.TrueMin + ". Add genes with positive metabolism or remove costly ones."; return null; }
            if (ignore)
            {
                if (arc > 0 && p.Inheritable) p.Warnings.Add("Archite genes in an inheritable xenotype break the normal limits.");
                if (met > range.TrueMax) p.Warnings.Add("Metabolism " + met + " exceeds the normal maximum " + range.TrueMax + ".");
                else if (met < range.TrueMin) p.Warnings.Add("Metabolism " + met + " is below the normal minimum " + range.TrueMin + ".");
            }
            var iconQ = a.GetString("icon");
            if (!string.IsNullOrWhiteSpace(iconQ)) { p.Icon = Kit.FindDef<XenotypeIconDef>(iconQ, "xenotype icon", out error); if (p.Icon == null) return null; }
            p.Icon = p.Icon ?? XenotypeIconDefOf.Basic;
            genes.SortGeneDefs();
            p.Genes = genes;
            p.Path = GenFilePaths.AbsFilePathForXenotype(GenFile.SanitizedFileName(p.Name));
            p.Exists = File.Exists(p.Path);
            if (p.Exists && !a.GetBool("overwrite")) { error = "A custom xenotype named '" + p.Name + "' already exists. Use another name or overwrite=true."; return null; }
            if (!p.Exists && GenFilePaths.AllCustomXenotypeFiles.Count() >= 200) { error = "There are already 200 custom xenotypes; the game allows no more."; return null; }
            return p;
        }

        static string PreviewCreate(ToolContext ctx, JsonValue a)
        {
            var p = ParseCreate(a, out var err);
            if (p == null) return Kit.Blocked(err);
            return Kit.T(p.Exists ? "Rimling.Editors.Xeno.PreviewOverwrite" : "Rimling.Editors.Xeno.Preview", p.Name, p.Genes.Count, p.Cpx, p.Met);
        }

        static ToolResult CreateXenotype(ToolContext ctx, JsonValue a)
        {
            if (Current.ProgramState != ProgramState.Playing && !PreGame.CheckReady(false, out var busy)) return ToolResult.Fail("unavailable", busy);
            var p = ParseCreate(a, out var err);
            if (p == null) return ToolResult.Fail("invalid_args", err);
            byte[] oldBytes = null;
            try { if (p.Exists) oldBytes = File.ReadAllBytes(p.Path); } catch { }
            var cx = new CustomXenotype { name = p.Name, inheritable = p.Inheritable, iconDef = p.Icon };
            cx.genes.AddRange(p.Genes);
            try { GameDataSaveLoader.SaveXenotype(cx, p.Path); }
            catch (Exception e) { return ToolResult.Fail("failed", "Saving the xenotype failed: " + e.Message); }
            if (!File.Exists(p.Path)) return ToolResult.Fail("failed", "Saving the xenotype failed (see the game log).");
            CharacterCardUtility.cachedCustomXenotypes = null;

            var data = JsonValue.NewObject().Set("name", p.Name).Set("inheritable", p.Inheritable).Set("stats", p.Stats);
            data["genes"] = Kit.StrArr(p.Genes.Select(g => g.defName));
            var res = ToolResult.Success("Saved custom xenotype '" + p.Name + "' (" + p.Genes.Count + " genes, " + p.Stats + "). " + Kit.Join(p.Warnings, " ") +
                                         (PreGame.HasPawns ? " Use apply_xenotype to give it to a colonist." : ""), data);
            res.Changes.Add(Kit.T(p.Exists ? "Rimling.Editors.Xeno.Overwritten" : "Rimling.Editors.Xeno.Created", p.Name, p.Genes.Count));
            string path = p.Path; bool existed = p.Exists;
            res.WithUndo(() =>
            {
                if (existed && oldBytes != null) File.WriteAllBytes(path, oldBytes);
                else if (!existed && File.Exists(path)) File.Delete(path);
                CharacterCardUtility.cachedCustomXenotypes = null;
            }, Kit.T(existed ? "Rimling.Editors.Xeno.UndoOverwrite" : "Rimling.Editors.Xeno.UndoCreate", p.Name));
            return res;
        }

        // ---------- apply_xenotype ----------
        static bool ParseApply(JsonValue a, out int index, out XenotypeChoice choice, out string error)
        {
            index = -1; choice = null;
            if (!StartingPawnOps.CheckPawnStage(out error)) return false;
            if (!StartingPawnOps.TryIndex(a, "pawn", out index, out error)) return false;
            choice = Resolve(a.GetString("xenotype"), out error);
            return choice != null;
        }

        static string PreviewApply(ToolContext ctx, JsonValue a)
        {
            if (!ParseApply(a, out int i, out var choice, out var err)) return Kit.Blocked(err);
            return Kit.T("Rimling.Editors.Xeno.ApplyPreview", PawnDescriber.Name(PreGame.Pawns[i]), choice.LabelLocal);
        }

        static ToolResult ApplyXenotype(ToolContext ctx, JsonValue a)
        {
            if (!PreGame.CheckReady(true, out var err)) return ToolResult.Fail("unavailable", err);
            if (!ParseApply(a, out int i, out var choice, out err)) return ToolResult.Fail("invalid_args", err);
            string oldName = PawnDescriber.Name(PreGame.Pawns[i]);
            Pawn p;
            try { p = StartingPawnOps.Regenerate(i, req => choice.ApplyTo(req)); }
            catch (Exception e) { RLog.Exception("apply_xenotype", e); return ToolResult.Fail("failed", "Regenerating the colonist failed: " + e.Message); }
            var res = ToolResult.Success("Colonist " + i + " (" + oldName + ") was regenerated as " + choice.Label + ": now " + PawnDescriber.Name(p) + ". Later rerolls keep this xenotype.",
                                         PawnDescriber.Compact(p, i, PreGame.StartingCount));
            res.Changes.Add(Kit.T("Rimling.Editors.Xeno.Applied", oldName, choice.LabelLocal, PawnDescriber.Name(p)));
            return res;
        }
    }
}
