using System.Text.Json;
using GitHub.Copilot;
using Microsoft.Extensions.AI;
using SpecEngine;
using SpecEngine.Cli;
using Xunit;
namespace SpecEngine.Tests;

public sealed class CopilotStructuredFunctionTests
{
 private static JsonElement J(object value)=>JsonSerializer.SerializeToElement(value);
 private static string AsString(object? value)=>Assert.IsType<ToolResultAIContent>(value).Result.TextResultForLlm;
 private static AIFunctionDeclaration Function(IEnumerable<AIFunctionDeclaration> functions,string name)=>Assert.Single(functions,item=>item.Name==name);
 private static AgentRequest Request(Fixture fixture,Role role,string id)=>new(id,role,fixture.Manifest.Specs[0],"",fixture.Root);
 [Fact]
 public void DeclaracoesDiretasExibemSchemasExatosNaRaiz()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"schema-direto");var functions=CopilotAgentTools.Create(Request(f,Role.Implementer,"schema-direto"),broker,new(f.Manifest.Specs[0],Role.Implementer),default);
  Assert.DoesNotContain(functions,item=>item.Name is "engine_call" or "engine_catalog");Assert.Equal(broker.Catalog.Select(item=>AgentToolContracts.ExternalName(item.Name)).Concat(["engine_submit"]).OrderBy(x=>x,StringComparer.Ordinal),functions.Select(item=>item.Name).OrderBy(x=>x,StringComparer.Ordinal));
  foreach(var descriptor in broker.Catalog){var direct=Function(functions,AgentToolContracts.ExternalName(descriptor.Name));Assert.Equal(AgentToolContracts.SchemaFor(descriptor.Name).GetRawText(),direct.JsonSchema.GetRawText());var properties=direct.JsonSchema.GetProperty("properties");if(descriptor.Name=="tools.describe")Assert.Equal("string",properties.GetProperty("name").GetProperty("type").GetString());else Assert.False(properties.TryGetProperty("name",out _));Assert.False(properties.TryGetProperty("arguments",out _));Assert.False(properties.TryGetProperty("parameters",out _));Assert.False(direct.JsonSchema.GetProperty("additionalProperties").GetBoolean());}
  var read=Function(functions,"files_read").JsonSchema;Assert.Contains("path",read.GetProperty("required").EnumerateArray().Select(item=>item.GetString()!));Assert.Equal(32000,read.GetProperty("properties").GetProperty("limit").GetProperty("maximum").GetInt32());var submit=Function(functions,"engine_submit");var resultSchema=submit.JsonSchema.GetProperty("properties").GetProperty("result");Assert.False(resultSchema.GetProperty("additionalProperties").GetBoolean());var resultProps=resultSchema.GetProperty("properties");Assert.True(resultProps.TryGetProperty("verdict",out _));Assert.False(resultProps.TryGetProperty("usage",out _));Assert.False(resultProps.TryGetProperty("executionId",out _));
 }
 [Fact]
 public async Task ChamadasDiretasEncaminhamAoBrokerERespeitamPoliticas()
 {
  using var f=new Fixture();var middleware=new List<string>();var store=new Store(f.Root);var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,store,"roundtrip-direto",new RuleDecisionEngine()){Middleware=(tool,args,ct,next)=>{middleware.Add(tool);return next();}};var capture=new CopilotSubmission(f.Manifest.Specs[0],Role.Implementer);var functions=CopilotAgentTools.Create(Request(f,Role.Implementer,"roundtrip-direto"),broker,capture,default);var content="linha 1\r\n\"aspas\" e barra \\\nUnicode: coração 日本語 😄\n"+JsonSerializer.Serialize(new{objeto=new object[]{1,"x"}});
  await Invoke(Function(functions,"files_write"),("path",J("src/contrato-direto.txt")),("content",J(content)));Assert.Equal(content,File.ReadAllText(Path.Combine(f.Root,"src","contrato-direto.txt")));var described=AsString(await Invoke(Function(functions,"files_read"),("path",J("src/contrato-direto.txt")),("force",J(true))));Assert.Equal(content,Json.Decode<JsonElement>(described).GetProperty("content").GetString());await Invoke(Function(functions,"orchestrator_describe"));var batch=AsString(await Invoke(Function(functions,"decision_batch"),("state",J("estado")),("questions",J(new[]{new{name="q1",kind="Binary",question="Aprovar?",options=new[]{"sim","não"}}}))));Assert.Single(Json.Decode<JsonElement>(batch).EnumerateArray());
  Assert.Contains("files.write",middleware);Assert.Contains("files.read",middleware);Assert.Contains(store.Journal(),entry=>entry.Kind=="ToolCompleted"&&entry.Data.GetProperty("name").GetString()=="files.write");await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(Function(functions,"files_read"),("path",J("../outside"))));await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(Function(functions,"files_write"),("path",J("../outside")),("content",J("x"))));
 }
 [Fact]
 public async Task ChamadasDiretasRejeitamEnvelopeCamposLimitesENomesInventados()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"invalid-direto");var functions=CopilotAgentTools.Create(Request(f,Role.Implementer,"invalid-direto"),broker,new(f.Manifest.Specs[0],Role.Implementer),default);var write=Function(functions,"files_write");await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(write,("path",J("src/x"))));await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(write,("path",J("src/x")),("content",J("x")),("arguments",J(new{}))));var read=Function(functions,"files_read");await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(read,("path",J("src/x")),("limit",J(32001))));await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(read,("path",J("src/x")),("offset",J(-1))));Assert.False(AgentToolContracts.TryInternalName("engine_call",out _));Assert.False(AgentToolContracts.TryInternalName("inventada",out _));Assert.Throws<InvalidDataException>(()=>AgentToolContracts.ExternalName("inventada"));
 }
 [Fact]
 public async Task DeclaracoesRespeitamAllowlistDoBrokerEPapel()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"allowlist");var functions=CopilotAgentTools.Create(Request(f,Role.Implementer,"allowlist"),broker,new(f.Manifest.Specs[0],Role.Implementer),default,["files.read"]);Assert.Equal(["engine_submit","files_read"],functions.Select(item=>item.Name).OrderBy(x=>x,StringComparer.Ordinal));var reviewer=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Reviewer,new Store(f.Root),"reviewer");var readerFunctions=CopilotAgentTools.Create(Request(f,Role.Reviewer,"reviewer"),reviewer,new(f.Manifest.Specs[0],Role.Reviewer),default);Assert.DoesNotContain(readerFunctions,item=>item.Name=="files_write");await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(Function(readerFunctions,"files_read"),("path",J("src/x")),("content",J("x"))));
 }
 [Fact]
 public void DeclaracoesRespeitamAllowlistDoGrafoAntesDaSessao()
 {
  using var f=new Fixture();var role=new RoleDefinition("Implementer",[RoleCapability.Read],["files.read"],"agent-result-v3","test-model");var graph=new GraphDefinition("direto","roles","agent",["agent"],[new("agent",GraphNodeType.Agent,Role:"Implementer")],[],MaxVisits:1);var manifest=f.Manifest with{RoleSets=[new("roles",[role])],Graphs=[graph]};var request=Request(f,Role.Implementer,"graph-schema");var allowed=CopilotAgentTools.AllowedGraphTools(manifest,request);Assert.Equal(["files.read"],allowed!);var broker=new ToolBroker(manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"graph-schema");var functions=CopilotAgentTools.Create(request,broker,new(f.Manifest.Specs[0],Role.Implementer),default,allowed);Assert.Equal(["engine_submit","files_read"],functions.Select(item=>item.Name).OrderBy(x=>x,StringComparer.Ordinal));
 }
 [Fact]
 public async Task SubmissaoDiretaContinuaTipadaEObrigatoria()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"submit-direto");var capture=new CopilotSubmission(f.Manifest.Specs[0],Role.Implementer);var submit=Function(CopilotAgentTools.Create(Request(f,Role.Implementer,"submit-direto"),broker,capture,default),"engine_submit");Assert.Throws<InvalidDataException>(()=>capture.Complete(new(null,"fixture")));var payload=J(new{verdict="Pass",summary="ok",coveredCriteria=f.Manifest.Specs[0].Criteria.Select(c=>c.Id).ToArray(),findings=Array.Empty<object>(),handoff="implementado"});await Invoke(submit,("result",payload));Assert.Equal(Verdict.Pass,capture.Complete(new(2,"fixture")).Verdict);var withUsage=J(new{verdict="Pass",summary="ok",coveredCriteria=f.Manifest.Specs[0].Criteria.Select(c=>c.Id).ToArray(),findings=Array.Empty<object>(),handoff="ok",usage=new{aiCredits=999}});var ex=await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(submit,("result",withUsage)));Assert.DoesNotContain("999",ex.ToString());Assert.Null(ex.InnerException);
 }
 [Fact]
 public async Task ReservaDeEnvioRecusaFerramentasMasAceitaSubmit()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"submit-reservado");var capture=new CopilotSubmission(f.Manifest.Specs[0],Role.Implementer);var functions=CopilotAgentTools.Create(Request(f,Role.Implementer,"submit-reservado"),broker,capture,default);capture.SubmitOnly=true;
  var refused=await Assert.ThrowsAnyAsync<Exception>(()=>Invoke(Function(functions,"files_read"),("path",J("README.md"))));Assert.Contains("reservado ao envio",refused.Message);
  var visible=Assert.IsType<ToolResultAIContent>(await Invoke(CopilotAgentTools.VisibleFailures(Function(functions,"files_read")),("path",J("README.md"))));Assert.Equal("failure",visible.Result.ResultType);Assert.Contains("reservado ao envio",visible.Result.TextResultForLlm);
  var missing=Assert.Throws<InvalidDataException>(()=>capture.Complete(new(null,"fixture"),"Créditos medidos: 51 de 50."));Assert.Contains("Créditos medidos: 51 de 50.",missing.Message);
  await Invoke(Function(functions,"engine_submit"),("result",J(new{verdict="Repair",summary="parcial",coveredCriteria=Array.Empty<string>(),findings=new[]{new{id="F1",criterionId=f.Manifest.Specs[0].Criteria[0].Id,description="falta concluir",evidence="orçamento reservado"}},handoff="pendências registradas"})));Assert.True(capture.HasResult);Assert.Equal(Verdict.Repair,capture.Complete(new(1,"fixture")).Verdict);
 }
 [Fact]
 public async Task FalhaDeIoChegaAoModeloEListagemVaziaUsaRaiz()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"io-visivel");var functions=CopilotAgentTools.Create(Request(f,Role.Implementer,"io-visivel"),broker,new(f.Manifest.Specs[0],Role.Implementer),default);
  var missing=Assert.IsType<ToolResultAIContent>(await Invoke(CopilotAgentTools.VisibleFailures(Function(functions,"files_read")),("path",J("src/inexistente.cs"))));Assert.Equal("failure",missing.Result.ResultType);Assert.Contains("Falha de files_read",missing.Result.TextResultForLlm);Assert.Contains("inexistente.cs",missing.Result.TextResultForLlm);
  var dir=Assert.IsType<ToolResultAIContent>(await Invoke(CopilotAgentTools.VisibleFailures(Function(functions,"files_list")),("path",J("nao-existe"))));Assert.Equal("failure",dir.Result.ResultType);Assert.Contains("nao-existe",dir.Result.TextResultForLlm);
  var root=Assert.IsType<ToolResultAIContent>(await Invoke(Function(functions,"files_list"),("path",J(""))));Assert.Contains("authority.md",root.Result.TextResultForLlm);
  var omitted=Assert.IsType<ToolResultAIContent>(await Invoke(Function(functions,"files_list")));Assert.Equal(root.Result.TextResultForLlm,omitted.Result.TextResultForLlm);
 }
 [Fact]
 public void GuardaDeEnvioReservaUmaVezERecuperacaoElevaLimite()
 {
  var guard=new SubmitGuard(50m,0.2m);Assert.Equal(50d,guard.SessionLimit);
  Assert.All(Enumerable.Range(0,7),_=>Assert.False(guard.Record(5e9)));Assert.True(guard.Record(5e9));Assert.Null(guard.RecoveryLimit(1));Assert.False(guard.Record(0.5e9));
  Assert.False(guard.Record(7.5e9));Assert.Equal(48m,guard.Spent);
  Assert.Equal(48d+15d,guard.RecoveryLimit(1));Assert.Equal(63d,guard.SessionLimit);Assert.Null(guard.RecoveryLimit(1));Assert.Equal(48d+30d,guard.RecoveryLimit(2));
  var small=new SubmitGuard(12m,0.2m);Assert.Equal((double)SubmitGuard.MinimumSessionCredits,small.SessionLimit);Assert.Equal(12m,small.Limit);Assert.True(small.Record(10e9));
  var unlimited=new SubmitGuard(null,0.2m);Assert.Null(unlimited.SessionLimit);Assert.False(unlimited.Record(100e9));Assert.Null(unlimited.RecoveryLimit(2));
  Assert.False(new SubmitGuard(50m,0m).Record(49e9));
  using var f=new Fixture();GraphSequence.Validate(f.Manifest with{Execution=new(SubmitReserve:0.25m)});var invalid=Assert.Throws<InvalidDataException>(()=>GraphSequence.Validate(f.Manifest with{Execution=new(SubmitReserve:1m)}));Assert.Contains("submitReserve",invalid.Message);
 }
 private static Task<object?> Invoke(AIFunctionDeclaration function,params(string Key,object? Value)[] values){var args=new AIFunctionArguments();foreach(var(key,value)in values)args[key]=value;return Assert.IsAssignableFrom<AIFunction>(function).InvokeAsync(args).AsTask();}
}
