using System.Net;
using System.Net.Sockets;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

/// <summary>Plan §16: local typed decisions back only the decision.* broker tools and run under the supervised memory budget.</summary>
public class LocalDecisionTests
{
    private sealed class FixedDecision(Func<DecisionRequest, DecisionResult> answer) : ILocalDecisionEngine
    {
        public Task<DecisionResult> DecideAsync(DecisionRequest request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    [Fact] public async Task BrokerExposesDecisionBatchOnlyWithBackendAndKeepsPerQuestionAbstention()
    {
        using var f = new Fixture(); var m = f.Manifest; var store = new Store(f.Root);
        Assert.DoesNotContain(new ToolBroker(m, m.Specs[0], Role.Reviewer, store, "x").Catalog, d => d.Name.StartsWith("decision.", StringComparison.Ordinal));
        var engine = new FixedDecision(r => r.Question == "ruim"
            ? throw new InvalidDataException("saída inválida")
            : new(r.Options[^1], r.Options.Select((_, i) => i == r.Options.Length - 1 ? 0.9 : 0.1 / (r.Options.Length - 1)).ToArray(), false, "stub", "c1", "ok"));
        var broker = new ToolBroker(m, m.Specs[0], Role.Reviewer, store, "x", engine);
        Assert.Contains(broker.Catalog, d => d.Name == "decision.batch");
        var json = await broker.CallAsync("decision.batch", """
            {"state":"estado","questions":[
              {"name":"risco","kind":"Ordinal","question":"Qual o risco?","options":["baixo","medio","alto"]},
              {"name":"falha","kind":"choice","question":"ruim","options":["a","b"]}],"policyVersion":"p1"}
            """, default);
        var result = Json.Decode<NamedDecision[]>(json);
        Assert.Equal("alto", result[0].Result.SelectedOption); Assert.Equal(DecisionQuestionKind.Ordinal, result[0].Kind);
        Assert.True(result[1].Result.Abstained);
        await Assert.ThrowsAsync<InvalidDataException>(() => broker.CallAsync("decision.batch",
            """{"state":"e","questions":[{"name":"q","kind":"Livre","question":"x","options":["a","b"]}]}""", default));
    }

    [Fact] public void ManifestValidatesLocalDecisionSettings()
    {
        using var f = new Fixture();
        Engine.Validate(f.Manifest with { LocalDecision = new("http://127.0.0.1:5005/decide", "server.exe", BudgetBytes: 1_500_000_000) });
        Assert.Throws<InvalidDataException>(() => Engine.Validate(f.Manifest with { LocalDecision = new("http://example.com/decide") }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(f.Manifest with { LocalDecision = new("http://127.0.0.1:1/d", "s", BudgetBytes: 3_000_000_000) }));
        Assert.Throws<InvalidDataException>(() => Engine.Validate(f.Manifest with { LocalDecision = new("http://127.0.0.1:1/d", Model: new("m", "", "q4", "rt", "t")) }));
    }

    [Fact] public async Task SupervisedServerServesDecisionsAndIsTerminatedOnDispose()
    {
        if (!OperatingSystem.IsWindows()) return;
        var port = FreePort(); var endpoint = new Uri($"http://localhost:{port}/decide");
        const string body = """{"selectedOption":"b","scores":[0.1,0.9],"abstained":false,"modelId":"stub","calibrationVersion":"c1","reason":"ok"}""";
        var script = $"$l=[Net.HttpListener]::new(); $l.Prefixes.Add('http://localhost:{port}/'); $l.Start(); " +
                     $"while($true){{ $c=$l.GetContext(); $b=[Text.Encoding]::UTF8.GetBytes('{body}'); $c.Response.ContentType='application/json'; " +
                     "$c.Response.OutputStream.Write($b,0,$b.Length); $c.Response.Close() }";
        var server = await SupervisedDecisionServer.StartAsync("pwsh", ["-NoProfile", "-Command", script], Path.GetTempPath(), endpoint, 1_500_000_000, 60, default);
        try
        {
            using var client = new LocalHttpDecisionEngine(endpoint);
            var result = await client.DecideAsync(new("estado", "pergunta", ["a", "b"]), default);
            Assert.Equal("b", result.SelectedOption); Assert.Equal("c1", result.CalibrationVersion);
            Assert.True(server.PeakCommittedBytes >= 0); Assert.False(server.BudgetExceeded); Assert.Equal("job-committed", server.Scope);
        }
        finally { await server.DisposeAsync(); }
        Assert.True(server.HasExited);
        using var after = new LocalHttpDecisionEngine(endpoint);
        var degraded = await after.DecideAsync(new("estado", "pergunta", ["a", "b"]), default);
        Assert.True(degraded.Abstained); Assert.Equal("fallback", degraded.ModelId);
    }

    [Fact] public async Task SupervisedServerOverBudgetIsKilledBeforeServing()
    {
        if (!OperatingSystem.IsWindows()) return;
        var endpoint = new Uri($"http://127.0.0.1:{FreePort()}/decide");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SupervisedDecisionServer.StartAsync("pwsh",
            ["-NoProfile", "-Command", "$l=[Collections.Generic.List[byte[]]]::new(); try { while($true){ $a=[byte[]]::new(8MB); [Array]::Fill($a,[byte]1); $l.Add($a) } } catch {}; Start-Sleep 30"], Path.GetTempPath(), endpoint, 64 * 1024 * 1024, 30, default));
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; } finally { l.Stop(); }
    }
}
