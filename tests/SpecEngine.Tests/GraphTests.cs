using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class GraphTests
{
    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";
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
    [Fact]
    public async Task GraphSequencePersistsCompletionAndRejectsChangedContract()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor")) with
        {
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
        };
        var calls = 0;
        var runner = new CustomGraphRunner((_, _) =>
        {
            calls++;
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "fake")));
        });
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner);
        Engine.Validate(manifest);
        Assert.NotNull(await GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default));
        Assert.Null(await GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default));
        Assert.Equal(2, calls);
        var changed = manifest with { Graphs = [graph with { CreditBudget = 500 }] };
        Assert.Throws<InvalidOperationException>(() => GraphSequence.IsDone(changed, changed.Specs[0]));
        var tolerant = changed with { Execution = changed.Execution! with { ExternalEdits = ExternalEditPolicy.Warn } };
        Assert.True(GraphSequence.IsDone(tolerant, tolerant.Specs[0]));
        Assert.True(GraphSequence.IsDone(tolerant, tolerant.Specs[0]));
        Assert.Single(new Store(fixture.Root).Journal(), e => e.Kind == "ExternalEditAccepted" && e.Data.GetProperty("kind").GetString() == "contract");
    }

    [Fact]
    public async Task GraphSequenceAcceptsAuthorityEditDuringRunOnlyWhenTolerated()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor")) with
        {
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
        };
        var runner = new CustomGraphRunner((_, _) =>
        {
            File.AppendAllText(Path.Combine(fixture.Root, "authority.md"), "\nedição humana");
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "fake")));
        });
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new FakeVerifier(), runner);
        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default));
        Assert.Contains("alterado durante a execução", blocked.Message);
        var tolerant = manifest with { Execution = manifest.Execution! with { ExternalEdits = ExternalEditPolicy.Warn } };
        Assert.NotNull(await GraphSequence.RunAsync(tolerant, tolerant.Specs[0], executor, default));
        Assert.True(GraphSequence.IsDone(tolerant, tolerant.Specs[0]));
        Assert.Contains(new Store(fixture.Root).Journal(), e => e.Kind == "ExternalEditAccepted" && e.Data.GetProperty("kind").GetString() == "contract");
    }

    [Fact]
    public async Task GraphSequenceRejectsMissingGateAndDoesNotPersistCompletion()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        graph = graph with { Nodes = graph.Nodes.Select(n => n.Id == "verify" ? n with { VerifyIds = ["other"] } : n).ToArray() };
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor")) with
        {
            Verification = [new("check", "dotnet", ["--version"]), new("other", "dotnet", ["--info"])],
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
        };
        var runner = new CustomGraphRunner((_, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff)));
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new NamedVerifier(), runner);
        await Assert.ThrowsAsync<InvalidDataException>(() => GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default));
        Assert.False(GraphSequence.IsDone(manifest, manifest.Specs[0]));
    }

    [Fact]
    public void ProfileSelectsGraphIndependentlyOfLoop()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        var second = graph with { Id = "analysis-flow" };
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor")) with
        {
            Graphs = [graph, second],
            Execution = new(ExecutionMode.Graph, graph.Id),
            SpecProfiles = new() { ["analysis"] = new(["001"], Graph: second.Id) },
        };
        Engine.Validate(manifest);
        Assert.Equal(second.Id, GraphSequence.GraphFor(manifest, "001"));
        Assert.Null(manifest.Loop);
    }

    [Fact]
    public async Task GraphSequenceAppliesProfileAndAllowsToolsBeyondNodeCallLimit()
    {
        using var fixture = new Fixture();
        var graph = DefaultGraph.Definition("check") with { CreditBudget = 100 };
        graph = graph with { Nodes = graph.Nodes.Select(n => n.Type == GraphNodeType.Agent ? n with { MaxCalls = 1 } : n).ToArray() };
        var manifest = fixture.Manifest with
        {
            Graphs = [graph],
            RoleSets = [new("default", [Role("Implementer"), Role("Reviewer")])],
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
            SpecProfiles = new() { ["profile"] = new(["001"], Roles: [new(SpecEngine.Role.Implementer, "profile-model", 20)], MaxToolCalls: 5, CreditBudget: 100) },
        };
        var models = new List<string>();
        var runner = new FakeRunner(async (request, broker) =>
        {
            models.Add(request.Settings!.Model);
            await broker.CallAsync("files.read", Json.Encode(new { path = "spec.md" }), default);
            await broker.CallAsync("files.read", Json.Encode(new { path = "authority.md" }), default);
            return new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "fake"));
        });
        await GraphSequence.RunAsync(manifest, manifest.Specs[0], new GraphExecutor(runner, new FakeVerifier()), default);
        Assert.Equal("profile-model", models[0]);
        Assert.Equal(2, CreditLedger.Spent(new Store(fixture.Root), "001"));
        var invoked = new Store(fixture.Root).Journal().Where(e => e.Kind == "AgentInvoked").Select(e => e.Data).ToArray();
        var entered = new Store(fixture.Root).Journal().First(e => e.Kind == "NodeEntered").Data;
        Assert.Equal(("Agent", "Implementer"), (entered.GetProperty("type").GetString(), entered.GetProperty("role").GetString()));
        Assert.Equal(["Implementer", "Reviewer"], invoked.Select(d => d.GetProperty("role").GetString()));
        Assert.Equal("profile-model", invoked[0].GetProperty("model").GetString());
        Assert.Equal(20, invoked[0].GetProperty("maxAiCredits").GetDecimal());
        Assert.Equal(invoked.Select(d => d.GetProperty("agentId").GetString()), new Store(fixture.Root).Lines<CreditRecord>("001", CreditLedger.File).Select(c => c.ExecutionId));
    }

    [Fact]
    public async Task PlanningRoleCanPassBeforeCriteriaAreImplemented()
    {
        using var fixture = new Fixture();
        var graph = DefaultGraph.Definition("check");
        graph = graph with
        {
            EntryNode = "plan",
            Nodes = [new("plan", GraphNodeType.Agent, Role: "Architect"), .. graph.Nodes],
            Edges = [new("plan", "implement", 1, new(Verdict: Verdict.Pass)), new("plan", "plan"), .. graph.Edges],
        };
        var manifest = fixture.Manifest with
        {
            Graphs = [graph],
            RoleSets = [new("default", [Role("Architect"), Role("Implementer"), Role("Reviewer")])],
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
        };
        var runner = new FakeRunner((request, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok",
            request.Role == SpecEngine.Role.Architect ? [] : ["C1"], [], Handoff, Usage: new(1, "fake"))));
        var result = await GraphSequence.RunAsync(manifest, manifest.Specs[0], new GraphExecutor(runner, new FakeVerifier()), default);
        Assert.NotNull(result);
        Assert.Equal("done", result.TerminalNode);
    }

    [Fact]
    public async Task ResumeChecksOutputsUsingMostRecentCompletedWriter()
    {
        using var fixture = new Fixture();
        var graph = DefaultGraph.Definition("check");
        var first = fixture.Manifest.Specs[0];
        var second = first with { Id = "002", Dependencies = [first.Id] };
        var manifest = fixture.Manifest with
        {
            Specs = [first, second], Graphs = [graph],
            RoleSets = [new("default", [Role("Implementer") with { Capabilities = [RoleCapability.Read, RoleCapability.Write] }, Role("Reviewer")])],
            Execution = new(ExecutionMode.Graph, graph.Id),
            Middleware = [new("invariant-verifier")],
        };
        var path = Path.Combine(fixture.Root, "src", "result.txt");
        var runner = new FakeRunner((request, _) =>
        {
            if (request.Role == SpecEngine.Role.Implementer) File.WriteAllText(path, request.Spec.Id);
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "fake")));
        });
        var executor = new GraphExecutor(runner, new FakeVerifier());
        await GraphSequence.RunAsync(manifest, first, executor, default);
        await GraphSequence.RunAsync(manifest, second, executor, default);
        Assert.True(GraphSequence.IsDone(manifest, first));
        File.WriteAllText(path, "alterado");
        Assert.Throws<InvalidOperationException>(() => GraphSequence.IsDone(manifest, second));
        var tolerant = manifest with { Execution = manifest.Execution! with { ExternalEdits = ExternalEditPolicy.Warn } };
        Assert.True(GraphSequence.IsDone(tolerant, second));
        Assert.Contains(new Store(fixture.Root).Journal(), e => e.Kind == "ExternalEditAccepted" && e.Data.GetProperty("kind").GetString() == "output");
    }

    [Fact]
    public async Task ReviewerAddendumMustPassBeforeGraphCompletion()
    {
        using var fixture = new Fixture();
        var graph = DefaultGraph.Definition("check");
        var manifest = fixture.Manifest with
        {
            Graphs = [graph], RoleSets = [new("default", [Role("Implementer"), Role("Reviewer")])],
            Execution = new(ExecutionMode.Graph, graph.Id), Middleware = [new("invariant-verifier")],
        };
        var runner = new FakeRunner((request, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff,
            VerifyAddenda: request.Role == SpecEngine.Role.Reviewer ? [new("check-extra", "critério", "return 1;")] : null,
            Usage: new(1, "fake"))));
        var executor = new GraphExecutor(runner, new FakeVerifier());
        await Assert.ThrowsAsync<InvalidOperationException>(() => GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default, new FakeAddendumRunner(_ => 1)));
        Assert.False(GraphSequence.IsDone(manifest, manifest.Specs[0]));
    }

    private sealed class NamedVerifier : IVerifier
    {
        public Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct) =>
            Task.FromResult(manifest.Verification.Select(v => new CommandResult(v.Id, 0, false, "ok", 1)).ToArray());
    }
}

public sealed class CustomGraphRunner(Func<GraphAgentRequest, CancellationToken, Task<AgentResult>> action) : IGraphAgentRunner
{
    public Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct) => action(request, ct);
}
