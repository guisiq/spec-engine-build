using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using Microsoft.Extensions.AI;
using SpecEngine;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner(Manifest manifest,bool webEnabled):IAgentRunner
{
 public async Task<AgentResult> RunAsync(AgentRequest request,ToolBroker tools,CancellationToken ct)
 {
  var settings=request.Settings??RolePolicy.For(manifest,request.Role,request.Envelope?.Attempt??1);if(string.IsNullOrWhiteSpace(settings.Model))throw new InvalidDataException($"Configure model (ou roles[{request.Role}].model) no manifesto.");
  var runtime=Path.Combine(manifest.Workspace,".spec-engine","runtime",request.ExecutionId);Directory.CreateDirectory(runtime);await using var client=new CopilotClient(new CopilotClientOptions{WorkingDirectory=runtime,Connection=RuntimeConnection.ForStdio(manifest.CopilotPath)});await client.StartAsync(ct);var submission=new CopilotSubmission(request.Spec,request.Role,manifest.Execution?.Mode==ExecutionMode.Graph&&(request.Role is Role.Architect or Role.Analyst));
  var functions=CopilotAgentTools.Create(request,tools,submission,ct,CopilotAgentTools.AllowedGraphTools(manifest,request));
  functions.Add(AIFunctionFactory.Create(async(string source,string profile,string ticket,string purpose,string property,string capabilities)=>await RunScriptAsync(request,tools,source,profile,ticket,purpose,property,capabilities,ct),"engine_script","Executar .cs isolado; declare perfil, ticket, finalidade, propriedade e capacidades. Ferramentas: TOOL {name,arguments}; resultado em /output/result.json."));
  var available=functions.Select(function=>function.Name).ToList();var mcp=webEnabled?McpServers(manifest):null;if(webEnabled)available.AddRange(["web_search","web_fetch"]);if(mcp is not null)available.AddRange(McpToolNames(manifest));
  await using var session=await client.CreateSessionAsync(new SessionConfig{Model=settings.Model,WorkingDirectory=runtime,Tools=functions,AvailableTools=available,McpServers=mcp,EnableExperimentalMode=settings.Experimental,SessionLimits=settings.MaxAiCredits is{}credits?new SessionLimitsConfig{MaxAiCredits=(double)credits}:null,OnPermissionRequest=(permission,_)=>Task.FromResult(permission.ManagedApprovalRequired is true?PermissionDecision.Reject("Aprovação gerenciada exigida; execução autônoma bloqueada."):permission switch{PermissionRequestCustomTool=>PermissionDecision.ApproveOnce(),PermissionRequestUrl url when webEnabled&&IsPublicUrl(url.Url)=>PermissionDecision.ApproveOnce(),PermissionRequestMcp tool when webEnabled&&McpAllowed(manifest,tool.ServerName,tool.ToolName)=>PermissionDecision.ApproveOnce(),_=>PermissionDecision.Reject("Use as ferramentas controladas da engine.")})},ct);
  await session.SendAndWaitAsync(new MessageOptions{Prompt=Prompt(request,webEnabled,mcp)},TimeSpan.FromSeconds(manifest.AgentTimeoutSeconds),ct);var usage=await UsageAsync(session,ct);return submission.Complete(usage);
 }
}
