using System.Text.Json.Nodes;
namespace SpecEngine;
public static partial class AgentToolContracts
{
 private static void AddSecondarySchemas(Dictionary<string,JsonObject> r)
 {
  r["traces.list"]=O(("objectiveId",S(),false),("runId",S(),false),("skip",I(0,int.MaxValue),false),("limit",I(1,100),false));
  r["traces.read"]=O(("objectiveId",S(),true),("runId",S(),true),("path",S(),true),("offset",I(0,int.MaxValue),false),("limit",I(1,32000),false));
  r["traces.search"]=O(("query",S(),true),("objectiveId",S(),false),("runId",S(),false),("skip",I(0,int.MaxValue),false),("limit",I(1,100),false));
  r["harness.list"]=O(("objectiveId",S(),false),("workloadProfile",S(),false),("taskFamily",S(),false));
  r["harness.read"]=O(("harnessHash",S(),true));
  r["harness.frontier"]=O(("objectiveId",S(),false),("workloadProfile",S(),false),("taskFamily",S(),false));
  r["harness.compare"]=O(("candidateHash",S(),true),("activeHash",S(),true));
 }
}
