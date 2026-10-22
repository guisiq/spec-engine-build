using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public class AnalystAndCommitTests
{
    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";
    private static AgentResult Pass => new(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "test"));
    private static AgentResult Repair => Pass with { Verdict = Verdict.Repair, Summary = "Falta reparar", Findings = [new("F1", "C1", "Reparar", "teste")] };

    [Theory]
    [InlineData(1, 6)]
    [InlineData(2, 12)]
    public async Task FiveAnalysesPromoteOnFourthAndBlockOnSixthEvenWithUnlimitedAttempts(int analyzeEvery, int expectedAttempts)
    {
        using var f = new Fixture();
        var m = f.Manifest with { MaxAttempts = 0, CreditBudget = 100, AnalyzeEvery = analyzeEvery };
        var analyses = new List<ExecutionEnvelope>();
        var implementationContexts = new List<string>();
        var runner = new FakeRunner((r, _) =>
        {
            if (r.Role == Role.Analyst)
            {
                analyses.Add(r.Envelope!);
                Assert.Contains("runs.history", r.Context);
                Assert.Contains("writableRoots", r.Context);
                if (analyses.Count >= 4) Assert.Contains("PERFIL TUNADO", r.Context);
                return Task.FromResult(Pass with { Summary = $"Orientação {analyses.Count}" });
            }
            implementationContexts.Add(r.Context);
            return Task.FromResult(Repair);
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default);
        Assert.Equal(Phase.Blocked, state.Phase);
        Assert.Equal(expectedAttempts, state.Attempts);
        Assert.Equal(5, state.AnalystRuns);
        Assert.Equal(analyzeEvery * 5, state.LastAnalyzedAttempt);
        Assert.Contains("Limite de análises", state.Message);
        Assert.Equal(["analyst-standard", "analyst-standard", "analyst-standard", "analyst-tuned", "analyst-tuned"], analyses.Select(e => e.Profile));
        Assert.Equal([1, 2, 3, 4, 5], analyses.Select(e => e.AnalysisNumber!.Value));
        Assert.Single(analyses.Select(e => e.Model).Distinct());
        Assert.Contains(Json.Encode("Orientação 5"), implementationContexts[^1]);
        var resumed = new FakeRunner((_, _) => throw new Xunit.Sdk.XunitException("Não deve chamar agente ao retomar com orçamento de análises esgotado."));
        var again = await new Engine(resumed, new FakeVerifier()).RunAsync(m, "001", "V1", default);
        Assert.Equal(5, again.AnalystRuns);
        Assert.Equal(expectedAttempts, again.Attempts);
    }

    [Fact]
    public async Task PersistedAnalystCountContinuesAcrossNewEngineInvocation()
    {
        using var f = new Fixture();
        var store = new Store(f.Root);
        store.Write("001", "state.json", new RunState("001", Phase.Blocked, 3, null, null, [], "Interrompido", DateTimeOffset.UtcNow, 3, 2));
        var analyses = new List<ExecutionEnvelope>();
        var runner = new FakeRunner((r, _) =>
        {
            if (r.Role == Role.Analyst) analyses.Add(r.Envelope!);
            return Task.FromResult(r.Role == Role.Analyst ? Pass : Repair);
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(
            f.Manifest with { MaxAttempts = 0, CreditBudget = 100, AnalyzeEvery = 1 }, "001", "V1", default);
        Assert.Equal([4, 5], analyses.Select(e => e.AnalysisNumber!.Value));
        Assert.All(analyses, e => Assert.Equal("analyst-tuned", e.Profile));
        Assert.Equal(5, state.AnalystRuns);
        Assert.Equal(Phase.Blocked, state.Phase);
    }

    [Fact]
    public async Task AnalystCanStopOnOperationalImpedimentWithoutInvokingArchitect()
    {
        using var f = new Fixture();
        var roles = new List<Role>();
        var runner = new FakeRunner((r, _) =>
        {
            roles.Add(r.Role);
            return Task.FromResult(r.Role == Role.Analyst ? Pass with { Verdict = Verdict.Blocked, Summary = "Arquivo exigido fora das raízes autorizadas." } : Repair);
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(
            f.Manifest with { MaxAttempts = 0, CreditBudget = 100, AnalyzeEvery = 1 }, "001", "V1", default);
        Assert.Equal([Role.Implementer, Role.Analyst], roles);
        Assert.Equal(Phase.Blocked, state.Phase);
        Assert.Equal(1, state.AnalystRuns);
        Assert.Contains("raízes autorizadas", state.Message);
    }

    [Fact]
    public async Task AnalystFindingsAndAdviceReachRepairer()
    {
        using var f = new Fixture();
        var runner = new FakeRunner((r, _) =>
        {
            if (r.Role == Role.Implementer) return Task.FromResult(Repair);
            if (r.Role == Role.Analyst) return Task.FromResult(Pass with
            {
                Summary = "Inspecionar o caminho correto.",
                Findings = [new("analysis-case", "C1", "Cobrir caso novo", "exec anterior")],
                Progress = new("Causa isolada", "Escrever src/novo.cs")
            });
            if (r.Role == Role.Repairer)
            {
                Assert.Contains("analysis-case", r.Context);
                Assert.Contains("Inspecionar o caminho correto.", r.Context);
                Assert.Contains("Escrever src/novo.cs", r.Context);
            }
            return Task.FromResult(Pass);
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest with { AnalyzeEvery = 1 }, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(1, state.AnalystRuns);
    }

    [Fact]
    public async Task ExecutionToolsAreScopedPaginatedAndRedacted()
    {
        using var f = new Fixture();
        var m = f.Manifest;
        var store = new Store(f.Root);
        var env = new ExecutionEnvelope("old", Role.Repairer, "001", "V1", 2, ["C1"], "base", "manifest", "prompt", "policy", "result",
            [], "context", new(60, 10, 10000), [], DateTimeOffset.UtcNow);
        store.Artifact("001", "old", "envelope", Json.Encode(env));
        store.Artifact("001", "old", "result", Json.Encode(Repair with { Summary = "password=private-value" }));
        store.Artifact("002", "foreign", "envelope", Json.Encode(env with { ExecutionId = "foreign", SpecId = "002" }));
        store.Event("old", "ToolIntent", new { callId = "call", name = "files.write", target = "docs.md" }, "001");
        store.Event("old", "ToolFailed", new { callId = "call", name = "files.write", error = "Fora das raízes; password=private-value", elapsedMs = 50 }, "001");
        store.Event("foreign", "ToolFailed", new { error = "Outra spec" }, "002");
        var broker = new ToolBroker(m, m.Specs[0], Role.Analyst, store, "current");
        using var history = JsonDocument.Parse(await broker.CallAsync("runs.history", "{\"limit\":1}", default));
        Assert.Equal(1, history.RootElement.GetProperty("total").GetInt32());
        Assert.Single(history.RootElement.GetProperty("invocations").EnumerateArray());
        Assert.DoesNotContain("Outra spec", history.RootElement.ToString());
        Assert.DoesNotContain("private-value", history.RootElement.ToString());
        using var detail = JsonDocument.Parse(await broker.CallAsync("runs.inspect", "{\"executionId\":\"old\"}", default));
        Assert.DoesNotContain("private-value", detail.RootElement.ToString());
        Assert.Contains("[REDACTED]", detail.RootElement.ToString());
        Assert.Contains("docs.md", detail.RootElement.ToString());
        Assert.Equal(50, detail.RootElement.GetProperty("tools").GetProperty("elapsedMs").GetInt64());
        await Assert.ThrowsAsync<InvalidDataException>(() => broker.CallAsync("runs.inspect", "{\"executionId\":\"foreign\"}", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => broker.CallAsync("runs.history", "{\"limit\":21}", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => broker.CallAsync("runs.inspect", "{\"executionId\":\"../002\"}", default));
        var implementer = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl");
        Assert.DoesNotContain(implementer.Catalog, d => d.Name.StartsWith("runs."));
        await Assert.ThrowsAsync<InvalidDataException>(() => implementer.CallAsync("runs.history", "{}", default));
        var description = await broker.CallAsync("orchestrator.describe", "{}", default);
        Assert.Contains("protectedFiles", description);
        Assert.Contains("analystTunedAfter", description);
    }

    [Fact]
    public async Task CommitOccursOnlyAfterReviewAndBothGatesAndPreservesUnrelatedStaging()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        File.WriteAllText(Path.Combine(f.Root, "unrelated.txt"), "trabalho alheio");
        await GitAsync(f.Root, "add", "--", "unrelated.txt");
        var staged = await GitAsync(f.Root, "diff", "--cached", "--binary");
        var head = await GitAsync(f.Root, "rev-parse", "HEAD");
        var verified = 0;
        var runner = new FakeRunner(async (r, tools) =>
        {
            Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
            if (r.Role == Role.Implementer)
                await tools.CallAsync("files.write", "{\"path\":\"src/new.cs\",\"content\":\"changed\"}", default);
            else Assert.Equal(1, verified);
            return Pass;
        });
        var verifier = new CountingVerifier(() => { verified++; return 0; });
        var state = await new Engine(runner, verifier).RunAsync(f.Manifest with { AutoCommit = true }, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        Assert.Equal(2, verified);
        Assert.Equal(staged, await GitAsync(f.Root, "diff", "--cached", "--binary"));
        Assert.Equal("src/new.cs", (await GitAsync(f.Root, "show", "--format=", "--name-only", "HEAD")).Trim());
        Assert.Contains("Co-authored-by: Copilot", await GitAsync(f.Root, "log", "-1", "--format=%B"));
        Assert.NotEqual(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.Single(new Store(f.Root).Read<CommitReceipt[]>("001", CompletionCommit.ReceiptsFile)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExactDocumentationPathsCanBeWrittenAndCommittedAfterGates(bool global)
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var files = new[] { "03-cli-e-persistencia.md", "SPEC-KIT.md" };
        foreach (var file in files) File.WriteAllText(Path.Combine(f.Root, file), "original");
        await GitAsync(f.Root, ["add", "--", .. files]);
        await GitAsync(f.Root, "commit", "-m", "Documentation baseline");
        var spec = f.Manifest.Specs[0] with { WritableRoots = global ? null : files };
        var m = f.Manifest with { AutoCommit = true, Specs = [spec], WritableRoots = global ? ["src", .. files] : ["src"] };
        var runner = new FakeRunner(async (r, tools) =>
        {
            if (r.Role == Role.Implementer)
                foreach (var file in files)
                    await tools.CallAsync("files.write", Json.Encode(new { path = file, content = "updated" }), default);
            return Pass;
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(m, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase);
        var receipt = Assert.Single(new Store(f.Root).Read<CommitReceipt[]>("001", CompletionCommit.ReceiptsFile)!);
        Assert.Equal(files.Order(StringComparer.Ordinal), receipt.Paths.Order(StringComparer.Ordinal));
        foreach (var file in files)
            Assert.Equal("updated", await GitAsync(f.Root, "show", "HEAD:" + file));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task DisabledCommitOrFailingGatesNeverCommit(bool enabled, bool fail)
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var head = await GitAsync(f.Root, "rev-parse", "HEAD");
        var runner = new FakeRunner(async (r, tools) =>
        {
            if (r.Role is Role.Implementer or Role.Repairer)
                await tools.CallAsync("files.write", "{\"path\":\"src/new.cs\",\"content\":\"changed\"}", default);
            return Pass;
        });
        var state = await new Engine(runner, new FakeVerifier(fail)).RunAsync(
            f.Manifest with { AutoCommit = enabled, MaxAttempts = 1, MaxAnalystRuns = 0 }, "001", "V1", default);
        Assert.Equal(fail ? Phase.Blocked : Phase.Done, state.Phase);
        Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.Empty(new Store(f.Root).Read<CommitReceipt[]>("001", CompletionCommit.ReceiptsFile) ?? []);
    }

    [Fact]
    public async Task DirtyFileIsNotAdoptedIntoAutomaticCommit()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        File.WriteAllText(Path.Combine(f.Root, "src", "base.cs"), "preexisting changes");
        var head = await GitAsync(f.Root, "rev-parse", "HEAD");
        var runner = new FakeRunner(async (r, tools) =>
        {
            if (r.Role == Role.Implementer)
                await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"integrated change\"}", default);
            return Pass;
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest with { AutoCommit = true }, "001", "V1", default);
        Assert.Equal(Phase.Blocked, state.Phase);
        Assert.Contains("já continha alterações", state.Message);
        Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.False(File.Exists(Path.Combine(new Store(f.Root).SpecDir("001"), "done.json")));
    }

    [Fact]
    public async Task FailingIndependentReviewNeverCommits()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var head = await GitAsync(f.Root, "rev-parse", "HEAD");
        var runner = new FakeRunner(async (r, tools) =>
        {
            if (r.Role == Role.Implementer)
                await tools.CallAsync("files.write", "{\"path\":\"src/new.cs\",\"content\":\"owned\"}", default);
            return r.Role == Role.Reviewer ? Repair : Pass;
        });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(
            f.Manifest with { AutoCommit = true, MaxAttempts = 1, MaxAnalystRuns = 0 }, "001", "V1", default);
        Assert.Equal(Phase.Blocked, state.Phase);
        Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task WriteIntentCanBeRetriedIfInterruptedBeforeAtomicWrite()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = f.Manifest with { AutoCommit = true };
        var store = new Store(f.Root);
        await CompletionCommit.RecordWriteAsync(m, m.Specs[0], store, "src/base.cs", "owned", "interrupted", default);
        Assert.Equal("base", File.ReadAllText(Path.Combine(f.Root, "src", "base.cs")));
        await new ToolBroker(m, m.Specs[0], Role.Repairer, store, "resume")
            .CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
        Assert.Single(await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default));
    }

    [Fact]
    public void AnalystAndCommitSettingsAreOperationalAndDoNotInvalidateCompletionProofs()
    {
        using var f = new Fixture();
        var m = f.Manifest;
        Assert.Equal(Engine.ContractHash(m, m.Specs[0]),
            Engine.ContractHash(m with { MaxAttempts = 0, MaxAnalystRuns = 7, AnalystTunedAfter = 2, AutoCommit = true }, m.Specs[0]));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { AnalystTunedAfter = -1 }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { MaxAnalystRuns = 11 }));
    }

    [Fact]
    public async Task ConcurrentFileOrIndexChangeBlocksWithoutDiscardingIt()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = f.Manifest with { AutoCommit = true };
        var store = new Store(f.Root);
        var tools = new ToolBroker(m, m.Specs[0], Role.Repairer, store, "repair");
        await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
        File.WriteAllText(Path.Combine(f.Root, "src", "base.cs"), "external");
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"overwrite\"}", default));
        Assert.Equal("external", File.ReadAllText(Path.Combine(f.Root, "src", "base.cs")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default));
        File.WriteAllText(Path.Combine(f.Root, "src", "base.cs"), "owned");
        await GitAsync(f.Root, "add", "--", "src/base.cs");
        await Assert.ThrowsAsync<InvalidOperationException>(() => CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default));
        Assert.Contains("src/base.cs", await GitAsync(f.Root, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task InterruptedCommitIsReconciledWithoutDuplicatingIt()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = f.Manifest with { AutoCommit = true };
        var store = new Store(f.Root);
        await new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl").CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
        var pending = store.Read<OwnedWrite[]>("001", CompletionCommit.WritesFile)!;
        var committed = await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default);
        store.Write("001", CompletionCommit.WritesFile, pending);
        store.Write("001", CompletionCommit.ReceiptsFile, Array.Empty<CommitReceipt>());
        var recovered = await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default);
        Assert.Equal(Assert.Single(committed).Commit, Assert.Single(recovered).Commit);
        Assert.Equal("2", (await GitAsync(f.Root, "rev-list", "--count", "HEAD")).Trim());
    }

    [Fact]
    public async Task RepairCanWriteAgainAfterCommitRecovery()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = f.Manifest with { AutoCommit = true };
        var store = new Store(f.Root);
        var tools = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl");
        await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"first\"}", default);
        var pending = store.Read<OwnedWrite[]>("001", CompletionCommit.WritesFile)!;
        await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default);
        store.Write("001", CompletionCommit.WritesFile, pending);
        store.Write("001", CompletionCommit.ReceiptsFile, Array.Empty<CommitReceipt>());
        await new ToolBroker(m, m.Specs[0], Role.Repairer, store, "resume")
            .CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"second\"}", default);
        Assert.Equal(2, (await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default)).Length);
        Assert.Equal("3", await GitAsync(f.Root, "rev-list", "--count", "HEAD"));
        Assert.Equal("second", File.ReadAllText(Path.Combine(f.Root, "src", "base.cs")));
    }

    [Fact]
    public async Task NestedRepositoryCommitsPropagateParentGitlink()
    {
        using var f = new Fixture();
        using var source = new Fixture();
        await InitAsync(f.Root);
        await InitAsync(source.Root);
        var product = Path.Combine(f.Root, "product");
        await GitAsync(f.Root, "-c", "protocol.file.allow=always", "submodule", "add", source.Root, "product");
        await GitAsync(f.Root, "commit", "-am", "Add product");
        await ConfigureAsync(product);
        var m = f.Manifest with { AutoCommit = true, WritableRoots = ["src", "product"] };
        var store = new Store(f.Root);
        var tools = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl");
        await tools.CallAsync("files.write", "{\"path\":\"product/src/base.cs\",\"content\":\"product owned\"}", default);
        await tools.CallAsync("files.write", "{\"path\":\"src/root.cs\",\"content\":\"root owned\"}", default);
        var commits = await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default);
        Assert.Equal(2, commits.Length);
        Assert.Empty((await GitAsync(f.Root, "diff", "--cached", "--name-only")).Trim());
        Assert.DoesNotContain("product", await GitAsync(f.Root, "diff", "--name-only"));
        Assert.Equal("src/base.cs", (await GitAsync(product, "show", "--format=", "--name-only", "HEAD")).Trim());
        var parentLog = await GitAsync(f.Root, "log", "--format=", "--name-only", "-3");
        Assert.Contains("product", parentLog);
        Assert.Contains("src/root.cs", parentLog);
    }

    private sealed class CountingVerifier(Func<int> exit) : IVerifier
    {
        public Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct) =>
            Task.FromResult(new[] { new CommandResult("check", exit(), false, "gate", 1) });
    }

    private static async Task InitAsync(string root)
    {
        File.WriteAllText(Path.Combine(root, "src", "base.cs"), "base");
        await GitAsync(root, "init");
        await ConfigureAsync(root);
        await GitAsync(root, "add", "--", "src/base.cs", "authority.md", "spec.md");
        await GitAsync(root, "commit", "-m", "Base");
    }
    private static async Task ConfigureAsync(string root)
    {
        await GitAsync(root, "config", "user.name", "SpecEngine Tests");
        await GitAsync(root, "config", "user.email", "spec-engine@example.invalid");
        await GitAsync(root, "config", "commit.gpgSign", "false");
        await GitAsync(root, "config", "core.autocrlf", "false");
    }
    private static async Task<string> GitAsync(string root, params string[] arguments)
    {
        var result = await Processes.RunAsync(new("git", "git", ["--no-pager", .. arguments], 120), root, default);
        Assert.True(result.ExitCode == 0 && !result.TimedOut, result.Output);
        return result.Output.TrimEnd('\r', '\n');
    }
}
