using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class Fixture : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "spec-engine-test-" + Guid.NewGuid().ToString("N"));
    public Fixture() { Directory.CreateDirectory(Root); File.WriteAllText(Path.Combine(Root, "authority.md"), "Contract"); File.WriteAllText(Path.Combine(Root, "spec.md"), "Criterion"); Directory.CreateDirectory(Path.Combine(Root, "src")); }
    public Manifest Manifest => new(Root, ["authority.md"], [new("001", "V1", [], ["spec.md"], [new("C1", "Works", ["check"])])], [new("check", "dotnet", ["--version"])], ["src"]);
    public void Dispose() { /* Retain failure artifacts in OS temp for diagnosis; no recursive cleanup of caller paths. */ }
}
public sealed class FakeRunner(Func<AgentRequest, ToolBroker, Task<AgentResult>> action) : IAgentRunner
{ public Task<AgentResult> RunAsync(AgentRequest r, ToolBroker tools, CancellationToken ct) => action(r, tools); }
public sealed class FakeVerifier(bool fail = false) : IVerifier
{ public Task<CommandResult[]> VerifyAsync(Manifest m, CancellationToken ct) => Task.FromResult(new[] { new CommandResult("check", fail ? 1 : 0, false, "checked", 1) }); }

public class EngineTests
{
    [Fact] public void ManifestFragmentsMergeAndRewritesGoToTheOwningFile()
    {
        using var f = new Fixture();
        var whole = System.Text.Json.JsonSerializer.SerializeToNode(f.Manifest, Json.Options)!.AsObject();
        var specs = whole["specs"]!.DeepClone(); whole.Remove("specs");
        var main = Path.Combine(f.Root, "manifest.json");
        File.WriteAllText(main, whole.ToJsonString());
        File.WriteAllText(Path.Combine(f.Root, "manifest.specs.json"), new System.Text.Json.Nodes.JsonObject { ["$comment"] = "specs", ["specs"] = specs }.ToJsonString());
        File.WriteAllText(Path.Combine(f.Root, "prompts.manifest.json"), """{"prompts":{"passRule":"Regra própria."}}""");
        File.WriteAllText(Path.Combine(f.Root, "outro.json"), """{"specs":[]}""");
        var loaded = Engine.Load(main); Engine.Validate(loaded);
        Assert.Equal("001", Assert.Single(loaded.Specs).Id);
        Assert.Equal("Regra própria.", loaded.Prompts!["passRule"].Value);
        var hash = ManifestSources.Hash(main);

        var raw = ManifestSources.Read(main);
        ManifestSources.Save(main, raw, raw with { Specs = [raw.Specs[0] with { Id = "000" }, .. raw.Specs] }, Json.Options);
        Assert.DoesNotContain("\"specs\"", File.ReadAllText(main));
        var fragment = File.ReadAllText(Path.Combine(f.Root, "manifest.specs.json"));
        Assert.True(fragment.IndexOf("\"000\"", StringComparison.Ordinal) < fragment.IndexOf("\"001\"", StringComparison.Ordinal));
        Assert.Contains("$comment", fragment);
        Assert.Equal(["000", "001"], Engine.Load(main).Specs.Select(s => s.Id));
        Assert.NotEqual(hash, ManifestSources.Hash(main));

        File.WriteAllText(Path.Combine(f.Root, "zz.manifest.json"), """{"specs":[{"id":"001","version":"V1","dependencies":[],"files":["spec.md"],"criteria":[]}]}""");
        Assert.Contains("repete o id '001'", Assert.Throws<InvalidDataException>(() => ManifestSources.Read(main)).Message);
    }

