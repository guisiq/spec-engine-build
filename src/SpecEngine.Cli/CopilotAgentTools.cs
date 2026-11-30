using System.Text.Json;
using System.Text.Json.Nodes;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using SpecEngine;
namespace SpecEngine.Cli;

public sealed class CopilotSubmission(SpecDefinition spec,Role role,bool allowPartialPass = false,Func<AgentResult,string[]>? resultCheck = null)
{
 public const string ReservedMessage="orçamento reservado ao envio; chame apenas engine_submit agora.";
 private AgentResult? result;
 private volatile bool submitOnly;
 public bool HasResult=>result is not null;
 /// <summary>Quando ativo, todas as ferramentas exceto engine_submit são recusadas.</summary>
 public bool SubmitOnly{get=>submitOnly;set=>submitOnly=value;}
 public void EnsureOpen(string toolName){if(submitOnly)throw new InvalidDataException($"Falha de {toolName}: {ReservedMessage}");}
 public string Submit(AgentSubmission submission)=>SubmitElement(JsonSerializer.SerializeToElement(submission,Json.Options));
 /// <summary>Violações das invariantes do grafo mantêm o envio registrado (o pós-nó o trata se o agente não reenviar) e voltam ao agente como falha para correção na mesma sessão.</summary>
 public string SubmitElement(JsonElement value)
 {
  try{result=AgentSubmission.Parse(value,spec,role,allowPartialPass,resultCheck is not null);}catch(InvalidDataException ex){throw new InvalidDataException("Falha de engine_submit: "+Redaction.Apply(ex.Message));}
  var errors=resultCheck?.Invoke(result)??[];
  return errors.Length==0?"Resultado registrado.":throw new InvalidDataException("Falha de engine_submit: envio registrado, mas viola invariantes do grafo; corrija todos os itens e chame engine_submit de novo com o result completo (vale o último envio):\n"+Redaction.Apply(string.Join("\n",errors.Distinct())));
 }
 public AgentResult Complete(AgentUsage usage,string? detail=null)=>result is null?throw new InvalidDataException("Agente não enviou engine_submit; texto livre não conclui execução."+(detail is null?"":" "+detail)):result with{Usage=usage};
}
public static class CopilotAgentTools
{
 public static List<AIFunctionDeclaration> Create(AgentRequest request,ToolBroker broker,CopilotSubmission submission,CancellationToken ct,IReadOnlyCollection<string>? allowedTools=null)
 {
  var allowed=allowedTools is null?null:allowedTools.ToHashSet(StringComparer.Ordinal);var functions=broker.Catalog.Where(tool=>allowed is null||allowed.Contains(tool.Name)).Select(tool=>CreateDirect(tool,broker,submission,ct)).Cast<AIFunctionDeclaration>().ToList();functions.Add(CreateSubmit(submission));return functions;
 }
 public static string[]? AllowedGraphTools(Manifest manifest,AgentRequest request)
 {
  var roleId=request.Settings?.Name??request.Role.ToString();var graphs=(manifest.Graphs??[]).AsEnumerable();var objective=manifest.Objectives?.FirstOrDefault(item=>item.Specs.Contains(request.Spec.Id,StringComparer.Ordinal));if(objective is not null)graphs=graphs.Where(graph=>graph.Id==objective.Graph);
  var definitions=graphs.Where(graph=>graph.Nodes.Any(node=>node.Type==GraphNodeType.Agent&&node.EffectiveRole==roleId)).Select(graph=>GraphValidator.Roles(manifest,graph.RoleSet).GetValueOrDefault(roleId)).Where(role=>role is not null).Cast<RoleDefinition>().ToArray();if(definitions.Length==0)return null;
  var allowed=definitions[0].AllowedTools.ToHashSet(StringComparer.Ordinal);foreach(var definition in definitions.Skip(1))allowed.IntersectWith(definition.AllowedTools);if(definitions.Any(definition=>!definition.Capabilities.Contains(RoleCapability.Write)))allowed.Remove("files.write");return [..allowed];
 }
 private static AIFunctionDeclaration CreateDirect(ToolDescriptor tool,ToolBroker broker,CopilotSubmission submission,CancellationToken ct){var externalName=AgentToolContracts.ExternalName(tool.Name);var inner=AIFunctionFactory.Create(()=>"",externalName,tool.Description);return new DirectAIFunction(inner,tool.Name,externalName,broker,submission,AgentToolContracts.SchemaFor(tool.Name),ct);}
 private static AIFunctionDeclaration CreateSubmit(CopilotSubmission submission){var inner=AIFunctionFactory.Create((AgentSubmission result)=>submission.Submit(result),"engine_submit","Enviar o objeto result tipado. O contrato rejeita campos desconhecidos, usage e executionId.",Json.Options);return new SubmitAIFunction(inner,submission);}
 /// <summary>Entrega o texto do broker sem nova serialização; retornar string faria o SDK enviar um literal JSON com escapes duplicados.</summary>
 public static ToolResultAIContent Text(string text)=>new(new ToolResultObject{TextResultForLlm=text,ResultType="success"});
 private static InvalidDataException Redacted(string toolName,Exception ex){var prefix=$"Falha de {toolName}: ";var detail=Redaction.Apply(ex.InnerException is JsonException jex?jex.Message:ex.Message);if(ex is FileNotFoundException or DirectoryNotFoundException)detail+=" Caminho inexistente; confirme com files_list antes de ler.";return new InvalidDataException(detail.StartsWith(prefix,StringComparison.Ordinal)?detail:prefix+detail);}
 private static bool Reportable(Exception ex)=>ex is not OperationCanceledException;
 /// <summary>O runtime do Copilot troca exceções de ferramentas por "Tool execution failed"; aqui a falha redigida volta visível ao modelo.</summary>
 public static AIFunctionDeclaration VisibleFailures(AIFunctionDeclaration function)=>function is AIFunction callable?new VisibleFailureFunction(callable):function;
 private sealed class VisibleFailureFunction(AIFunction inner):DelegatingAIFunction(inner)
 {
  protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,CancellationToken cancellationToken){try{var result=await base.InvokeCoreAsync(arguments,cancellationToken).ConfigureAwait(false);return result switch{string text=>Text(text),JsonElement{ValueKind:JsonValueKind.String}element=>Text(element.GetString()!),_=>result};}catch(Exception ex)when(Reportable(ex)){var message=Redaction.Apply(ex is InvalidDataException?ex.Message:$"Falha de {Name}: {ex.Message}");return new ToolResultAIContent(new ToolResultObject{TextResultForLlm=message,ResultType="failure",Error=message});}}
 }
 private sealed class DirectAIFunction(AIFunction inner,string internalName,string externalName,ToolBroker broker,CopilotSubmission submission,JsonElement schema,CancellationToken ct):DelegatingAIFunction(inner)
 {
  public override JsonElement JsonSchema=>schema;
  protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,CancellationToken cancellationToken){submission.EnsureOpen(externalName);try{var payload=new JsonObject();foreach(var pair in arguments)payload[pair.Key]=pair.Value is JsonElement element?JsonNode.Parse(element.GetRawText()):JsonSerializer.SerializeToNode(pair.Value,Json.Options);return Text(await broker.CallStructuredAsync(internalName,JsonSerializer.SerializeToElement(payload,Json.Options),ct));}catch(Exception ex)when(Reportable(ex)){throw Redacted(externalName,ex);}}
 }
 private sealed class SubmitAIFunction(AIFunction inner,CopilotSubmission submission):DelegatingAIFunction(inner)
 {
  protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments,CancellationToken cancellationToken){try{if(arguments.TryGetValue("result",out var raw)){if(raw is JsonElement element)return submission.SubmitElement(element);if(raw is AgentSubmission typed)return submission.Submit(typed);}return await base.InvokeCoreAsync(arguments,cancellationToken).ConfigureAwait(false);}catch(Exception ex)when(Reportable(ex)){throw Redacted("engine_submit",ex);}}
 }
}
