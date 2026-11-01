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

    [Fact] public void RoleSettingsFallBackAndRepairIsPromoted()
    {
        using var f = new Fixture();
        var m = f.Manifest with { Model = "base", Roles = [new(Role.Implementer, "impl", 10), new(Role.Architect, "arch")], RepairPromotionModel = "strong", RepairPromotionAfter = 1 };
        Assert.Equal("impl", RolePolicy.For(m, Role.Implementer, 1).Model);
        Assert.Equal("impl", RolePolicy.For(m, Role.Repairer, 2).Model);
        Assert.Equal(10, RolePolicy.For(m, Role.Repairer, 2).MaxAiCredits);
        Assert.Equal("strong", RolePolicy.For(m, Role.Repairer, 3).Model);
        Assert.Equal("arch", RolePolicy.For(m, Role.Analyst, 1).Model);
        Assert.Equal("base", RolePolicy.For(m, Role.Reviewer, 1).Model);
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { Roles = [new(Role.Reviewer, "a"), new(Role.Reviewer, "b")] }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { CreditBudget = 0 }));
    }

    [Fact] public async Task ModelEscalatesAfterPriorCallsOfTheRoleInTheSpec()
    {
        using var f = new Fixture(); var seen = new List<(Role, string)>();
        var m = f.Manifest with
        {
            MaxAttempts = 4, MaxAnalystRuns = 0,
            Roles = [new(Role.Implementer, "cheap", Escalation: [new(2, "mid"), new(3, "strong", 9)]), new(Role.Reviewer, "cheap-rev", Escalation: [new(1, "strong-rev")])],
        };
        Engine.Validate(m);
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { Roles = [new(Role.Implementer, "a", Escalation: [new(2, "b"), new(2, "c")])] }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { Roles = [new(Role.Implementer, "a", Escalation: [new(0, "b")])] }));
        var reviews = 0;
        var runner = new FakeRunner((r, _) =>
        {
            seen.Add((r.Role, r.Settings!.Model));
            var pass = PassFor(r);
            return Task.FromResult(r.Role == Role.Reviewer && ++reviews < 3 ? pass with { Verdict = Verdict.Repair, Findings = [new("F1", "C1", "falta teste", "x")] } : pass);
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(new[]
        {
            (Role.Implementer, "cheap"), (Role.Reviewer, "cheap-rev"),
            (Role.Repairer, "cheap"), (Role.Reviewer, "strong-rev"),
            (Role.Repairer, "mid"), (Role.Reviewer, "strong-rev"),
        }, seen);
        Assert.Equal(9m, RolePolicy.For(m, Role.Repairer, 4, 3).MaxAiCredits);
        Assert.Equal("strong", RolePolicy.For(m, Role.Repairer, 4, 3).Model);
    }

    [Fact] public async Task SpecProfileOverridesModelsAndBudgetsOnlyForListedSpecs()
    {
        using var f = new Fixture(); var seen = new List<(Role, string, int)>();
        var m = f.Manifest with
        {
            Roles = [new(Role.Implementer, "impl"), new(Role.Reviewer, "rev")], ContextChars = 48000,
            SpecProfiles = new() { ["contexto-grande"] = new(["001"], [new(Role.Implementer, "hydrafusion")], ContextChars: 400000, MaxToolCalls: 700) },
        };
        Engine.Validate(m);
        var effective = SpecProfilePolicy.For(m, "001");
        Assert.Equal("hydrafusion", RolePolicy.For(effective, Role.Repairer, 2).Model);
        Assert.Equal("rev", RolePolicy.For(effective, Role.Reviewer, 1).Model);
        Assert.Same(m, SpecProfilePolicy.For(m, "outra"));
        Assert.Equal(Engine.ContractHash(m with { SpecProfiles = null }, m.Specs[0]), Engine.ContractHash(m, m.Specs[0]));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new(["nao-existe"], ContextChars: 50000) } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new(["001"]) } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["a"] = new(["001"], ContextChars: 50000), ["b"] = new(["001"], MaxToolCalls: 5) } }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new(["001"], [new(Role.Reviewer, " ")]) } }));

        var runner = new FakeRunner((r, _) => { seen.Add((r.Role, r.Settings!.Model, r.Envelope!.Budget.ContextChars)); return Task.FromResult(PassFor(r)); });
        Assert.Equal(Phase.Done, (await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default)).Phase);
        Assert.Equal(new[] { (Role.Implementer, "hydrafusion", 400000), (Role.Reviewer, "rev", 400000) }, seen);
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
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(new decimal?[] { 468.05m, 467.05m }, limits);
        Assert.Equal(433.95m, state.CreditsSpent);
    }

    [Fact] public async Task ModelsAndMeasuredCreditsAreRecordedPerInvocation()
    {
        using var f = new Fixture(); var seen = new List<(Role, string, decimal?)>();
        var m = f.Manifest with { Roles = [new(Role.Implementer, "impl", 5), new(Role.Reviewer, "rev", 3)], CreditBudget = 100 };
        var runner = new FakeRunner((r, _) => { seen.Add((r.Role, r.Settings!.Model, r.Settings.MaxAiCredits)); return Task.FromResult(PassFor(r) with { Usage = new(1.5m, "fake") }); });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(new[] { (Role.Implementer, "impl", (decimal?)5m), (Role.Reviewer, "rev", (decimal?)3m) }, seen);
        Assert.Equal(3.0m, state.CreditsSpent);
        var records = new Store(f.Root).Lines<CreditRecord>("001", CreditLedger.File);
        Assert.All(records, r => Assert.Equal(1.5m, r.Measured));
    }

    [Fact] public async Task CreditBudgetBlocksAndUnknownUsageIsChargedAtLimit()
    {
        using var f = new Fixture(); var limits = new List<decimal?>();
        var m = f.Manifest with { Roles = [new(Role.Implementer, "impl", 4)], CreditBudget = 6, MaxAttempts = 5, MaxAnalystRuns = 0 };
        var runner = new FakeRunner((r, _) => { limits.Add(r.Settings!.MaxAiCredits); return Task.FromResult(PassFor(r)); });
        var state = await new Engine(runner, new FakeVerifier(true)).RunAsync(m, "001", "V1", default);
        Assert.Equal(Phase.Blocked, state.Phase);
        Assert.Contains("créditos", state.Message);
        Assert.Equal(new decimal?[] { 4m, 2m }, limits);
        Assert.Equal(6m, state.CreditsSpent);
        Assert.All(new Store(f.Root).Lines<CreditRecord>("001", CreditLedger.File), r => Assert.Null(r.Measured));
    }

    [Fact] public async Task UnlimitedAttemptsStopOnlyOnCreditBudget()
    {
        using var f = new Fixture(); var calls = 0;
        Assert.Throws<InvalidDataException>(() => Engine.Validate(f.Manifest with { MaxAttempts = 0, CreditBudget = null }));
        var m = f.Manifest with { Roles = [new(Role.Implementer, "impl", 1)], CreditBudget = 7, MaxAttempts = 0, MaxAnalystRuns = 0 };
        Engine.Validate(m);
        var runner = new FakeRunner((r, _) => { calls++; return Task.FromResult(PassFor(r)); });
        var log = new List<string>();
        var state = await new Engine(runner, new FakeVerifier(true)) { Log = log.Add }.RunAsync(m, "001", "V1", default);
        Assert.Contains(log, l => l.Contains("tentativa 1/∞") && l.Contains("Implementer iniciado"));
        Assert.Contains(log, l => l.Contains("Gates (initial)"));
        Assert.Contains(log, l => l.Contains("créditos 7/7") && l.Contains("Blocked"));
        Assert.Equal(Phase.Blocked, state.Phase);
        Assert.Contains("créditos", state.Message);
        Assert.Equal(7, calls);
        Assert.Equal(8, state.Attempts); // a tentativa interrompida pelo orçamento também é contada
    }

    [Fact] public async Task ReviewerAddendumRunsAtEveryVerificationAndFailureBecomesRepair()
    {
        using var f = new Fixture(); var roles = new List<Role>(); var calls = 0;
        var addenda = new FakeAddendumRunner(_ => ++calls == 1 ? 1 : 0);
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
        var state = await new Engine(runner, new FakeVerifier(), addenda: addenda).RunAsync(f.Manifest with { MaxAttempts = 3 }, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(new[] { Role.Implementer, Role.Reviewer, Role.Repairer, Role.Reviewer }, roles);
        Assert.True(addenda.Calls.Count >= 3);
        Assert.All(addenda.Calls, c => Assert.Equal(VerifyAddenda.Prefix + "extra-check", c));
        var store = new Store(f.Root);
        Assert.Equal(new[] { "extra-check" }, VerifyAddenda.List(store, "001").Select(a => a.Name));
        Assert.Contains(new TaskLedger(store, f.Manifest.Specs[0]).Entries, e => e.Key.Contains("addendum-extra-check") || e.Description.Contains("extra-check"));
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

    [Fact] public async Task AnalystSplitRequiresExplicitApprovalAndKeepsCompletedSpecs()
    {
        using var f = new Fixture();
        Directory.CreateDirectory(Path.Combine(f.Root, "changes", "001"));
        File.WriteAllText(Path.Combine(f.Root, "changes", "001", "spec.md"), "Parent spec");
        var initial = f.Manifest with
        {
            Workspace = ".", MaxAttempts = 1,
            Specs = [new("000", "V1", [], ["spec.md"], [new("C0", "Base", ["check"])]), new("001", "V1", ["000"], ["changes/001/spec.md"], [new("C1", "Works", ["check"])])],
        };
        var path = Path.Combine(f.Root, "manifest.json");
        File.WriteAllText(path, Json.Encode(initial));
        var passing = new FakeRunner((r, _) => Task.FromResult(PassFor(r)));
        Assert.Equal(Phase.Done, (await new Engine(passing, new FakeVerifier()).RunAsync(Engine.Load(path), "000", "V1", default)).Phase);

        var proposal = new SplitProposal("001", "Escopo grande demais para uma sessão.", ["3 gates falharam no mesmo achado"],
            [new("001a-core", "Núcleo", "Tipos", ["tipos"], ["cli"], ["criar tipos"], ["tipos compilam"]),
             new("001b-rest", "Resto", "Integração", ["integração"], [], ["integrar"], ["integração passa", "docs"])]);
        var analyst = new FakeRunner((r, _) => Task.FromResult(r.Role == Role.Analyst ? PassFor(r) with { Split = proposal } : PassFor(r)));
        var blocked = await new Engine(analyst, new FakeVerifier(true)).RunAsync(Engine.Load(path), "001", "V1", default);
        Assert.Equal(Phase.Blocked, blocked.Phase); Assert.NotNull(blocked.PendingSplit); Assert.Contains("approve-split", blocked.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Engine(passing, new FakeVerifier()).RunAsync(Engine.Load(path), "001", "V1", default));

        Assert.Equal(new[] { "001a-core", "001b-rest" }, SplitPlanner.Apply(path, "001"));
        var m = Engine.Load(path);
        Assert.Equal(new[] { "000", "001a-core", "001b-rest", "001" }, m.Specs.Select(s => s.Id));
        Assert.Equal("001", m.Specs[1].Parent);
        Assert.Equal(new[] { "001b-rest-A1", "001b-rest-A2" }, m.Specs[2].Criteria.Select(c => c.Id));
        Assert.True(File.Exists(Path.Combine(f.Root, "changes", "001a-core", "spec.md")));
        Assert.Null(new Store(f.Root).Read<RunState>("001", "state.json")!.PendingSplit);
        // 000 was completed before the manifest was rewritten; its proof must remain valid.
        foreach (var id in new[] { "001a-core", "001b-rest", "001" })
            Assert.Equal(Phase.Done, (await new Engine(passing, new FakeVerifier()).RunAsync(m, id, "V1", default)).Phase);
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
        var m = f.Manifest with
        {
            Specs = [f.Manifest.Specs[0] with { Dependencies = ["000"] }],
            ExternalPrerequisites = [new("000", "status/000.done", "status/000/state.json", "handoffs/000.md")],
            SnapshotExclude = ["status"],
        };
        string? context = null;
        var runner = new FakeRunner((r, _) => { context ??= r.Context; return Task.FromResult(PassFor(r)); });
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default));
        File.WriteAllText(Path.Combine(f.Root, "status", "000", "state.json"), "{\"spec\":\"000\",\"phase\":\"DONE\"}");
        Assert.Equal(Phase.Done, (await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default)).Phase);
        Assert.Contains("HANDOFF 000", context); Assert.Contains("Legacy handoff text", context);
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
