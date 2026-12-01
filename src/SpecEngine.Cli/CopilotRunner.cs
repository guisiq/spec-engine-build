using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Extensions.AI;
using SpecEngine;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner(Manifest manifest,bool webEnabled):IAgentRunner
{
 private const int RecoveryAttempts=2;
 public async Task<AgentResult> RunAsync(AgentRequest request,ToolBroker tools,CancellationToken ct)
 {
  var settings=request.Settings??RolePolicy.For(manifest,request.Role);if(string.IsNullOrWhiteSpace(settings.Model))throw new InvalidDataException($"Configure model (ou roles[{request.Role}].model) no manifesto.");

  var (resolvedModelId, provider) = ResolveModel(manifest, settings.Model);
  var external = provider is not null || resolvedModelId.Contains('/');
  var runtime=Path.Combine(manifest.Workspace,".spec-engine","runtime",request.ExecutionId);Directory.CreateDirectory(runtime);await using var client=new CopilotClient(new CopilotClientOptions{WorkingDirectory=runtime,Connection=RuntimeConnection.ForStdio(manifest.CopilotPath)});await client.StartAsync(ct);var submission=new CopilotSubmission(request.Spec,request.Role,request.Role is Role.Architect or Role.Analyst,request.ResultCheck);
  var guard=new SubmitGuard(external ? null : settings.MaxAiCredits,manifest.Execution?.SubmitReserve??0.2m);
  var functions=CopilotAgentTools.Create(request,tools,submission,ct,CopilotAgentTools.AllowedGraphTools(manifest,request));
  functions.Add(AIFunctionFactory.Create(async(string source,string profile,string ticket,string purpose,string property,string capabilities)=>{submission.EnsureOpen("engine_script");return await RunScriptAsync(request,tools,source,profile,ticket,purpose,property,capabilities,ct);},"engine_script","Executar .cs isolado; declare perfil, ticket, finalidade, propriedade e capacidades. Ferramentas: TOOL {name,arguments}; resultado em /output/result.json."));
  var available=functions.Select(function=>function.Name).ToList();functions=functions.Select(CopilotAgentTools.VisibleFailures).ToList();

  var mcp = webEnabled ? McpServers(manifest) : null;
  if(webEnabled)available.AddRange(["web_search","web_fetch"]);if(mcp is not null)available.AddRange(McpToolNames(manifest));
  await using var session=await client.CreateSessionAsync(new SessionConfig{Model=resolvedModelId,Provider=provider,WorkingDirectory=runtime,Tools=functions,AvailableTools=available,McpServers=mcp,EnableExperimentalMode=settings.Experimental,SessionLimits=guard.SessionLimit is{}credits?new SessionLimitsConfig{MaxAiCredits=credits}:null,OnPermissionRequest=(permission,_)=>Task.FromResult(permission.ManagedApprovalRequired is true?PermissionDecision.Reject("Aprovação gerenciada exigida; execução autônoma bloqueada."):submission.SubmitOnly&&permission is not PermissionRequestCustomTool?PermissionDecision.Reject(CopilotSubmission.ReservedMessage):permission switch{PermissionRequestCustomTool=>PermissionDecision.ApproveOnce(),PermissionRequestUrl url when webEnabled&&IsPublicUrl(url.Url)=>PermissionDecision.ApproveOnce(),PermissionRequestMcp tool when webEnabled&&McpAllowed(manifest,tool.ServerName,tool.ToolName)=>PermissionDecision.ApproveOnce(),_=>PermissionDecision.Reject("Use as ferramentas controladas da engine.")})},ct);
  if (external) await VerifyExternalModelAsync(session, resolvedModelId, ct);
  var reserve=Task.CompletedTask;
  using var usageEvents=session.On<AssistantUsageEvent>(usage=>{if(!guard.Record(usage.Data.CopilotUsage?.TotalNanoAiu)||submission.HasResult||submission.SubmitOnly)return;submission.SubmitOnly=true;tools.Event("AgentSubmitReserved",new{role=settings.Name,model=settings.Model,spent=guard.Spent,limit=guard.Limit});reserve=InterjectAsync(session,ReservePrompt(request),ct);});
  await session.SendAndWaitAsync(new MessageOptions{Prompt=Prompt(request,webEnabled,mcp)},TimeSpan.FromSeconds(manifest.AgentTimeoutSeconds),ct);await reserve;
  var attempts=0;
  while(!submission.HasResult&&attempts<RecoveryAttempts)
  {
   attempts++;submission.SubmitOnly=true;
   if(guard.RecoveryLimit(attempts) is{}raised)await session.Rpc.Options.UpdateAsync(sessionLimits:new SessionLimitsConfig{MaxAiCredits=raised},cancellationToken:ct);
   tools.Event("AgentSubmitRecovery",new{role=settings.Name,model=settings.Model,attempt=attempts,spent=guard.Spent,limit=guard.Limit,sessionLimit=guard.SessionLimit});
   try{await session.SendAndWaitAsync(new MessageOptions{Prompt=RecoveryPrompt(request)},TimeSpan.FromSeconds(Math.Min(manifest.AgentTimeoutSeconds,600)),ct);}catch(TimeoutException){}
  }
  await reserve;
  if (external)
      return submission.Complete(new AgentUsage(null, "byok", "Consumo faturado pelo provedor externo.", BilledExternally: true),
          $"Cobrança pelo provedor externo. Tentativas de recuperação: {attempts}.");

  var usage = await UsageAsync(session, ct);
  return submission.Complete(usage, $"Créditos medidos: {guard.Spent:0.##}" +
      (guard.Limit is { } limit ? $" de {limit:0.##}" : "") + $"; tentativas de recuperação: {attempts}.");
 }
 private static async Task InterjectAsync(CopilotSession session,string prompt,CancellationToken ct){try{await session.SendAsync(new MessageOptions{Prompt=prompt,Mode="immediate"},ct);}catch(Exception ex)when(ex is not OperationCanceledException){}}
}
