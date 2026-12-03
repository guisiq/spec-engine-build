using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;

public sealed class MiddlewareRepairTests
{
 static AgentResult Pass => new(Verdict.Pass, "ok", ["C1"], [], "ok");
 static RoleDefinition Writer => new("Implementer", [RoleCapability.Read, RoleCapability.Write], ["files.read"], "agent-result-v3", "test");

 [Fact] public async Task SmallToolOutputIsPreserved()
 {
  using var f = new Fixture(); var m = new ToolOutputCompactionMiddleware(new("tool-compaction", MaxOutputChars: 10));
  Assert.Equal("small", await m.CompactAsync("small", f.Root, new Store(f.Root), f.Manifest.Specs[0], "run", "read", default));
 }

 [Fact] public void GateHeartbeatDistinguishesFreshProgressMarkerAndStall()
 {
  using var f = new Fixture(); var monitor = new GateHeartbeatMonitor(); var now = DateTimeOffset.UtcNow;
  File.WriteAllText(Path.Combine(f.Root, "progress.json"), "{}");
  Assert.Equal(GateHeartbeatState.Active, monitor.Inspect(f.Root, new("gate", 3, false, "", 0), now, 120));
  File.Delete(Path.Combine(f.Root, "progress.json"));
  Assert.Equal(GateHeartbeatState.Active, monitor.Inspect(f.Root, new("gate", 3, false, "[PROGRESSO] 2/5", 0), now, 120));
  Assert.Equal(GateHeartbeatState.Stalled, monitor.Inspect(f.Root, new("gate", 3, false, "sem sinal", 0), now, 120));
 }

 [Fact] public async Task InvariantHookPreservesFindingsAndReportsEveryIndependentViolation()
 {
  using var f = new Fixture(); var middleware = new InvariantVerifierMiddleware(new("invariant-verifier"), null);
  var graph = DefaultGraph.Definition("check"); var result = Pass with { CoveredCriteria = ["unknown"], Findings = [new("domain", "C1", "defeito encontrado", "teste")] }; var context = Context(f, graph, graph.Nodes[0]); context.AgentResult = result;
  await middleware.OnAfterNodeAsync(context, default);
  Assert.Equal(Verdict.Repair, context.AgentResult!.Verdict); Assert.Contains(result.Findings[0], context.AgentResult.Findings);
  Assert.Equal(3, context.AuthorCorrections.Length);
  Assert.Equal(middleware.Validate(f.Root, f.Manifest.Specs[0], result), context.AuthorCorrections);
 }

 [Fact] public void HashIgnoreAndRunsPointerValidationAreDeterministic()
 {
  using var f = new Fixture(); var middleware = new InvariantVerifierMiddleware(new("invariant-verifier"), ["README.md", "*.Tests"]);
  Directory.CreateDirectory(Path.Combine(f.Root, "tests", "SpecEngine.Tests")); File.WriteAllText(Path.Combine(f.Root, "tests", "SpecEngine.Tests", "Unit.cs"), "ok"); File.WriteAllText(Path.Combine(f.Root, "README.md"), "ok");
  Assert.Empty(middleware.Validate(f.Root, f.Manifest.Specs[0], Pass with { Memories = [new(MemoryKind.Decision, "x", [new("README.md", "not-a-hash"), new("tests/SpecEngine.Tests/Unit.cs", "not-a-hash")])] }));
  var runs = Path.Combine(f.Root, "runs"); Directory.CreateDirectory(runs); var file = Path.Combine(runs, "evidence.json"); File.WriteAllText(file, "{\"a\":[{\"value\":1}]}");
  var citation = "(runs/evidence.json#sha256=" + Identity.FileHash(file) + "#/a/0/value)";
  Assert.Empty(middleware.Validate(f.Root, f.Manifest.Specs[0], Pass with { Verdict = Verdict.Repair, Findings = [new("f", "C1", "ok", citation)] }));
  var errors = middleware.Validate(f.Root, f.Manifest.Specs[0], Pass with { Verdict = Verdict.Repair, Findings = [new("f", "C1", "bad", "runs/no-pointer.json " + citation.Replace("/a/0/value", "/a/9/value"))] });
  Assert.Equal(2, errors.Length); Assert.Contains(errors, e => e.Description.Contains("no-pointer.json")); Assert.Contains(errors, e => e.Description.Contains("/a/9/value"));
 }

