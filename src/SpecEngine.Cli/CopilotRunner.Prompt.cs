using GitHub.Copilot;
using SpecEngine;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner
{
 // Textos vêm de PromptTemplates (padrões) com sobrescritas em manifest.prompts; chaves podem ter sufixo .<Papel>.
 internal string ReservePrompt(AgentRequest request)=>Render(manifest,"reserve",request,Hint(manifest,request));
 internal string RecoveryPrompt(AgentRequest request)=>Render(manifest,"recovery",request,Hint(manifest,request));
 private static Dictionary<string,string> Hint(Manifest manifest,AgentRequest request){var criteria=string.Join(", ",request.Spec.Criteria.Select(c=>c.Id));return new(){["criteria"]=criteria,["submitHint"]=Render(manifest,"submitHint",request,new(){["criteria"]=criteria})};}
 private string Prompt(AgentRequest request,bool webEnabled,Dictionary<string,McpServerConfig>? mcp)
 {
  var planning=manifest.Execution?.Mode==ExecutionMode.Graph&&(request.Role is Role.Architect or Role.Analyst);
  var schema=Json.Encode(new AgentSubmission(Verdict.Pass,"Resumo em português",planning?[]:request.Spec.Criteria.Select(c=>c.Id).ToArray(),[],manifest.HandoffHeadings is{Length:>0}headings?string.Join("\n\n",headings)+"\n":"Resumo da implementação e das evidências.",[new(MemoryKind.Decision,"Decisão ativa com fonte verificável",[new("caminho/relativo.cs","SHA256-HEX-do-files.read")])],new("Motivo de parada","Próxima ação concreta",["Hipótese descartada e por quê"])));
  var web=webEnabled?Render(manifest,"web.enabled",request,new(){["mcp"]=mcp is null?"":" e servidores MCP ("+string.Join(", ",mcp.Keys)+")",["mcpServers"]=mcp is null?"":string.Join(", ",mcp.Keys)}):Render(manifest,"web.disabled",request,[]);
  var values=Hint(manifest,request);
  values["roleIntro"]=RoleIntro(manifest,request);
  values["autoCommit"]=manifest.AutoCommit&&request.Role is Role.Implementer or Role.Repairer?Render(manifest,"autoCommit",request,[]):"";
  values["schema"]=schema;
  values["passRule"]=Render(manifest,planning?"passRule.planning":"passRule",request,[]);
  values["web"]=web;
  values["envelope"]=request.Envelope is null?"":"\nENVELOPE\n"+Json.Encode(request.Envelope);
  values["context"]=request.Context;
  return Render(manifest,"agent",request,values);
 }
 // Papel customizado (baseRole): cabeçalho com o id do manifesto e instruções do papel no lugar das regras do papel base,
 // que só fornece ferramentas e formato de envio. Papel embutido com prompt inline: as instruções substituem as regras.
 public static string RoleIntro(Manifest manifest,AgentRequest request)=>request.Settings is{RoleId:{}id}settings
  ?Render(manifest,"customRoleIntro",request,new(){["roleId"]=id,["baseRole"]=settings.Role.ToString(),["instructions"]=settings.RoleInstructions?.Trim()??""})
  :Render(manifest,"roleIntro",request,new(){["role"]=request.Role.ToString(),["rules"]=request.Settings?.RoleInstructions is{}own?own.Trim()+" ":PromptTemplates.Get(manifest,"rules",Roles(request))});
 private static string[] Roles(AgentRequest request)=>request.Settings?.RoleId is{}id?[id,request.Role.ToString()]:[request.Role.ToString()];
 private static string Render(Manifest manifest,string key,AgentRequest request,Dictionary<string,string> values)
 {
  values.TryAdd("role",request.Role.ToString());values.TryAdd("roleId",request.Settings?.RoleId??request.Role.ToString());values.TryAdd("spec",request.Spec.Id);
  return PromptTemplates.Render(manifest,key,values,Roles(request));
 }
}
