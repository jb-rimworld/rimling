using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Rimling.Core;
using RimWorld;
using Verse;

namespace Rimling.Tools.Editors
{
    internal static class ProgressionSetup
    {
        const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        public static bool Category(Page p) => p?.GetType().FullName == "ProgressionStorytellers.Page_SelectStorytellerCategory";
        public static bool Roster(Page p) => p?.GetType().FullName == "ProgressionStorytellers.Page_StorytellerRoster";
        public static JsonValue Describe(Page p)
        {
            var o = JsonValue.NewObject();
            if (Category(p))
            {
                var members = p.GetType().GetField("members", Flags)?.GetValue(p) as IDictionary;
                var choices = JsonValue.NewArray();
                if (members != null) foreach (DictionaryEntry e in members)
                    if (e.Value is IList list && list.Count > 0) choices.Add(JsonValue.Of(e.Key.ToString()));
                o.Set("categories", choices).Set("next", "setup_next_page with category exactly as listed");
            }
            else if (Roster(p))
            {
                var roster = p.GetType().GetField("roster", Flags)?.GetValue(p) as IEnumerable;
                o.Set("storytellers", JsonValue.ArrayOf(roster?.Cast<StorytellerDef>().Select(x => x.defName) ?? Enumerable.Empty<string>()))
                    .Set("next", "setup_next_page with storyteller defName, then configure difficulty on the native storyteller page");
            }
            return o;
        }
        public static ToolResult Navigate(Page p, JsonValue a)
        {
            if (!Category(p) && !Roster(p)) return null;
            if (Category(p))
            {
                var method = p.GetType().GetMethod("OpenCategory", Flags);
                var type = method?.GetParameters().FirstOrDefault()?.ParameterType;
                string requested = a.GetString("category", "");
                var choices = Describe(p)["categories"];
                if (type == null || !type.IsEnum || !choices.Arr.Any(x => x.AsString() == requested))
                    return ToolResult.Fail("invalid_args", "Select category from: " + choices.ToJson());
                method.Invoke(p, new[] { Enum.Parse(type, requested) });
                return ToolResult.Success("Opened native Progression Storytellers category.")
                    .WithChange("Rimling.Auto3.SetupSelectionChanged".Translate(requested).Resolve());
            }
            var field = p.GetType().GetField("selected", Flags);
            var roster = p.GetType().GetField("roster", Flags)?.GetValue(p) as IEnumerable;
            var selected = roster?.Cast<StorytellerDef>().FirstOrDefault(x => x.defName == a.GetString("storyteller", ""));
            if (field == null || selected == null) return ToolResult.Fail("invalid_args", "Give storyteller defName from get_setup_state.progression.storytellers.");
            field.SetValue(p, selected); // exactly the roster button's selection; navigation uses the page's virtual checks
            return null;
        }
    }
}
