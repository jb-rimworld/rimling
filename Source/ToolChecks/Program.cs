using Rimling.Core;
using Rimling.Core.Mods;

static class Tests
{
    static int count;
    static void Check(bool ok,string name) { if(!ok) throw new Exception(name); count++; }
    static JsonValue J(string json) => StrictJson.Parse(json);
    static void Main()
    {
        var definition = new ToolDef { Name="modify", Mutates=true, Tier=ToolTier.Destructive, ParametersSchema="""
        {"type":"object","additionalProperties":false,"required":["action","ids"],"properties":{"action":{"type":"string","enum":["configure","list"]},"ids":{"type":"array","items":{"type":"string"}},"count":{"type":"integer","minimum":1,"maximum":5},"rows":{"type":"array","items":{"type":"object","required":["id"],"properties":{"id":{"type":"integer"}}}},"confirm":{"type":"boolean"},"map_id":{"type":"integer"},"expected_revision":{"type":"integer"}}}
        """,ReadActions=new HashSet<string>{"list"} };
        var normalized=ToolArguments.Normalize(definition,J("{\"action\":\"CONFIGURE\",\"ids\":123}"));
        Check(normalized.GetString("action")=="configure" && normalized["ids"].IsArray && ToolArguments.Validate(definition,normalized)==null,"legacy scalar reference normalized; enum canonicalized");
        Check(ToolArguments.Validate(definition,J("{\"action\":\"list\"}"))?.Contains("ids")==true,"missing required rejected");
        Check(ToolArguments.Validate(definition,J("{\"action\":\"list\",\"ids\":[],\"extra\":1}"))?.Contains("unknown")==true,"unexpected property rejected when additionalProperties false");
        Check(ToolArguments.Validate(definition,J("{\"action\":\"list\",\"ids\":[],\"count\":1.5}"))?.Contains("integer")==true,"fractional integer rejected");
        Check(ToolArguments.Validate(definition,J("{\"action\":\"list\",\"ids\":[],\"count\":7}"))?.Contains("maximum")==true,"range rejected");
        Check(ToolArguments.Validate(definition,J("{\"action\":\"list\",\"ids\":[],\"rows\":[{}]}"))?.Contains("id")==true,"nested required validated");
        ToolRegistry.Register(definition); ToolRegistry.Register(new ToolDef{Name="apply_actions",Mutates=true}); ToolCatalog.Register();
        string tool="invoke_tool"; var args=J("{\"tool\":\"modify\",\"args\":{\"action\":\"configure\",\"ids\":[\"a\"]},\"confirm\":true,\"map_id\":7,\"expected_revision\":8}");
        Check(ToolCatalog.Resolve(ref tool,ref args)==null && tool=="modify" && args.GetBool("confirm") && args.GetInt("map_id")==7 && args.GetInt("expected_revision")==8,"facade resolves permissions and preserves confirmation/map/freshness");
        Check(ToolRegistry.Get(tool).ForCall(args).Tier==ToolTier.Destructive,"facade does not replace real permission tier");
        tool="invoke_tool";args=J("{\"tool\":\"modify\",\"confirm\":true,\"args\":{\"confirm\":false}}");
        Check(ToolCatalog.Resolve(ref tool,ref args)==null && args.GetBool("confirm"),"outer confirmation cannot be disabled by inner false");
        tool="invoke_tool";args=J("{\"tool\":\"modify\",\"map_id\":1,\"args\":{\"map_id\":2}}");
        Check(ToolCatalog.Resolve(ref tool,ref args)?.Error=="invalid_args","conflicting outer and inner map ids rejected");
        tool="invoke_tool";args=J("{\"tool\":\"apply_actions\",\"args\":{\"actions\":[{\"tool\":\"invoke_tool\",\"args\":{\"tool\":\"modify\",\"args\":{\"action\":\"configure\",\"ids\":[]}}}]}}");
        Check(ToolCatalog.Resolve(ref tool,ref args)==null && args["actions"][0].GetString("tool")=="modify","outer batch facade normalizes inner facade before approval classification");
        tool="invoke_tool";args=J("{\"tool\":\"apply_actions\",\"args\":{\"actions\":{\"tool\":\"invoke_tool\",\"args\":{\"tool\":\"modify\",\"args\":{\"action\":\"configure\",\"ids\":[]}}}}}");
        Check(ToolCatalog.Resolve(ref tool,ref args)==null && tool=="apply_actions" && args["actions"].IsArray && args["actions"][0].GetString("tool")=="modify" && !ToolCatalog.HasUnresolvedItem(args),"single-object batch item is unwrapped before approval classification");
        tool="mcp__rimling__apply_actions";args=J("{\"actions\":[{\"tool\":\"mcp__rimling__modify\",\"args\":{\"action\":\"list\",\"ids\":[]}},{\"tool\":\"mcp__rimling__apply_actions\",\"args\":{\"actions\":[]}},{\"tool\":\"mcp__rimling__invoke_tool\",\"args\":{\"tool\":\"mcp__rimling__modify\",\"args\":{}}}]}");
        Check(ToolCatalog.Resolve(ref tool,ref args)==null && tool=="apply_actions" && args["actions"][0].GetString("tool")=="modify" && args["actions"][1].GetString("tool")=="apply_actions" && args["actions"][2].GetString("tool")=="modify","aliased call and batch items resolve to canonical names for fair-play, nesting and approval checks");
        Check(ToolCatalog.HasUnresolvedItem(J("{\"actions\":[{\"tool\":\"mcp__rimling__invoke_tool\",\"args\":{}}]}")) && !ToolCatalog.HasUnresolvedItem(args),"unresolved facade batch item detected as safety net");
        tool="invoke_tool";args=J("{\"tool\":\"invoke_tool\",\"args\":{}}");Check(ToolCatalog.Resolve(ref tool,ref args)?.Ok==false,"recursive facade rejected");
        tool="invoke_tool";args=J("{\"tool\":\"missing\",\"args\":{}}");Check(ToolCatalog.Resolve(ref tool,ref args)?.Ok==false,"unknown target rejected");
        tool="invoke_tool";args=J("{\"tool\":\"modify\",\"args\":{\"action\":\"list\",\"ids\":[]}}");ToolCatalog.Resolve(ref tool,ref args);
        Check(!ToolRegistry.Get(tool).ForCall(args).Mutates,"typed read action remains nonmutating through facade");
        ToolRegistry.Register(new ToolDef{Name="set_bed_owner",Description="Assign a bed owner."}); ToolRegistry.Register(new ToolDef{Name="manage_storage_area",Description="Storage settings."});
        var found=ToolRegistry.Get("discover_tools").Execute(new ToolContext(),J("{\"query\":\"assign a bed to a pawn\"}")).Data["tools"];
        Check(found.Count==1 && found[0].GetString("tool")=="set_bed_owner","discover ranking ignores short/filler words and prefers whole name segments");
        for(int i=0;i<200;i++) ToolRegistry.Register(new ToolDef{Name="extra_"+i});
        Check(ToolCatalog.Compact(ToolRegistry.All).Count<=11 && !ToolCatalog.Compact(ToolRegistry.All).Any(t=>t.Name.StartsWith("extra_")),"internal growth does not inflate provider toolset");

        string escaped=string.Concat(Enumerable.Repeat("\\\"\n",40000));
        var data=JsonValue.NewObject().Set("large",escaped); data[""]=JsonValue.NewObject().Set("a/b~c","value");
        var result=ToolResult.NoChange("Observation " + escaped,data); var compact=J(result.ToModelString(1200));
        Check(compact!=null && compact.GetBool("ok") && !compact.GetBool("changed") && compact.GetBool("truncated"),"large escaped result stays valid structured JSON with outcome");
        Check(compact.ToJson().Length<=1200 && compact.Has("evidence_hash"),"compact respects envelope budget and preserves evidence fingerprint");
        string id=compact.GetString("result_id");
        var page=ToolResultPages.Read(JsonValue.NewObject().Set("result_id",id).Set("path","/data/large").Set("offset",100).Set("limit",2));
        Check(page.Ok && !page.Changed && page.Data["value"].Str==escaped.Substring(100,160) && page.Data.GetInt("next_offset")==260,"string page lossless with explicit next offset");
        var special=ToolResultPages.Read(JsonValue.NewObject().Set("result_id",id).Set("path","/data//a~1b~0c"));
        Check(special.Ok && special.Data["value"].Str=="value","JSON pointer preserves empty keys and escaped slash/tilde");
        Check(!ToolResultPages.Read(JsonValue.NewObject().Set("result_id",id).Set("path","invalid")).Ok,"invalid pointer rejected");
        var huge=JsonValue.NewObject().Set("last","retained").Set("oversize",new string('x',5*1024*1024));string hugeId=ToolResultPages.Store(huge);
        Check(ToolResultPages.Read(JsonValue.NewObject().Set("result_id",hugeId).Set("path","/last")).Data["value"].Str=="retained","single oversize result cursor remains readable after soft cache pruning");
        AgentTurnContext.GameGeneration++;
        Check(!ToolResultPages.Read(JsonValue.NewObject().Set("result_id",hugeId)).Ok,"old-game result cursor rejected");
        var list=JsonValue.NewArray();for(int i=0;i<12;i++)list.Add(JsonValue.Of(i));id=ToolResultPages.Store(list);
        Check(ToolResultPages.Read(JsonValue.NewObject().Set("result_id",id).Set("offset",10).Set("limit",4)).Data["value"].Count==2,"array final page correct");
        Check(ModKnowledgeLinter.CheckRecipe(J("{\"tool\":\"modify\",\"args\":{\"action\":\"list\",\"ids\":[]}}" )).GetString("status")=="schema_valid","recipe validated against live tool schema");
        Check(ModKnowledgeLinter.CheckRecipe(J("{\"tool\":\"modify\",\"args\":{\"action\":\"invented\",\"ids\":[]}}" )).GetString("status")=="invalid_schema","recipe invalid action rejected");
        Check(ModKnowledgeLinter.CheckRecipe(J("{\"tool\":\"nonexistent\",\"args\":{}}" )).GetString("status")=="unavailable","recipe cannot claim nonexistent action");
        Console.WriteLine(count + " tool contract checks passed; no game process/provider calls.");
    }
}
namespace Rimling.Core
{
    public sealed class AgentTurn { public ToolTier? TierCap; public ToolCaller Caller; }
    public static class AgentTurnContext { public static int GameGeneration; }
    public sealed class LlmImage { }
    public sealed class RimlingToolProviderAttribute : Attribute { }
    public static class MapContext { public static Verse.Map Current; public static Verse.Map Resolve(int id)=>Current; }
    public static class ToolRegistry
    {
        static readonly Dictionary<string,ToolDef> defs=new();
        public static IEnumerable<ToolDef> All=>defs.Values;
        public static void Register(ToolDef d)=>defs[d.Name]=d;
        public static ToolDef Get(string n){ if(n!=null && n.StartsWith("mcp__")){ int i=n.LastIndexOf("__"); if(i>4) n=n.Substring(i+2); } return n!=null && defs.TryGetValue(n,out var d)?d:null; }   // mirrors the CLI alias rule
        public static string SchemaWithReserved(ToolDef d)=>d.ParametersSchema;
        public static ToolScope CurrentScope()=>ToolScope.InGame;
        public static bool TierAllowed(ToolTier t,out string why){why=null;return true;}
        public static bool IsFairAutopilot(ToolContext c)=>false;
    }
}
namespace Rimling.Core.Mods { public sealed class ModKnowledgeEntry { public string Rimling; public List<JsonValue> Recipes=new(); } }
namespace RimWorld { }
namespace Verse
{
    public sealed class Map { public int uniqueID; public MapParent Parent; public IntVec3 Size; public MapPawns mapPawns=new(); }
    public sealed class MapParent { public string Label; }
    public sealed class MapPawns { public int FreeColonistsSpawnedCount; }
    public struct IntVec3 { public int x,z; }
    public static class Find { public static Map CurrentMap; public static List<Map> Maps=new(); }
    public sealed class ModContentPack { public bool IsOfficialMod; public string Name; }
    public static class LoadedModManager { public static List<ModContentPack> RunningModsListForReading=new(); }
}
