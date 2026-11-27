using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class CompositionTests
{
    private static RoleDefinition Role(string id) => new(id, [RoleCapability.Read], ["files.read"], "agent-result-v3", "test-model");

    [Fact]
    public void ObjectiveAcceptsIndependentSpecsAndAggregationWithoutSharingContractHash()
    {
        using var fixture = new Fixture();
        var first = fixture.Manifest.Specs[0];
        var second = first with { Id = "002" };
        var aggregate = first with { Id = "003", Dependencies = ["001", "002"] };
        var graph = new GraphDefinition("objective", "roles", "done", ["done"], [new("done", GraphNodeType.Decision)], [], MaxVisits: 1);
        var manifest = fixture.Manifest with
        {
            Specs = [aggregate, second, first], CreditBudget = 20,
            RoleSets = [new("roles", [Role("Implementer")])], Graphs = [graph],
            Objectives = [new("batch", "agregar", graph.Id, ["001", "002", "003"], 20)]
        };
        Engine.Validate(manifest);
        var original = Engine.ContractHash(manifest, first);
        var unrelated = first with { Id = "900", Scope = "OUTRO" };
        var changedSiblings = manifest with { Specs = [.. manifest.Specs, unrelated], Verification = [.. manifest.Verification, new("optional", "dotnet", ["--info"], Required: false)] };
        Assert.Equal(original, Engine.ContractHash(changedSiblings, first));
        var changedReferencedGate = manifest with { Verification = [new("check", "dotnet", ["--version", "extra"])] };
        Assert.NotEqual(original, Engine.ContractHash(changedReferencedGate, first));
    }

    [Fact]
    public async Task EngineLoadResolvesImportedSubgraphAndPropagatesBudgetAndState()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "modules"));
        var child = new GraphDefinition("child", "library-roles", "work", ["work"], [new("work", GraphNodeType.Agent, Role: "Implementer")], [], MaxVisits: 1, CreditBudget: 6);
        var root = new GraphDefinition("root", "library-roles", "invoke", ["invoke"],
            [new("invoke", GraphNodeType.Subgraph, TargetGraph: child.Id, BudgetShare: 0.5m,
                InputBindings: new() { ["source"] = "spec" }, OutputBindings: new() { ["result"] = "source" }, MaxCalls: 1)], [], MaxVisits: 1);
        File.WriteAllText(Path.Combine(fixture.Root, "modules", "library.json"), Json.Encode(new GraphModule(null, [new("library-roles", [Role("Implementer")])], [child, root], null)));
        var source = fixture.Manifest with
        {
            Workspace = ".", Imports = ["modules/library.json"], CreditBudget = 10,
            Middleware = [new("credit-floor", CreditFloor: 1)],
            Objectives = [new("batch", "objetivo", root.Id, ["001"], 10)]
        };
        var manifestPath = Path.Combine(fixture.Root, "manifest.json"); File.WriteAllText(manifestPath, Json.Encode(source));
        var manifest = Engine.Load(manifestPath);
        Assert.Empty(manifest.Imports!); Assert.Equal(2, manifest.Graphs!.Length);
        decimal observed = 0; string? nodePath = null;
        var runner = new CompositionGraphRunner((request, ct) =>
        {
            ct.ThrowIfCancellationRequested(); observed = request.RemainingCredits; nodePath = request.NodePath;
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], "ok", Usage: new(3, "fake")));
        });
        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner)
            .ExecuteAsync(manifest, root.Id, manifest.Specs[0], default);
        Assert.Equal(5, observed); Assert.Equal(7, result.RemainingCredits); Assert.Equal("root/invoke", nodePath);
        Assert.NotNull(result.NodeResults.Single().SubgraphResult);
        Assert.True(File.Exists(Path.Combine(fixture.Root, ".spec-engine", "objectives", "batch", "001", "root", "invoke", "state.json")));
    }

    [Fact]
    public void ValidationRejectsSpecSubgraphAndImportCycles()
    {
        using var fixture = new Fixture();
        var spec = fixture.Manifest.Specs[0];
        var dag = fixture.Manifest with { Specs = [spec with { Dependencies = ["002"] }, spec with { Id = "002", Dependencies = ["001"] }] };
        Assert.Contains("Ciclo de dependências", Assert.Throws<InvalidDataException>(() => Engine.Validate(dag)).Message);
        var a = new GraphDefinition("a", "roles", "sub", ["sub"], [new("sub", GraphNodeType.Subgraph, TargetGraph: "b")], [], MaxVisits: 1);
        var b = new GraphDefinition("b", "roles", "sub", ["sub"], [new("sub", GraphNodeType.Subgraph, TargetGraph: "a")], [], MaxVisits: 1);
        var cyclicGraphs = fixture.Manifest with { RoleSets = [new("roles", [Role("Implementer")])], Graphs = [a, b] };
        Assert.Contains("Ciclo de Subgraph", Assert.Throws<InvalidDataException>(() => Engine.Validate(cyclicGraphs)).Message);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "imports"));
        File.WriteAllText(Path.Combine(fixture.Root, "imports", "a.json"), Json.Encode(new GraphModule(["b.json"], null, null, null)));
        File.WriteAllText(Path.Combine(fixture.Root, "imports", "b.json"), Json.Encode(new GraphModule(["a.json"], null, null, null)));
        Assert.Contains("Ciclo de imports", Assert.Throws<InvalidDataException>(() => Engine.Validate(fixture.Manifest with { Imports = ["imports/a.json"] })).Message);
    }

    [Fact]
    public void DiagnosticGuardCountsOnlyConsecutiveDiagnosticIterations()
    {
        using var fixture = new Fixture();
        var manifest = fixture.Manifest with { MaxConsecutiveDiagnosticIterations = 2 };
        var diagnostic = new ProgressRecord("001", 1, "x", global::SpecEngine.Role.Repairer, "a", "a", [], [], "falha", [], "rever", DateTimeOffset.UtcNow);
        Assert.False(ManifestComposition.DiagnosticGuardTripped(manifest, manifest.Specs[0], [diagnostic]));
        Assert.True(ManifestComposition.DiagnosticGuardTripped(manifest, manifest.Specs[0], [diagnostic, diagnostic]));
        Assert.False(ManifestComposition.DiagnosticGuardTripped(manifest, manifest.Specs[0], [diagnostic, diagnostic, diagnostic with { DiscardedHypotheses = ["uma hipótese"] }]));
    }
}

public sealed class CompositionGraphRunner(Func<GraphAgentRequest, CancellationToken, Task<AgentResult>> action) : IGraphAgentRunner
{
    public Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct) => action(request, ct);
}
