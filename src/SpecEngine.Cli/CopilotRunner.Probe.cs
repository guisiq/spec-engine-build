using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using SpecEngine;
using Microsoft.Extensions.AI;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner
{
 public static async Task<object> ProbeMcpAsync(Manifest manifest,CancellationToken ct)
 {
  var runtime=Path.Combine(manifest.Workspace,".spec-engine","runtime","probe-mcp");Directory.CreateDirectory(runtime);await using var client=new CopilotClient(new CopilotClientOptions{WorkingDirectory=runtime,Connection=RuntimeConnection.ForStdio(manifest.CopilotPath)});await client.StartAsync(ct);
  async Task<object[]> ListAsync(List<string>? filter) { await using var session=await client.CreateSessionAsync(new SessionConfig{WorkingDirectory=runtime,McpServers=McpServers(manifest),AvailableTools=filter,OnPermissionRequest=(_,_)=>Task.FromResult(PermissionDecision.Reject("probe"))},ct);var deadline=DateTime.UtcNow.AddSeconds(60);IList<CurrentToolMetadata> tools;do{await session.Rpc.Tools.InitializeAndValidateAsync(ct);tools=(await session.Rpc.Tools.GetCurrentMetadataAsync(ct)).Tools??[];if(tools.Any(t=>t.McpServerName is not null)||filter is not null)break;await Task.Delay(2000,ct);}while(DateTime.UtcNow<deadline);if(filter is null){Console.Error.WriteLine("Servidores MCP: "+System.Text.Json.JsonSerializer.Serialize(await session.Rpc.Mcp.ListAsync(ct)));foreach(var server in manifest.McpServers?.Keys.ToArray()??[])Console.Error.WriteLine($"Ferramentas de {server}: "+System.Text.Json.JsonSerializer.Serialize(await session.Rpc.Mcp.ListToolsAsync(server,ct)));}return tools.Select(t=>(object)new{t.Name,t.NamespacedName,t.McpServerName,t.McpToolName}).ToArray(); }
  var models=(await client.ListModelsAsync(ct)).Select(x=>new{x.Id,x.Billing?.Multiplier,x.Billing?.TokenPrices}).ToArray();Console.Error.WriteLine("Modelos: "+string.Join(", ",models.Select(x=>$"{x.Id} (x{x.Multiplier})")));

  var externalModels = (manifest.ExternalModels ?? []).Select(entry => new
  {
      name = entry.Key,
      provider = entry.Value.Provider,
      modelId = entry.Value.ModelId,
      verified = false
  }).ToArray();
  return new { models, externalModels, unfiltered = await ListAsync(null), allowlisted = await ListAsync([..McpToolNames(manifest), "web_search"]) };
 }

 public static async Task<object> ProbeModelAsync(Manifest manifest, string model, CancellationToken ct)
 {
     var (modelId, provider) = ResolveModel(manifest, model);
     var runtime = Path.Combine(manifest.Workspace, ".spec-engine", "runtime", "probe-mcp", "model-" + Guid.NewGuid().ToString("N"));
     Directory.CreateDirectory(runtime);
     await using var client = new CopilotClient(new CopilotClientOptions
     {
         WorkingDirectory = runtime,
         Connection = RuntimeConnection.ForStdio(manifest.CopilotPath)
     });
     await client.StartAsync(ct);
     var submitted = 0;
     var streamed = 0;
     var submit = AIFunctionFactory.Create((string value) =>
     {
         if (value == "ok") Interlocked.Exchange(ref submitted, 1);
         return "Recebido";
     }, "probe_submit", "Registra o valor de teste.");
     await using var session = await client.CreateSessionAsync(new SessionConfig
     {
         Model = modelId,
         Provider = provider,
         Streaming = true,
         WorkingDirectory = runtime,
         Tools = [submit],
         AvailableTools = [submit.Name],
         OnPermissionRequest = (permission, _) => Task.FromResult(
             permission is PermissionRequestCustomTool && permission.ManagedApprovalRequired is not true
                 ? PermissionDecision.ApproveOnce() : PermissionDecision.Reject("probe"))
     }, ct);
     var activeModel = await VerifyExternalModelAsync(session, modelId, ct);
     using var subscription = session.On<AssistantMessageDeltaEvent>(_ => Interlocked.Exchange(ref streamed, 1));
     await session.SendAndWaitAsync(new MessageOptions
     {
         Prompt = "Call probe_submit with value ok, then reply with the sentence 'Model check complete.'"
     }, TimeSpan.FromSeconds(manifest.AgentTimeoutSeconds), ct);
     if (Volatile.Read(ref submitted) != 1 || Volatile.Read(ref streamed) != 1)
         throw new InvalidDataException("O modelo não completou a chamada de ferramenta e a resposta em streaming.");
     return new { requestedModel = model, activeModel, streaming = true, toolCall = true };
 }
}
