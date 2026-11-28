using System.Text.Json;
using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;
public sealed class HarnessOptimizationTests
{
 [Fact] public void TemplatesImportamValidamESaoEstritosNosContratos()
 {
  using var f=new Fixture(); var m=ImportTemplates(f); Engine.Validate(m);
  var o=Assert.Single(GraphValidator.Roles(m,"harness-optimization-roles-v1").Values,r=>r.Id=="HarnessOptimizer");
  Assert.Equal("harness-optimization-proposal-v1",o.OutputSchemaId); Assert.DoesNotContain(RoleCapability.Write,o.Capabilities);
  Assert.All(o.AllowedTools,t=>Assert.True(t.StartsWith("traces.")||t.StartsWith("harness.")));
  var badTool=m with {RoleSets=m.RoleSets!.Select(s=>s with {Roles=s.Roles.Select(r=>r.Id==o.Id?r with {AllowedTools=["inexistente"]}:r).ToArray()}).ToArray()}; Assert.Throws<InvalidDataException>(()=>Engine.Validate(badTool));
  var badSchema=m with {RoleSets=m.RoleSets!.Select(s=>s with {Roles=s.Roles.Select(r=>r.Id==o.Id?r with {OutputSchemaId="schema-inexistente"}:r).ToArray()}).ToArray()}; Assert.Throws<InvalidDataException>(()=>Engine.Validate(badSchema));
  var badRole=m with {Graphs=m.Graphs!.Select(g=>g.Id=="harness-optimization-v1"?g with {Nodes=g.Nodes.Select(n=>n.Id=="propose"?n with {Role="PapelInexistente"}:n).ToArray()}:g).ToArray()}; Assert.Contains("papel inexistente",Assert.Throws<InvalidDataException>(()=>Engine.Validate(badRole)).Message,StringComparison.OrdinalIgnoreCase);
  var unboundedCycle=m with {Graphs=m.Graphs!.Select(g=>g.Id=="harness-optimization-v1"?g with {MaxVisits=null,CreditBudget=null,Edges=[..g.Edges,new("eligibility-decision","eligibility",5,new(ExitCode:99))]}:g).ToArray()}; Assert.Contains("ciclo sem limite",Assert.Throws<InvalidDataException>(()=>Engine.Validate(unboundedCycle)).Message,StringComparison.OrdinalIgnoreCase);
  var immutable=m with {Graphs=m.Graphs!.Select(g=>g.Id=="harness-candidate-probe-v1"?g with {WritableRoots=["authority.md"]}:g).ToArray()}; Assert.Contains("imutavel",Assert.Throws<InvalidDataException>(()=>Engine.Validate(immutable)).Message);
  var external=m with {Graphs=m.Graphs!.Select(g=>g.Id=="harness-candidate-probe-v1"?g with {WritableRoots=["nao-autorizado"]}:g).ToArray()}; Assert.Contains("fora do escopo",Assert.Throws<InvalidDataException>(()=>Engine.Validate(external)).Message);
 }
 [Theory][InlineData("authority.md")][InlineData("nao-autorizado")][InlineData("malformado")]
 public async Task PropostaComSuperficieForaDoEscopoOuImutavelERejeitadaDeterministicamente(string invalidCase)
 {
  using var f=new Fixture(); var m=ImportTemplates(f); var a=new HarnessArchive(f.Root); var active=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.9,100,2,40,0),workloadProfile:"repository-maintenance",taskFamily:"repair"); a.Append(active);
  var v=new OptimizationVerifier((id,_)=>id=="harness-eligibility");
  var runner=new CustomGraphRunner((_,_)=>Task.FromResult(invalidCase=="malformado"
   ? new AgentResult(Verdict.Pass,"json invalido",["C1"],[],"nao-e-json",Usage:new(1,"fixture"))
   : Proposta(mutableSurfaces:[invalidCase])));
  var r=await ExecuteAsync(m,v,runner);
  Assert.Equal("reject",r.TerminalNode); Assert.DoesNotContain("probe",r.VisitedNodes); Assert.DoesNotContain("archive",r.VisitedNodes);
  Assert.Single(a.List(workloadProfile:"repository-maintenance",taskFamily:"repair")); Assert.Equal(active,a.Read(active.HarnessHash));
 }
 [Fact] public async Task ObjetivoCurtoIgnoraOtimizadorProbeEOrcamento()
 {
  using var f=new Fixture(); var m=ImportTemplates(f); SeedTrace(f.Root,m,"short-1","execucao curta unica"); var gates=new List<string>(); var calls=new List<string>();
  var traces=new TraceStore(f.Root); Assert.NotEmpty(traces.List("objective-optimization","short-1"));
  var v=new OptimizationVerifier((id,_)=>{gates.Add(id);return id!="harness-eligibility"||RecomendarOtimizacao(FixturePath("objective-short.json"));});
  var r=await ExecuteAsync(m,v,new CustomGraphRunner((req,_)=>{calls.Add(req.Node.Id);return Task.FromResult(Proposta());}));
  Assert.Equal("skip",r.TerminalNode); Assert.Empty(calls); Assert.Equal(["harness-eligibility"],gates); Assert.Equal(m.Graphs!.Single(g=>g.Id=="harness-optimization-v1").CreditBudget!.Value,r.RemainingCredits); Assert.DoesNotContain("probe",r.VisitedNodes); Assert.False(RecomendarOtimizacao(FixturePath("objective-short.json")));
 }
 [Fact] public async Task CadeiaLongaExecutaOtimizadorEmProbeIsoladoEArquivaSomentePerfilCorrespondente()
 {
  using var f=new Fixture(); var m=ImportTemplates(f); await InitGit(f.Root);
  SeedTrace(f.Root,m,"long-1","execucao longa 1"); SeedTrace(f.Root,m,"long-2","execucao longa 2"); SeedTrace(f.Root,m,"long-3","execucao longa 3");
  var a=new HarnessArchive(f.Root); var baseline=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.9,100,2,40,0),workloadProfile:"repository-maintenance",taskFamily:"repair"); a.Append(baseline); var archived=false;
  var broker=new ToolBroker(m,m.Specs[0],Role.Reviewer,new Store(f.Root),"optimizer-probe");
  var tracesConsultados=false; var archiveConsultado=false;
  var v=new OptimizationVerifier((id,_)=>id switch{"harness-eligibility"=>RecomendarOtimizacao(FixturePath("objective-long.json")),"harness-proposal-policy"=>true,"harness-probe"=>true,"harness-archive-selection"=>ArchiveCandidate(),_=>false});
  var calls=new List<(string Node,string Path)>();
  var runner=new CustomGraphRunner(async (req,ct)=>
  {
   calls.Add((req.Node.Id,req.NodePath));
   if(req.Node.Id=="propose")
   {
    var listedTraces=await broker.CallAsync("traces.list",Json.Encode(new{objectiveId="objective-optimization"}),ct);
    var listedArchive=await broker.CallAsync("harness.list",Json.Encode(new{workloadProfile="repository-maintenance",taskFamily="repair"}),ct);
    tracesConsultados=listedTraces.Contains("long-1",StringComparison.Ordinal)&&listedTraces.Contains("long-3",StringComparison.Ordinal);
    archiveConsultado=listedArchive.Contains(baseline.HarnessHash,StringComparison.Ordinal);
   }
   return Proposta();
  });
  bool ArchiveCandidate(){var c=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.92,80,1,32,0),baseline.HarnessHash,"repository-maintenance","repair",new(30,10,15,8),[new("probe-long","objective-optimization","repository-maintenance","repair",new(.92,80,1,32,0),DateTimeOffset.UtcNow,true)]);var x=ParetoFrontier.Compare(c,baseline,[baseline]);if(x.Dominated||x.PassRateRegression)return false;a.Append(c);archived=true;return true;}
  var r=await ExecuteAsync(m,v,runner); Assert.True(RecomendarOtimizacao(FixturePath("objective-long.json"))); Assert.True(tracesConsultados); Assert.True(archiveConsultado); Assert.Equal("accept",r.TerminalNode); Assert.True(archived); Assert.Contains(calls,c=>c.Node=="propose"); Assert.Contains(calls,c=>c.Node=="report"&&c.Path.Contains("probe",StringComparison.Ordinal)); var snapshots=a.List(workloadProfile:"repository-maintenance",taskFamily:"repair"); Assert.Equal(2,snapshots.Length); var candidate=snapshots.Single(s=>s.HarnessHash!=baseline.HarnessHash); Assert.Equal(baseline.HarnessHash,candidate.ParentHarnessHash); Assert.Empty(a.List(workloadProfile:"outro-perfil")); Assert.True(ParetoFrontier.Dominates(candidate.Metrics,baseline.Metrics));
 }
 [Theory]
 [InlineData(0.9,120,3,50,0,true,false)]
 [InlineData(0.85,60,1,20,0,false,true)]
 public async Task CandidatoDominadoOuComRegressaoDeParetoERejeitadoNoNoArchiveSemAlterarAtivo(double passRate,decimal creditsSpent,int retries,double wallSeconds,int gateFailures,bool expectDominated,bool expectPassRateRegression)
 {
  using var f=new Fixture(); var m=ImportTemplates(f); await InitGit(f.Root); var a=new HarnessArchive(f.Root);
  var active=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.9,100,2,40,0),workloadProfile:"repository-maintenance",taskFamily:"repair"); a.Append(active);
  ParetoRegression? observed=null;
  var v=new OptimizationVerifier((id,_)=>id switch{"harness-eligibility"=>true,"harness-proposal-policy"=>true,"harness-probe"=>true,"harness-archive-selection"=>SelectByPareto(),_=>false});
  bool SelectByPareto()
  {
   var candidate=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(passRate,creditsSpent,retries,wallSeconds,gateFailures),active.HarnessHash,"repository-maintenance","repair");
   observed=ParetoFrontier.Compare(candidate,active,[active]);
   if(observed.Dominated||observed.PassRateRegression) return false;
   a.Append(candidate);
   return true;
  }
  var r=await ExecuteAsync(m,v,new CustomGraphRunner((_,_)=>Task.FromResult(Proposta())));
  Assert.Equal("reject",r.TerminalNode); Assert.Contains("archive",r.VisitedNodes); Assert.NotNull(observed);
  Assert.Equal(expectDominated,observed!.Dominated); Assert.Equal(expectPassRateRegression,observed.PassRateRegression);
  Assert.Single(a.List(workloadProfile:"repository-maintenance",taskFamily:"repair")); Assert.Equal(active,a.Read(active.HarnessHash));
 }
 [Fact] public async Task InviabilidadeRecorrenteNosTracosEncaminhaPropostaDeEmendaParaRevisaoHumanaSemAutoPromocao()
 {
  using var f=new Fixture(); var m=ImportTemplates(f);
  SeedTrace(f.Root,m,"infeasible-1","Inviabilidade recorrente em authority.md: CUDA+FP64 indisponivel");
  SeedTrace(f.Root,m,"infeasible-2","Inviabilidade recorrente em authority.md: CUDA+FP64 indisponivel");
  var a=new HarnessArchive(f.Root); var active=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.5,100,3,60,2),workloadProfile:"repository-maintenance",taskFamily:"repair"); a.Append(active);
  var broker=new ToolBroker(m,m.Specs[0],Role.Reviewer,new Store(f.Root),"optimizer-infeasible");
  HarnessOptimizationProposalOutput? emitted=null;
  var runner=new CustomGraphRunner(async (req,ct)=>
  {
   var hits=await broker.CallAsync("traces.search",Json.Encode(new{query="Inviabilidade recorrente",objectiveId="objective-optimization"}),ct);
   Assert.Contains("infeasible-1",hits,StringComparison.Ordinal); Assert.Contains("infeasible-2",hits,StringComparison.Ordinal);
   emitted=new HarnessOptimizationProposalOutput("repository-maintenance","repair",6,120,25,.25,"amendment-proposal-hash","Inviabilidade recorrente em authority.md exige emenda aprovada por humano",[new("trace","infeasible-1/trace.jsonl",new string('b',64))],MutableSurfaces:[],HumanApprovalRequiredFor:["authority.md:emenda-restricao-hardware"]);
   return new AgentResult(Verdict.Pass,"proposta de emenda de autoridade",["C1"],[],Json.Encode(emitted),Usage:new(2,"fixture"));
  });
  var v=new OptimizationVerifier((id,_)=>id switch{"harness-eligibility"=>0,"harness-proposal-policy"=>emitted is { HumanApprovalRequiredFor.Length: > 0, MutableSurfaces.Length: 0 } ? 2 : 1,_=>throw new Xunit.Sdk.XunitException("Probe ou archive nao pode executar em encaminhamento para revisao humana.")});
  var r=await ExecuteAsync(m,v,runner);
  Assert.Equal("human-review",r.TerminalNode); Assert.NotNull(emitted); Assert.Contains("authority.md:emenda-restricao-hardware",emitted!.HumanApprovalRequiredFor);
  Assert.DoesNotContain("probe",r.VisitedNodes); Assert.DoesNotContain("archive",r.VisitedNodes);
  Assert.Single(a.List(workloadProfile:"repository-maintenance",taskFamily:"repair")); Assert.Equal(active,a.Read(active.HarnessHash));
 }
 [Theory][InlineData(false,true,"reject-policy")][InlineData(true,false,"reject-probe")]
 public async Task CandidatoSemGanhoOuComProbeFalhoNaoAlteraArquivo(bool policyOk,bool probeOk,string scenario)
 {
  using var f=new Fixture(); var m=ImportTemplates(f); if(policyOk)await InitGit(f.Root); var a=new HarnessArchive(f.Root); var active=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.9,100,2,40,0),workloadProfile:"repository-maintenance",taskFamily:"repair"); a.Append(active);
  var v=new OptimizationVerifier((id,_)=>id switch{"harness-eligibility"=>true,"harness-proposal-policy"=>policyOk,"harness-probe"=>probeOk,"harness-archive-selection"=>throw new Xunit.Sdk.XunitException("Selecao nao pode ser consultada em rejeicao."),_=>false});
  var r=await ExecuteAsync(m,v,new CustomGraphRunner((_,_)=>Task.FromResult(Proposta()))); Assert.Equal("reject",r.TerminalNode); Assert.Equal(scenario,policyOk?"reject-probe":"reject-policy"); Assert.Single(a.List(workloadProfile:"repository-maintenance",taskFamily:"repair")); Assert.Equal(active,a.Read(active.HarnessHash));
 }
 [Fact] public async Task FerramentasDoArquivoSaoSomenteLeituraEComparamMesmoPerfil()
 {
  using var f=new Fixture(); var m=ImportTemplates(f); var a=new HarnessArchive(f.Root); var active=a.Snapshot(m,"harness-optimization-v1","objective-optimization",new(.8,100,2,40,1),workloadProfile:"repository-maintenance",taskFamily:"repair"); var candidate=a.Snapshot(m,"harness-optimization-v1","objective-optimization-2",new(.9,80,1,30,0),workloadProfile:"repository-maintenance",taskFamily:"repair"); a.Append(active);a.Append(candidate); var b=new ToolBroker(m,m.Specs[0],Role.Reviewer,new Store(f.Root),"archive-reader");
  var list=await b.CallAsync("harness.list",Json.Encode(new{workloadProfile="repository-maintenance"}),default); var frontier=await b.CallAsync("harness.frontier",Json.Encode(new{workloadProfile="repository-maintenance"}),default); var comparison=await b.CallAsync("harness.compare",Json.Encode(new{candidateHash=candidate.HarnessHash,activeHash=active.HarnessHash}),default);
  Assert.Contains(active.HarnessHash,list); Assert.Contains(candidate.HarnessHash,frontier); Assert.Contains("dominatedBy",comparison,StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain(b.Catalog,t=>t.Effect==ToolEffect.Write); await Assert.ThrowsAsync<FileNotFoundException>(()=>b.CallAsync("harness.compare",Json.Encode(new{candidateHash=candidate.HarnessHash,activeHash=active.HarnessHash+"x"}),default));
 }
 [Fact] public void ComportamentoNaoIntroduzServicoEspecialDeAutoAtualizacao() {var forbidden=new[]{"MetaPolicyGuard","AutoUpdater","HarnessPromotionService","RoiPolicy"};var names=typeof(GraphExecutor).Assembly.GetTypes().Select(t=>t.Name).ToArray();Assert.DoesNotContain(names,n=>forbidden.Any(x=>n.Contains(x,StringComparison.Ordinal)));}
 static Manifest ImportTemplates(Fixture f)
 {
  var relative=new[]{"roles/harness-optimizer.json","roles/harness-optimizer-prompt.md","graphs/harness-optimization.json"}; foreach(var x in relative){var source=Path.Combine(RepositoryRoot(),"templates","orchestrator",x.Replace('/',Path.DirectorySeparatorChar));var target=Path.Combine(f.Root,"templates","orchestrator",x.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(target)!);File.Copy(source,target,true);} Directory.CreateDirectory(Path.Combine(f.Root,"candidate-workspace"));
  return ManifestComposition.Resolve(f.Manifest with{Imports=["templates/orchestrator/graphs/harness-optimization.json"],WritableRoots=["src","candidate-workspace"],CreditBudget=120,Verification=[..f.Manifest.Verification,new("harness-eligibility","fixture",[]),new("harness-proposal-policy","fixture",[]),new("harness-probe","fixture",[]),new("harness-archive-selection","fixture",[])],Objectives=[new("objective-optimization","otimizar reutilizacao","harness-optimization-v1",["001"],PostObjectiveGraph:"harness-optimization-v1",WorkloadProfile:"repository-maintenance",TaskFamily:"repair")]});
 }
 static void SeedTrace(string root,Manifest m,string runId,string message){var traces=new TraceStore(root);traces.Begin(m,m.Specs[0],"harness-optimization-v1",runId,deferWrite:true);traces.Buffer(m,m.Specs[0],runId,"DiagnosticObserved",new{message},"harness-optimization-v1","eligibility");traces.Complete(m,m.Specs[0],new Store(root),runId,"harness-optimization-v1",null,null,10);}
 static Task<GraphExecutionResult> ExecuteAsync(Manifest m,IVerifier v,IGraphAgentRunner r)=>new GraphExecutor(new FakeRunner((_,_)=>throw new InvalidOperationException("Papel legado inesperado.")),v,r).ExecuteAsync(m,"harness-optimization-v1",m.Specs[0],default);
 static AgentResult Proposta(string[]? mutableSurfaces=null)=>new(Verdict.Pass,"proposta estruturada",["C1"],[],Json.Encode(new HarnessOptimizationProposalOutput("repository-maintenance","repair",8,160,55,.25,"candidate-hash","reuso previsto",[new("trace","traces/objective/run.json",new string('a',64))],mutableSurfaces??["candidate-workspace"],["authority","gates","budget"])),Usage:new(2,"fixture"));
 static bool RecomendarOtimizacao(string path){using var j=JsonDocument.Parse(File.ReadAllText(path));var x=j.RootElement;var future=x.GetProperty("expectedFutureRuns").GetInt32();var benefit=x.GetProperty("expectedBenefitCreditsPerRun").GetDecimal();var margin=x.GetProperty("uncertaintyMargin").GetDecimal();var cost=x.GetProperty("estimatedAnalysisCredits").GetDecimal()+x.GetProperty("estimatedProbeCredits").GetDecimal()+x.GetProperty("estimatedReviewCredits").GetDecimal();return future*benefit*(1-margin)>cost;}
 static string FixturePath(string name)=>Path.Combine(RepositoryRoot(),"templates","orchestrator","fixtures",name);
 static string RepositoryRoot(){for(var d=new DirectoryInfo(AppContext.BaseDirectory);d is not null;d=d.Parent)if(File.Exists(Path.Combine(d.FullName,"SpecEngine.sln")))return d.FullName;throw new DirectoryNotFoundException("Raiz do repositorio nao encontrada.");}
 static async Task InitGit(string root){File.WriteAllText(Path.Combine(root,".gitignore"),".spec-engine/\n");await Git(root,"init");await Git(root,"config","user.name","Teste");await Git(root,"config","user.email","teste@local");await Git(root,"add",".");await Git(root,"commit","-m","fixture");}
 static async Task Git(string root,params string[]args){var r=await Processes.RunAsync(new CommandSpec("git","git",args),root,default);Assert.True(r.ExitCode==0,r.Output);}
}
