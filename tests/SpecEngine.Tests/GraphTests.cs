using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class GraphTests
{
    private static RoleDefinition Role(string id) => new(id, [RoleCapability.Read], ["files.read"], "agent-result-v3", "test-model");

    private static Manifest WithGraph(Fixture fixture, GraphDefinition graph, params RoleDefinition[] roles) =>
        fixture.Manifest with
        {
            RoleSets = [new("custom", roles, null)],
            Graphs = [graph],
        };

    private static GraphDefinition ValidGraph() => new(
        "custom-flow", "custom", "implement", ["done"],
        [
            new("implement", GraphNodeType.Agent, Role: "Implementer"),
            new("verify", GraphNodeType.Gate, VerifyIds: ["check"]),
            new("audit", GraphNodeType.Agent, Role: "Auditor"),
            new("done", GraphNodeType.Decision),
        ],
        [
            new("implement", "verify", 10, new(Verdict: Verdict.Pass)),
            new("implement", "implement", 0, null),
            new("verify", "audit", 10, new(GateOk: true)),
            new("verify", "implement", 0, null),
            new("audit", "done", 10, new(Verdict: Verdict.Pass)),
            new("audit", "implement", 0, null),
        ], MaxVisits: 3);

    [Fact]
    public void EngineValidateAcceptsCustomRolesAndTypedGuardsAndSerializationIsStrict()
    {
        using var fixture = new Fixture();
        var manifest = WithGraph(fixture, ValidGraph(), Role("Implementer"), Role("Auditor"));
        Engine.Validate(manifest);
        var encoded = Json.Encode(manifest);
        Assert.NotNull(Json.Decode<Manifest>(encoded).Graphs);
        var invalid = encoded.Replace("\"roleSets\": [", "\"roleSets\": [\n    {\"desconhecido\":true,");
        Assert.Throws<JsonException>(() => Json.Decode<Manifest>(invalid));
    }

    [Fact]
    public async Task ExecutorTakesDeterministicGuardedTransitionsWithCustomRole()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor"));
        var calls = new List<string>();
        var runner = new CustomGraphRunner((request, _) =>
        {
            calls.Add(request.Role.Id);
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], "ok", Usage: new(1, "fake")));
        });
        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception("legado não esperado")), new FakeVerifier(), runner)
            .ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default);
        Assert.Equal(["implement", "verify", "audit", "done"], result.VisitedNodes);
        Assert.Equal(["Implementer", "Auditor"], calls);
        Assert.Equal(["verify", "audit", "done"], result.Transitions.Select(e => e.To));
        var journal = new Store(fixture.Root).Journal();
        Assert.Equal(4, journal.Count(e => e.Kind == "NodeEntered"));
        Assert.Equal(3, journal.Count(e => e.Kind == "EdgeTaken"));
        Assert.Equal(4, journal.Count(e => e.Kind == "NodeCompleted"));
    }

    [Fact]
    public void ValidatorRejectsUnboundedCycleUnreachableNodeAndMissingReferences()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph() with { MaxVisits = null };
        var cyclic = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor"));
        var cycle = Assert.Throws<InvalidDataException>(() => Engine.Validate(cyclic));
        Assert.Contains("ciclo sem limite", cycle.Message);

        var unreachable = graph with
        {
            MaxVisits = 2,
            Nodes = graph.Nodes.Append(new GraphNode("isolado", GraphNodeType.Decision)).ToArray(),
            TerminalNodes = ["done", "isolado"],
        };
        var unreachableError = Assert.Throws<InvalidDataException>(() => Engine.Validate(WithGraph(fixture, unreachable, Role("Implementer"), Role("Auditor"))));
        Assert.Contains("inalcançável", unreachableError.Message);

        var missingRole = graph with { MaxVisits = 2, Nodes = graph.Nodes.Select(n => n.Id == "audit" ? n with { Role = "Inexistente" } : n).ToArray() };
        var roleError = Assert.Throws<InvalidDataException>(() => Engine.Validate(WithGraph(fixture, missingRole, Role("Implementer"), Role("Auditor"))));
        Assert.Contains("papel inexistente", roleError.Message);

        var missingGate = graph with { MaxVisits = 2, Nodes = graph.Nodes.Select(n => n.Id == "verify" ? n with { VerifyIds = ["ausente"] } : n).ToArray() };
        var gateError = Assert.Throws<InvalidDataException>(() => Engine.Validate(WithGraph(fixture, missingGate, Role("Implementer"), Role("Auditor"))));
        Assert.Contains("gate inexistente", gateError.Message);
    }
}

public sealed class CustomGraphRunner(Func<GraphAgentRequest, CancellationToken, Task<AgentResult>> action) : IGraphAgentRunner
{
    public Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct) => action(request, ct);
}
