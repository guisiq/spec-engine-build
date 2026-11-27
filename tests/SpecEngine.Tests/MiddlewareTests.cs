using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;
public sealed class MiddlewareTests
{
 static AgentResult Pass => new(Verdict.Pass,"ok",["C1"],[],"ok");
 static RoleDefinition Role => new("Implementer",[RoleCapability.Read],["files.read"],"agent-result-v3","test");
 [Fact] public void MinimalPromptIsContractOnly() { using var f=new Fixture(); var p=MinimalPromptAssemblerMiddleware.Assemble(Role,f.Manifest.Specs[0],30,10,20,1000); var full=ContextAssembler.Build(f.Manifest,f.Manifest.Specs[0],new Store(f.Root),[]); Assert.Contains("SCHEMA DE SAÍDA",p); Assert.DoesNotContain("FONTE authority.md",p); Assert.True(p.Length<full.Length); }
 [Fact] public async Task OutputIsCompacted() { using var f=new Fixture(); var m=new ToolOutputCompactionMiddleware(new("tool-compaction",MaxOutputChars:10)); var result=await m.CompactAsync(new string('x',100),f.Root,new Store(f.Root),f.Manifest.Specs[0],"run","read",default); Assert.Contains("compact",result); }
 [Fact] public void InvariantsRejectBadPayload() { using var f=new Fixture(); var m=new InvariantVerifierMiddleware(new("invariant-verifier"),null); Assert.Throws<InvalidDataException>(()=>m.Validate(f.Root,f.Manifest.Specs[0],Pass with {CoveredCriteria=["unknown"]})); Assert.Throws<InvalidDataException>(()=>m.Validate(f.Root,f.Manifest.Specs[0],Pass with {Findings=[new("x","C1","x","runs/missing.json#sha256=00#/x")]})); }
 [Fact] public void DeadlineIsTyped() { Assert.Equal(LoopOutcome.PausedByDeadline,new CooperativeDeadlineMiddleware().Interpret([new("x",3,false,"pause",1)])); }
}
