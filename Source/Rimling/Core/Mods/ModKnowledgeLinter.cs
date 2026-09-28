using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Rimling.Core.Mods
{
    // Notes describe mechanics; structured recipes additionally carry checkable tool contracts.
    // This proves a schema match, never installed-mod behavior, resource availability or test success.
    public static class ModKnowledgeLinter
    {
        public static JsonValue CheckRecipe(JsonValue recipe)
        {
            string name=recipe?.GetString("tool"); var result=JsonValue.NewObject().Set("tool",name);
            var def=ToolRegistry.Get(name);
            if(def==null) return result.Set("status","unavailable").Set("reason","Tool is not registered in this runtime.");
            var args=StrictJson.Parse(recipe?["args"]?.ToJson());
            string error=ToolArguments.Validate(def,ToolArguments.Normalize(def,args));
            if(error!=null) return result.Set("status","invalid_schema").Set("reason",error);
            result.Set("status","schema_valid").Set("mutates",def.ForCall(args).Mutates).Set("tier",def.Tier.ToString());
            result["args"]=args;
            return result.Set("evidence","Schema checked only; replace placeholder ids and inspect live native availability before executing.");
        }
        public static JsonValue Inspect(ModKnowledgeEntry entry)
        {
            var result=JsonValue.NewObject(); var recipes=JsonValue.NewArray();
            foreach(var recipe in entry.Recipes) recipes.Add(CheckRecipe(recipe));
            result["recipes"]=recipes;
            var warnings=JsonValue.NewArray(); string prose=entry.Rimling ?? "";
            if(Regex.IsMatch(prose,@"list_defs[^\n.]*\btype=ThingDef",RegexOptions.IgnoreCase)) warnings.Add(JsonValue.Of("list_defs uses category names, not CLR type ThingDef; use get_mod_info section=defs def_type=ThingDef or category=building/storage/item."));
            if(prose.Contains("ui_click") || prose.Contains("ui_*")) warnings.Add(JsonValue.Of("UI fallback is not available to fair autopilot; inspect typed native adapters. Manual UI access is not evidence of an integrated gameplay action."));
            if(prose.Contains("set_mod_setting")) warnings.Add(JsonValue.Of("Mod settings are configuration, not ordinary gameplay; fair autopilot cannot change them."));
            result["warnings"]=warnings;
            result.Set("notes_are_execution_proof",false).Set("compatibility_is_gameplay_test",false);
            return result;
        }
    }
}
