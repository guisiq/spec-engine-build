using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public class LoopTests
{
    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";

    private static (string Path, Fixture F) Setup(LoopDecision[]? approval = null)
    {
        var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Root, "analysis.md"), "# Análise {{ITERATION}} -> {{NEXT_ITERATION}} em {{PROPOSAL_FILE}}\n{{ITERATION_SPECS}}");
        var m = f.Manifest with
        {
            Workspace = ".",
            Loop = new("V1", "L-I", "loop/next.json", "specs", "analysis.md", ["spec.md"], ["check"], ["Análise registrada", "Proposta válida"], 3, approval),
        };
        var path = Path.Combine(f.Root, "manifest.json");
        File.WriteAllText(path, Json.Encode(m));
        return (path, f);
    }
    private static void Propose(Fixture f, LoopProposal p)
    {
        Directory.CreateDirectory(Path.Combine(f.Root, "loop"));
        File.WriteAllText(Path.Combine(f.Root, "loop", "next.json"), Json.Encode(p));
    }
    private static LoopProposal Proposal(int iteration, LoopDecision decision = LoopDecision.Deepen) =>
        new(iteration, decision, "Ganho promissor com IC largo.", ["runs/registry.jsonl#exp-1"],
            [new("dim1-neuronio", "Dimensão 1", "Imitar neurônios", ["S1"], [], ["rodar experimento"], ["experimento executado", "métricas registradas"])]);

    [Fact] public async Task ProposalAppendsIterationSpecsAndAnalysisThatRun()
    {
        var (path, f) = Setup(); using var _ = f;
        Propose(f, Proposal(1));
        var step = LoopPlanner.Advance(path);
        Assert.Equal(LoopPlanner.Outcome.Applied, step.Outcome);
        Assert.Equal(new[] { "L-I01a-dim1-neuronio", "L-I01z-analise" }, step.SpecIds);
        var m = Engine.Load(path);
        Assert.Equal(new[] { "001", "L-I01a-dim1-neuronio", "L-I01z-analise" }, m.Specs.Select(s => s.Id));
        Assert.Equal(new[] { "L-I01a-dim1-neuronio" }, m.Specs[2].Dependencies);
        Assert.Equal(new[] { "A1", "A2" }, m.Specs[1].Criteria.Select(c => c.Id));
        Assert.Contains("specs/L-I01a-dim1-neuronio/spec.md", m.Specs[2].Inputs);
        var analysis = File.ReadAllText(Path.Combine(f.Root, "specs", "L-I01z-analise", "spec.md"));
        Assert.Contains("Análise 1 -> 2 em loop/next.json", analysis);
        Assert.Contains("- L-I01a-dim1-neuronio", analysis);
        Assert.Equal(1, LoopPlanner.State(new Store(f.Root)).Iteration);
        Assert.Equal(LoopPlanner.Outcome.NoNewProposal, LoopPlanner.Advance(path).Outcome);

        var passing = new FakeRunner((r, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok", r.Spec.Criteria.Select(c => c.Id).ToArray(), [], Handoff)));
        foreach (var spec in SpecSequence.Plan(m, "V1"))
            Assert.Equal(Phase.Done, (await new Engine(passing, new FakeVerifier()).RunAsync(m, spec.Id, "V1", default)).Phase);
    }

    [Fact] public void ProposalProfilesAreValidatedAndAssignedToCreatedSpecs()
    {
        var (path, f) = Setup(); using var _ = f;
        var m = Engine.Load(path);
        File.WriteAllText(path, Json.Encode(m with { Workspace = ".", SpecProfiles = new()
        {
            ["grande"] = new(["001"], ContextChars: 300000),
            ["autoridade"] = new([], AuthorityWrites: [m.AuthorityFiles[0]]),
        } }));
        Propose(f, Proposal(1) with { AnalysisProfile = "inexistente" });
        Assert.Contains("perfil desconhecido", Assert.Throws<InvalidDataException>(() => LoopPlanner.Advance(path)).Message);
        Propose(f, Proposal(1) with { AnalysisProfile = "autoridade" });
        Assert.Contains("arquivos de autoridade", Assert.Throws<InvalidDataException>(() => LoopPlanner.Advance(path)).Message);

        var p = Proposal(1);
        Propose(f, p with { Specs = [p.Specs[0] with { Profile = "grande" }], AnalysisProfile = "grande" });
        Assert.Equal(LoopPlanner.Outcome.Applied, LoopPlanner.Advance(path).Outcome);
        var updated = Engine.Load(path);
        Assert.Equal(new[] { "001", "L-I01a-dim1-neuronio", "L-I01z-analise" }, updated.SpecProfiles!["grande"].Specs);
        Assert.Equal(300000, SpecProfilePolicy.For(updated, "L-I01z-analise").ContextChars);
    }

    [Fact] public async Task LoopProfilesSelectGraphsAndResumeCompletedIterations()
    {
        var (path, f) = Setup(); using var _ = f;
        var original = Engine.Load(path);
        var roles = new RoleSetDefinition("roles", [
            new("Implementer", [RoleCapability.Read, RoleCapability.Write], ["files.read"], "agent-result-v3", "test"),
            new("Reviewer", [RoleCapability.Read], ["files.read"], "agent-result-v3", "test")]);
        var graph = DefaultGraph.Definition("check") with { RoleSet = roles.Id, CreditBudget = 100 };
        var analysisGraph = graph with { Id = "analysis-flow" };
        var manifest = original with
        {
            Workspace = ".", RoleSets = [roles], Graphs = [graph, analysisGraph],
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
            SpecProfiles = new() { ["analysis"] = new([], Graph: analysisGraph.Id) },
        };
        File.WriteAllText(path, Json.Encode(manifest));
        manifest = Engine.Load(path);
        var calls = new List<string>();
        var runner = new FakeRunner((r, _) =>
        {
            calls.Add(r.Spec.Id);
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", r.Spec.Criteria.Select(c => c.Id).ToArray(), [], Handoff, Usage: new(1, "test")));
        });
        var executor = new GraphExecutor(runner, new FakeVerifier());
        await GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default);
        Propose(f, Proposal(1) with { AnalysisProfile = "analysis" });
        Assert.Equal(LoopPlanner.Outcome.Applied, LoopPlanner.Advance(path).Outcome);
        manifest = Engine.Load(path);
        foreach (var spec in SpecSequence.Plan(manifest, "V1"))
            await GraphSequence.RunAsync(manifest, spec, executor, default);
        Assert.Equal("analysis-flow", GraphSequence.GraphFor(manifest, "L-I01z-analise"));
        Assert.Equal(2, calls.Count(id => id == "001"));
        Assert.All(manifest.Specs, spec => Assert.True(GraphSequence.IsDone(manifest, spec)));
    }

    [Fact] public void WrongIterationAndMalformedProposalsAreRejected()
    {
        var (path, f) = Setup(); using var _ = f;
        Propose(f, Proposal(2));
        Assert.Contains("iteration deve ser 1", Assert.Throws<InvalidDataException>(() => LoopPlanner.Advance(path)).Message);
        Propose(f, Proposal(1) with { Evidence = [], Specs = [new("Bad Slug", "", "g", [], [], [], [])] });
        var message = Assert.Throws<InvalidDataException>(() => LoopPlanner.Advance(path)).Message;
        Assert.Contains("evidence", message); Assert.Contains("slug", message); Assert.Contains("tasks", message);
        Assert.Single(Engine.Load(path).Specs);
    }

    [Fact] public void ScaleUpWaitsForApprovalAndStopEndsTheLoop()
    {
        var (path, f) = Setup(); using var _ = f;
        Propose(f, Proposal(1, LoopDecision.ScaleUp));
        Assert.Equal(LoopPlanner.Outcome.AwaitingApproval, LoopPlanner.Advance(path).Outcome);
        Assert.Single(Engine.Load(path).Specs);
        Assert.NotNull(LoopPlanner.State(new Store(f.Root)).PendingProposalHash);
        Assert.Equal(LoopPlanner.Outcome.Applied, LoopPlanner.Advance(path, approve: true).Outcome);
        Assert.Null(LoopPlanner.State(new Store(f.Root)).PendingProposalHash);

        Propose(f, Proposal(2, LoopDecision.Stop) with { Specs = [] });
        Assert.Equal(LoopPlanner.Outcome.Stopped, LoopPlanner.Advance(path).Outcome);
        Assert.Equal(3, Engine.Load(path).Specs.Length);
    }

    [Fact] public void McpServersRequireExplicitToolsAndResolveEnvironmentReferences()
    {
        using var f = new Fixture();
        var ok = f.Manifest with { McpServers = new() { ["hf"] = new("http", ["model_search"], Url: "https://huggingface.co/mcp") } };
        Engine.Validate(ok);
        Assert.Throws<InvalidDataException>(() => Engine.Validate(ok with { McpServers = new() { ["hf"] = new("http", [], Url: "https://huggingface.co/mcp") } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(ok with { McpServers = new() { ["hf"] = new("http", ["*"], Url: "https://huggingface.co/mcp") } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(ok with { McpServers = new() { ["x"] = new("http", ["t"], Url: "http://localhost/mcp") } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(ok with { McpServers = new() { ["x"] = new("stdio", ["t"]) } }));
        Func<string, string?> env = n => n == "HF_TOKEN" ? "abc" : null;
        Assert.Equal("Bearer abc", McpPolicy.Expand("Bearer ${env:HF_TOKEN}", env));
        Assert.Null(McpPolicy.Expand("Bearer ${env:MISSING}", env));
        Assert.Equal(new Dictionary<string, string> { ["a"] = "abc" }, McpPolicy.ExpandAll(new() { ["a"] = "${env:HF_TOKEN}", ["b"] = "${env:MISSING}" }, env));
    }
}
