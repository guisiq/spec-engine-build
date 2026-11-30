using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

/// <summary>Pontos de plugin (handlers de ferramenta, provedores de diagnóstico, política de escalação) e o ledger único de achados.</summary>
public class ExtensibilityTests
{
    private sealed class FakeDiagnostics(string command) : IDiagnosticsProvider
    {
        public string Stack => "fake-stack";
        public string Accepts => ".fakeext";
        public bool Handles(DiagnosticTarget target) => target.Extension == ".fakeext";
        public Task<(string Command, CommandResult Result)> RunAsync(DiagnosticTarget target, CancellationToken ct) =>
            Task.FromResult((command, new CommandResult("diagnostics.run", 0, false, "plugin ok", 1)));
    }

    private static ToolContext ContextFor(Fixture f, Role role) =>
        new(f.Manifest, f.Manifest.Specs[0], role, new Store(f.Root), "e1", new ToolBroker(f.Manifest, f.Manifest.Specs[0], role, new Store(f.Root), "e1"), null, null, null);

    [Fact]
    public async Task ToolHandlerRegisteredByAPluginIsInvokedAndScopedByRole()
    {
        using var f = new Fixture();
        ToolHandlerRegistry.Register("plugin.echo-test", (_, args) => "ok:" + ToolArgs.Required(args, "v"), c => c.Role == Role.Reviewer);
        var reviewer = ContextFor(f, Role.Reviewer);
        Assert.True(ToolHandlerRegistry.Contains("plugin.echo-test"));
        Assert.True(ToolHandlerRegistry.IsAvailable("plugin.echo-test", reviewer));
        Assert.False(ToolHandlerRegistry.IsAvailable("plugin.echo-test", reviewer with { Role = Role.Implementer }));
        Assert.Equal("ok:1", await ToolHandlerRegistry.InvokeAsync("plugin.echo-test", reviewer, JsonSerializer.Deserialize<JsonElement>("{\"v\":\"1\"}"), default));
        Assert.False(ToolHandlerRegistry.IsAvailable("plugin.unknown", reviewer));
        await Assert.ThrowsAsync<InvalidDataException>(() => ToolHandlerRegistry.InvokeAsync("plugin.unknown", reviewer, default, default));
    }

    [Fact]
    public void EveryBrokerToolHasAHandlerAndBuiltInAvailabilityFollowsTheRole()
    {
        using var f = new Fixture();
        Assert.All(ToolBroker.Names, name => Assert.True(ToolHandlerRegistry.Contains(name), name));
        Assert.True(ToolHandlerRegistry.IsAvailable("diagnostics.run", ContextFor(f, Role.Reviewer)));
        Assert.False(ToolHandlerRegistry.IsAvailable("diagnostics.run", ContextFor(f, Role.Architect)));
        Assert.True(ToolHandlerRegistry.IsAvailable("runs.history", ContextFor(f, Role.Analyst)));
        Assert.False(ToolHandlerRegistry.IsAvailable("runs.history", ContextFor(f, Role.Implementer)));
        Assert.False(ToolHandlerRegistry.IsAvailable("decision.decide", ContextFor(f, Role.Implementer)));
    }

    [Fact]
    public async Task DiagnosticsProviderIsRegisteredAndReplacedByStack()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Root, "a.fakeext"), "x");
        File.WriteAllText(Path.Combine(f.Root, "a.unsupported"), "x");
        var spec = f.Manifest.Specs[0];
        var args = JsonSerializer.Deserialize<JsonElement>("{\"kind\":\"syntax\",\"path\":\"a.fakeext\"}");

        WorkspaceDiagnostics.Register(new FakeDiagnostics("first"));
        WorkspaceDiagnostics.Register(new FakeDiagnostics("second"));
        Assert.Single(WorkspaceDiagnostics.All(), p => p.Stack == "fake-stack");
        var result = JsonSerializer.Deserialize<JsonElement>(await WorkspaceDiagnostics.RunAsync(f.Manifest, spec, "e1", Role.Implementer, args, default));
        Assert.Equal("fake-stack", result.GetProperty("stack").GetString());
        Assert.Equal("second", result.GetProperty("command").GetString());
        Assert.True(result.GetProperty("ok").GetBoolean());

        var unsupported = JsonSerializer.Deserialize<JsonElement>("{\"kind\":\"syntax\",\"path\":\"a.unsupported\"}");
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => WorkspaceDiagnostics.RunAsync(f.Manifest, spec, "e1", Role.Implementer, unsupported, default));
        Assert.Contains(".fakeext", error.Message);
    }

    [Fact]
    public void EscalationPolicyIsTheSingleRuleForModelSteps()
    {
        Assert.True(EscalationPolicy.IsValid(null));
        Assert.True(EscalationPolicy.IsValid([new(1, "a"), new(3, "b", 5)]));
        Assert.False(EscalationPolicy.IsValid([new(0, "a")]));
        Assert.False(EscalationPolicy.IsValid([new(2, "a"), new(2, "b")]));
        Assert.False(EscalationPolicy.IsValid([new(2, "a"), new(1, "b")]));
        Assert.False(EscalationPolicy.IsValid([new(1, " ")]));
        Assert.False(EscalationPolicy.IsValid([new(1, "a", 0)]));
    }

    [Fact]
    public void LedgerDeduplicatesByNormalizedKeyAndResolvesWhatASourceStopsReporting()
    {
        using var f = new Fixture(); var store = new Store(f.Root); var spec = f.Manifest.Specs[0];
        var ledger = new TaskLedger(store, spec);
        ledger.Report("implement", [new("a", "C1", "falha 12 no parser", "e1"), new("b", "C1", "outra falha", "e2")], "run/1");
        Assert.Equal(2, ledger.OpenBy("implement").Length);

        ledger.Report("implement", [new("z", "C1", "falha 99 no parser", "e3")], "run/2");
        var open = Assert.Single(ledger.OpenBy("implement"));
        Assert.Equal(2, open.Occurrences);
        Assert.Equal(TaskLedger.Key("C1", "falha 12 no parser"), open.Key);
        Assert.Equal(2, ledger.Entries.Length);

        ledger.Report("review", [], "run/3", "implement");
        Assert.Empty(ledger.Open);
        Assert.All(new TaskLedger(store, spec).Entries, e => Assert.Equal(FindingStatus.Resolved, e.Status));
    }

    [Fact]
    public void LedgerReusesTheEntryWhenAnAgentResendsTheIssuedKey()
    {
        using var f = new Fixture(); var spec = f.Manifest.Specs[0];
        var ledger = new TaskLedger(new Store(f.Root), spec);
        ledger.Report("review", [new("r1", "C1", "Teste de borda ausente", "tests/x.cs")], "run/1");
        var key = Assert.Single(ledger.Open).Key;
        ledger.Report("review", [new(key, "C1", "Teste de borda ainda ausente", "tests/x.cs:10")], "run/2");
        var entry = Assert.Single(ledger.Entries);
        Assert.Equal(key, entry.Key); Assert.Equal(2, entry.Occurrences); Assert.Equal("Teste de borda ainda ausente", entry.Description);
    }
}
