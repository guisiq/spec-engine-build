using System.Diagnostics;
using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class RoleRunLimitsTests
{
    private static RoleDefinition Role(string id) => new(id, [RoleCapability.Read], ["files.read"], "agent-result-v3", "test-model");

    private static GraphDefinition Flow() => new(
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
        ], MaxVisits: 5);

    private static Manifest Custom(Fixture fixture, ExecutionSettings? execution = null, Dictionary<string, SpecProfile>? profiles = null) =>
        fixture.Manifest with { RoleSets = [new("custom", [Role("Implementer"), Role("Auditor")], null)], Graphs = [Flow()], Execution = execution, SpecProfiles = profiles };

    private static (GraphExecutor Executor, List<string> Calls, Func<Verdict> Auditor, Action<Verdict> SetAuditor) Executor()
    {
        var calls = new List<string>(); var auditor = Verdict.Repair;
        var runner = new CustomGraphRunner((request, _) =>
        {
            calls.Add(request.Role.Id);
            return Task.FromResult(new AgentResult(request.Role.Id == "Auditor" ? auditor : Verdict.Pass, request.Role.Id + " ok", ["C1"], [], "ok", Usage: new(1, "fake")));
        });
        return (new GraphExecutor(new FakeRunner((_, _) => throw new Exception()), new PassingVerifier(), runner), calls, () => auditor, verdict => auditor = verdict);
    }

    [Fact]
    public void ParseAcceptsRepeatedAndCommaSeparatedPairsAndRejectsInvalidOnes()
    {
        var parsed = RoleRunLimits.Parse(["Auditor=2, Implementer=3", "Reviewer=1"]);
        Assert.Equal(new Dictionary<string, int> { ["Auditor"] = 2, ["Implementer"] = 3, ["Reviewer"] = 1 }, parsed.ToDictionary(p => p.Key, p => p.Value));
        Assert.Empty(RoleRunLimits.Parse([]));
        foreach (var invalid in new[] { "Auditor", "Auditor=0", "Auditor=-1", "Auditor=x", "=3", "Auditor=1,auditor=2", "", "  ", ",", "Auditor=2,", ",Auditor=2", "Auditor=2,,Reviewer=1" })
            Assert.Throws<InvalidDataException>(() => RoleRunLimits.Parse([invalid]));
        Assert.Contains("valor vazio", Assert.Throws<InvalidDataException>(() => RoleRunLimits.Parse(["Auditor=2", ""])).Message);
    }

    [Fact]
    public void FromArgsCollectsEveryOccurrenceAndRefusesAMissingEmptyOrMalformedValue()
    {
        var parsed = RoleRunLimits.FromArgs(["run", "m.json", "001", "V1", "--max-role-runs", "Auditor=2", "--quiet", "--max-role-runs", "Implementer=3,Reviewer=1"]);
        Assert.Equal(new Dictionary<string, int> { ["Auditor"] = 2, ["Implementer"] = 3, ["Reviewer"] = 1 }, parsed.ToDictionary(p => p.Key, p => p.Value));
        Assert.Empty(RoleRunLimits.FromArgs(["run", "m.json", "001", "V1", "--quiet"]));

        foreach (var (args, message) in new (string[] Args, string Message)[]
        {
            (["run", "m.json", "001", "V1", "--max-role-runs"], "valor ausente"),
            (["run", "m.json", "--max-role-runs", "Auditor=2", "--max-role-runs"], "valor ausente"),
            (["run", "m.json", "--max-role-runs", ""], "valor vazio"),
            (["run", "m.json", "--max-role-runs", "--quiet"], "'--quiet'"),
            (["run", "m.json", "--max-role-runs=Auditor=2"], "argumento separado"),
        })
            Assert.Contains(message, Assert.Throws<InvalidDataException>(() => RoleRunLimits.FromArgs(args)).Message);
    }

    [Fact]
    public void OverrideResolvesRoleIdsIgnoringCaseAndBeatsExecutionAndProfileLimits()
    {
        using var fixture = new Fixture();
        var manifest = Custom(fixture, new(MaxRoleRuns: new() { ["Auditor"] = 9 }),
            new() { ["p"] = new(["001"], MaxRoleRuns: new() { ["Auditor"] = 5, ["Implementer"] = 3 }) });
        Engine.Validate(manifest);
        var profile = SpecProfilePolicy.For(manifest, "001").Execution!.MaxRoleRuns!;
        Assert.Equal((5, 3), (profile["Auditor"], profile["Implementer"]));

        var overridden = RoleRunLimits.Override(manifest, RoleRunLimits.Parse(["auditor=2"]));
        Engine.Validate(overridden);
        var effective = SpecProfilePolicy.For(overridden, "001").Execution!.MaxRoleRuns!;
        Assert.Equal((2, 3), (effective["Auditor"], effective["Implementer"]));
        Assert.Equal(5, manifest.SpecProfiles!["p"].MaxRoleRuns!["Auditor"]);

        Assert.Contains("inexistente", Assert.Throws<InvalidDataException>(() => RoleRunLimits.Override(manifest, RoleRunLimits.Parse(["Ninguem=1"]))).Message);
        Assert.Equal(1, RoleRunLimits.Override(fixture.Manifest, RoleRunLimits.Parse(["reviewer=1"])).Execution!.MaxRoleRuns!["Reviewer"]);
    }

    [Fact]
    public void ValidateRequiresDeclaredRolesAndPositiveLimitsInExecutionAndProfiles()
    {
        using var fixture = new Fixture();
        Engine.Validate(Custom(fixture, new(MaxRoleRuns: new() { ["Auditor"] = 1 })));
        Engine.Validate(Custom(fixture, profiles: new() { ["p"] = new(["001"], MaxRoleRuns: new() { ["Implementer"] = 2 }) }));
        foreach (var invalid in new Dictionary<string, int>[] { new() { ["auditor"] = 1 }, new() { ["Ninguem"] = 1 }, new() { ["Auditor"] = 0 } })
        {
            Assert.Contains("maxRoleRuns", Assert.Throws<InvalidDataException>(() => Engine.Validate(Custom(fixture, new(MaxRoleRuns: invalid)))).Message);
            Assert.Contains("maxRoleRuns", Assert.Throws<InvalidDataException>(() => Engine.Validate(Custom(fixture, profiles: new() { ["p"] = new(["001"], MaxRoleRuns: invalid) }))).Message);
        }
    }

    [Fact]
    public async Task LimitFailsBeforeInvokingTheRoleAndPersistsAcrossExecutionsUntilRaised()
    {
        using var fixture = new Fixture();
        var manifest = Custom(fixture, new(MaxRoleRuns: new() { ["Auditor"] = 1 }));
        var (executor, calls, _, setAuditor) = Executor();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(manifest, "custom-flow", manifest.Specs[0], default));
        Assert.Contains("Limite de execuções do papel 'Auditor' esgotado (1/1)", failure.Message);
        Assert.Equal(["Implementer", "Auditor", "Implementer"], calls);
        var store = new Store(fixture.Root);
        Assert.Equal(new RoleRunUsage("Auditor", 1, 1), Assert.Single(RoleRunLimits.Report(manifest, manifest.Specs[0], store)));

        calls.Clear(); setAuditor(Verdict.Pass);
        var again = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(manifest, "custom-flow", manifest.Specs[0], default));
        Assert.Contains("(1/1)", again.Message);
        Assert.DoesNotContain("Auditor", calls);

        var raised = manifest with { Execution = new(MaxRoleRuns: new() { ["Auditor"] = 2 }) };
        var result = await executor.ExecuteAsync(raised, "custom-flow", raised.Specs[0], default);
        Assert.Equal("done", result.VisitedNodes[^1]);
        Assert.Equal(new RoleRunUsage("Auditor", 2, 2), Assert.Single(RoleRunLimits.Report(raised, raised.Specs[0], store)));
    }

    [Fact]
    public async Task RolesWithoutLimitAreNotCappedAndProfileLimitBeatsExecutionLimit()
    {
        using var fixture = new Fixture();
        var manifest = Custom(fixture, new(MaxRoleRuns: new() { ["Implementer"] = 1 }), new() { ["p"] = new(["001"], MaxRoleRuns: new() { ["Implementer"] = 3 }) });
        var (executor, calls, _, _) = Executor();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(manifest, "custom-flow", manifest.Specs[0], default));
        Assert.Contains("'Implementer' esgotado (3/3)", failure.Message);
        Assert.Equal(["Implementer", "Auditor", "Implementer", "Auditor", "Implementer", "Auditor"], calls);
        Assert.Equal(new RoleRunUsage("Implementer", 3, 3), Assert.Single(RoleRunLimits.Report(manifest, manifest.Specs[0], new Store(fixture.Root))));
    }

    [Fact]
    public async Task CounterReservesAtomicallyAcrossParallelBranches()
    {
        using var fixture = new Fixture();
        var manifest = Custom(fixture, new(MaxRoleRuns: new() { ["Auditor"] = 5 }));
        var counter = new RoleRunCounter(manifest, new Store(fixture.Root), "001");
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
        {
            try { counter.Reserve("Auditor"); counter.Reserve("Implementer"); return true; }
            catch (InvalidOperationException) { return false; }
        })));
        Assert.Equal(5, results.Count(ok => ok));
    }

    [Fact]
    public async Task CliRefusesAMissingEmptyOrMalformedOptionValueBeforeAnyStateOrAgentStarts()
    {
        using var fixture = new Fixture();
        var manifest = SaveManifest(fixture, Custom(fixture, new("custom-flow")));
        foreach (var args in new[]
        {
            new[] { "run", manifest, "001", "V1", "--max-role-runs" },
            new[] { "run", manifest, "001", "V1", "--max-role-runs", "" },
            new[] { "run", manifest, "001", "V1", "--max-role-runs", "Auditor=2," },
            new[] { "run-all", manifest, "V1", "--max-role-runs" },
            new[] { "run-all", manifest, "V1", "--max-role-runs=Auditor=2" },
        })
        {
            var (exitCode, output, error) = await Cli(args);
            var command = string.Join(' ', args);
            Assert.True(exitCode == 1, $"{command}: exit {exitCode}; {error}");
            Assert.True(error.StartsWith("InvalidDataException: --max-role-runs", StringComparison.Ordinal), $"{command}: {error}");
            Assert.True(output.Length == 0, $"{command}: {output}");
            Assert.False(Directory.Exists(Path.Combine(fixture.Root, ".spec-engine")), command);
        }
    }

    [Fact]
    public async Task CliAppliesRepeatedLimitsToManifestRolesIgnoringCaseAndRefusesUnknownRoles()
    {
        using var fixture = new Fixture();
        var manifest = SaveManifest(fixture, Custom(fixture, new("custom-flow", MaxRoleRuns: new() { ["Auditor"] = 9 })));

        var (exitCode, output, error) = await Cli("status", manifest, "--max-role-runs", "implementer=2", "--max-role-runs", "AUDITOR=3");
        Assert.True(exitCode == 0, error);
        using var status = JsonDocument.Parse(output);
        var usage = status.RootElement[0].GetProperty("roleRuns").EnumerateArray()
            .Select(item => (item.GetProperty("role").GetString()!, item.GetProperty("used").GetInt32(), item.GetProperty("limit").GetInt32())).ToArray();
        Assert.Equal([("Auditor", 0, 3), ("Implementer", 0, 2)], usage);

        var unknown = await Cli("status", manifest, "--max-role-runs", "Ninguem=1");
        Assert.Equal(1, unknown.ExitCode);
        Assert.Contains("papel inexistente em roleSets: Ninguem", unknown.Error);
    }

    // CopilotPath inexistente: se uma regressão deixar a execução prosseguir, nenhum agente real é iniciado.
    private static string SaveManifest(Fixture fixture, Manifest manifest)
    {
        var path = Path.Combine(fixture.Root, "manifest.json");
        File.WriteAllText(path, Json.Encode(manifest with { CopilotPath = Path.Combine(fixture.Root, "copilot-inexistente") }));
        return path;
    }

    private static async Task<(int ExitCode, string Output, string Error)> Cli(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SpecEngine.Cli.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Não foi possível iniciar a CLI.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("A CLI não terminou em 90 s: " + string.Join(' ', args));
        }
        return (process.ExitCode, await output, await error);
    }

    private sealed class PassingVerifier : IVerifier
    {
        public Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct) =>
            Task.FromResult(manifest.Verification.Select(v => new CommandResult(v.Id, 0, false, "ok", 1)).ToArray());
    }
}
