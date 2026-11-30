using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class TraceAndArchiveTests
{
    [Fact]
    public async Task GraphExecutionPersistsSearchableRedactedWorkloadTracesAndSeparatesCosts()
    {
        using var fixture = new Fixture();
        File.WriteAllText(Path.Combine(fixture.Root, "input.json"), "{\"token\":\"segredo-muito-sensivel-1234567890\",\"value\":7}");
        var spec = fixture.Manifest.Specs[0];
        var graph = new GraphDefinition("trace-flow", "trace-roles", "implement", ["implement"],
            [new GraphNode("implement", GraphNodeType.Agent, Role: "Implementer")], [], MaxVisits: 1, WorkloadProfile: "small-repository", TaskFamily: "repair");
        var manifest = fixture.Manifest with
        {
            RoleSets = [new("trace-roles", [new("Implementer", [RoleCapability.Read], ["files.read"], "agent-result-v3", "test")])],
            Graphs = [graph],
            Objectives = [new("objective-1", "objetivo", graph.Id, [spec.Id], WorkloadProfile: "objective-profile", TaskFamily: "compiler-repair", RunId: "objective-run")],
            CreditBudget = 100,
        };
        var runner = new FakeRunner(async (_, tools) =>
        {
            var output = await tools.CallAsync("files.read", Json.Encode(new { path = "input.json" }), default);
            Assert.Contains("segredo-muito-sensivel", output);
            return new AgentResult(Verdict.Repair, "correção pendente", ["C1"], [new("finding-1", "C1", "pendência rastreável", "trace")], "ok", Usage: new(3, "teste"));
        });
        await new GraphExecutor(runner, new FakeVerifier()).ExecuteAsync(manifest, graph.Id, spec, default);

        var broker = new ToolBroker(manifest, spec, Role.Reviewer, new Store(fixture.Root), "reader");
        Assert.Contains("traces.read", broker.Catalog.Select(t => t.Name));
        var listing = Json.Decode<JsonElement>(await broker.CallAsync("traces.list", Json.Encode(new { objectiveId = "objective-1", limit = 20 }), default));
        var files = listing.EnumerateArray().Select(x => x.GetProperty("path").GetString()!).ToArray();
        Assert.Contains("objective-1/", files[0]);
        var runPath = Assert.Single(files, path => path.EndsWith("run.json", StringComparison.Ordinal));
        var runId = runPath.Split('/')[1];
        var metadata = await broker.CallAsync("traces.read", Json.Encode(new { objectiveId = "objective-1", runId, path = "run.json" }), default);
        Assert.Contains("objective-profile", metadata);
        Assert.Contains("compiler-repair", metadata);
        Assert.Contains("objective-run", metadata);
        var search = await broker.CallAsync("traces.search", Json.Encode(new { query = "files.read", objectiveId = "objective-1", runId, limit = 20 }), default);
        var trace = await broker.CallAsync("traces.read", Json.Encode(new { objectiveId = "objective-1", runId, path = "trace.jsonl" }), default);
        Assert.Contains("files.read", search);
        Assert.Contains("AgentUsage", trace);
        Assert.Contains("creditsSpent", trace);
        Assert.Contains("wallMilliseconds", trace);
        Assert.Contains("deadlinePauseCount", trace);
        Assert.Contains("gateWallMilliseconds", trace);
        Assert.Contains("DiffApplied", trace);
        Assert.DoesNotContain("NodeEntered", trace);
        Assert.Contains(TaskLedger.Key("C1", "pendência rastreável"), trace);
        Assert.DoesNotContain("segredo-muito-sensivel", trace);
        Assert.Contains("[REDACTED]", trace);
        var tracePath = Path.Combine(fixture.Root, ".spec-engine", "traces", "objective-1", runId, "trace.jsonl");
        var lines = File.ReadAllLines(tracePath);
        Assert.NotEmpty(lines);
        Assert.All(lines, line => { using var parsed = JsonDocument.Parse(line); Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind); });
        Assert.All(lines, line => Assert.DoesNotContain("\n", line));
    }

    [Fact]
    public void TraceQueriesArePaginatedRedactedAndCannotEscapeRunDirectory()
    {
        using var fixture = new Fixture();
        var store = new TraceStore(fixture.Root);
        var manifest = fixture.Manifest;
        var spec = manifest.Specs[0];
        var run = store.Begin(manifest, spec, "graph", "run1");
        Parallel.For(0, 20, index => store.Tool(manifest, spec, run.RunId, "tool-" + index, "{\"api_key\":\"chave-privada-1234567890\"}", "ok", 5, false));
        Assert.Single(store.List(run.ObjectiveId, run.RunId, 0, 1));
        Assert.Single(store.Search("tool-7", run.ObjectiveId, run.RunId, 0, 1));
        Assert.Throws<InvalidDataException>(() => store.List(skip: -1));
        Assert.Throws<InvalidDataException>(() => store.List(limit: 101));
        Assert.Throws<InvalidDataException>(() => store.Search("tool", limit: 101));
        Assert.Throws<UnauthorizedAccessException>(() => store.Read(run.ObjectiveId, run.RunId, "../segredo.txt"));
        var content = store.Read(run.ObjectiveId, run.RunId, "trace.jsonl");
        Assert.DoesNotContain("chave-privada", content);
        Assert.Contains("[REDACTED]", content);
        Assert.DoesNotContain(".lock", store.List(run.ObjectiveId, run.RunId).Select(f => f.Path));
        Assert.All(File.ReadAllLines(Path.Combine(fixture.Root, ".spec-engine", "traces", run.ObjectiveId, run.RunId, "trace.jsonl")), line => JsonDocument.Parse(line).Dispose());
    }

    [Fact]
    public void HarnessArchivePersistsCostsReuseEvidenceAndUsesDeterministicParetoFrontier()
    {
        using var fixture = new Fixture();
        var archive = new HarnessArchive(fixture.Root);
        var profile = "repository-repair";
        var created = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var baseMetrics = new HarnessMetrics(0.80, 100, 2, 40, 1);
        var baseline = Snapshot("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null, baseMetrics, profile, [], created);
        var dominated = Snapshot("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", baseline.HarnessHash, new(0.75, 120, 3, 50, 2), profile, [], created.AddMinutes(1));
        var efficient = Snapshot("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc", baseline.HarnessHash, new(0.80, 70, 2, 40, 1), profile, [], created.AddMinutes(2));
        var tradeoff = Snapshot("dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd", baseline.HarnessHash, new(0.95, 130, 2, 45, 1), profile, [new("reuse-run", "objective", profile, "repair", new(0.95, 1, 0, 2, 0), created.AddMinutes(3), Reused: true)], created.AddMinutes(3), new(5, 12, 2, 4));
        archive.Append(baseline); archive.Append(dominated); archive.Append(efficient); archive.Append(tradeoff);

        var frontier = archive.Frontier(workloadProfile: profile);
        Assert.Equal([efficient.HarnessHash, tradeoff.HarnessHash], frontier.Select(s => s.HarnessHash).ToArray());
        Assert.DoesNotContain(dominated.HarnessHash, frontier.Select(s => s.HarnessHash));
        var regression = archive.Compare(dominated, baseline);
        Assert.True(regression.PassRateRegression); Assert.True(regression.Dominated); Assert.Contains(baseline.HarnessHash, regression.DominatedBy);
        var activeWithoutObjective = baseline with { ObjectiveId = "outro-objective" };
        Assert.Contains(activeWithoutObjective.HarnessHash, archive.Compare(dominated, activeWithoutObjective).DominatedBy);
        var evidence = Assert.Single(archive.ComparableEvidence(profile), s => s.HarnessHash == tradeoff.HarnessHash);
        Assert.Equal(5, evidence.CandidateCost.CreationCredits);
        Assert.True(Assert.Single(evidence.Observations).Reused);
        Assert.Equal(evidence, archive.Read(evidence.HarnessHash));
        var incompatible = tradeoff with { Metrics = tradeoff.Metrics with { PassRate = 0.1 } };
        Assert.Throws<InvalidOperationException>(() => archive.Append(incompatible));
        var archiveLines = File.ReadAllLines(Path.Combine(fixture.Root, ".spec-engine", "harness-archive", "archive.jsonl"));
        Assert.NotEmpty(archiveLines);
        Assert.All(archiveLines, line => { using var parsed = JsonDocument.Parse(line); Assert.Equal(JsonValueKind.Object, parsed.RootElement.ValueKind); });
    }

    [Fact]
    public void ParetoKeepsMetricTiesButRejectsStrictRegressionOfPassRate()
    {
        var one = Snapshot("1111111111111111111111111111111111111111111111111111111111111111", null, new(0.9, 10, 1, 5, 0), "p", [], DateTimeOffset.UtcNow);
        var equal = one with { HarnessHash = "2222222222222222222222222222222222222222222222222222222222222222" };
        Assert.Equal(2, ParetoFrontier.Calculate([one, equal]).Length);
        var worse = equal with { HarnessHash = "3333333333333333333333333333333333333333333333333333333333333333", Metrics = new(0.8, 10, 1, 5, 0) };
        var comparison = ParetoFrontier.Compare(worse, one, [equal]);
        Assert.True(comparison.PassRateRegression);
        Assert.True(comparison.Dominated);
        Assert.True(ParetoFrontier.Dominates(one.Metrics, worse.Metrics));
        Assert.False(ParetoFrontier.Dominates(one.Metrics, equal.Metrics));
    }

    private static HarnessSnapshot Snapshot(string hash, string? parent, HarnessMetrics metrics, string profile, HarnessObservation[] observations, DateTimeOffset at, HarnessCandidateCost? cost = null) =>
        new(hash, parent, "objective", profile, "repair", metrics, cost ?? new(), observations, at, "4444444444444444444444444444444444444444444444444444444444444444");
}
