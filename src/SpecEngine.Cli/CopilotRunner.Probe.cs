using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using SpecEngine;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner
{
 public static async Task<object> ProbeMcpAsync(Manifest manifest,CancellationToken ct)
 {
  var runtime=Path.Combine(manifest.Workspace,".spec-engine","runtime","probe-mcp");Directory.CreateDirectory(runtime);await using var client=new CopilotClient(new CopilotClientOptions{WorkingDirectory=runtime,Connection=RuntimeConnection.ForStdio(manifest.CopilotPath)});await client.StartAsync(ct);
  async Task<object[]> ListAsync(List<string>? filter) { await using var session=await client.CreateSessionAsync(new SessionConfig{WorkingDirectory=runtime,McpServers=McpServers(manifest),AvailableTools=filter,OnPermissionRequest=(_,_)=>Task.FromResult(PermissionDecision.Reject("probe"))},ct);var deadline=DateTime.UtcNow.AddSeconds(60);IList<CurrentToolMetadata> tools;do{await session.Rpc.Tools.InitializeAndValidateAsync(ct);tools=(await session.Rpc.Tools.GetCurrentMetadataAsync(ct)).Tools??[];if(tools.Any(t=>t.McpServerName is not null)||filter is not null)break;await Task.Delay(2000,ct);}while(DateTime.UtcNow<deadline);if(filter is null){Console.Error.WriteLine("Servidores MCP: "+System.Text.Json.JsonSerializer.Serialize(await session.Rpc.Mcp.ListAsync(ct)));foreach(var server in manifest.McpServers?.Keys.ToArray()??[])Console.Error.WriteLine($"Ferramentas de {server}: "+System.Text.Json.JsonSerializer.Serialize(await session.Rpc.Mcp.ListToolsAsync(server,ct)));}return tools.Select(t=>(object)new{t.Name,t.NamespacedName,t.McpServerName,t.McpToolName}).ToArray(); }
  var models=(await client.ListModelsAsync(ct)).Select(x=>new{x.Id,x.Billing?.Multiplier,x.Billing?.TokenPrices}).ToArray();Console.Error.WriteLine("Modelos: "+string.Join(", ",models.Select(x=>$"{x.Id} (x{x.Multiplier})")));
  
  // Inclui modelos externos configurados
  var externalModels = manifest.ExternalModels?.Select(kv => new { 
      name = kv.Key, 
      provider = kv.Value.Provider, 
      modelId = kv.Value.ModelId, 
      endpoint = kv.Value.Endpoint,
      runtime = kv.Value.Runtime,
      template = kv.Value.Template
  }).ToArray() ?? [];
  Console.Error.WriteLine("Modelos externos: " + string.Join(", ", externalModels.Select(x => $"{x.name} ({x.provider}:{x.modelId})")));
  
  return new{models,externalModels,unfiltered=await ListAsync(null),allowlisted=await ListAsync([..McpToolNames(manifest),"web_search"])};
 }
}
