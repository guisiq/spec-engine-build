using System.Text.Json.Nodes;
namespace SpecEngine;
public static partial class AgentToolContracts
{
 private static JsonObject O(params (string N,JsonObject S,bool R)[] fields){var p=new JsonObject();var r=new JsonArray();foreach(var f in fields){p[f.N]=f.S.DeepClone();if(f.R)r.Add(f.N);}var o=new JsonObject{["type"]="object",["properties"]=p,["additionalProperties"]=false};if(r.Count>0)o["required"]=r;return o;}
 private static JsonObject S(int min=1)=>new(){["type"]="string",["minLength"]=min};
 private static JsonObject I(int min,int max)=>new(){["type"]="integer",["minimum"]=min,["maximum"]=max};
 private static JsonObject B()=>new(){["type"]="boolean"};
 private static JsonObject A(JsonObject item,int min,int max)=>new(){["type"]="array",["items"]=item,["minItems"]=min,["maxItems"]=max};
 private static JsonObject E(params string[] values)=>new(){["type"]="string",["enum"]=new JsonArray(values.Select(v=>(JsonNode)JsonValue.Create(v)!).ToArray())};
 private static void AddPrimarySchemas(Dictionary<string,JsonObject> r)
 {
  r["files.list"]=O(("path",S(0),false),("depth",I(1,6),false),("outline",B(),false),("maxChars",I(2000,32000),false));
  r["files.read"]=O(("path",S(),true),("offset",I(0,int.MaxValue),false),("limit",I(1,32000),false),("force",B(),false));
  r["files.write"]=O(("path",S(),true),("content",S(0),true));
  r["memory.search"]=O(("query",S(),true),("limit",I(1,16),false));
  r["tools.search"]=O(("query",S(),true));
  r["tools.describe"]=O(("name",S(),true));
  r["verify.last"]=O(("maxChars",I(1000,32000),false));
  r["scripts.run"]=O(("purpose",S(),true),("language",E("python","csharp"),false),("source",S(),false),("path",S(),false),("args",A(S(0),0,32),false),("timeoutSeconds",I(5,900),false),("maxChars",I(1000,32000),false));
  r["diagnostics.run"]=O(("kind",E("build","syntax","deps"),true),("path",S(0),false),("timeoutSeconds",I(10,900),false),("maxChars",I(1000,32000),false));
  r["orchestrator.describe"]=O();
  r["runs.history"]=O(("skip",I(0,int.MaxValue),false),("limit",I(1,20),false));
  r["runs.inspect"]=O(("executionId",S(),true));
  r["decision.decide"]=O(("state",S(),true),("question",S(),true),("options",A(S(),1,16),true));
  var question=O(("name",S(),true),("kind",E("Binary","Choice","Ordinal"),true),("question",S(),true),("options",A(S(),1,16),true));
  r["decision.batch"]=O(("state",S(),true),("questions",A(question,1,16),true),("contextRefs",A(S(),0,32),false),("policyVersion",S(),false));
 }
}
