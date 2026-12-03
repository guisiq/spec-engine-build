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
            Execution = new(graph.Id),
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
            Execution = new(graph.Id),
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GraphSequenceRejectsMissingOrStaleGateWithoutPersistingCompletion(bool writerAfterGate)
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        graph = graph with { Nodes = graph.Nodes.Select(n => n.Id == "verify" ? n with { VerifyIds = [writerAfterGate ? "check" : "other"] } : n).ToArray() };
        var auditor = writerAfterGate ? Role("Auditor") with { Capabilities = [RoleCapability.Read, RoleCapability.Write] } : Role("Auditor");
        var manifest = WithGraph(fixture, graph, Role("Implementer"), auditor) with
        {
            Verification = [new("check", "dotnet", ["--version"]), new("other", "dotnet", ["--info"])],
            Execution = new(graph.Id),
            Middleware = [new("invariant-verifier")],
        };
        var runner = new CustomGraphRunner((_, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff)));
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new NamedVerifier(), runner);
        await Assert.ThrowsAsync<InvalidDataException>(() => GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default));
        Assert.False(GraphSequence.IsDone(manifest, manifest.Specs[0]));
        Assert.Single(Directory.GetFiles(new Store(fixture.Root).Root, "resume.json", SearchOption.AllDirectories));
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
            Execution = new(graph.Id),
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
            Execution = new(graph.Id),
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
            Execution = new(graph.Id),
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
            Execution = new(graph.Id),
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
        var firstSpec = fixture.Manifest.Specs.Single();
        var secondSpec = firstSpec with { Id = "002" };
        var manifest = fixture.Manifest with
        {
            Specs = [firstSpec, secondSpec],
            Graphs = [graph], RoleSets = [new("default", [Role("Implementer"), Role("Reviewer")])],
            Execution = new(graph.Id), Middleware = [new("invariant-verifier")],
        };
        var store = new Store(fixture.Root);
        VerifyAddenda.Register(store, secondSpec.Id, SpecEngine.Role.Reviewer, "other-spec", [new("other-check", "somente da segunda spec", "return 0;")]);
        var calls = 0;
        var output = Path.Combine(fixture.Root, "src", "result.txt");
        var runner = new FakeRunner((request, _) =>
        {
            calls++;
            if (request.Role == SpecEngine.Role.Implementer) File.WriteAllText(output, "implemented");
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff,
                VerifyAddenda: request.Role == SpecEngine.Role.Reviewer ? [new("check-extra", "critério", "return 1;")] : null,
                Usage: new(1, "fake")));
        });
        var addendumAttempts = 0;
        var addendumRunner = new FakeAddendumRunner(_ => ++addendumAttempts == 1 ? 1 : 0);
        var executor = new GraphExecutor(runner, new FakeVerifier());
        var result = await GraphSequence.RunAsync(manifest, firstSpec, executor, default, addendumRunner);
        Assert.Equal("done", result!.TerminalNode);
        Assert.Equal(4, calls);
        Assert.Equal(2, addendumAttempts);
        Assert.Equal(2, result.NodeResults.Count(n => n.NodeId == "implement"));
        Assert.Contains(new GraphTransition("addenda", "implement", 0), result.Transitions);
        Assert.Equal(new bool?[] { false, true }, result.NodeResults.Where(n => n.Type == GraphNodeType.Addendum).Select(n => n.GateOk).ToArray());
        Assert.Equal(["addendum:check-extra", "addendum:check-extra"], addendumRunner.Calls);
        Assert.All(addendumRunner.ScriptPaths, path => Assert.EndsWith(Path.Combine("specs", firstSpec.Id, "verify-addenda", "check-extra.cs"), path));
        Assert.True(GraphSequence.IsDone(manifest, firstSpec));
        Assert.False(GraphSequence.IsDone(manifest, secondSpec));
        Assert.Equal(Identity.FileHash(output), store.Read<GraphCompletion>(firstSpec.Id, GraphSequence.CompletionFile)!.Outputs["src/result.txt"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanRetainsCompletedCheckpointUntilAdvancingToNextSpec(bool interrupt)
    {
        using var fixture = new Fixture();
        var first = fixture.Manifest.Specs[0];
        var second = first with { Id = "002", Dependencies = [first.Id] };
        var manifest = fixture.Manifest with
        {
            Workspace = ".", Specs = [first, second],
            Graphs = [ValidGraph()], RoleSets = [new("custom", [Role("Implementer"), Role("Auditor")])],
            Execution = new("custom-flow"), Middleware = [new("invariant-verifier")],
        };
        var path = Path.Combine(fixture.Root, "manifest.json");
        Store.Atomic(path, Json.Encode(manifest));
        var store = new Store(fixture.Root);
        var calls = new List<string>();
        string? firstCheckpoint = null;
        var runner = new CustomGraphRunner((request, _) =>
        {
            calls.Add(request.Spec.Id);
            if (request.Spec.Id == second.Id)
            {
                Assert.NotNull(firstCheckpoint);
                Assert.False(File.Exists(firstCheckpoint));
                Assert.NotNull(store.Read<GraphCompletion>(first.Id, GraphSequence.CompletionFile));
            }
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff));
        });
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new NamedVerifier(), runner);
        using var stop = new CancellationTokenSource();
        if (interrupt)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphSequence.RunPlanAsync(path, "V1", null, null, _ => executor, stop.Token,
                report: (spec, _) =>
                {
                    if (spec.Id != first.Id) return;
                    firstCheckpoint = Assert.Single(Directory.GetFiles(store.Root, "resume.json", SearchOption.AllDirectories));
                    stop.Cancel();
                }));
            Assert.True(File.Exists(firstCheckpoint));
        }
        await GraphSequence.RunPlanAsync(path, "V1", null, null, _ => executor, default,
            report: (spec, _) =>
            {
                if (spec.Id == first.Id)
                    firstCheckpoint = Assert.Single(Directory.GetFiles(store.Root, "resume.json", SearchOption.AllDirectories));
            });
        Assert.Equal([first.Id, first.Id, second.Id, second.Id], calls);
        var remaining = Assert.Single(Directory.GetFiles(store.Root, "resume.json", SearchOption.AllDirectories));
        Assert.NotEqual(firstCheckpoint, remaining);
        Assert.True(GraphSequence.IsDone(Engine.Load(path), second));
    }

    [Fact]
    public async Task CompletionPublicationFailureRetainsCheckpointWithoutRepeatingAgents()
    {
        using var fixture = new Fixture();
        var graph = ValidGraph();
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor")) with
        {
            Execution = new(graph.Id), Middleware = [new("invariant-verifier")],
        };
        var store = new Store(fixture.Root);
        var completionPath = Path.Combine(store.SpecDir(manifest.Specs[0].Id), GraphSequence.CompletionFile);
        Directory.CreateDirectory(completionPath);
        var calls = 0;
        var runner = new CustomGraphRunner((_, _) =>
        {
            calls++;
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff));
        });
        var executor = new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new NamedVerifier(), runner);
        var error = await Record.ExceptionAsync(() => GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default));
        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        var checkpoint = Assert.Single(Directory.GetFiles(store.Root, "resume.json", SearchOption.AllDirectories));
        Assert.False(GraphSequence.IsDone(manifest, manifest.Specs[0]));
        Directory.Delete(completionPath);

        var resumed = await GraphSequence.RunAsync(manifest, manifest.Specs[0], executor, default);
        Assert.Equal("done", resumed!.TerminalNode);
        Assert.Equal(2, calls);
        Assert.True(File.Exists(checkpoint));
        Assert.True(GraphSequence.IsDone(manifest, manifest.Specs[0]));
    }

    [Fact]
    public async Task CustomRoleWithBaseRoleRunsOnLegacyRunnerWithItsPromptTemplate()
    {
        using var fixture = new Fixture();
        var graph = DefaultGraph.Definition("check");
        graph = graph with
        {
            Nodes = [.. graph.Nodes.Select(n => n.Id == "review" ? n with { Role = "GateAuditor" } : n)],
        };
        var auditor = Role("GateAuditor") with { Capabilities = [RoleCapability.Read, RoleCapability.Verify], BaseRole = "Reviewer", PromptTemplateRef = "roles/gate-auditor.md" };
        var manifest = fixture.Manifest with
        {
            Graphs = [graph], RoleSets = [new("default", [Role("Implementer"), auditor])],
            Execution = new(graph.Id),
        };
        Assert.Contains("promptTemplateRef inexistente", Assert.Throws<InvalidDataException>(() => Engine.Validate(manifest)).Message);
        Directory.CreateDirectory(Path.Combine(fixture.Root, "roles"));
        File.WriteAllText(Path.Combine(fixture.Root, "roles", "gate-auditor.md"), "Audite runs/gate-events.jsonl.");
        Engine.Validate(manifest);
        Assert.Throws<InvalidDataException>(() => Engine.Validate(manifest with { RoleSets = [new("default", [Role("Implementer"), auditor with { BaseRole = "Inexistente" }])] }));
        var prompts = new List<(SpecEngine.Role Role, string Prompt, RoleSettings? Settings)>();
        var runner = new FakeRunner((request, _) =>
        {
            prompts.Add((request.Role, request.Context, request.Settings));
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "fake")));
        });
        var result = await new GraphExecutor(runner, new FakeVerifier()).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default);
        Assert.Equal("done", result.TerminalNode);
        var audit = Assert.Single(prompts, p => p.Role == SpecEngine.Role.Reviewer);
        Assert.Equal("GateAuditor", audit.Settings!.RoleId);
        Assert.Equal("Audite runs/gate-events.jsonl.", audit.Settings.RoleInstructions);
        Assert.All(prompts.Where(p => p.Role != SpecEngine.Role.Reviewer), p => Assert.Null(p.Settings?.RoleId));
        var custom = manifest with { Prompts = new() { ["rules"] = "REGRAS-DO-REVIEWER " } };
        var intro = SpecEngine.Cli.CopilotRunner.RoleIntro(custom, new AgentRequest("x", SpecEngine.Role.Reviewer, manifest.Specs[0], "", fixture.Root, Settings: audit.Settings));
        Assert.StartsWith("Papel: GateAuditor", intro);
        Assert.Contains("INSTRUÇÕES DO PAPEL GateAuditor\nAudite runs/gate-events.jsonl.", intro);
        Assert.DoesNotContain("REGRAS-DO-REVIEWER", intro);
        var plain = new AgentRequest("x", SpecEngine.Role.Reviewer, manifest.Specs[0], "", fixture.Root);
        Assert.StartsWith("Papel: Reviewer. Se um critério", SpecEngine.Cli.CopilotRunner.RoleIntro(manifest, plain));
        Assert.StartsWith("Papel: Reviewer. REGRAS-DO-REVIEWER", SpecEngine.Cli.CopilotRunner.RoleIntro(custom, plain));
    }

    [Fact]
    public void ManifestPromptTemplatesOverrideDefaultsPerRoleAndRejectUnknownPlaceholders()
    {
        using var fixture = new Fixture();
        var request = new AgentRequest("x", SpecEngine.Role.Implementer, fixture.Manifest.Specs[0], "", fixture.Root);
        Assert.StartsWith("Papel: Implementer. Antes do envio, confira seu trabalho", SpecEngine.Cli.CopilotRunner.RoleIntro(fixture.Manifest, request));
        Assert.StartsWith("Papel: Repairer. Você REPARA falhas pontuais", SpecEngine.Cli.CopilotRunner.RoleIntro(fixture.Manifest, request with { Role = SpecEngine.Role.Repairer }));
        var manifest = fixture.Manifest with { Prompts = new() { ["roleIntro"] = "[{{role}}|{{spec}}] {{rules}}", ["rules.Implementer"] = new PromptText("linha 1\nlinha 2") } };
        Engine.Validate(manifest);
        Assert.Equal($"[Implementer|{manifest.Specs[0].Id}] linha 1\nlinha 2", SpecEngine.Cli.CopilotRunner.RoleIntro(manifest, request));
        Assert.Contains("Papel: Reviewer. Se um critério", SpecEngine.Cli.CopilotRunner.RoleIntro(fixture.Manifest, request with { Role = SpecEngine.Role.Reviewer }));
        Assert.Contains("{{inexistente}}", Assert.Throws<InvalidDataException>(() => Engine.Validate(fixture.Manifest with { Prompts = new() { ["passRule"] = "{{inexistente}}" } })).Message);
        Assert.Contains("chave desconhecida", Assert.Throws<InvalidDataException>(() => Engine.Validate(fixture.Manifest with { Prompts = new() { ["naoExiste"] = "x" } })).Message);
        var decoded = Json.Decode<Manifest>(Json.Encode(manifest));
        Assert.Equal("linha 1\nlinha 2", decoded.Prompts!["rules.Implementer"].Value);
    }

    [Fact]
    public void BuiltInRoleWithInlinePromptReplacesRules()
    {
        using var fixture = new Fixture();
        var request = new AgentRequest("x", SpecEngine.Role.Reviewer, fixture.Manifest.Specs[0], "", fixture.Root, Settings: new(SpecEngine.Role.Reviewer, "m", RoleInstructions: "Revise só a API pública."));
        Assert.Equal("Papel: Reviewer. Revise só a API pública. ", SpecEngine.Cli.CopilotRunner.RoleIntro(fixture.Manifest, request));
    }

    [Fact]
    public async Task InterruptedGateResumesAtTheGateOnNextExecution()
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
        var legacy = new FakeRunner((_, _) => throw new Exception());
        await Assert.ThrowsAsync<IOException>(() => new GraphExecutor(legacy, new CrashingVerifier(), runner).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default));
        Assert.Equal(["Implementer"], calls);

        var result = await new GraphExecutor(legacy, new NamedVerifier(), runner).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default);
        Assert.Equal(["verify", "audit", "done"], result.VisitedNodes);
        Assert.Equal(["Implementer", "Auditor"], calls);
        var resumed = Assert.Single(new Store(fixture.Root).Journal(), e => e.Kind == "GraphResumed");
        Assert.Equal("verify", resumed.Data.GetProperty("node").GetString());

        var again = await new GraphExecutor(legacy, new NamedVerifier(), runner).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default);
        Assert.Equal("implement", again.VisitedNodes[0]);
    }

    [Fact]
    public async Task RunFailedOnAgentMaxCallsResumesAtThatAgentWithItsInput()
    {
        using var fixture = new Fixture();
        var baseGraph = ValidGraph();
        var graph = baseGraph with { Nodes = baseGraph.Nodes.Select(n => n.Id == "audit" ? n with { MaxCalls = 1 } : n).ToArray() };
        var manifest = WithGraph(fixture, graph, Role("Implementer"), Role("Auditor"));
        var calls = new List<string>();
        var auditorVerdict = Verdict.Repair;
        var runner = new CustomGraphRunner((request, _) =>
        {
            calls.Add(request.Role.Id);
            var verdict = request.Role.Id == "Auditor" ? auditorVerdict : Verdict.Pass;
            return Task.FromResult(new AgentResult(verdict, request.Role.Id + " ok", ["C1"], [], "ok", Usage: new(1, "fake")));
        });
        var legacy = new FakeRunner((_, _) => throw new Exception());
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new GraphExecutor(legacy, new NamedVerifier(), runner).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default));
        Assert.Contains("maxCalls", failure.Message);
        Assert.Equal(["Implementer", "Auditor", "Implementer"], calls);

        calls.Clear(); auditorVerdict = Verdict.Pass;
        var result = await new GraphExecutor(legacy, new NamedVerifier(), runner).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default);
        Assert.Equal(["audit", "done"], result.VisitedNodes);
        Assert.Equal(["Auditor"], calls);
        var resumed = new Store(fixture.Root).Journal().Last(e => e.Kind == "GraphResumed");
        Assert.Equal("audit", resumed.Data.GetProperty("node").GetString());
        var entered = new Store(fixture.Root).Journal().Last(e => e.Kind == "NodeEntered" && e.Data.GetProperty("node").GetString() == "audit");
        Assert.Equal("True", entered.Data.GetProperty("input").GetProperty("gateOk").GetString());

        var changed = manifest with { Specs = [manifest.Specs[0] with { Criteria = manifest.Specs[0].Criteria.Select(c => c with { Description = c.Description + " (alterada)" }).ToArray() }, .. manifest.Specs.Skip(1)] };
        auditorVerdict = Verdict.Repair; calls.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new GraphExecutor(legacy, new NamedVerifier(), runner).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default));
        auditorVerdict = Verdict.Pass; calls.Clear();
        var fresh = await new GraphExecutor(legacy, new NamedVerifier(), runner).ExecuteAsync(changed, graph.Id, changed.Specs[0], default);
        Assert.Equal("implement", fresh.VisitedNodes[0]);
    }

    [Fact]
    public async Task ScriptsRunExecutesPythonInWorkspaceAndIsOnlyOfferedToAnalystAndBuilders()
    {
        using var fixture = new Fixture();
        var store = new Store(fixture.Root);
        var analyst = new ToolBroker(fixture.Manifest, fixture.Manifest.Specs[0], SpecEngine.Role.Analyst, store, "script");
        Assert.Contains(analyst.Catalog, d => d.Name == "scripts.run");
        Assert.Contains(new ToolBroker(fixture.Manifest, fixture.Manifest.Specs[0], SpecEngine.Role.Reviewer, store, "r").Catalog, d => d.Name == "scripts.run");
        Assert.DoesNotContain(new ToolBroker(fixture.Manifest, fixture.Manifest.Specs[0], SpecEngine.Role.Architect, store, "a").Catalog, d => d.Name == "scripts.run");
        var args = JsonSerializer.SerializeToElement(new
        {
            purpose = "média",
            source = "import os, statistics\nprint('media', statistics.mean([1, 2, 3, 6]))\nopen(os.path.join(os.environ['SCRIPT_OUT'], 'r.txt'), 'w').write('x')",
        });
        var result = Json.Decode<JsonElement>(await analyst.CallStructuredAsync("scripts.run", args, default));
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Contains("media 3", result.GetProperty("output").GetString());
        Assert.Single(Directory.EnumerateFiles(Path.Combine(fixture.Root, ".spec-engine", "scripts"), "r.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DiagnosticsRunChecksSyntaxOfPythonAndJsonWithoutWritingBytecode()
    {
        using var fixture = new Fixture();
        var store = new Store(fixture.Root);
        var repairer = new ToolBroker(fixture.Manifest, fixture.Manifest.Specs[0], SpecEngine.Role.Repairer, store, "diag");
        Assert.DoesNotContain(new ToolBroker(fixture.Manifest, fixture.Manifest.Specs[0], SpecEngine.Role.Architect, store, "a").Catalog, d => d.Name == "diagnostics.run");
        Directory.CreateDirectory(Path.Combine(fixture.Root, "pkg"));
        File.WriteAllText(Path.Combine(fixture.Root, "pkg", "ok.py"), "x = 1\n");
        File.WriteAllText(Path.Combine(fixture.Root, "pkg", "bad.py"), "def f(:\n  pass\n");
        File.WriteAllText(Path.Combine(fixture.Root, "bad.json"), "{\"a\": 1,}");

        var python = Json.Decode<JsonElement>(await repairer.CallStructuredAsync("diagnostics.run", JsonSerializer.SerializeToElement(new { kind = "syntax", path = "pkg" }), default));
        Assert.False(python.GetProperty("ok").GetBoolean());
        Assert.Contains(python.GetProperty("errors").EnumerateArray(), e => e.GetString()!.Contains("bad.py") && e.GetString()!.Contains("SyntaxError"));
        Assert.False(Directory.Exists(Path.Combine(fixture.Root, "pkg", "__pycache__")));

        var json = Json.Decode<JsonElement>(await repairer.CallStructuredAsync("diagnostics.run", JsonSerializer.SerializeToElement(new { kind = "syntax", path = "bad.json" }), default));
        Assert.False(json.GetProperty("ok").GetBoolean());
        Assert.True(File.Exists(Path.Combine(fixture.Root, json.GetProperty("outputDir").GetString()!, "receipt.json")));
    }

    [Fact]
    public async Task NextAgentPromptStartsWithGateFailuresFindingsAndPreviousHandoff()
    {
        using var fixture = new Fixture();
        var graph = new GraphDefinition("repair-flow", "custom", "implement", ["done"],
        [
            new("implement", GraphNodeType.Agent, Role: "Implementer"),
            new("verify", GraphNodeType.Gate, VerifyIds: ["check"]),
            new("repair", GraphNodeType.Agent, Role: "Repairer"),
            new("review", GraphNodeType.Agent, Role: "Reviewer"),
            new("addenda", GraphNodeType.Addendum),
            new("done", GraphNodeType.Decision),
        ],
        [
            new("implement", "verify", 0, null),
            new("verify", "review", 10, new(GateOk: true)),
            new("verify", "repair", 0, null),
            new("repair", "verify", 0, null),
            new("review", "addenda", 10, new(Verdict: Verdict.Pass)),
            new("review", "repair", 0, null),
            new("addenda", "done", 10, new(GateOk: true)),
            new("addenda", "repair", 0, null),
        ], MaxVisits: 4);
        var manifest = WithGraph(fixture, graph, Role("Implementer"), new("Repairer", [RoleCapability.Read, RoleCapability.Write], ["files.read"], "agent-result-v3", "test-model"), Role("Reviewer"));
        var source = Path.Combine(fixture.Root, "src", "a.cs"); File.WriteAllText(source, "class A {}");
        var prompts = new List<(string Node, string Prompt)>();
        var reviews = 0;
        var runner = new CustomGraphRunner((request, _) =>
        {
            prompts.Add((request.Node.Id, request.Prompt));
            if (request.Role.Id == "Reviewer" && ++reviews == 1)
                return Task.FromResult(new AgentResult(Verdict.Repair, "falta teste", ["C1"], [new("F1", "C1", "Teste de borda ausente", "tests/x.cs sem caso vazio")], "revisão",
                    VerifyAddenda: [new("check-borda", "cobre entrada vazia", "checks/borda.cs")], Usage: new(1, "fake")));
            var handoff = request.Node.Id == "repair" ? "corrigi " + (reviews == 0 ? "check" : "F1") : "feito";
            if (request.Node.Id == "implement")
                return Task.FromResult(new AgentResult(Verdict.Repair, "implementação parcial", [], [], handoff,
                    Memories: [new(MemoryKind.Decision, "usar cache por hash", [new("src/a.cs", Identity.FileHash(source))], Condition: "entrada estável")],
                    Progress: new("orçamento curto", "rodar gate", ["cache corrompido"]), Usage: new(1, "fake")));
            return Task.FromResult(new AgentResult(Verdict.Pass, request.Node.Id + " ok", ["C1"], [], handoff, Progress: new("fim", "rodar gate", ["cache corrompido"]), Usage: new(1, "fake")));
        });
        var gateRuns = 0;
        var verifier = new FuncVerifier(m => m.Verification.Select(v => ++gateRuns == 1
            ? new CommandResult(v.Id, 1, false, string.Join('\n', Enumerable.Range(1, 60).Select(i => "linha " + i)) + "\nsrc/a.cs(3,1): error CS1002: ; expected", 5)
            : new CommandResult(v.Id, 0, false, "ok", 1)).ToArray());

        var result = await new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), verifier, runner, defaultAddendumRunner: new FakeAddendumRunner(_ => 0)).ExecuteAsync(manifest, graph.Id, manifest.Specs[0], default);

        Assert.Equal("done", result.TerminalNode);
        Assert.DoesNotContain("ENTRADA DESTA ETAPA", prompts[0].Prompt);
        var firstRepair = prompts.First(p => p.Node == "repair").Prompt;
        Assert.StartsWith("ENTRADA DESTA ETAPA (nó repair, visita 1; veio de verify, gateOk False)", firstRepair);
        Assert.Contains("FALHAS DO GATE 'verify'", firstRepair);
        Assert.Contains("- check: exit 1", firstRepair);
        Assert.Contains("error CS1002", firstRepair);
        Assert.Contains("linhas anteriores", firstRepair);
        Assert.Contains("REPARO PONTUAL", firstRepair);
        Assert.Contains("cache corrompido", firstRepair);
        Assert.Contains("Critérios declarados cobertos: nenhum; ainda não cobertos: C1", firstRepair);
        Assert.Contains("Motivo de parada: orçamento curto", firstRepair);
        Assert.Contains("Decision: usar cache por hash [fontes: src/a.cs] (condição: entrada estável)", firstRepair);
        var secondRepair = prompts.Where(p => p.Node == "repair").Skip(1).First().Prompt;
        Assert.Contains("- check-borda (checks/borda.cs): cobre entrada vazia", secondRepair);
        var key = TaskLedger.Key("C1", "Teste de borda ausente");
        Assert.Contains($"[{key}] critério C1", secondRepair);
        Assert.Contains("Teste de borda ausente", secondRepair);
        Assert.Contains("tests/x.cs sem caso vazio", secondRepair);
        Assert.DoesNotContain("FALHAS DO GATE", secondRepair);
        var secondReview = prompts.Where(p => p.Node == "review").Skip(1).First().Prompt;
        Assert.Contains("ACHADOS ABERTOS (ledger da spec", secondReview);
        Assert.Contains($"[{key}]", secondReview);
        Assert.Contains("corrigi F1", secondReview);
        Assert.Contains("reutilize o mesmo id", secondReview);
        var journal = new Store(fixture.Root).Journal();
        Assert.Contains(journal, e => e.Kind == "StepInputBuilt" && e.Data.GetProperty("node").GetString() == "repair" && !e.Data.TryGetProperty("text", out _));
        Assert.DoesNotContain(journal, e => e.Data.GetRawText().Contains("ENTRADA DESTA ETAPA", StringComparison.Ordinal));
        Assert.All(journal.Where(e => e.Kind == "NodeEntered"), e => Assert.All(e.Data.GetProperty("input").EnumerateObject(), p => Assert.True(p.Value.GetString()!.Length <= 200)));
        var traces = Directory.EnumerateFiles(Path.Combine(fixture.Root, ".spec-engine", "traces"), "trace.jsonl", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
        Assert.Contains(traces, t => t.Contains("\"StepInput\"", StringComparison.Ordinal) && t.Contains("ENTRADA DESTA ETAPA", StringComparison.Ordinal));
        Assert.DoesNotContain(traces, t => t.Contains("\"NodeEntered\"", StringComparison.Ordinal));
    }

    private sealed class FuncVerifier(Func<Manifest, CommandResult[]> run) : IVerifier
    {
        public Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct) => Task.FromResult(run(manifest));
    }

    private sealed class CrashingVerifier : IVerifier
    {
        public Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct) => throw new IOException("gate interrompido");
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
