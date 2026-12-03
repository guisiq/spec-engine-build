using System.Text.Json;
using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;
public sealed class StructuredSubmissionContractTests
{
 private static JsonElement E(string json)=>JsonSerializer.Deserialize<JsonElement>(json);
 [Fact] public void TypedSubmissionAcceptsValidPayloadAndRejectsControlledFields()
 {
  using var f=new Fixture();var spec=f.Manifest.Specs[0];var valid=Json.Encode(new AgentSubmission(Verdict.Pass,"ok",["C1"],[],"implementado"));var result=AgentSubmission.Parse(E(valid),spec,Role.Implementer);Assert.Equal(Verdict.Pass,result.Verdict);Assert.Null(result.Usage);
  Assert.Throws<InvalidDataException>(()=>AgentSubmission.Parse(E("{\"verdict\":\"Pass\",\"summary\":\"ok\",\"coveredCriteria\":[\"C1\"],\"findings\":[],\"handoff\":\"ok\",\"usage\":{\"aiCredits\":999}}"),spec,Role.Implementer));
  Assert.Throws<InvalidDataException>(()=>AgentSubmission.Parse(E("{\"verdict\":\"Pass\",\"summary\":\"ok\",\"coveredCriteria\":[\"C1\"],\"findings\":[],\"handoff\":\"ok\",\"executionId\":\"inventado\"}"),spec,Role.Implementer));
 }
 [Fact] public void TypedSubmissionRejectsUnknownCriterionFindingsAndMissingRequiredFields()
 {
  using var f=new Fixture();var spec=f.Manifest.Specs[0];Assert.Throws<InvalidDataException>(()=>AgentSubmission.Parse(E("{\"verdict\":\"Pass\",\"summary\":\"ok\",\"coveredCriteria\":[\"X\"],\"findings\":[],\"handoff\":\"ok\"}"),spec,Role.Implementer));Assert.Throws<InvalidDataException>(()=>AgentSubmission.Parse(E("{\"verdict\":\"Repair\",\"summary\":\"ok\",\"coveredCriteria\":[],\"findings\":[{\"id\":\"f\",\"criterionId\":\"X\",\"description\":\"x\",\"evidence\":\"y\"}],\"handoff\":\"ok\"}"),spec,Role.Implementer));Assert.Throws<InvalidDataException>(()=>AgentSubmission.Parse(E("{\"verdict\":\"Pass\",\"summary\":\"ok\",\"coveredCriteria\":[\"C1\"],\"handoff\":\"ok\"}"),spec,Role.Implementer));
 }
 [Fact] public void GraphPlanningPassMayHavePartialCoverageWithoutChangingDefault()
 {
  using var f=new Fixture();var spec=f.Manifest.Specs[0];var payload=E("{\"verdict\":\"Pass\",\"summary\":\"planejado\",\"coveredCriteria\":[],\"findings\":[],\"handoff\":\"ok\"}");
  Assert.Throws<InvalidDataException>(()=>AgentSubmission.Parse(payload,spec,Role.Architect));
  Assert.Equal(Verdict.Pass,AgentSubmission.Parse(payload,spec,Role.Architect,allowPartialPass:true).Verdict);
 }
 [Fact] public async Task GraphCollectsTypedSubmitAndFileErrorsInTheSameRetry()
 {
  using var f = new Fixture(); var m = DefaultGraph.Apply(f.Manifest); var calls = 0;
  var runner = new FakeRunner((request, _) =>
  {
   var submit = new SpecEngine.Cli.CopilotSubmission(request.Spec, request.Role, resultCheck: request.ResultCheck);
   if (++calls == 1)
   {
    Assert.Throws<InvalidDataException>(() => submit.SubmitElement(E("""{"verdict":"Pass","summary":"ok","findings":[],"handoff":"ok"}""")));
    var inSession = Assert.Throws<InvalidDataException>(() => submit.Submit(new(Verdict.Pass,"ok",["X"],[],"feito", [new(MemoryKind.Fact,"estado",[new("spec.md","inválido")])])));
    Assert.Contains("coveredCriteria: X", inSession.Message); Assert.Contains("citado=inválido; atual=", inSession.Message);
   }
   else
   {
    if (calls == 2)
    {
     Assert.Equal(Role.Implementer, request.Role); Assert.Contains("coveredCriteria: X", request.Context);
     Assert.Contains("citado=inválido; atual=" + Identity.FileHash(Path.Combine(f.Root, "spec.md")), request.Context);
    }
    submit.Submit(new(Verdict.Pass,"ok",["C1"],[],"feito"));
   }
   return Task.FromResult(submit.Complete(new(null,"test")));
  });
  var result = await new GraphExecutor(runner, new FakeVerifier()).ExecuteAsync(m, DefaultGraph.Id, m.Specs[0], default);
  Assert.Equal(new[]{"implement","implement","verify","review","final_verify","addenda","done"}, result.VisitedNodes);
 }
 [Fact] public async Task AuthorFixesGraphInvariantsInsideTheSessionWithoutAnotherNodeCall()
 {
  using var f = new Fixture(); var m = DefaultGraph.Apply(f.Manifest); var hash = Identity.FileHash(Path.Combine(f.Root, "spec.md")); var first = true;
  var runner = new FakeRunner((request, _) =>
  {
   var submit = new SpecEngine.Cli.CopilotSubmission(request.Spec, request.Role, resultCheck: request.ResultCheck);
   if (first)
   {
    first = false;
    var typo = Assert.Throws<InvalidDataException>(() => submit.Submit(new(Verdict.Pass,"ok",["C1"],[],"feito",[new(MemoryKind.Fact,"estado",[new("spec.md",hash[..20]+hash[21..])])])));
    Assert.Contains("atual=" + hash, typo.Message);
    Assert.Equal("Resultado registrado.", submit.Submit(new(Verdict.Pass,"ok",["C1"],[],"feito",[new(MemoryKind.Fact,"estado",[new("spec.md",hash)])])));
   }
   else submit.Submit(new(Verdict.Pass,"ok",["C1"],[],"feito"));
   return Task.FromResult(submit.Complete(new(null,"test")));
  });
  var result = await new GraphExecutor(runner, new FakeVerifier()).ExecuteAsync(m, DefaultGraph.Id, m.Specs[0], default);
  Assert.Equal(new[]{"implement","verify","review","final_verify","addenda","done"}, result.VisitedNodes);
  Assert.DoesNotContain(new Store(f.Root).Journal(), e => e.Kind == "InvariantRejected");
  Assert.Equal(hash, Assert.Single(new MemoryCatalog(new Store(f.Root), m).Records).Sources.Single().Hash);
 }
 [Fact] public async Task StructuredObjectsAndArraysReachDecisionBrokerIntact()
 {
  using var f=new Fixture();var broker=new ToolBroker(f.Manifest,f.Manifest.Specs[0],Role.Implementer,new Store(f.Root),"array",new RuleDecisionEngine());var args=JsonSerializer.SerializeToElement(new{state="estado\n{\"x\":1}",questions=new[]{new{name="q1",kind="Binary",question="É seguro?",options=new[]{"sim","não"}}},contextRefs=new[]{"src/a"},policyVersion="v1"});var result=Json.Decode<JsonElement>(await broker.CallStructuredAsync("decision.batch",args,default));Assert.Single(result.EnumerateArray());
 }
}
