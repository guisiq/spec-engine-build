using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class CompositionRepairTests
{
    private static RoleDefinition Role(string id) => new(id, [RoleCapability.Read], ["files.read"], "agent-result-v3", "test-model");

    [Fact]
    public async Task SubgraphPublishesProducedOutputsInParentState()
    {
        using var fixture = new Fixture();
        var child = new GraphDefinition("child", "roles", "work", ["work"], [new("work", GraphNodeType.Agent, Role: "Implementer")], [], MaxVisits: 1, CreditBudget: 6);
        var root = new GraphDefinition("root", "roles", "invoke", ["invoke"],
            [new("invoke", GraphNodeType.Subgraph, TargetGraph: child.Id, BudgetShare: 0.5m,
                OutputBindings: new() { ["result"] = "summary", ["lastNode"] = "terminalNode" })], [], MaxVisits: 1);
        var manifest = fixture.Manifest with
        {
            CreditBudget = 10, RoleSets = [new("roles", [Role("Implementer")])], Graphs = [root, child],
            Middleware = [new("credit-floor", CreditFloor: 1)],
            Objectives = [new("batch", "objetivo", root.Id, ["001"], 10)]
        };
        var runner = new CompositionRepairGraphRunner((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new AgentResult(Verdict.Pass, "saida produzida", ["C1"], [], "ok", Usage: new(3, "fake")));
        });

        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner)
            .ExecuteAsync(manifest, root.Id, manifest.Specs[0], default);

        Assert.Equal(7, result.RemainingCredits);
        var path = Path.Combine(fixture.Root, ".spec-engine", "objectives", "batch", "001", "root", "state.json");
        var state = File.ReadAllText(path);
        Assert.Contains("saida produzida", state);
        Assert.Contains("lastNode", state);
        Assert.Contains("work", state);
    }

    [Fact]
    public async Task CompletionHashIgnoresOnlyDeclaredExperimentPaths()
    {
        using var fixture = new Fixture();
        var experiments = Path.Combine(fixture.Root, "experiments");
        Directory.CreateDirectory(experiments);
        File.WriteAllText(Path.Combine(experiments, "baseline.json"), "antes");
        var manifest = fixture.Manifest with { HashIgnore = ["experiments"] };
        var calls = 0;
        var pass = new AgentResult(Verdict.Pass, "ok", ["C1"], [], "implementado");
        var runner = new FakeRunner((_, _) => { calls++; return Task.FromResult(pass); });

        Assert.Equal(Phase.Done, (await new Engine(runner, new FakeVerifier()).RunAsync(manifest, "001", "V1", default)).Phase);
        File.WriteAllText(Path.Combine(experiments, "baseline.json"), "depois");
        Assert.Equal(Phase.Done, (await new Engine(runner, new FakeVerifier()).RunAsync(manifest, "001", "V1", default)).Phase);
        Assert.Equal(2, calls);

        File.WriteAllText(Path.Combine(fixture.Root, "src", "codigo.cs"), "mudanca");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Engine(runner, new FakeVerifier()).RunAsync(manifest, "001", "V1", default));
    }
}

public sealed class CompositionRepairGraphRunner(Func<GraphAgentRequest, CancellationToken, Task<AgentResult>> action) : IGraphAgentRunner
{
    public Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct) => action(request, ct);
}
