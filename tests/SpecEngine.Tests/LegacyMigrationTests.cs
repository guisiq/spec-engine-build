using SpecEngine;
using SpecEngine.Cli;
using Xunit;

namespace SpecEngine.Tests;

public sealed class LegacyMigrationTests
{
    [Fact]
    public void AdapterProjectsAllFiveRolesAndPreservesContractHash()
    {
        using var fixture = new Fixture();
        var legacy = fixture.Manifest with { Roles = [new(Role.Implementer, "legacy-model"), new(Role.Reviewer, "review-model")] };
        var before = Engine.ContractHash(legacy, legacy.Specs[0]);

        var migrated = LegacyManifestAdapter.Adapt(legacy);

        Assert.True(LegacyManifestAdapter.IsLegacy(legacy));
        Assert.False(LegacyManifestAdapter.IsLegacy(migrated));
        Assert.Equal(before, Engine.ContractHash(migrated, migrated.Specs[0]));
        var roles = GraphValidator.Roles(migrated, DefaultGraph.RoleSetId);
        Assert.Equal(["Analyst", "Architect", "Implementer", "Repairer", "Reviewer"], roles.Keys.Order().ToArray());
        Assert.Equal("legacy-model", roles["Repairer"].Model);
        Assert.Equal("review-model", roles["Reviewer"].Model);
        Assert.Equal(["implement", "verify", "review", "final_verify", "done"], migrated.Graphs![0].Nodes.Select(node => node.Id));
        Assert.NotEmpty(migrated.Middleware!);
        Engine.Validate(migrated);
    }

    [Fact]
    public void AdapterIsIdempotentAndRetainsV2Configuration()
    {
        using var fixture = new Fixture();
        var v2 = DefaultGraph.ManifestWithDefaults(fixture.Manifest) with { Objectives = [new("objective", "goal", DefaultGraph.Id, ["001"])] };
        var adapted = LegacyManifestAdapter.Adapt(v2);
        Assert.Same(v2.RoleSets, adapted.RoleSets);
        Assert.Same(v2.Graphs, adapted.Graphs);
        Assert.Same(v2.Objectives, adapted.Objectives);
    }

    [Fact]
    public async Task MigrationCliRoutesAllCommandsAndValidatesBaseV2Template()
    {
        using var fixture = new Fixture();
        var role = new RoleDefinition("Implementer", [RoleCapability.Read], [], "agent-result-v3", "test");
        var graph = new GraphDefinition("objective-flow", "r", "done", ["done"], [new("done", GraphNodeType.Decision)], []);
        var manifest = fixture.Manifest with
        {
            RoleSets = [new("r", [role])],
            Graphs = [graph],
            Objectives = [new("objective", "goal", graph.Id, [fixture.Manifest.Specs[0].Id])],
            Middleware = []
        };
        var path = Path.Combine(fixture.Root, "manifest.json");
        File.WriteAllText(path, Json.Encode(manifest));
        Environment.ExitCode = 0;

        Assert.True(await HarnessMigrationCli.TryRunAsync(["graph-validate", path], default));
        Assert.True(await HarnessMigrationCli.TryRunAsync(["run-objective", path, "objective", "--no-web"], default));
        Assert.True(await HarnessMigrationCli.TryRunAsync(["harness-archive", path, "list"], default));
        Assert.True(await HarnessMigrationCli.TryRunAsync(["reconcile-writes", path, fixture.Manifest.Specs[0].Id], default));
        Assert.Equal(0, Environment.ExitCode);

        var template = Path.Combine(FindRepositoryRoot(), "templates", "orchestrator", "manifest.v2.base.json");
        Assert.True(await HarnessMigrationCli.TryRunAsync(["graph-validate", template], default));
    }

    [Fact]
    public void ArchiveRollbackIsExplicitAndAudited()
    {
        using var fixture = new Fixture();
        var archive = new HarnessArchive(fixture.Root);
        var snapshot = new HarnessSnapshot("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null, "objective", null, null,
            new HarnessMetrics(1, 1, 0, 1, 0), new(), [], DateTimeOffset.UtcNow, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        archive.Append(snapshot);

        var selected = HarnessArchiveMigration.Rollback(archive, fixture.Root, snapshot.HarnessHash);

        Assert.Equal(snapshot, selected);
        Assert.Contains(snapshot.HarnessHash, File.ReadAllText(Path.Combine(fixture.Root, ".spec-engine", "harness-archive", "active.json")));
        Assert.Contains("ManualRollback", File.ReadAllText(Path.Combine(fixture.Root, ".spec-engine", "harness-archive", "rollbacks.jsonl")));
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "SpecEngine.sln"))) current = current.Parent;
        return current?.FullName ?? throw new DirectoryNotFoundException("Raiz do repositório não encontrada.");
    }
}
