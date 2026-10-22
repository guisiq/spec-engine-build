using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class CountingDecision(Func<DecisionRequest, DecisionResult> answer) : ILocalDecisionEngine
{
    public int Calls { get; private set; }
    public Task<DecisionResult> DecideAsync(DecisionRequest request, CancellationToken ct) { Calls++; return Task.FromResult(answer(request)); }
}

public class ComponentTests
{
    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";
    private static string SpecHash(Fixture f) => Identity.FileHash(Path.Combine(f.Root, "spec.md"));
    private static DecisionResult Answer(string? option, params double[] scores) => new(option, scores, option is null, "m", null, "");

    [Fact] public void LedgerDeduplicatesVolatileTokensAndResolvesWhenNotReported()
    {
        using var f = new Fixture(); var spec = f.Manifest.Specs[0]; var ledger = new TaskLedger(new Store(f.Root), spec);
        ledger.Report("verify", [new("a", "C1", "Falha no teste 12 em 3400 ms", "x")], "run1");
        ledger.Report("verify", [new("b", "C1", "Falha no teste 13 em 9100 ms", "y")], "run2");
        var entry = Assert.Single(new TaskLedger(new Store(f.Root), spec).Entries);
        Assert.Equal(2, entry.Occurrences); Assert.Equal(FindingStatus.Open, entry.Status);
        ledger.Report("review", [], "run3");
        Assert.Single(ledger.Open);
        ledger.Report("verify", [], "run4");
        Assert.Empty(ledger.Open); Assert.Equal("run4", ledger.Entries[0].ResolvedBy);
    }

    [Fact] public void MemoryProposalsAreValidatedPromotedOnlyOnCompletionAndSupersede()
    {
        using var f = new Fixture(); var store = new Store(f.Root); var catalog = new MemoryCatalog(store, f.Root);
        var bad = catalog.Propose("001", Role.Implementer, "e1", [new(MemoryKind.Fact, "criterion fact", [new("spec.md", "00")])]);
        Assert.Equal(MemoryStatus.Invalid, bad[0].Status);
        var outside = catalog.Propose("001", Role.Implementer, "e1", [new(MemoryKind.Fact, "outside", [new("../x", "00")])]);
        Assert.Equal(MemoryStatus.Invalid, outside[0].Status);
        var first = catalog.Propose("001", Role.Implementer, "e1", [new(MemoryKind.Decision, "use criterion approach A", [new("spec.md", SpecHash(f))])])[0];
        Assert.Equal(MemoryStatus.Proposed, first.Status); Assert.Empty(catalog.Search("001", "criterion approach"));
        Assert.Equal(1, catalog.PromoteOnCompletion("001", "review1"));
        Assert.Single(new MemoryCatalog(store, f.Root).ActiveDecisions("001"));
        var second = catalog.Propose("001", Role.Repairer, "e2", [new(MemoryKind.Decision, "use criterion approach B", [new("spec.md", SpecHash(f))], first.Id)])[0];
        catalog.PromoteOnCompletion("001", "review2");
        var decisions = catalog.ActiveDecisions("001");
        Assert.Equal(second.Id, Assert.Single(decisions).Id);
        Assert.Equal(MemoryStatus.Superseded, catalog.Records.Single(r => r.Id == first.Id).Status);
        File.WriteAllText(Path.Combine(f.Root, "spec.md"), "changed");
        Assert.Empty(catalog.ActiveDecisions("001"));
    }

    [Fact] public void LessonsRequireConditionActionAndExternalEvaluation()
    {
        using var f = new Fixture(); var catalog = new MemoryCatalog(f.Root);
        Assert.Equal(MemoryStatus.Invalid, catalog.Propose("001", Role.Analyst, "e", [new(MemoryKind.Lesson, "vague", [new("spec.md", SpecHash(f))])])[0].Status);
        var lesson = catalog.Propose("001", Role.Analyst, "e", [new(MemoryKind.Lesson, "retry lesson", [new("spec.md", SpecHash(f))], Condition: "gate flaky", Action: "rerun focal test")])[0];
        Assert.Equal(0, catalog.PromoteOnCompletion("001", "r"));
        Assert.Throws<FileNotFoundException>(() => catalog.PromoteLesson(lesson.Id, "eval.json"));
        File.WriteAllText(Path.Combine(f.Root, "eval.json"), "{}");
        Assert.Equal(MemoryStatus.Verified, catalog.PromoteLesson(lesson.Id, "eval.json").Status);
    }