 [Fact] public async Task InvalidLoopProposalWrittenByCurrentExecutionIsReturnedForRepair()
 {
  using var f = new Fixture();
  var graph = DefaultGraph.Definition("check");
  var manifest = f.Manifest with { Loop = new("V1", "L-I", "loop/next.json", "specs", "analysis.md", ["spec.md"], ["check"], ["Análise registrada"], 3) };
  var store = new Store(f.Root);
  var context = new LoopContext { Manifest = manifest, Graph = graph, Node = graph.Nodes[0], Spec = manifest.Specs[0], Store = store, RunId = "run", Workspace = f.Root, RemainingCredits = 30, Role = Writer };
  Directory.CreateDirectory(Path.Combine(f.Root, "loop"));
  File.WriteAllText(Path.Combine(f.Root, "loop", "next.json"), """{"iteration":1,"decision":"Pivot","rationale":"evidência","evidence":["runs/registry.jsonl"],"specs":[{"id":"CGP2-I01a-pivot","goal":"testar pivot","scope":["teste"],"hypothesis":"ganho"}]}""");
  context.Store.Event(context.RunId, "ToolIntent", new { callId = "write-1", name = "files.write", target = "loop/next.json" }, context.Spec.Id);
  context.Store.Event(context.RunId, "ToolCompleted", new { callId = "write-1", name = "files.write" }, context.Spec.Id);

  var middleware = new InvariantVerifierMiddleware(new("invariant-verifier"), null);
  var errors = middleware.Precheck(context, Pass);
  context.AgentResult = Pass;
  await middleware.OnAfterNodeAsync(context, default);

  Assert.Contains(errors, error => error.Contains("Proposta do loop inválida", StringComparison.Ordinal));
  Assert.Equal(Verdict.Repair, context.AgentResult!.Verdict);
  Assert.Contains(context.AgentResult.Findings, finding => finding.Description.Contains("Proposta do loop inválida", StringComparison.Ordinal));
 }

 [Fact] public void ExistingInvalidLoopProposalIsIgnoredWhenCurrentExecutionDidNotWriteIt()
 {
  using var f = new Fixture();
  var graph = DefaultGraph.Definition("check");
  var manifest = f.Manifest with { Loop = new("V1", "L-I", "loop/next.json", "specs", "analysis.md", ["spec.md"], ["check"], ["Análise registrada"], 3) };
  var context = new LoopContext { Manifest = manifest, Graph = graph, Node = graph.Nodes[0], Spec = manifest.Specs[0], Store = new Store(f.Root), RunId = "run", Workspace = f.Root, RemainingCredits = 30, Role = Writer };
  Directory.CreateDirectory(Path.Combine(f.Root, "loop"));
  File.WriteAllText(Path.Combine(f.Root, "loop", "next.json"), """{"id":"stale-invalid-proposal"}""");

  Assert.Empty(new InvariantVerifierMiddleware(new("invariant-verifier"), null).Precheck(context, Pass));
 }

 [Fact] public async Task PrecheckIgnoresNonGitWorkspaceAndBlocksDirtyGitTarget()
 {
  using var f = new Fixture(); var graph = DefaultGraph.Definition("check");
  await new CleanWorktreePreCommitMiddleware(new("clean-worktree", TargetPaths: ["src"])).OnBeforeNodeAsync(Context(f, graph, graph.Nodes[0]), default);
  Directory.CreateDirectory(Path.Combine(f.Root, "repo", "src")); var file = Path.Combine(f.Root, "repo", "src", "tracked.txt"); File.WriteAllText(file, "base");
  await Git(f.Root, "init"); await Git(f.Root, "config", "user.email", "spec@example.test"); await Git(f.Root, "config", "user.name", "Spec Tests");
  await Git(f.Root, "add", "repo/src/tracked.txt"); await Git(f.Root, "commit", "-m", "base"); File.WriteAllText(file, "dirty");
  var dirty = Context(f, graph, graph.Nodes[0]);
  await Assert.ThrowsAsync<InvalidOperationException>(() => new CleanWorktreePreCommitMiddleware(new("clean-worktree", TargetPaths: ["repo/src"])).OnBeforeNodeAsync(dirty, default));
  dirty.RemainingCredits = 5;
  var pipeline = new LoopMiddlewarePipeline([new CreditFloorGuardMiddleware(new("credit-floor", CreditFloor: 30)), new CleanWorktreePreCommitMiddleware(new("clean-worktree", TargetPaths: ["repo/src"]))]);
  await pipeline.BeforeAsync(dirty, default);
  Assert.Equal(LoopOutcome.InsufficientCredits, dirty.Outcome);
 }