    private const string Handoff = "## Contracts implemented\nOk\n## Public API\nOk\n## Decisions\nOk\n## Tests and gates\nOk\n## Known limitations\nOk";
    private static AgentResult Pass => new(Verdict.Pass, "ok", ["C1"], [], Handoff);
    [Fact] public async Task CompletionRequiresIndependentReviewAndStableContent()
    {
        using var f = new Fixture(); var roles = new List<Role>();
        var runner = new FakeRunner((r, _) => { roles.Add(r.Role); return Task.FromResult(Pass); });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest, "001", "V1", default);
        Assert.Equal(Phase.Done, state.Phase); Assert.Equal(new[] { Role.Implementer, Role.Reviewer }, roles);
        File.WriteAllText(Path.Combine(f.Root, "src", "new.cs"), "changed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest, "001", "V1", default));
    }
    [Fact] public async Task LegacyCompletionAllowsUnchangedSpecAndDependencyWithoutRewritingProof()
    {
        using var f = new Fixture();
        var first = f.Manifest.Specs[0];
        var m = f.Manifest with
        {
            Specs = [first, first with { Id = "002", Dependencies = ["001"] }],
            Verification = [.. f.Manifest.Verification, new("optional", "dotnet", ["--info"], Required: false)]
        };
        var store = new Store(f.Root); var proof = WriteLegacyCompletion(store, m);
        var proofPath = Path.Combine(store.SpecDir(first.Id), "done.json"); var original = File.ReadAllText(proofPath);
        var roles = new List<Role>(); var logs = new List<string>();
        var runner = new FakeRunner((r, _) => { roles.Add(r.Role); return Task.FromResult(Pass); });
        var engine = new Engine(runner, new FakeVerifier()) { Log = logs.Add };
        Assert.Equal(Phase.Done, (await engine.RunAsync(m, first.Id, first.Scope, default)).Phase);
        Assert.Empty(roles);
        Assert.Equal(Phase.Done, (await engine.RunAsync(m, "002", first.Scope, default)).Phase);
        Assert.Equal(new[] { Role.Implementer, Role.Reviewer }, roles);
        Assert.Equal(original, File.ReadAllText(proofPath));
        Assert.Equal(proof, store.Read<Completion>(first.Id, "done.json"));
        Assert.Equal(Engine.ContractHash(m, m.Specs[1]), store.Read<Completion>("002", "done.json")!.ManifestHash);
        Assert.Contains(store.Journal(), entry => entry.Kind == "LegacyCompletionContractAccepted" && entry.SpecId == first.Id);
        Assert.Contains(logs, line => line.Contains("formato legado", StringComparison.Ordinal));
    }
    [Theory]
    [InlineData("stage")]
    [InlineData("hash-ignore")]
    [InlineData("gate")]
    [InlineData("spec")]
    [InlineData("handoff")]
    [InlineData("content")]
    [InlineData("policy")]
    public async Task LegacyCompletionRejectsChangedSemanticsOrTamperedEvidence(string change)
    {
        using var f = new Fixture();
        var first = f.Manifest.Specs[0];
        var m = f.Manifest with
        {
            Specs = [first, first with { Id = "002", Dependencies = ["001"] }],
            Verification = [.. f.Manifest.Verification, new("optional", "dotnet", ["--info"], Required: false)]
        };
        var store = new Store(f.Root);
        var proof = WriteLegacyCompletion(store, m, change == "policy" ? "engine-policy-v2" : Engine.PolicyVersion);
        m = change switch
        {
            "stage" => m with { Verification = m.Verification.Select(v => v.Id == "optional" ? v with { Stage = GateStage.Heavy } : v).ToArray() },
            "hash-ignore" => m with { HashIgnore = ["src/ignored.cs"] },
            "gate" => m with { Verification = [m.Verification[0] with { Arguments = ["--info"] }, m.Verification[1]] },
            "spec" => m with { Specs = [first with { Criteria = [first.Criteria[0] with { Description = "Changed" }] }, m.Specs[1]] },
            _ => m
        };
        if (change == "handoff") File.WriteAllText(Path.Combine(store.SpecDir(first.Id), "handoff.md"), "tampered");
        if (change == "content") File.WriteAllText(Path.Combine(f.Root, "src", "new.cs"), "changed");
        var calls = 0;
        var engine = new Engine(new FakeRunner((_, _) => { calls++; return Task.FromResult(Pass); }), new FakeVerifier());
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RunAsync(m, change == "content" ? first.Id : "002", first.Scope, default));
        Assert.Equal(0, calls);
        Assert.Equal(proof, store.Read<Completion>(first.Id, "done.json"));
        Assert.DoesNotContain(store.Journal(), entry => entry.Kind == "LegacyCompletionContractAccepted");
    }
    private static Completion WriteLegacyCompletion(Store store, Manifest m, string policyVersion = Engine.PolicyVersion)
    {
        var spec = m.Specs[0];
        var verification = m.Verification.Select(v => new { v.Id, v.FileName, v.Arguments, v.TimeoutSeconds, v.Required }).ToArray();
        var hash = Identity.Text(Json.Encode(new { m.AuthorityFiles, Verification = verification, m.WritableRoots, m.HandoffHeadings, spec, PolicyVersion = policyVersion }));
        var handoff = Path.Combine(store.SpecDir(spec.Id), "handoff.md"); File.WriteAllText(handoff, Handoff);
        var proof = new Completion(spec.Id, Identity.Workspace(m.Workspace), hash, Identity.FileHash(handoff), "legacy-review", DateTimeOffset.UtcNow);
        store.Write(spec.Id, "done.json", proof);
        store.Write(spec.Id, "state.json", new RunState(spec.Id, Phase.Done, 1, proof.ContentHash, proof.ReviewExecutionId, [], "Completed by legacy runner", proof.At));
        return proof;
    }
    [Fact] public async Task ReviewerMutationCannotPass()
    {
        using var f = new Fixture();
        var runner = new FakeRunner((r, _) => { if (r.Role == Role.Reviewer) File.WriteAllText(Path.Combine(f.Root, "src", "x"), "bad"); return Task.FromResult(Pass); });
        var state = await new Engine(runner, new FakeVerifier()).RunAsync(f.Manifest, "001", "V1", default);
        Assert.Equal(Phase.Blocked, state.Phase); Assert.False(File.Exists(Path.Combine(f.Root, ".spec-engine/specs/001/done.json")));
    }
    [Fact] public async Task FailedGateExhaustsBudgetWithoutDone()
    {
        using var f = new Fixture(); var runner = new FakeRunner((_, _) => Task.FromResult(Pass));
        var state = await new Engine(runner, new FakeVerifier(true)).RunAsync(f.Manifest with { MaxAttempts = 2 }, "001", "V1", default);
        Assert.Equal(2, state.Attempts); Assert.Equal(Phase.Blocked, state.Phase);
    }
    [Fact] public async Task BrokerRejectsTraversalAuthorityAndReviewerWrites()
    {
        using var f = new Fixture(); var m = f.Manifest;
        var broker = new ToolBroker(m, m.Specs[0], Role.Reviewer, new Store(f.Root), "test");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.CallAsync("files.write", "{\"path\":\"src/x\",\"content\":\"bad\"}", default));
        Assert.Throws<UnauthorizedAccessException>(() => Paths.Inside(f.Root, "../outside"));
        Assert.Throws<UnauthorizedAccessException>(() => Paths.Inside(f.Root, ".spec-engine/state.json"));
        Assert.Equal(Path.GetFullPath(f.Root), Paths.Inside(f.Root, "."));
        var listing = await new ToolBroker(m, m.Specs[0], Role.Reviewer, new Store(f.Root), "test").CallAsync("files.list", "{\"path\":\".\"}", default);
        Assert.Contains("authority.md  [contract", System.Text.Json.JsonDocument.Parse(listing).RootElement.GetProperty("tree").GetString());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.CallAsync("files.list", "{\"path\":\"./.git\"}", default));
    }
    [Theory]
    [InlineData(Role.Implementer, false)]
    [InlineData(Role.Implementer, true)]
    [InlineData(Role.Repairer, false)]
    [InlineData(Role.Repairer, true)]
    public async Task BrokerAllowsExactFilesWithoutGrantingSiblingOrProtectedWrites(Role role, bool global)
    {
        using var f = new Fixture();
        var files = new[] { "03-cli-e-persistencia.md", "SPEC-KIT.md", "authority.md", "spec.md" };
        var spec = f.Manifest.Specs[0] with { WritableRoots = global ? null : files };
        var m = f.Manifest with { Specs = [spec], WritableRoots = global ? ["src", .. files] : ["src"] };
        var broker = new ToolBroker(m, spec, role, new Store(f.Root), "test");
        foreach (var file in files.Take(2))
        {
            await broker.CallAsync("files.write", Json.Encode(new { path = file, content = "updated" }), default);
            Assert.Equal("updated", File.ReadAllText(Path.Combine(f.Root, file)));
        }
        await broker.CallAsync("files.write", Json.Encode(new { path = "src/nested/code.cs", content = "code" }), default);
        foreach (var file in new[] { "other.md", "SPEC-KIT.md.bak", "src-other/code.cs", "authority.md", "spec.md", "../outside.md" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                broker.CallAsync("files.write", Json.Encode(new { path = file, content = "forbidden" }), default));
        foreach (var reader in new[] { Role.Reviewer, Role.Analyst, Role.Architect })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new ToolBroker(m, spec, reader, new Store(f.Root), "reader")
                    .CallAsync("files.write", Json.Encode(new { path = files[0], content = "forbidden" }), default));
        Assert.Equal("Contract", File.ReadAllText(Path.Combine(f.Root, "authority.md")));
        Assert.Equal("Criterion", File.ReadAllText(Path.Combine(f.Root, "spec.md")));
        if (!global)
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                new ToolBroker(m, f.Manifest.Specs[0] with { Id = "002" }, role, new Store(f.Root), "other")
                    .CallAsync("files.write", Json.Encode(new { path = files[0], content = "forbidden" }), default));
    }

    [Fact] public async Task ProfileAuthorityWritesReleaseOnlyListedAuthorityFilesForProfileSpecs()
    {
        using var f = new Fixture();
        var spec = f.Manifest.Specs[0];
        var m = f.Manifest with { SpecProfiles = new() { ["replanejamento"] = new([spec.Id], AuthorityWrites: ["authority.md"]) } };
        Engine.Validate(m);
        await new ToolBroker(m, spec, Role.Implementer, new Store(f.Root), "impl")
            .CallAsync("files.write", Json.Encode(new { path = "authority.md", content = "emenda" }), default);
        Assert.Equal("emenda", File.ReadAllText(Path.Combine(f.Root, "authority.md")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new ToolBroker(m, spec, Role.Implementer, new Store(f.Root), "impl")
            .CallAsync("files.write", Json.Encode(new { path = "spec.md", content = "x" }), default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new ToolBroker(m, spec with { Id = "002" }, Role.Implementer, new Store(f.Root), "other")
            .CallAsync("files.write", Json.Encode(new { path = "authority.md", content = "x" }), default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new ToolBroker(m, spec, Role.Reviewer, new Store(f.Root), "rev")
            .CallAsync("files.write", Json.Encode(new { path = "authority.md", content = "x" }), default));
        Assert.Equal(Engine.ContractHash(f.Manifest, spec), Engine.ContractHash(m, spec));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(m with { SpecProfiles = new() { ["x"] = new([spec.Id], AuthorityWrites: ["spec.md"]) } }));
    }

    [Fact] public async Task SequencePlansDependenciesFirstAndSkipsDoneSpecs()
    {
        using var f = new Fixture(); var b = f.Manifest; var c = b.Specs[0];
        var m = b with { Specs = [c with { Id = "003", Dependencies = ["002"] }, c with { Id = "001", Dependencies = ["000-externa"] }, c with { Id = "002", Dependencies = ["001"] }, c with { Id = "900", Scope = "V2" }] };
        Assert.Equal(["001", "002", "003"], SpecSequence.Plan(m, "V1").Select(s => s.Id));
        Assert.Equal(["002"], SpecSequence.Plan(m, "V1", "002", "002").Select(s => s.Id));
        Assert.Throws<InvalidOperationException>(() => SpecSequence.Plan(m, "V1", "003", "001"));
        Assert.Throws<InvalidOperationException>(() => SpecSequence.Plan(m with { Specs = [c with { Dependencies = ["001"] }] }, "V1"));
        var store = new Store(f.Root);
        Assert.False(SpecSequence.IsDone(store, "001"));
        await new Engine(new FakeRunner((_, _) => Task.FromResult(Pass)), new FakeVerifier()).RunAsync(b, "001", "V1", default);
        Assert.True(SpecSequence.IsDone(store, "001"));
    }
    [Fact] public async Task VerifyLastExposesRedactedGateErrors()
    {
        using var f = new Fixture(); var m = f.Manifest; var store = new Store(f.Root);
        var broker = new ToolBroker(m, m.Specs[0], Role.Repairer, store, "test");
        Assert.Contains("\"found\":false", (await broker.CallAsync("verify.last", "{}", default)).Replace(" ", ""));
        store.Artifact(m.Specs[0].Id, "exec-1-initial", "verification", Json.Encode(new[]
            { new CommandResult("verify", 1, false, "ok\r\nX.cs(1,1): error CS1001: token=abcdefgh\r\nfim", 10) }));
        var last = await broker.CallAsync("verify.last", "{}", default);
        Assert.Contains("CS1001", last);
        Assert.DoesNotContain("abcdefgh", last);
    }
    [Fact] public void GpuMarginUsesFreeMemoryAndDoesNotForceMinimumAllocation()
    {
        var p = new GpuPolicy(); var sample = new GpuSample(0, "GTX 1650", 4294967296, 4294967296);
        Assert.Equal(3_700_000_000, p.Allowance(sample));
        Assert.False(p.CanLoad(sample with { FreeBytes = 2_000_000_000 }, 2_000_000_000));
        Assert.True(p.CanLoad(sample, 500_000_000));
        Assert.Equal(0, p.Allowance(sample with { FreeBytes = 100 }));
    }
    [Fact] public void MandatoryContextNeverSilentlyTruncates()
    {
        using var f = new Fixture(); File.WriteAllText(Path.Combine(f.Root, "authority.md"), new string('a', 5000));
        Assert.Throws<InvalidDataException>(() => ContextAssembler.Build(f.Manifest with { ContextChars = 1024 }, f.Manifest.Specs[0], new Store(f.Root), []));
    }
    [Fact] public void StaleMemoryIsExcluded()
    {
        using var f = new Fixture(); var m = new MemoryCatalog(f.Root);
        m.Add(new("m1", "001", "known criterion", "spec.md", Identity.FileHash(Path.Combine(f.Root, "spec.md")), true));
        Assert.Single(m.Search("001", "criterion")); File.WriteAllText(Path.Combine(f.Root, "spec.md"), "changed");
        Assert.Empty(m.Search("001", "criterion"));
    }
    [Fact] public void WriterLockIsExclusive()
    {
        using var f = new Fixture(); var store = new Store(f.Root); using var first = store.Lock();
        Assert.Throws<IOException>(() => store.Lock());
    }
    [Fact] public void EvaluationDoesNotCountAbstentionAsCorrect()
    {
        var r = OfflineEvaluation.Summarize([new("a", "yes", new("yes", [1], false, "test", "v1", "")), new("b", "yes", new(null, [0], true, "test", null, ""))]);
        Assert.Equal(0.5, r.Coverage); Assert.Equal(1, r.Correct);
    }
    [Fact] public async Task ProcessTimeoutKillsChild()
    {
        var result = await Processes.RunAsync(new("wait", "dotnet", ["--info"], 30), Environment.CurrentDirectory, default);
        Assert.Equal(0, result.ExitCode); Assert.False(result.TimedOut);
    }
}
