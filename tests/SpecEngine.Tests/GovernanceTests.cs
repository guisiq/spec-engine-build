using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class FakeAddendumRunner(Func<string, int> exit) : IAddendumRunner
{
    public List<string> Calls { get; } = [];
    public Task<CommandResult> RunAsync(string id, string scriptPath, string workspace, int timeoutSeconds, CancellationToken ct)
    { Calls.Add(id); return Task.FromResult(new CommandResult(id, exit(id), false, "addendum output", 1)); }
}

public class GovernanceTests
{
    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";
    private static AgentResult PassFor(AgentRequest r) => new(Verdict.Pass, "ok", r.Spec.Criteria.Select(c => c.Id).ToArray(), [], Handoff);

    private static Manifest Applied(Manifest manifest)
    {
        var applied = DefaultGraph.Apply(manifest);
        Engine.Validate(applied);
        return applied;
    }

    private static Task<GraphExecutionResult?> RunAsync(Manifest manifest, IAgentRunner runner, IVerifier? verifier = null, IAddendumRunner? addenda = null, string spec = "001") =>
        GraphSequence.RunAsync(manifest, manifest.Specs.Single(s => s.Id == spec), new GraphExecutor(runner, verifier ?? new FakeVerifier()), default, addenda);

    [Fact] public void RoleSettingsFallBackToTheirBaseRole()
    {
        using var f = new Fixture();
        var m = f.Manifest with { Model = "base", Roles = [new(Role.Implementer, "impl", 10, Escalation: [new(2, "strong")]), new(Role.Architect, "arch")] };
        Engine.Validate(m);
        Assert.Equal("impl", RolePolicy.For(m, Role.Implementer, 1).Model);
        Assert.Equal("impl", RolePolicy.For(m, Role.Repairer, 1).Model);
        Assert.Equal(10, RolePolicy.For(m, Role.Repairer, 1).MaxAiCredits);
        Assert.Equal("strong", RolePolicy.For(m, Role.Repairer, 2).Model);
        Assert.Equal("arch", RolePolicy.For(m, Role.Analyst, 1).Model);
        Assert.Equal("base", RolePolicy.For(m, Role.Reviewer, 1).Model);
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { Roles = [new(Role.Reviewer, "a"), new(Role.Reviewer, "b")] }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { CreditBudget = 0 }));
    }

    [Fact] public async Task ModelEscalatesAfterPriorVisitsOfTheNode()
    {
        using var f = new Fixture(); var seen = new List<(Role, string)>();
        var m = f.Manifest with
        {
            Roles = [new(Role.Implementer, "cheap", Escalation: [new(2, "mid"), new(3, "strong", 9)]), new(Role.Reviewer, "cheap-rev", Escalation: [new(1, "strong-rev")])],
        };
        m = Applied(m);
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { Roles = [new(Role.Implementer, "a", Escalation: [new(2, "b"), new(2, "c")])] }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { Roles = [new(Role.Implementer, "a", Escalation: [new(0, "b")])] }));
        var reviews = 0;
        var runner = new FakeRunner((r, _) =>
        {
            seen.Add((r.Role, r.Settings!.Model));
            var pass = PassFor(r);
            return Task.FromResult(r.Role == Role.Reviewer && ++reviews < 3 ? pass with { Verdict = Verdict.Repair, Findings = [new("F1", "C1", "falta teste", "x")] } : pass);
        });
        Assert.Equal("done", (await RunAsync(m, runner))!.TerminalNode);
        Assert.Equal(new[]
        {
            (Role.Implementer, "cheap"), (Role.Reviewer, "cheap-rev"),
            (Role.Implementer, "cheap"), (Role.Reviewer, "strong-rev"),
            (Role.Implementer, "mid"), (Role.Reviewer, "strong-rev"),
        }, seen);
        Assert.Equal(9m, RolePolicy.For(m, Role.Implementer, 3).MaxAiCredits);
        Assert.Equal("strong", RolePolicy.For(m, Role.Implementer, 3).Model);
    }

    [Fact] public async Task SpecProfileOverridesModelsAndBudgetsOnlyForListedSpecs()
    {
        using var f = new Fixture(); var seen = new List<(Role, string)>();
        var m = f.Manifest with
        {
            Roles = [new(Role.Implementer, "impl"), new(Role.Reviewer, "rev")], ContextChars = 48000,
            SpecProfiles = new() { ["contexto-grande"] = new(["001"], [new(Role.Implementer, "hydrafusion")], ContextChars: 400000, MaxToolCalls: 700) },
        };
        Engine.Validate(m);
        var effective = SpecProfilePolicy.For(m, "001");
        Assert.Equal(400000, effective.ContextChars);
        Assert.Equal("hydrafusion", RolePolicy.For(effective, Role.Repairer, 2).Model);
        Assert.Equal("rev", RolePolicy.For(effective, Role.Reviewer, 1).Model);
        Assert.Same(m, SpecProfilePolicy.For(m, "outra"));
        Assert.Equal(Engine.ContractHash(m with { SpecProfiles = null }, m.Specs[0]), Engine.ContractHash(m, m.Specs[0]));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new(["nao-existe"], ContextChars: 50000) } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new(["001"]) } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["a"] = new(["001"], ContextChars: 50000), ["b"] = new(["001"], MaxToolCalls: 5) } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new(["001"], [new(Role.Reviewer, " ")]) } }));

        var runner = new FakeRunner((r, _) => { seen.Add((r.Role, r.Settings!.Model)); return Task.FromResult(PassFor(r)); });
        Assert.Equal("done", (await RunAsync(Applied(m), runner))!.TerminalNode);
        Assert.Equal(new[] { (Role.Implementer, "hydrafusion"), (Role.Reviewer, "rev") }, seen);
    }

    [Fact] public async Task SpecProfileCreditBudgetPreservesGlobalBudgetAndRecordedSpending()
    {
        using var f = new Fixture(); var limits = new List<decimal?>();
        var m = f.Manifest with
        {
            CreditBudget = 450,
            SpecProfiles = new() { ["replanejamento"] = new(["001"], CreditBudget: 900) },
        };
        Engine.Validate(m);
        m = Json.Decode<Manifest>(Json.Encode(m));
        Assert.Equal(900m, SpecProfilePolicy.For(m, "001").CreditBudget);
        Assert.Equal(450m, SpecProfilePolicy.For(m, "outra").CreditBudget);
        Assert.Equal(450m, m.CreditBudget);
        Assert.Equal(450m, SpecProfilePolicy.For(m with
        {
            SpecProfiles = new() { ["herdado"] = new(["001"], ContextChars: 50000) },
        }, "001").CreditBudget);
        foreach (var invalid in new[] { 0m, -1m })
            Assert.Throws<InvalidDataException>(() => Engine.Validate(m with
            {
                SpecProfiles = new() { ["invalido"] = new(["001"], CreditBudget: invalid) },
            }));
        var store = new Store(f.Root);
        CreditLedger.Charge(store, "001", "anterior", new(Role.Implementer, "impl"), 450, new(431.95m, "fake"));
        var runner = new FakeRunner((r, _) =>
        {
            limits.Add(r.Settings!.MaxAiCredits);
            return Task.FromResult(PassFor(r) with { Usage = new(1m, "fake") });
        });
        Assert.Equal("done", (await RunAsync(Applied(m), runner))!.TerminalNode);
        Assert.Equal(new decimal?[] { 468.05m, 467.05m }, limits);
        Assert.Equal(433.95m, CreditLedger.Spent(store, "001"));
    }

    [Fact] public async Task ModelsAndMeasuredCreditsAreRecordedPerInvocation()
    {
        using var f = new Fixture(); var seen = new List<(Role, string, decimal?)>();
        var m = Applied(f.Manifest with { Roles = [new(Role.Implementer, "impl", 5), new(Role.Reviewer, "rev", 3)], CreditBudget = 100 });
        var runner = new FakeRunner((r, _) => { seen.Add((r.Role, r.Settings!.Model, r.Settings.MaxAiCredits)); return Task.FromResult(PassFor(r) with { Usage = new(1.5m, "fake") }); });
        Assert.Equal("done", (await RunAsync(m, runner))!.TerminalNode);
        Assert.Equal(new[] { (Role.Implementer, "impl", (decimal?)5m), (Role.Reviewer, "rev", (decimal?)3m) }, seen);
        var store = new Store(f.Root);
        Assert.Equal(3.0m, CreditLedger.Spent(store, "001"));
        Assert.All(store.Lines<CreditRecord>("001", CreditLedger.File), r => Assert.Equal(1.5m, r.Measured));
    }

    [Fact] public async Task CreditFloorStopsTheLoopAndUnknownUsageIsChargedAtTheRoleLimit()
    {
        using var f = new Fixture(); var limits = new List<decimal?>();
        var m = Applied(f.Manifest with
        {
            Roles = [new(Role.Implementer, "impl", 4)], CreditBudget = 6,
            Middleware = [new("invariant-verifier"), new("credit-floor", CreditFloor: 2)],
        });
        var runner = new FakeRunner((r, _) => { limits.Add(r.Settings!.MaxAiCredits); return Task.FromResult(PassFor(r)); });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner, new FakeVerifier(true)));
        Assert.Contains("InsufficientCredits", error.Message);
        Assert.Equal(new decimal?[] { 4m, 2m }, limits);
        var store = new Store(f.Root);
        Assert.Equal(6m, CreditLedger.Spent(store, "001"));
        Assert.All(store.Lines<CreditRecord>("001", CreditLedger.File), r => Assert.Null(r.Measured));
        Assert.False(GraphSequence.IsDone(m, m.Specs[0]));
    }

    [Fact] public void ExternallyBilledUsageDoesNotConsumeCopilotCredits()
    {
        using var fixture = new Fixture();
        var store = new Store(fixture.Root);
        var role = new RoleSettings(Role.Implementer, "external", 5m);
        var usage = new AgentUsage(null, "byok", "Faturado pelo provedor.", BilledExternally: true);

        var record = CreditLedger.Charge(store, "001", "byok-run", role, 5m, usage);

        Assert.Null(record.Measured);
        Assert.Equal("byok", record.Source);
        Assert.Equal(0m, CreditLedger.Spent(store, "001"));
    }

    [Fact] public async Task CreditsSpentByEarlierRunsReduceTheBudgetOfTheNextRun()
    {
        using var f = new Fixture(); var calls = 0;
        var m = Applied(f.Manifest with { CreditBudget = 100, Middleware = [new("invariant-verifier"), new("credit-floor", CreditFloor: 30)] });
        CreditLedger.Charge(new Store(f.Root), "001", "anterior", new(Role.Implementer, "impl"), 90, new(75m, "fake"));
        var runner = new FakeRunner((r, _) => { calls++; return Task.FromResult(PassFor(r)); });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner));
        Assert.Contains("InsufficientCredits", error.Message);
        Assert.Equal(0, calls);
    }

    [Fact] public async Task ReviewerAddendumFailureBlocksCompletionAndOnlyTheReviewerMayRegister()
    {
        using var f = new Fixture(); var roles = new List<Role>();
        var addenda = new FakeAddendumRunner(_ => 1);
        var runner = new FakeRunner((r, _) =>
        {
            roles.Add(r.Role);
            var result = PassFor(r);
            return Task.FromResult(r.Role switch
            {
                Role.Reviewer => result with { VerifyAddenda = [new("extra-check", "Cobre o critério C1 em profundidade.", "return 0;")] },
                Role.Implementer => result with { VerifyAddenda = [new("sneaky", "Implementador não pode registrar.", "return 0;")] },
                _ => result,
            });
        });
        var m = Applied(f.Manifest);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => RunAsync(m, runner, addenda: addenda));
        Assert.Contains("somente revisor", error.Message);
        Assert.Empty(addenda.Calls);
        runner = new FakeRunner((r, _) => Task.FromResult(r.Role == Role.Reviewer
            ? PassFor(r) with { VerifyAddenda = [new("extra-check", "Cobre o critério C1 em profundidade.", "return 0;")] }
            : PassFor(r)));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner, addenda: addenda));
        Assert.Contains("extra-check", failure.Message);
        Assert.All(addenda.Calls, c => Assert.Equal(VerifyAddenda.Prefix + "extra-check", c));
        Assert.Equal(new[] { "extra-check" }, VerifyAddenda.List(new Store(f.Root), "001").Select(a => a.Name));
        Assert.False(GraphSequence.IsDone(m, m.Specs[0]));
        Assert.Equal("done", (await RunAsync(m, runner, addenda: new FakeAddendumRunner(_ => 0)))!.TerminalNode);
        Assert.True(GraphSequence.IsDone(m, m.Specs[0]));
    }

    [Fact] public async Task TamperedAddendumFailsWithoutRunning()
    {
        using var f = new Fixture(); var store = new Store(f.Root);
        var messages = VerifyAddenda.Register(store, "001", Role.Reviewer, "exec", [new("guard", "motivo", "return 0;"), new("Bad Name", "motivo", "x")]);
        Assert.Equal(2, messages.Length); Assert.Contains("rejeitado", messages[1]);
        File.AppendAllText(Path.Combine(VerifyAddenda.Dir(store, "001"), "guard.cs"), "// weakened");
        var runner = new FakeAddendumRunner(_ => 0);
        var results = await VerifyAddenda.RunAsync(store, f.Manifest, "001", runner, default);
        Assert.Equal(-2, Assert.Single(results).ExitCode); Assert.Empty(runner.Calls);
    }

    [Fact] public void SplitValidationRejectsNestedAndMalformedProposals()
    {
        using var f = new Fixture(); var m = f.Manifest; var spec = m.Specs[0];
        SubspecProposal Sub(string id, params string[] tasks) => new(id, "T", "G", ["s"], [], tasks, ["a"]);
        Assert.Empty(SplitPlanner.Validate(m, spec, new("001", "r", ["m"], [Sub("001a-x", "t"), Sub("001b-y", "t")])));
        Assert.NotEmpty(SplitPlanner.Validate(m, spec, new("001", "r", [], [Sub("001a-x", "t"), Sub("001b-y", "t")])));
        Assert.NotEmpty(SplitPlanner.Validate(m, spec, new("001", "r", ["m"], [Sub("002a-x", "t"), Sub("001b-y", "t")])));
        Assert.NotEmpty(SplitPlanner.Validate(m, spec, new("001", "r", ["m"], [Sub("001a-x", "R1-2: copiar reparo"), Sub("001b-y", "t")])));
        Assert.NotEmpty(SplitPlanner.Validate(m, spec, new("001", "r", ["m"], [Sub("001a-x", "t")])));
        Assert.NotEmpty(SplitPlanner.Validate(m, spec with { Parent = "002" }, new("001", "r", ["m"], [Sub("001a-x", "t"), Sub("001b-y", "t")])));
    }

    [Fact] public async Task ExternalPrerequisiteIsCheckedReadOnlyAndItsHandoffIsInContext()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.Combine(f.Root, "status", "000")); Directory.CreateDirectory(Path.Combine(f.Root, "handoffs"));
        File.WriteAllText(Path.Combine(f.Root, "status", "000.done"), "{}");
        File.WriteAllText(Path.Combine(f.Root, "status", "000", "state.json"), "{\"spec\":\"000\",\"phase\":\"IMPLEMENTING\"}");
        File.WriteAllText(Path.Combine(f.Root, "handoffs", "000.md"), "Legacy handoff text");
        var m = Applied(f.Manifest with
        {
            Specs = [f.Manifest.Specs[0] with { Dependencies = ["000"] }],
            ExternalPrerequisites = [new("000", "status/000.done", "status/000/state.json", "handoffs/000.md")],
        });
        string? context = null;
        var runner = new FakeRunner((r, _) => { context ??= r.Context; return Task.FromResult(PassFor(r)); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner));
        Assert.Null(context);
        File.WriteAllText(Path.Combine(f.Root, "status", "000", "state.json"), "{\"spec\":\"000\",\"phase\":\"DONE\"}");
        Assert.Equal("done", (await RunAsync(m, runner))!.TerminalNode);
        Assert.Contains("Legacy handoff text", context);
        Assert.Equal("{\"spec\":\"000\",\"phase\":\"DONE\"}", File.ReadAllText(Path.Combine(f.Root, "status", "000", "state.json")));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { ExternalPrerequisites = [new("001", "status/000.done", "status/000/state.json")] }));
    }

    [Fact] public void SnapshotExcludeOmitsRunLogs()
    {
        using var f = new Fixture();
        var before = Identity.Workspace(f.Root, ["logs"]);
        Directory.CreateDirectory(Path.Combine(f.Root, "logs")); File.WriteAllText(Path.Combine(f.Root, "logs", "run.txt"), "x");
        Assert.Equal(before, Identity.Workspace(f.Root, ["logs"]));
        Assert.NotEqual(before, Identity.Workspace(f.Root));
    }
}