 [Fact] public async Task PrecheckIgnoresEngineWritesAndWarnsOnExternalEdits()
 {
  using var f = new Fixture(); var graph = DefaultGraph.Definition("check");
  Directory.CreateDirectory(Path.Combine(f.Root, "repo", "src")); var tracked = Path.Combine(f.Root, "repo", "src", "tracked.txt"); File.WriteAllText(tracked, "base");
  await Git(f.Root, "init"); await Git(f.Root, "config", "user.email", "spec@example.test"); await Git(f.Root, "config", "user.name", "Spec Tests");
  await Git(f.Root, "add", "repo/src/tracked.txt"); await Git(f.Root, "commit", "-m", "base");
  var middleware = new CleanWorktreePreCommitMiddleware(new("clean-worktree", TargetPaths: ["repo/src"])); var context = Context(f, graph, graph.Nodes[0]);
  context.Store.Event("previous", "ToolIntent", new { callId = "w1", name = "files.write", target = "repo/src/ação.txt", arguments = new { path = "repo/src/ação.txt", content = "engine" } }, context.Spec.Id);
  File.WriteAllText(Path.Combine(f.Root, "repo", "src", "ação.txt"), "engine");
  await middleware.OnBeforeNodeAsync(context, default);
  File.WriteAllText(tracked, "external");
  var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.OnBeforeNodeAsync(context, default));
  Assert.Contains("repo/src/tracked.txt", blocked.Message); Assert.DoesNotContain("ação", blocked.Message);
  var tolerant = new LoopContext { Manifest = context.Manifest with { Execution = new(graph.Id, ExternalEdits: ExternalEditPolicy.Warn) }, Graph = graph, Node = graph.Nodes[0], Spec = context.Spec, Store = context.Store, RunId = "run", Workspace = f.Root, RemainingCredits = 30, Role = Writer };
  await middleware.OnBeforeNodeAsync(tolerant, default);
  var detected = Assert.Single(context.Store.Journal(), e => e.Kind == "ExternalEditDetected");
  Assert.Equal("repo/src/tracked.txt", Assert.Single(detected.Data.GetProperty("files").EnumerateArray()).GetString());
 }

 [Fact] public async Task CooperativeDeadlineLogsHeartbeatAndReconcileRunsWithoutAutoCommit()
 {
  using var f = new Fixture(); var graph = DefaultGraph.Definition("check"); var context = Context(f, graph, graph.Nodes[0]);
  context.GateResults = [new("gate", 3, false, "[PROGRESSO] 1/2", 0)];
  await new CooperativeDeadlineMiddleware(new("cooperative-deadline", HeartbeatTimeoutSeconds: 45)).OnAfterNodeAsync(context, default);
  Assert.Equal(LoopOutcome.PausedByDeadline, context.Outcome);
  Assert.Contains(context.Store.Journal().Where(e => e.SpecId == f.Manifest.Specs[0].Id), e => e.Kind == "GateHeartbeatChecked" && e.Data.GetProperty("timeoutSeconds").GetInt32() == 45);

  var manifest = f.Manifest with { AutoCommit = false }; var spec = manifest.Specs[0]; var file = Path.Combine(f.Root, "src", "owned.txt"); File.WriteAllText(file, "base");
  await Git(f.Root, "init"); await Git(f.Root, "config", "user.email", "spec@example.test"); await Git(f.Root, "config", "user.name", "Spec Tests");
  await Git(f.Root, "add", "src/owned.txt"); await Git(f.Root, "commit", "-m", "base");
  await CompletionCommit.RecordWriteAsync(manifest, spec, context.Store, "src/owned.txt", "external", "run", default);
  File.WriteAllText(file, "external"); await Git(f.Root, "add", "src/owned.txt"); await Git(f.Root, "commit", "-m", "commit humano");
  await new CleanWorktreePreCommitMiddleware(new("clean-worktree")).ReconcileAsync(manifest, spec, context.Store, "reconcile", default);
  Assert.Empty(context.Store.Read<OwnedWrite[]>(spec.Id, CompletionCommit.WritesFile)!);
 }

 [Fact] public async Task PrecheckIncludesExternalRootsAndRecognizesEngineWrites()
 {
  using var f = new Fixture(); var workspace = Path.Combine(f.Root, "workspace"); var external = Path.Combine(f.Root, "EvoCore");
  Directory.CreateDirectory(workspace); Directory.CreateDirectory(external);
  var tracked = Path.Combine(external, "tracked.txt"); File.WriteAllText(tracked, "base");
  await Git(external, "init"); await Git(external, "config", "user.email", "spec@example.test"); await Git(external, "config", "user.name", "Spec Tests");
  await Git(external, "add", "tracked.txt"); await Git(external, "commit", "-m", "base");
  var graph = DefaultGraph.Definition("check");
  var manifest = f.Manifest with { Workspace = workspace, ExternalRoots = [new("EvoCore", "../EvoCore", true)] };
  var store = new Store(workspace);
  var context = new LoopContext { Manifest = manifest, Graph = graph, Node = graph.Nodes[0], Spec = manifest.Specs[0], Store = store, RunId = "run", Workspace = workspace, RemainingCredits = 30, Role = Writer };
  var broker = new ToolBroker(manifest, manifest.Specs[0], Role.Implementer, store, "run");
  await broker.CallAsync("files.write", """{"path":"@EvoCore/owned.txt","content":"engine"}""", default);
  var middleware = new CleanWorktreePreCommitMiddleware(new("clean-worktree"));
  await middleware.OnBeforeNodeAsync(context, default);
  File.WriteAllText(tracked, "external");
  var error = await Assert.ThrowsAsync<InvalidOperationException>(() => middleware.OnBeforeNodeAsync(context, default));
  Assert.Contains("tracked.txt", error.Message);
  Assert.DoesNotContain("owned.txt", error.Message);
 }

 [Fact] public async Task ReconcilesIdenticalExternalCommitWithoutEngineMarker()
 {
  using var f = new Fixture(); var manifest = f.Manifest with { AutoCommit = true }; var store = new Store(f.Root); var spec = manifest.Specs[0];
  var file = Path.Combine(f.Root, "src", "owned.txt"); File.WriteAllText(file, "base");
  await Git(f.Root, "init"); await Git(f.Root, "config", "user.email", "spec@example.test"); await Git(f.Root, "config", "user.name", "Spec Tests");
  await Git(f.Root, "add", "src/owned.txt"); await Git(f.Root, "commit", "-m", "base");
  await CompletionCommit.RecordWriteAsync(manifest, spec, store, "src/owned.txt", "external", "run", default); File.WriteAllText(file, "external");
  await Git(f.Root, "add", "src/owned.txt"); await Git(f.Root, "commit", "-m", "commit humano sem marcador");
  var write = store.Read<OwnedWrite[]>(spec.Id, CompletionCommit.WritesFile)!.Single() with { InitiallyClean = false };
  store.Write(spec.Id, CompletionCommit.WritesFile, new[] { write });
  await new CleanWorktreePreCommitMiddleware(new("clean-worktree")).ReconcileAsync(manifest, spec, store, "reconcile", default);
  Assert.Empty(store.Read<OwnedWrite[]>(spec.Id, CompletionCommit.WritesFile)!);
 }

 static LoopContext Context(Fixture f, GraphDefinition graph, GraphNode node) => new()
 { Manifest = f.Manifest with { RoleSets = [new("default", [Writer])], Graphs = [graph] }, Graph = graph, Node = node, Spec = f.Manifest.Specs[0], Store = new Store(f.Root), RunId = "run", Workspace = f.Root, RemainingCredits = 30, Role = Writer };
 static async Task Git(string directory, params string[] args)
 {
  var r = await Processes.RunAsync(new("git-test", "git", args, 30), directory, default);
  Assert.True(r.ExitCode == 0 && !r.TimedOut, r.Output);
 }
}
