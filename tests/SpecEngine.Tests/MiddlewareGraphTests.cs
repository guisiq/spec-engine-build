using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;
public sealed class MiddlewareGraphTests
{
 static RoleDefinition Writer => new("Implementer",[RoleCapability.Read,RoleCapability.Write],["files.read"],"agent-result-v3","test");
 static AgentResult Pass => new(Verdict.Pass,"ok",["C1"],[],"ok");
 [Fact] public async Task CreditFloorBlocksBeforeAgent() { using var f=new Fixture();var calls=0;var g=DefaultGraph.Definition("check") with {CreditBudget=29};var m=f.Manifest with {CreditBudget=29,RoleSets=[new("default",[Writer,Writer with {Id="Reviewer"}])],Graphs=[g]};var runner=new CustomGraphRunner((_,_)=>{calls++;return Task.FromResult(Pass);});var r=await new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()),new FakeVerifier(),runner).ExecuteAsync(m,g.Id,m.Specs[0],default);Assert.Equal("InsufficientCredits",r.TerminalNode);Assert.Equal(0,calls); }
 [Fact] public async Task ExitThreePausesWithoutRepair() { using var f=new Fixture();var calls=0;var g=new GraphDefinition("p","r","a",["d"],[new("a",GraphNodeType.Agent,Role:"Implementer"),new("v",GraphNodeType.Gate,VerifyIds:["check"]),new("d",GraphNodeType.Decision)],[new("a","v",1,new(Verdict:Verdict.Pass)),new("a","a"),new("v","d",1,new(GateOk:true)),new("v","a")],MaxVisits:2);var m=f.Manifest with {RoleSets=[new("r",[Writer])],Graphs=[g]};var runner=new CustomGraphRunner((_,_)=>{calls++;return Task.FromResult(Pass);});var r=await new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()),new PauseVerifier(),runner).ExecuteAsync(m,g.Id,m.Specs[0],default);Assert.Equal("PausedByDeadline",r.TerminalNode);Assert.Equal(1,calls); }
 [Fact] public void GatesAreStaged() { using var f=new Fixture();var m=f.Manifest with {Verification=[new("fast","dotnet",["--version"]),new("heavy","dotnet",["--info"],Stage:GateStage.Heavy)]};var g=DefaultGraph.Apply(m).Graphs!.Single();Assert.Equal(["fast"],g.Nodes.Single(n=>n.Id=="fast_verify").VerifyIds!);Assert.Equal(["heavy"],g.Nodes.Single(n=>n.Id=="heavy_verify").VerifyIds!); }

 [Fact] public async Task CustomAndLegacyRunnersReceiveOnlyMinimalPromptAndCompactedTools()
 {
  using var f=new Fixture(); File.WriteAllText(Path.Combine(f.Root,"src","large.txt"),new string('x',200));
  var graph=AgentOnlyGraph(); string? customPrompt=null, legacyPrompt=null, toolOutput=null;
  var manifest=f.Manifest with {RoleSets=[new("r",[Writer])],Graphs=[graph],Middleware=[new("minimal-prompt"),new("tool-compaction",MaxOutputChars:10)]};
  var custom=new CustomGraphRunner((r,_)=>{customPrompt=r.Prompt;return Task.FromResult(Pass);});
  await new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()),new FakeVerifier(),custom).ExecuteAsync(manifest,graph.Id,manifest.Specs[0],default);
  var legacy=new FakeRunner(async (r,b)=>{legacyPrompt=r.Context;toolOutput=await b.CallAsync("files.read",Json.Encode(new {path="src/large.txt"}),default);return Pass;});
  await new GraphExecutor(legacy,new FakeVerifier()).ExecuteAsync(manifest,graph.Id,manifest.Specs[0],default);
  AssertPrompt(customPrompt); AssertPrompt(legacyPrompt); Assert.Contains("compact",toolOutput ?? throw new InvalidOperationException("Saída da ferramenta não foi capturada."));
 }

 [Fact] public async Task AuthorReceivesWholeBatchThenDomainRepairStillTakesItsEdge()
 {
  using var f=new Fixture();var graph=new GraphDefinition("invariant","r","agent",["done","repair"],[new("agent",GraphNodeType.Agent,Role:"Implementer"),new("done",GraphNodeType.Decision),new("repair",GraphNodeType.Decision)],[new("agent","done",1,new(Verdict:Verdict.Pass)),new("agent","repair")]);
  var manifest=f.Manifest with {RoleSets=[new("r",[Writer])],Graphs=[graph],Middleware=[new("invariant-verifier")]};
  var hash = Identity.FileHash(Path.Combine(f.Root, "spec.md")); var calls = 0;
  var runner=new CustomGraphRunner((request,_)=>
  {
   calls++; Assert.Equal("agent", request.Node.Id);
   if (calls == 1) return Task.FromResult(Pass with { Memories = [new(MemoryKind.Fact, "rejected", [new("spec.md", "not-computed"), new("missing.md","bad")], Supersedes: "M-absent")] });
   Assert.Contains("citado=not-computed; atual=" + hash, request.Prompt); Assert.Contains("Fonte inexistente: missing.md", request.Prompt); Assert.Contains("Supersedes referencia memória inexistente: M-absent", request.Prompt);
   return Task.FromResult(Pass with { Verdict = Verdict.Repair, Findings = [new("x", "C1", "defeito real", "check")] });
  });
  var result=await new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()),new FakeVerifier(),runner).ExecuteAsync(manifest,graph.Id,manifest.Specs[0],default);
  Assert.Equal(new[]{"agent","agent","repair"},result.VisitedNodes); var store = new Store(f.Root);
  Assert.Equal(3,store.Journal().Count(e=>e.Kind=="InvariantRejected")); Assert.Empty(new MemoryCatalog(store, manifest).Records);
  Assert.Equal("defeito real",Assert.Single(new TaskLedger(store, manifest.Specs[0]).Open).Description);
 }

 [Fact] public async Task ExhaustedAuthorHandsWholeBatchToManifestRepairEdge()
 {
  using var f=new Fixture();var graph=new GraphDefinition("escalate","r","agent",["done"],[new("agent",GraphNodeType.Agent,Role:"Implementer",MaxCalls:1),new("fix",GraphNodeType.Agent,Role:"Repairer"),new("done",GraphNodeType.Decision)],[new("agent","done",1,new(Verdict:Verdict.Pass)),new("agent","fix"),new("fix","done")]);
  var manifest=f.Manifest with {RoleSets=[new("r",[Writer,Writer with {Id="Repairer"}])],Graphs=[graph],Middleware=[new("invariant-verifier")]};
  var hash=Identity.FileHash(Path.Combine(f.Root,"spec.md")); var nodes=new List<string>();
  var runner=new CustomGraphRunner((request,_)=>
  {
   nodes.Add(request.Node.Id);
   if (request.Node.Id=="agent") return Task.FromResult(Pass with { Memories = [new(MemoryKind.Fact, "rejeitada", [new("spec.md", "not-computed"), new("missing.md","bad")])] });
   Assert.Contains("Handoff de 'agent' rejeitado (maxCalls): memories[0]: SHA-256 divergente: spec.md; citado=not-computed; atual="+hash, request.Prompt);
   Assert.Contains("Handoff de 'agent' rejeitado (maxCalls): memories[0]: Fonte inexistente: missing.md", request.Prompt);
   return Task.FromResult(Pass);
  });
  var result=await new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()),new FakeVerifier(),runner).ExecuteAsync(manifest,graph.Id,manifest.Specs[0],default);
  Assert.Equal(new[]{"agent","fix","done"},result.VisitedNodes); Assert.Equal(new[]{"agent","fix"},nodes);
  var store=new Store(f.Root); Assert.Empty(new MemoryCatalog(store, manifest).Records); Assert.Empty(new TaskLedger(store, manifest.Specs[0]).Open);
 }

 [Fact] public async Task CallLimitStopsInvalidTerminalHandoffAndResumeReturnsFeedbackToAuthor()
 {
  using var f = new Fixture(); var graph = AgentOnlyGraph() with { Nodes = [new("agent", GraphNodeType.Agent, Role: "Implementer", MaxCalls: 1)], HashIgnore = ["spec.md"] };
  var manifest = f.Manifest with { RoleSets = [new("r", [Writer])], Graphs = [graph], Middleware = [new("invariant-verifier")] };
  var calls = 0;
  var runner = new CustomGraphRunner((request, _) =>
  {
   calls++;
   if (calls == 1) return Task.FromResult(Pass with { Summary = "resumo original", Memories = [new(MemoryKind.Fact, "inválida", [new("../spec.md","ignorado"),new("missing/spec.md","ignorado")])] });
   Assert.Contains("resumo original",request.Prompt); Assert.Contains("Fonte fora do contrato",request.Prompt); Assert.Contains("Fonte inexistente",request.Prompt);
   return Task.FromResult(Pass with { Memories = [new(MemoryKind.Fact, "válida", [new("spec.md","ignorado")])] });
  });
  var executor = new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()), new FakeVerifier(), runner);
  var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default));
  Assert.Contains("maxCalls", error.Message); Assert.Equal(1, calls);
  var result = await executor.ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default); Assert.Equal("agent", result.TerminalNode); Assert.Equal(2, calls);
  var store = new Store(f.Root); var catalog = new MemoryCatalog(store, manifest); Assert.Equal(1, catalog.PromoteOnCompletion(manifest.Specs[0].Id, "done"));
  Assert.Single(new MemoryCatalog(store, manifest).Search(manifest.Specs[0].Id, "")); Assert.Empty(new TaskLedger(store, manifest.Specs[0]).Open);
  File.Delete(Path.Combine(f.Root,"spec.md")); Assert.Empty(catalog.Search(manifest.Specs[0].Id,""));
 }

 [Theory]
 [InlineData(false,true,false)] [InlineData(true,false,false)] [InlineData(true,true,true)]
 public async Task StagedFlowRunsHeavyOnlyAfterFastAndReview(bool fast,bool review,bool heavy)
 {
  using var f=new Fixture();var graph=StagedGraph();var verifier=new RecordingVerifier(fast);var manifest=f.Manifest with {Verification=[new("fast","dotnet",["--version"]),new("heavy","dotnet",["--info"],Stage:GateStage.Heavy)],RoleSets=[new("r",[Writer,Writer with {Id="Reviewer"}])],Graphs=[graph],Middleware=[]};
  var runner=new CustomGraphRunner((r,_)=>Task.FromResult(r.Node.Id=="review" && !review ? Pass with {Verdict=Verdict.Repair} : Pass));
  var result=await new GraphExecutor(new FakeRunner((_,_)=>throw new Exception()),verifier,runner).ExecuteAsync(manifest,graph.Id,manifest.Specs[0],default);
  Assert.Equal(fast && review && heavy ? "done" : "failed",result.TerminalNode);Assert.Contains("fast",verifier.Calls);Assert.Equal(heavy,verifier.Calls.Contains("heavy"));
 }

 [Fact] public void MiddlewareConfigurationIsValidated()
 {
  using var f=new Fixture();var graph=AgentOnlyGraph();var manifest=f.Manifest with {RoleSets=[new("r",[Writer])],Graphs=[graph],Middleware=[new("unknown")]};
  Assert.Throws<InvalidDataException>(()=>GraphValidator.Validate(manifest));Assert.Throws<InvalidDataException>(()=>GraphValidator.Validate(manifest with {Middleware=[new("credit-floor",CreditFloor:0)]}));
 }
 static void AssertPrompt(string? prompt) { if(prompt is null)throw new InvalidOperationException("Prompt não foi capturado.");Assert.Contains("PAPEL",prompt);Assert.Contains("SCHEMA DE SAÍDA",prompt);Assert.Contains("CRITÉRIOS ABERTOS",prompt);Assert.Contains("FERRAMENTAS PERMITIDAS",prompt);Assert.Contains("ORÇAMENTO",prompt);Assert.DoesNotContain("owned-writes",prompt);Assert.DoesNotContain("exitCode",prompt);Assert.DoesNotContain("JSON Pointer",prompt); }
 static GraphDefinition AgentOnlyGraph()=>new("agent-only","r","agent",["agent"],[new("agent",GraphNodeType.Agent,Role:"Implementer")],[]);
 static GraphDefinition StagedGraph()=>new("staged","r","implement",["done","failed"],[new("implement",GraphNodeType.Agent,Role:"Implementer"),new("fast_verify",GraphNodeType.Gate,VerifyIds:["fast"]),new("review",GraphNodeType.Agent,Role:"Reviewer"),new("heavy_verify",GraphNodeType.Gate,VerifyIds:["heavy"]),new("done",GraphNodeType.Decision),new("failed",GraphNodeType.Decision)],[new("implement","fast_verify",1,new(Verdict:Verdict.Pass)),new("fast_verify","review",1,new(GateOk:true)),new("fast_verify","failed"),new("review","heavy_verify",1,new(Verdict:Verdict.Pass)),new("review","failed"),new("heavy_verify","done",1,new(GateOk:true)),new("heavy_verify","failed")]);
 sealed class PauseVerifier:IVerifier {public Task<CommandResult[]> VerifyAsync(Manifest m,CancellationToken ct)=>Task.FromResult(new[]{new CommandResult("check",3,false,"pause",1)});}
 sealed class RecordingVerifier(bool fast):IVerifier { public List<string> Calls=[]; public Task<CommandResult[]> VerifyAsync(Manifest m,CancellationToken ct){var results=m.Verification.Select(v=>new CommandResult(v.Id,v.Id=="fast" && !fast?1:0,false,"checked",1)).ToArray();Calls.AddRange(results.Select(r=>r.Id));return Task.FromResult(results);} }
}