    [Fact] public void ContextKeepsMandatorySectionsAndFillsOptionalMemoriesWithinBudget()
    {
        using var f = new Fixture(); var catalog = new MemoryCatalog(f.Root);
        var fact = catalog.Propose("001", Role.Implementer, "e", [new(MemoryKind.Fact, "Works criterion fact " + new string('x', 200), [new("spec.md", SpecHash(f))])])[0];
        catalog.PromoteOnCompletion("001", "r");
        var input = new ContextInputs(Role.Implementer, 1, [], null, [], [], catalog);
        var wide = ContextAssembler.Package(f.Manifest, f.Manifest.Specs[0], new Store(f.Root), input);
        Assert.Contains(fact.Id, wide.MemoryIds); Assert.Contains("PRÓXIMA AÇÃO", wide.Text);
        var tight = ContextAssembler.Package(f.Manifest with { ContextChars = wide.MandatoryChars + 10 }, f.Manifest.Specs[0], new Store(f.Root), input);
        Assert.DoesNotContain(fact.Id, tight.MemoryIds); Assert.Equal(0, tight.OptionalChars); Assert.True(tight.Text.Length <= wide.MandatoryChars + 10);
    }

    [Fact] public async Task EngineRecordsProgressLedgerAndPromotesMemoriesOnDone()
    {
        using var f = new Fixture(); var calls = 0;
        var runner = new FakeRunner((r, _) =>
        {
            calls++;
            if (calls == 1) return Task.FromResult(new AgentResult(Verdict.Repair, "falta", ["C1"], [new("x1", "C1", "Missing case 1", "e")], Handoff,
                Progress: new("Parei no caso 1", "Cobrir caso 1", ["Hipótese A descartada"])));
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff,
                r.Role == Role.Repairer ? [new(MemoryKind.Fact, "Criterion covered by check", [new("spec.md", SpecHash(f))])] : null));
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase); Assert.Equal(2, state.Attempts);
        var store = new Store(f.Root);
        var progress = store.Lines<ProgressRecord>("001", "progress.jsonl");
        Assert.Equal(2, progress.Length); Assert.Equal("Cobrir caso 1", progress[0].NextAction); Assert.Contains("Hipótese A descartada", progress[0].DiscardedHypotheses);
        Assert.All(new TaskLedger(store, f.Manifest.Specs[0]).Entries, e => Assert.Equal(FindingStatus.Resolved, e.Status));
        Assert.Contains(new MemoryCatalog(store, f.Root).Records, r => r.Status == MemoryStatus.Verified && r.Statement == "Criterion covered by check");
        Assert.Contains(store.Journal(), e => e.Kind == "Progress" && e.SpecId == "001");
    }

    [Fact] public async Task InterruptedRunIsReconciledWithoutReplayingEffects()
    {
        using var f = new Fixture(); var store = new Store(f.Root); var contexts = new List<string>();
        store.Write("001", "state.json", new RunState("001", Phase.Implementing, 0, null, null, [], "", DateTimeOffset.UtcNow));
        store.Event("old", "ToolIntent", new { callId = "c1", name = "files.write", target = "src/a.cs" }, "001");
        store.Event("old", "ToolIntent", new { callId = "c2", name = "files.read", target = (string?)null }, "001");
        store.Event("old", "ToolCompleted", new { callId = "c2", name = "files.read" }, "001");
        File.AppendAllText(Path.Combine(store.Root, "journal.jsonl"), "{\"torn\":");
        var runner = new FakeRunner((r, _) => { contexts.Add(r.Context); return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff)); });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        var recovery = store.Read<RecoveryReport>("001", "recovery.json")!;
        Assert.Equal(Phase.Implementing, recovery.InterruptedPhase);
        var op = Assert.Single(recovery.Operations); Assert.Equal("c1", op.CallId); Assert.Equal("absent", op.CurrentHash);
        Assert.Contains("OPERAÇÕES NÃO CONFIRMADAS", contexts[0]); Assert.DoesNotContain("OPERAÇÕES NÃO CONFIRMADAS", contexts[1]);
        Assert.Contains(store.Journal(), e => e.Kind == "Recovered");
        Assert.DoesNotContain("torn", File.ReadAllText(Path.Combine(store.Root, "journal.jsonl")));
    }

    [Fact] public async Task EnvelopeIdentifiesEveryInvocation()
    {
        using var f = new Fixture(); var envelopes = new List<ExecutionEnvelope>();
        var runner = new FakeRunner((r, _) => { envelopes.Add(r.Envelope!); return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [], Handoff)); });
        await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest, "001", "V1", default);
        Assert.Equal(2, envelopes.Count);
        Assert.DoesNotContain("files.write", envelopes[1].Tools); Assert.Contains("files.write", envelopes[0].Tools);
        Assert.All(envelopes, e => { Assert.Equal(ContextAssembler.PromptVersion, e.PromptVersion); Assert.Equal(64, e.ContextHash.Length); });
        Assert.True(File.Exists(Path.Combine(f.Root, ".spec-engine", "specs", "001", "runs", envelopes[0].ExecutionId, "envelope.json")));
    }

    [Fact] public void TornFinalJsonlLineIsIgnoredButInnerCorruptionFails()
    {
        var path = Path.Combine(Path.GetTempPath(), "spec-engine-lines-" + Guid.NewGuid().ToString("N") + ".jsonl");
        File.WriteAllText(path, "{\"path\":\"a\",\"hash\":\"1\"}\n{\"path\":");
        Assert.Single(Store.ReadLines<SourceRef>(path));
        File.WriteAllText(path, "{\"path\":\nx\n{\"path\":\"a\",\"hash\":\"1\"}\n");
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => Store.ReadLines<SourceRef>(path));
    }

    [Theory]
    [InlineData(0, false, "{\"status\":\"PropertyPassed\",\"summary\":\"ok\"}", ScriptOutcome.PropertyPassed)]
    [InlineData(0, false, null, ScriptOutcome.Inconclusive)]
    [InlineData(1, false, "{\"status\":\"PropertyPassed\",\"summary\":\"ok\"}", ScriptOutcome.Inconclusive)]
    [InlineData(1, false, "{\"status\":\"PropertyFailed\",\"summary\":\"bad\"}", ScriptOutcome.PropertyFailed)]
    [InlineData(125, false, null, ScriptOutcome.InfrastructureFailed)]
    [InlineData(0, true, "{\"status\":\"PropertyPassed\",\"summary\":\"ok\"}", ScriptOutcome.Inconclusive)]
    [InlineData(0, false, "not json", ScriptOutcome.Inconclusive)]
    public void ScriptExitCodeIsNecessaryButNotSufficient(int exit, bool timedOut, string? report, ScriptOutcome expected) =>
        Assert.Equal(expected, ScriptHost.Classify(exit, timedOut, report).Outcome);

    [Fact] public void ScriptDeclarationCapsCapabilitiesByProfileRoleAndSpec()
    {
        using var f = new Fixture(); var spec = f.Manifest.Specs[0];
        ScriptDeclaration D(ScriptProfile p, params ToolEffect[] c) => new("001", "EVO-1", "Investigar", "Propriedade falsificável", p, c);
        D(ScriptProfile.Diagnostic, ToolEffect.Read, ToolEffect.Compute).Validate(spec, Role.Reviewer);
        D(ScriptProfile.ToolComposition, ToolEffect.Write).Validate(spec, Role.Implementer);
        Assert.Throws<UnauthorizedAccessException>(() => D(ScriptProfile.Diagnostic, ToolEffect.Write).Validate(spec, Role.Implementer));
        Assert.Throws<UnauthorizedAccessException>(() => D(ScriptProfile.ToolComposition, ToolEffect.Write).Validate(spec, Role.Reviewer));
        Assert.Throws<UnauthorizedAccessException>(() => (D(ScriptProfile.Diagnostic, ToolEffect.Read) with { SpecId = "002" }).Validate(spec, Role.Implementer));
        Assert.Throws<InvalidDataException>(() => (D(ScriptProfile.Diagnostic, ToolEffect.Read) with { Property = " " }).Validate(spec, Role.Implementer));
        Assert.Throws<InvalidDataException>(() => D(ScriptProfile.Diagnostic).Validate(spec, Role.Implementer));
    }

    [Fact] public async Task BrokerEnforcesScriptCapabilitiesAndDiscoversTools()
    {
        using var f = new Fixture(); var m = f.Manifest; var store = new Store(f.Root);
        var broker = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "exec", maxCalls: 4);
        var diagnostic = new ScriptDeclaration("001", "EVO-1", "Investigar", "Propriedade", ScriptProfile.Diagnostic, [ToolEffect.Read]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.CallAsync("files.write", "{\"path\":\"src/a.cs\",\"content\":\"x\"}", default, diagnostic));
        Assert.False(File.Exists(Path.Combine(f.Root, "src", "a.cs")));
        Assert.Contains("files.read", await broker.CallAsync("tools.search", "{\"query\":\"read file\"}", default, diagnostic));
        await Assert.ThrowsAsync<InvalidDataException>(() => broker.CallAsync("decision.decide", "{}", default));
        await broker.CallAsync("files.write", "{\"path\":\"src/a.cs\",\"content\":\"x\"}", default);
        Assert.True(File.Exists(Path.Combine(f.Root, "src", "a.cs")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => broker.CallAsync("tools.search", "{\"query\":\"x\"}", default));
        Assert.Empty(store.Unconfirmed("001", f.Root));
        Assert.DoesNotContain(new ToolBroker(m, m.Specs[0], Role.Reviewer, store, "r").Catalog, d => d.Effect == ToolEffect.Write);
    }

    [Fact] public async Task CachingDecisionEngineKeysByModelAndSkipsFallback()
    {
        var inner = new CountingDecision(r => r.Question == "fail" ? new(null, [0, 0], true, "fallback", null, "x") : Answer(r.Options[0], 0.9, 0.1));
        var model = new ModelIdentity("m", "w", "q4", "llama.cpp", "t1");
        var dir = Path.Combine(Path.GetTempPath(), "spec-engine-cache-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var cache = new CachingDecisionEngine(inner, model, "cfg", dir);
        await cache.DecideAsync(new("s", "q", ["a", "b"]), default); await cache.DecideAsync(new("s", "q", ["a", "b"]), default);
        await cache.DecideAsync(new("s", "fail", ["a", "b"]), default); await cache.DecideAsync(new("s", "fail", ["a", "b"]), default);
        Assert.Equal(3, inner.Calls); Assert.Equal(1, cache.Hits);
        var reloaded = new CachingDecisionEngine(inner, model, "cfg", dir); await reloaded.DecideAsync(new("s", "q", ["a", "b"]), default);
        Assert.Equal(3, inner.Calls);
        await new CachingDecisionEngine(inner, model with { Quantization = "q8" }, "cfg", dir).DecideAsync(new("s", "q", ["a", "b"]), default);
        Assert.Equal(4, inner.Calls);
    }

    [Fact] public async Task DecisionBatchAbstainsPerQuestionAndValidatesShape()
    {
        var engine = new CountingDecision(r => r.Question == "bad" ? throw new InvalidDataException("saída inválida") : Answer(r.Options[1], 0.2, 0.8));
        var result = await engine.DecideAllAsync(new("estado", [new("q1", DecisionQuestionKind.Binary, "ok", ["no", "yes"]), new("q2", DecisionQuestionKind.Choice, "bad", ["a", "b", "c"])], [], "p1"), default);
        Assert.Equal("yes", result[0].Result.SelectedOption); Assert.True(result[1].Result.Abstained);
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.DecideAllAsync(new("e", [new("q", DecisionQuestionKind.Binary, "x", ["a", "b", "c"])], [], "p"), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => engine.DecideAllAsync(new("e", [new("q", DecisionQuestionKind.Choice, "x", ["a", "b"]), new("q", DecisionQuestionKind.Choice, "y", ["a", "b"])], [], "p"), default));
    }

    [Fact] public void EvaluationReportsMacroF1BrierLatencyAndRiskCoverage()
    {
        string[] o = ["a", "b"];
        var s = OfflineEvaluation.Summarize([
            new("1", "a", Answer("a", 1, 0), Options: o, LatencyMs: 10), new("2", "b", Answer("a", 0.6, 0.4), Options: o, LatencyMs: 20),
            new("3", "b", Answer("b", 0, 1), Options: o, LatencyMs: 30), new("4", "a", Answer(null, 0.5, 0.5), Options: o, LatencyMs: 40)]);
        Assert.Equal(0.75, s.Coverage); Assert.Equal(2.0 / 3, s.SelectiveAccuracy, 6);
        Assert.Equal((0.5 + 2.0 / 3) / 2, s.MacroF1, 6);
        Assert.Equal((0 + 0.72 + 0 + 0.5) / 4, s.Brier!.Value, 6);
        Assert.Equal(40, s.LatencyP95Ms); Assert.Equal(1, s.Confusion!["a"][OfflineEvaluation.Abstain]);
        Assert.Equal(0, s.RiskCoverage![0].Risk); Assert.Equal(1.0 / 3, s.RiskCoverage[^1].Risk, 6);
    }

    [Fact] public void SplitValidatorDetectsGroupAndNearDuplicateLeakage()
    {
        Assert.Empty(SplitValidator.Check([new("1", "a", Answer("a"), "spec-1", "dev", Input: "um"), new("2", "a", Answer("a"), "spec-2", "test", Input: "dois")]));
        Assert.NotEmpty(SplitValidator.Check([new("1", "a", Answer("a"), "spec-1", "dev"), new("2", "a", Answer("a"), "spec-1", "test")]));
        Assert.NotEmpty(SplitValidator.Check([new("1", "a", Answer("a"), "g1", "dev", Input: "Falha no teste 12"), new("2", "a", Answer("a"), "g2", "test", Input: "falha  no TESTE 13")]));
        Assert.NotEmpty(SplitValidator.Check([new("1", "a", Answer("a"))]));
    }

    [Fact] public void ImprovementRejectsProtectedKeysAndCaseRegressions()
    {
        EvaluationRow R(string id, string? got, string split = "test") => new(id, "a", Answer(got, 1), "g" + id, split);
        EvaluationRow[] baseline = [R("1", "a"), R("2", null), R("3", "b"), R("d", "a", "dev")];
        var better = ImprovementEvaluator.Compare(new("p1", "v2", ImprovementTarget.Prompt, "d", ["prompt.reviewer"]), new(), baseline, [R("1", "a"), R("2", null), R("3", "a"), R("d", "a", "dev")]);
        Assert.True(better.Promote, string.Join("; ", better.Reasons)); Assert.Equal(1, better.Fixes);
        var guarded = ImprovementEvaluator.Compare(new("p2", "v2", ImprovementTarget.Prompt, "d", ["quality.threshold"]), new(), baseline, baseline);
        Assert.False(guarded.Promote);
        var riskier = ImprovementEvaluator.Compare(new("p3", "v2", ImprovementTarget.LocalModel, "d", ["model"]), new(MaxCoverageDrop: 1), baseline, [R("1", "a"), R("2", "b"), R("3", "a"), R("d", "a", "dev")]);
        Assert.False(riskier.Promote); Assert.Equal(1, riskier.Regressions);
    }

    [Fact] public async Task InferenceSupervisorMeasuresAndEnforcesBudget()
    {
        var ok = await InferenceSupervisor.RunAsync("dotnet", ["--version"], InferenceSupervisor.DefaultBudgetBytes, 60, null, default);
        Assert.Equal(0, ok.ExitCode); Assert.False(ok.BudgetExceeded); Assert.True(ok.PeakCommittedBytes > 0);
        // pwsh keeps allocating well after it is assigned to the job, so the measurement does not race the process start.
        var tight = OperatingSystem.IsWindows()
            ? await InferenceSupervisor.RunAsync("pwsh", ["-NoProfile", "-Command", "$b=[byte[]]::new(300MB); [Array]::Fill($b,[byte]1); Start-Sleep 2"], 16 * 1024 * 1024, 60, null, default)
            : await InferenceSupervisor.RunAsync("dotnet", ["--info"], 16 * 1024 * 1024, 60, null, default);
        Assert.True(tight.BudgetExceeded); Assert.Equal(-1, tight.ExitCode);
        await Assert.ThrowsAsync<InvalidDataException>(() => InferenceSupervisor.RunAsync("dotnet", [], 1024, 60, null, default));
    }
}
