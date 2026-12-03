using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public class CommitTests
{
    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";
    private static AgentResult Pass => new(Verdict.Pass, "ok", ["C1"], [], Handoff, Usage: new(1, "test"));
    private static AgentResult Repair => Pass with { Verdict = Verdict.Repair, Summary = "Falta reparar", Findings = [new("F1", "C1", "Reparar", "teste")] };

    private static Manifest Applied(Manifest manifest, int? maxVisits = null)
    {
        var applied = DefaultGraph.Apply(manifest);
        Engine.Validate(applied);
        return maxVisits is { } visits ? applied with { Graphs = [applied.Graphs![0] with { MaxVisits = visits }] } : applied;
    }

    private static Task<GraphExecutionResult?> RunAsync(Manifest manifest, IAgentRunner runner, IVerifier? verifier = null, IAddendumRunner? addenda = null) =>
        GraphSequence.RunAsync(manifest, manifest.Specs[0], new GraphExecutor(runner, verifier ?? new FakeVerifier()), default, addenda);

    [Fact]
    public async Task ExecutionToolsAreScopedPaginatedAndRedacted()
    {
        using var f = new Fixture();
        var m = Applied(f.Manifest);
        var store = new Store(f.Root);
        store.Event("old", "NodeEntered", new { node = "implement" }, "001");
        store.Event("old", "AgentInvoked", new { node = "implement", role = "Implementer", model = "m", agentId = "old-agent" }, "001");
        store.Artifact("001", "old-agent", "result", Json.Encode(Repair with { Summary = "password=private-value" }));
        store.Event("old", "ToolIntent", new { callId = "call", name = "files.write", target = "docs.md" }, "001");
        store.Event("old", "ToolFailed", new { callId = "call", name = "files.write", error = "Fora das raízes; password=private-value", elapsedMs = 50 }, "001");
        store.Event("foreign", "NodeEntered", new { node = "implement" }, "002");
        store.Event("foreign", "ToolFailed", new { error = "Outra spec" }, "002");
        var broker = new ToolBroker(m, m.Specs[0], Role.Analyst, store, "current");
        using var history = JsonDocument.Parse(await broker.CallAsync("runs.history", "{\"limit\":1}", default));
        Assert.Equal(1, history.RootElement.GetProperty("total").GetInt32());
        Assert.Single(history.RootElement.GetProperty("runs").EnumerateArray());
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
        Assert.Contains(DefaultGraph.Id, description);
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
        var result = await RunAsync(Applied(f.Manifest with { AutoCommit = true }), runner, verifier);
        Assert.Equal("done", result!.TerminalNode);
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
        var m = Applied(f.Manifest with { AutoCommit = true, Specs = [spec], WritableRoots = global ? ["src", .. files] : ["src"] });
        var runner = new FakeRunner(async (r, tools) =>
        {
            if (r.Role == Role.Implementer)
                foreach (var file in files)
                    await tools.CallAsync("files.write", Json.Encode(new { path = file, content = "updated" }), default);
            return Pass;
        });
        Assert.Equal("done", (await RunAsync(m, runner))!.TerminalNode);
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
        var m = Applied(f.Manifest with { AutoCommit = enabled }, maxVisits: 2);
        if (fail) await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner, new FakeVerifier(true)));
        else Assert.Equal("done", (await RunAsync(m, runner))!.TerminalNode);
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
        var m = Applied(f.Manifest with { AutoCommit = true });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner));
        Assert.Contains("src", error.Message);
        Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.False(GraphSequence.IsDone(m, m.Specs[0]));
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
        var m = Applied(f.Manifest with { AutoCommit = true }, maxVisits: 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner));
        Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.False(GraphSequence.IsDone(m, m.Specs[0]));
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
    public async Task AutoCommitIsOperationalAndDoesNotInvalidateCompletionProofs()
    {
        using var f = new Fixture();
        var m = Applied(f.Manifest);
        Assert.Equal("done", (await RunAsync(m, new FakeRunner((_, _) => Task.FromResult(Pass))))!.TerminalNode);
        Assert.Equal(Engine.ContractHash(m, m.Specs[0]), Engine.ContractHash(m with { AutoCommit = true }, m.Specs[0]));
        Assert.True(GraphSequence.IsDone(m with { AutoCommit = true }, m.Specs[0]));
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
    public async Task WarnCommitsCurrentRecordedFileAndJournalsAcceptedDrift()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = f.Manifest with { AutoCommit = true, Execution = new() { ExternalEdits = ExternalEditPolicy.Warn } };
        var store = new Store(f.Root);
        await new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl")
            .CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
        File.WriteAllText(Path.Combine(f.Root, "src", "base.cs"), "script change");
        File.WriteAllText(Path.Combine(f.Root, "src", "unregistered.cs"), "not owned");

        Assert.Single(await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default));
        Assert.Equal("script change", await GitAsync(f.Root, "show", "HEAD:src/base.cs"));
        Assert.Equal("src/base.cs", (await GitAsync(f.Root, "show", "--format=", "--name-only", "HEAD")).Trim());
        var accepted = Assert.Single(store.Journal(), e => e.Kind == "ExternalEditAccepted");
        Assert.Equal("commit-output", accepted.Data.GetProperty("kind").GetString());
        Assert.Equal(Identity.Text("owned"), accepted.Data.GetProperty("previous").GetString());
        Assert.Equal(Identity.Text("script change"), accepted.Data.GetProperty("current").GetString());
        Assert.Empty(store.Read<OwnedWrite[]>("001", CompletionCommit.WritesFile)!);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("staged")]
    public async Task WarnDoesNotBypassOtherCommitGuards(string scenario)
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var full = Path.Combine(f.Root, "src", "base.cs");
        var m = f.Manifest with { AutoCommit = true, Execution = new() { ExternalEdits = ExternalEditPolicy.Warn } };
        var store = new Store(f.Root);
        await new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl")
            .CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
        File.WriteAllText(full, "script change");
        if (scenario == "missing") File.Delete(full);
        if (scenario == "staged") await GitAsync(f.Root, "add", "--", "src/base.cs");
        var head = await GitAsync(f.Root, "rev-parse", "HEAD");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default));
        Assert.Contains(scenario == "missing" ? "divergiu" : "Índice", error.Message);
        Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
        if (scenario != "missing") Assert.Equal("script change", File.ReadAllText(full));
        if (scenario == "staged") Assert.Contains("src/base.cs", await GitAsync(f.Root, "diff", "--cached", "--name-only"));
    }

    [Theory]
    [InlineData(ExternalEditPolicy.Block)]
    [InlineData(ExternalEditPolicy.Warn)]
    public async Task PreexistingScriptChangesAreCommittedOnlyUnderWarn(ExternalEditPolicy policy)
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var full = Path.Combine(f.Root, "src", "base.cs");
        File.WriteAllText(full, "script before engine");
        var m = f.Manifest with { AutoCommit = true, Execution = new() { ExternalEdits = policy } };
        var store = new Store(f.Root);
        var tools = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl");
        await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
        File.WriteAllText(full, "script between writes");
        var head = await GitAsync(f.Root, "rev-parse", "HEAD");

        if (policy == ExternalEditPolicy.Block)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned again\"}", default));
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default));
            Assert.Contains("divergiu", error.Message);
            File.WriteAllText(full, "owned");
            error = await Assert.ThrowsAsync<InvalidOperationException>(() => CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default));
            Assert.Contains("antes da primeira escrita", error.Message);
            Assert.Equal(head, await GitAsync(f.Root, "rev-parse", "HEAD"));
            return;
        }

        await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned again\"}", default);
        Assert.Single(await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default));
        Assert.Equal("owned again", await GitAsync(f.Root, "show", "HEAD:src/base.cs"));
        var kinds = store.Journal().Where(e => e.Kind == "ExternalEditAccepted").Select(e => e.Data.GetProperty("kind").GetString()).ToArray();
        Assert.Contains("write-base", kinds);
        Assert.Contains("commit-preexisting", kinds);
    }

    [Fact]
    public async Task ResumedGateStillRequiresSuccessAfterTheLatestWriter()
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = Applied(f.Manifest with { AutoCommit = true });
        var calls = 0;
        var gates = 0;
        var runner = new FakeRunner(async (r, tools) =>
        {
            calls++;
            if (r.Role == Role.Implementer)
                await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
            return Pass;
        });
        var verifier = new CountingVerifier(() => ++gates == 1 ? throw new IOException("interrupted gate") : 0);
        await Assert.ThrowsAsync<IOException>(() => RunAsync(m, runner, verifier));

        var resumed = await RunAsync(m, runner, verifier);
        Assert.Equal("done", resumed!.TerminalNode);
        Assert.Single(resumed.PriorNodeResults!);
        Assert.Equal(2, calls);
        Assert.True(GraphSequence.IsDone(m, m.Specs[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitRetryPreservesGateEvidenceWithoutRepeatingAgents(bool legacyCheckpoint)
    {
        using var f = new Fixture();
        await InitAsync(f.Root);
        var m = Applied(f.Manifest with { AutoCommit = true });
        var calls = 0;
        var gates = 0;
        var full = Path.Combine(f.Root, "src", "base.cs");
        var runner = new FakeRunner(async (r, tools) =>
        {
            calls++;
            if (r.Role == Role.Implementer)
                await tools.CallAsync("files.write", "{\"path\":\"src/base.cs\",\"content\":\"owned\"}", default);
            return Pass;
        });
        var verifier = new CountingVerifier(() =>
        {
            gates++;
            if (gates == 2) File.WriteAllText(full, "external change");
            return 0;
        });
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner, verifier));
            Assert.Contains("divergiu", error.Message);
            var checkpoint = Assert.Single(Directory.GetFiles(new Store(f.Root).Root, "resume.json", SearchOption.AllDirectories));
            if (legacyCheckpoint)
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(checkpoint))!.AsObject();
                json.Remove("results");
                Store.Atomic(checkpoint, json.ToJsonString());
            }
        }
        File.WriteAllText(full, "owned");

        var resumed = await RunAsync(m, runner, verifier);
        Assert.Equal("done", resumed!.TerminalNode);
        Assert.Equal(2, resumed.PriorNodeResults!.Count(r => r.Commands is { Length: > 0 }));
        Assert.DoesNotContain(resumed.NodeResults, r => r.Commands is { Length: > 0 });
        Assert.Equal(2, calls);
        Assert.Equal(2, gates);
        Assert.True(GraphSequence.IsDone(m, m.Specs[0]));
        Assert.Single(Directory.GetFiles(new Store(f.Root).Root, "resume.json", SearchOption.AllDirectories));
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

    [Fact]
    public async Task ExternalSubmoduleAutoCommitUsesBothRepositoriesAndPreservesStaging()
    {
        using var f = new Fixture(); using var source = new Fixture();
        var (m, product) = await ExternalSubmoduleAsync(f, source);
        File.WriteAllText(Path.Combine(f.Root, "unrelated.txt"), "trabalho alheio");
        await GitAsync(f.Root, "add", "--", "unrelated.txt");
        var staged = await GitAsync(f.Root, "diff", "--cached", "--binary");
        var productHead = await GitAsync(product, "rev-parse", "HEAD");
        var checks = 0;
        var runner = new FakeRunner(async (request, tools) =>
        {
            Assert.Equal(productHead, await GitAsync(product, "rev-parse", "HEAD"));
            if (request.Role == Role.Implementer)
            {
                await tools.CallAsync("files.write", """{"path":"src/new.cs","content":"workspace"}""", default);
                await tools.CallAsync("files.write", """{"path":"@EvoCore/src/base.cs","content":"external"}""", default);
            }
            else Assert.Equal(1, checks);
            return Pass;
        });
        var result = await RunAsync(m, runner, new CountingVerifier(() => { checks++; return 0; }));
        Assert.Equal("done", result!.TerminalNode);
        Assert.Equal(2, checks);
        Assert.Equal("external", await GitAsync(product, "show", "HEAD:src/base.cs"));
        Assert.Equal(await GitAsync(product, "rev-parse", "HEAD"), await GitAsync(f.Root, "rev-parse", "HEAD:product"));
        Assert.Equal(staged, await GitAsync(f.Root, "diff", "--cached", "--binary"));
        var receipts = new Store(m.Workspace).Read<CommitReceipt[]>("001", CompletionCommit.ReceiptsFile)!;
        Assert.Equal(2, receipts.Length);
        Assert.Contains(receipts, receipt => receipt.Paths.Contains("@EvoCore/src/base.cs"));
        Assert.True(GraphSequence.IsDone(m, m.Specs[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalSubmoduleWithPreexistingGitlinkChangeIsNotAdopted(bool staged)
    {
        using var f = new Fixture(); using var source = new Fixture();
        var (m, product) = await ExternalSubmoduleAsync(f, source);
        File.WriteAllText(Path.Combine(product, "src", "base.cs"), "human");
        await GitAsync(product, "add", "--", "src/base.cs");
        await GitAsync(product, "commit", "-m", "Human change");
        if (staged) await GitAsync(f.Root, "add", "--", "product");
        var parentHead = await GitAsync(f.Root, "rev-parse", "HEAD");
        var childHead = await GitAsync(product, "rev-parse", "HEAD");
        var tools = new ToolBroker(m, m.Specs[0], Role.Implementer, new Store(m.Workspace), "impl");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            tools.CallAsync("files.write", """{"path":"@EvoCore/src/base.cs","content":"engine"}""", default));
        Assert.Contains("Gitlink", error.Message);
        Assert.Equal("human", File.ReadAllText(Path.Combine(product, "src", "base.cs")));
        Assert.Equal(parentHead, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.Equal(childHead, await GitAsync(product, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task ExternalSubmoduleCommitRecoveryPropagatesGitlinkOnce()
    {
        using var f = new Fixture(); using var source = new Fixture();
        var (m, product) = await ExternalSubmoduleAsync(f, source);
        var store = new Store(m.Workspace);
        var tools = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl");
        await tools.CallAsync("files.write", """{"path":"@EvoCore/src/base.cs","content":"engine"}""", default);
        var pending = Assert.Single(store.Read<OwnedWrite[]>("001", CompletionCommit.WritesFile)!);
        var marker = "SpecEngine-Change: 001/" + Identity.Text(pending.Path + ":" + pending.Hash);
        await GitAsync(product, "add", "--", "src/base.cs");
        await GitAsync(product, "commit", "-m", $"SpecEngine: 001\n\n{marker}\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>");
        var childHead = await GitAsync(product, "rev-parse", "HEAD");
        var receipts = await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume", default);
        Assert.Equal(childHead, Assert.Single(receipts).Commit);
        Assert.Equal(childHead, await GitAsync(f.Root, "rev-parse", "HEAD:product"));
        var parentHead = await GitAsync(f.Root, "rev-parse", "HEAD");
        await CompletionCommit.ApplyAsync(m, m.Specs[0], store, "resume-again", default);
        Assert.Equal(parentHead, await GitAsync(f.Root, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task ExternalHeadChangedAfterWriteBlocksAutomaticCommit()
    {
        using var f = new Fixture(); using var source = new Fixture();
        var (m, product) = await ExternalSubmoduleAsync(f, source);
        var store = new Store(m.Workspace);
        var tools = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "impl");
        await tools.CallAsync("files.write", """{"path":"@EvoCore/src/base.cs","content":"engine"}""", default);
        File.WriteAllText(Path.Combine(product, "authority.md"), "human");
        await GitAsync(product, "commit", "--only", "-m", "Human change", "--", "authority.md");
        var parentHead = await GitAsync(f.Root, "rev-parse", "HEAD");
        var childHead = await GitAsync(product, "rev-parse", "HEAD");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CompletionCommit.ApplyAsync(m, m.Specs[0], store, "run", default));
        Assert.Contains("HEAD", error.Message);
        Assert.Equal(parentHead, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.Equal(childHead, await GitAsync(product, "rev-parse", "HEAD"));
        Assert.Equal("engine", File.ReadAllText(Path.Combine(product, "src", "base.cs")));
    }

    [Fact]
    public async Task FailedGateDoesNotCommitExternalSubmodule()
    {
        using var f = new Fixture(); using var source = new Fixture();
        var (configured, product) = await ExternalSubmoduleAsync(f, source);
        var m = configured with { Graphs = [configured.Graphs![0] with { MaxVisits = 2 }] };
        var parentHead = await GitAsync(f.Root, "rev-parse", "HEAD");
        var childHead = await GitAsync(product, "rev-parse", "HEAD");
        var runner = new FakeRunner(async (request, tools) =>
        {
            if (request.Role == Role.Implementer)
                await tools.CallAsync("files.write", """{"path":"@EvoCore/src/base.cs","content":"engine"}""", default);
            return Pass;
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(m, runner, new FakeVerifier(true)));
        Assert.Equal(parentHead, await GitAsync(f.Root, "rev-parse", "HEAD"));
        Assert.Equal(childHead, await GitAsync(product, "rev-parse", "HEAD"));
    }

    private static async Task<(Manifest Manifest, string Product)> ExternalSubmoduleAsync(Fixture f, Fixture source)
    {
        await InitAsync(f.Root); await InitAsync(source.Root);
        var product = Path.Combine(f.Root, "product");
        await GitAsync(f.Root, "-c", "protocol.file.allow=always", "submodule", "add", source.Root, "product");
        await ConfigureAsync(product);
        var workspace = Path.Combine(f.Root, "research", "project");
        Directory.CreateDirectory(workspace);
        File.WriteAllText(Path.Combine(workspace, "authority.md"), "Contract");
        File.WriteAllText(Path.Combine(workspace, "spec.md"), "Criterion");
        await GitAsync(f.Root, "add", "--", "product", "research/project");
        await GitAsync(f.Root, "commit", "-m", "Add workspace and product");
        var manifest = Applied(f.Manifest with { Workspace = workspace, AutoCommit = true, ExternalRoots = [new("EvoCore", "../../product", true)] });
        return (manifest, product);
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
