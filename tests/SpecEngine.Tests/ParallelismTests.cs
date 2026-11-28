using System.Diagnostics;
using SpecEngine;
using Xunit;
namespace SpecEngine.Tests;

public sealed class ParallelismTests
{
    private static RoleDefinition Role(RoleCapability capability = RoleCapability.Read) => new("Implementer", [capability], ["files.read"], "agent-result-v3", "test");

    [Fact]
    public async Task SchedulerExecutaAteMaxConcurrencyESerializaRaizesSobrepostas()
    {
        var active = 0; var peak = 0; var overlapPeak = 0;
        var disjoint = Enumerable.Range(0, 3).Select(i => new DagBranch<int>(i.ToString(), [], [Path.Combine(Path.GetTempPath(), "root" + i)], async ct => { var now = Interlocked.Increment(ref active); InterlockedExtensions.Max(ref peak, now); try { await Task.Delay(150, ct); return i; } finally { Interlocked.Decrement(ref active); } })).ToArray();
        var scheduler = new DagScheduler(new ParallelismDefinition(3)); var watch = Stopwatch.StartNew(); await scheduler.RunAsync(disjoint); watch.Stop(); Assert.Equal(3, peak); Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(380));
        var sameRoot = Path.Combine(Path.GetTempPath(), "same"); var overlap = Enumerable.Range(0, 3).Select(i => new DagBranch<int>(i.ToString(), [], [sameRoot], async ct => { var now = Interlocked.Increment(ref active); InterlockedExtensions.Max(ref overlapPeak, now); try { await Task.Delay(20, ct); return i; } finally { Interlocked.Decrement(ref active); } })).ToArray();
        await scheduler.RunAsync(overlap); Assert.Equal(1, overlapPeak);
    }

    [Fact]
    public async Task ObjectiveSchedulerExecutaTresSpecsEmParaleloSemCorromperJournal()
    {
        using var fixture = new Fixture(); var graph = SingleAgentGraph("objective"); var first = fixture.Manifest.Specs[0] with { WritableRoots = ["src"] }; var specs = new[] { first, first with { Id = "002", WritableRoots = ["tests"] }, first with { Id = "003", WritableRoots = ["report"] } }; var manifest = fixture.Manifest with { Specs = specs, WritableRoots = [], RoleSets = [new("roles", [Role(RoleCapability.Write)])], Graphs = [graph], Objectives = [new("batch", "executar", graph.Id, ["001", "002", "003"])], Parallelism = new(3), CreditBudget = 30, Middleware = [new("credit-floor", CreditFloor: 1)] }; var active = 0; var peak = 0; var runner = new CustomGraphRunner(async (request, ct) => { var now = Interlocked.Increment(ref active); InterlockedExtensions.Max(ref peak, now); try { await Task.Delay(200, ct); var store = new Store(fixture.Root); store.Event(request.ExecutionId, "BranchCompleted", new { request.Spec.Id }, request.Spec.Id); store.Write(request.Spec.Id, "owned-writes.json", new[] { request.Spec.Id + ".cs" }); return new AgentResult(Verdict.Pass, "ok", ["A1"], [], "ok", Usage: new(1, "test")); } finally { Interlocked.Decrement(ref active); } });
        var watch = Stopwatch.StartNew();
        var results = await new ObjectiveScheduler(new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner)).ExecuteAsync(manifest, "batch", default);
        watch.Stop();
        Assert.Equal(3, peak); Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(520)); Assert.Equal(3, results.Count); Assert.All(results.Values, result => Assert.Equal(Verdict.Pass, LastVerdict(result))); Assert.Equal(3, new Store(fixture.Root).Journal().Count(e => e.Kind == "BranchCompleted"));
        var storeCheck = new Store(fixture.Root); foreach (var id in new[] { "001", "002", "003" }) { var owned = storeCheck.Read<string[]>(id, "owned-writes.json"); Assert.NotNull(owned); Assert.Equal(new[] { id + ".cs" }, owned!); }
    }

    [Fact]
    public async Task FanOutFanInCompositorRecebeResumoEResultaEmOrcamentoConsistente()
    {
        using var fixture = new Fixture(); var child = SingleAgentGraph("child"); var compose = SingleAgentGraph("compose"); var root = new GraphDefinition("root", "roles", "fanout", ["fanin"], [new("fanout", GraphNodeType.FanOut, Branches: ["child", "child", "child"]), new("fanin", GraphNodeType.FanIn, JoinMode: FanInMode.All, Compose: "compose")], [new("fanout", "fanin")], MaxVisits: 1, Parallelism: new(3)); var manifest = fixture.Manifest with { RoleSets = [new("roles", [Role()])], Graphs = [child, compose, root], CreditBudget = 30, Middleware = [new("credit-floor", CreditFloor: 1)] }; var active = 0; var peak = 0; var runner = new CustomGraphRunner(async (request, ct) => { var now = Interlocked.Increment(ref active); InterlockedExtensions.Max(ref peak, now); try { await Task.Delay(request.Graph.Id == "child" ? 120 : 1, ct); return new AgentResult(Verdict.Pass, request.Graph.Id + " ok", ["A2"], [], request.Graph.Id + " handoff", Usage: new(1, "test")); } finally { Interlocked.Decrement(ref active); } });
        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner).ExecuteAsync(manifest, root.Id, manifest.Specs[0], default); var fanIn = Assert.Single(result.NodeResults, x => x.Type == GraphNodeType.FanIn); Assert.Equal(Verdict.Pass, fanIn.Verdict); Assert.Equal("child", fanIn.SelectedBranch); Assert.Equal(3, peak); Assert.Equal(3, fanIn.BranchResults!.Length); Assert.Equal(26, result.RemainingCredits); Assert.Equal("child", result.State!["selectedBranch"]); Assert.Contains("child handoff", result.State["branchResults"]); Assert.Contains(Verdict.Pass.ToString(), result.State["branchResults"]); Assert.NotNull(fanIn.SubgraphResult); Assert.Equal("child", fanIn.SubgraphResult!.State!["selectedBranch"]); Assert.Contains("child handoff", fanIn.SubgraphResult.State["branchResults"]);
    }

    [Fact]
    public async Task FanOutComEscritaESobreposicaoSerializaEmDisjointRoots()
    {
        using var fixture = new Fixture(); var child = SingleAgentGraph("child"); var root = new GraphDefinition("root", "roles", "fanout", ["fanin"], [new("fanout", GraphNodeType.FanOut, Branches: ["child", "child", "child"]), new("fanin", GraphNodeType.FanIn, JoinMode: FanInMode.All)], [new("fanout", "fanin")], MaxVisits: 1, Parallelism: new(3, IsolationMode.DisjointRoots));
        var manifest = fixture.Manifest with { RoleSets = [new("roles", [Role(RoleCapability.Write)])], Graphs = [child, root], WritableRoots = ["src"], CreditBudget = 30, Middleware = [new("credit-floor", CreditFloor: 1)] };
        var active = 0; var peak = 0;
        var runner = new CustomGraphRunner(async (_, ct) => { var now = Interlocked.Increment(ref active); InterlockedExtensions.Max(ref peak, now); try { await Task.Delay(30, ct); return new AgentResult(Verdict.Pass, "ok", ["A3"], [], "ok", Usage: new(1, "test")); } finally { Interlocked.Decrement(ref active); } });
        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner).ExecuteAsync(manifest, root.Id, manifest.Specs[0], default);
        Assert.Equal(Verdict.Pass, LastVerdict(result)); Assert.Equal(1, peak);
    }

    [Fact]
    public async Task FailFastCancelaRamosAtivosEAguardaTermino()
    {
        var finished = false; var branches = new[] { new DagBranch<int>("falha", [], [], async ct => { await Task.Delay(10, ct); throw new InvalidOperationException("falha"); }), new DagBranch<int>("ativo", [], [], async ct => { try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } finally { finished = true; } return 1; }) }; var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => new DagScheduler(new(2, FailFast: true)).RunAsync(branches)); Assert.Equal("falha", exception.Message); Assert.True(finished);
    }

    [Fact]
    public async Task StoreSuportaLocksHierarquicosEAppendConcorrenteSemCorromperJournal()
    {
        using var fixture = new Fixture(); var storeA = new Store(fixture.Root); var storeB = new Store(fixture.Root); using (var outer = storeA.Lock("objective/spec")) using (var independent = storeB.Lock("objective/spec-2")) { await Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => (i % 2 == 0 ? storeA : storeB).Event("run-" + i, "NodeEntered", new { i }, "001")))); } var journal = new Store(fixture.Root).Journal(); Assert.Equal(100, journal.Length); Assert.Equal(100, journal.Select(x => x.ExecutionId).Distinct().Count());
    }

    [Fact]
    public async Task GitWorktreeIntegraRamosSemConflitoDeterministicamente()
    {
        using var fixture = new Fixture(); await InitGit(fixture.Root, "base\n");
        var child = SingleAgentGraph("child"); var root = new GraphDefinition("root", "roles", "fanout", ["fanin"], [new("fanout", GraphNodeType.FanOut, Branches: ["child", "child"]), new("fanin", GraphNodeType.FanIn, JoinMode: FanInMode.All)], [new("fanout", "fanin")], MaxVisits: 1, Parallelism: new(2, IsolationMode.GitWorktree));
        var manifest = fixture.Manifest with { RoleSets = [new("roles", [Role(RoleCapability.Write)])], Graphs = [child, root], WritableRoots = ["src"], CreditBudget = 30, Middleware = [new("credit-floor", CreditFloor: 1)] };
        var runner = new CustomGraphRunner((request, _) => { var file = request.NodePath.EndsWith("child-0", StringComparison.Ordinal) ? "a.txt" : "b.txt"; var dir = Path.Combine(request.Workspace, "src"); Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, file), file + "\n"); return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["A3"], [], "ok", Usage: new(1, "test"))); });
        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner).ExecuteAsync(manifest, root.Id, manifest.Specs[0], default);
        Assert.Equal(Verdict.Pass, LastVerdict(result));
        Assert.Equal("a.txt\n", File.ReadAllText(Path.Combine(fixture.Root, "src", "a.txt")).Replace("\r\n", "\n"));
        Assert.Equal("b.txt\n", File.ReadAllText(Path.Combine(fixture.Root, "src", "b.txt")).Replace("\r\n", "\n"));
        var status = await Processes.RunAsync(new CommandSpec("status", "git", ["status", "--porcelain"]), fixture.Root, default);
        Assert.Equal(0, status.ExitCode); Assert.Equal("", status.Output.Trim());
    }

    [Fact]
    public async Task GitWorktreeIntegraRamosEmGrafoEReverteConflitoSemSujarPrincipal()
    {
        using var fixture = new Fixture(); await InitGit(fixture.Root, "base\n");
        var child = SingleAgentGraph("child"); var root = new GraphDefinition("root", "roles", "fanout", ["fanin"], [new("fanout", GraphNodeType.FanOut, Branches: ["child", "child"]), new("fanin", GraphNodeType.FanIn)], [new("fanout", "fanin")], MaxVisits: 1, Parallelism: new(2, IsolationMode.GitWorktree));
        var manifest = fixture.Manifest with { RoleSets = [new("roles", [Role(RoleCapability.Write)])], Graphs = [child, root], WritableRoots = ["shared.txt"], CreditBudget = 30, Middleware = [new("credit-floor", CreditFloor: 1)] };
        var runner = new CustomGraphRunner((request, _) => { var text = request.NodePath.EndsWith("child-0", StringComparison.Ordinal) ? "primeiro\n" : "segundo\n"; File.WriteAllText(Path.Combine(request.Workspace, "shared.txt"), text); return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["A3"], [], "ok", Usage: new(1, "test"))); });
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(manifest, root.Id, manifest.Specs[0], default));
        Assert.Contains("Conflito", error.Message); Assert.Equal("base\n", File.ReadAllText(Path.Combine(fixture.Root, "shared.txt")).Replace("\r\n", "\n"));
        var status = await Processes.RunAsync(new CommandSpec("status", "git", ["status", "--porcelain"]), fixture.Root, default); Assert.Equal(0, status.ExitCode); Assert.Equal("", status.Output.Trim());
    }

    private static GraphDefinition SingleAgentGraph(string id) => new(id, "roles", "work", ["work"], [new("work", GraphNodeType.Agent, Role: "Implementer")], [], MaxVisits: 1);
    private static Verdict? LastVerdict(GraphExecutionResult result) => result.NodeResults.LastOrDefault()?.Verdict;
    private static async Task InitGit(string directory, string sharedContent) { await Git(directory, "init"); await Git(directory, "config", "user.name", "Teste"); await Git(directory, "config", "user.email", "teste@local"); File.WriteAllText(Path.Combine(directory, ".gitignore"), ".spec-engine/\n"); File.WriteAllText(Path.Combine(directory, "shared.txt"), sharedContent); await Git(directory, "add", "."); await Git(directory, "commit", "-m", "base"); }
    private static async Task Git(string directory, params string[] args) { var result = await Processes.RunAsync(new CommandSpec("git", "git", args), directory, default); Assert.True(result.ExitCode == 0, result.Output); }
}
internal static class InterlockedExtensions { public static void Max(ref int target, int value) { var observed = target; while (observed < value && Interlocked.CompareExchange(ref target, value, observed) != observed) observed = target; } }
