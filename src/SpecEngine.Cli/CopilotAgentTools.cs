using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using SpecEngine;
namespace SpecEngine.Cli;

public sealed class CopilotSubmission(SpecDefinition spec,Role role,bool allowPartialPass = false)
{
 private AgentResult? result;
 public string Submit(AgentSubmission submission)=>SubmitElement(JsonSerializer.SerializeToElement(submission,Json.Options));
 public string SubmitElement(JsonElement value){try{result=AgentSubmission.Parse(value,spec,role,allowPartialPass);return "Resultado registrado.";}catch(InvalidDataException ex){throw new InvalidDataException("Falha de engine_submit: "+Redaction.Apply(ex.Message));}}
 public AgentResult Complete(AgentUsage usage)=>result is null?throw new InvalidDataException("Agente não enviou engine_submit; texto livre não conclui execução."):result with{Usage=usage};
}
public static class CopilotAgentTools
{
 public static List<AIFunctionDeclaration> Create(AgentRequest request,ToolBroker broker,CopilotSubmission submission,CancellationToken ct,IReadOnlyCollection<string>? allowedTools=null)
 {
  var allowed=allowedTools is null?null:allowedTools.ToHashSet(StringComparer.Ordinal);var functions=broker.Catalog.Where(tool=>allowed is null||allowed.Contains(tool.Name)).Select(tool=>CreateDirect(tool,broker,ct)).Cast<AIFunctionDeclaration>().ToList();functions.Add(CreateSubmit(submission));return functions;
 }
 public static string[]? AllowedGraphTools(Manifest manifest,AgentRequest request)
 {
  var roleId=request.Role.ToString();var graphs=(manifest.Graphs??[]).AsEnumerable();var objective=manifest.Objectives?.FirstOrDefault(item=>item.Specs.Contains(request.Spec.Id,StringComparer.Ordinal));if(objective is not null)graphs=graphs.Where(graph=>graph.Id==objective.Graph);
  var definitions=graphs.Where(graph=>graph.Nodes.Any(node=>node.Type==GraphNodeType.Agent&&node.EffectiveRole==roleId)).Select(graph=>GraphValidator.Roles(manifest,graph.RoleSet).GetValueOrDefault(roleId)).Where(role=>role is not null).Cast<RoleDefinition>().ToArray();if(definitions.Length==0)return null;
  var allowed=definitions[0].AllowedTools.ToHashSet(StringComparer.Ordinal);foreach(var definition in definitions.Skip(1))allowed.IntersectWith(definition.AllowedTools);if(definitions.Any(definition=>!definition.Capabilities.Contains(RoleCapability.Write)))allowed.Remove("files.write");return [..allowed];
 }
 private static AIFunctionDeclaration CreateDirect(ToolDescriptor tool,ToolBroker broker,CancellationToken ct){var externalName=AgentToolContracts.ExternalName(tool.Name);var inner=AIFunctionFactory.Create(()=>"",externalName,tool.Description);return new DirectAIFunction(inner,tool.Name,externalName,broker,AgentToolContracts.SchemaFor(tool.Name),ct);}
 private static AIFunctionDeclaration CreateSubmit(CopilotSubmission submission){var inner=AIFunctionFactory.Create((AgentSubmission result)=>submission.Submit(result),"engine_submit","Enviar o objeto result tipado. O contrato rejeita campos desconhecidos, usage e executionId.",Json.Options);return new SubmitAIFunction(inner,submission);}
 private static InvalidDataException Redacted(string toolName,Exception ex){var prefix=$"Falha de {toolName}: ";var detail=Redaction.Apply(ex.InnerException is JsonException jex?jex.Message:ex.Message);return new InvalidDataException(detail.StartsWith(prefix,StringComparison.Ordinal)?detail:prefix+detail);}
 private sealed class DirectAIFunction(AIFunction inner,string internalName,string externalName,ToolBroker broker,JsonElement schema,CancellationToken ct):DelegatingAIFunction(inner)
 {
  public override JsonElement JsonSchema=>schema;
  protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,CancellationToken cancellationToken){try{var payload=new JsonObject();foreach(var pair in arguments)payload[pair.Key]=pair.Value is JsonElement element?JsonNode.Parse(element.GetRawText()):JsonSerializer.SerializeToNode(pair.Value,Json.Options);return await broker.CallStructuredAsync(internalName,JsonSerializer.SerializeToElement(payload,Json.Options),ct);}catch(InvalidDataException ex){throw Redacted(externalName,ex);}catch(Exception ex)when(ex is JsonException or ArgumentException or UnauthorizedAccessException){throw Redacted(externalName,ex);}}
 }
 private sealed class SubmitAIFunction(AIFunction inner,CopilotSubmission submission):DelegatingAIFunction(inner)
 {
  protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,CancellationToken cancellationToken){try{if(arguments.TryGetValue("result",out var raw)){if(raw is JsonElement element)return submission.SubmitElement(element);if(raw is AgentSubmission typed)return submission.Submit(typed);}return await base.InvokeCoreAsync(arguments,cancellationToken).ConfigureAwait(false);}catch(InvalidDataException ex){throw Redacted("engine_submit",ex);}catch(Exception ex)when(ex is JsonException or ArgumentException or UnauthorizedAccessException){throw Redacted("engine_submit",ex);}}
 }
}
