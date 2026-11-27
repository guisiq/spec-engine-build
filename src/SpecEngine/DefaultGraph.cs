namespace SpecEngine;

public static class DefaultGraph
{
    public const string Id = "default-flow";
    public const string RoleSetId = "default";

    public static GraphDefinition Definition(string gateId) => Definition([gateId], [gateId]);
    private static GraphDefinition Definition(string[] fastGateIds, string[] heavyGateIds) => new(
        Id, RoleSetId, "implement", ["done"],
        [
            new("implement", GraphNodeType.Agent, Role: "Implementer"),
            new("fast_verify", GraphNodeType.Gate, VerifyIds: fastGateIds),
            new("review", GraphNodeType.Agent, Role: "Reviewer"),
            new("heavy_verify", GraphNodeType.Gate, VerifyIds: heavyGateIds),
            new("done", GraphNodeType.Decision),
        ],
        [
            new("implement", "fast_verify", 10, new(Verdict: Verdict.Pass)),
            new("implement", "implement", 0),
            new("fast_verify", "review", 10, new(GateOk: true)),
            new("fast_verify", "implement", 0),
            new("review", "heavy_verify", 10, new(Verdict: Verdict.Pass)),
            new("review", "implement", 0),
            new("heavy_verify", "done", 10, new(GateOk: true)),
            new("heavy_verify", "implement", 0),
        ], MaxVisits: 20);

    public static Manifest ManifestWithDefaults(Manifest manifest)
    {
        var required = manifest.Verification.Where(v => v.Required).ToArray();
        var fast = required.Where(v => v.Stage == GateStage.Fast).Select(v => v.Id).ToArray();
        var heavy = required.Where(v => v.Stage == GateStage.Heavy).Select(v => v.Id).ToArray();
        if (fast.Length == 0) fast = [required[0].Id];
        if (heavy.Length == 0) heavy = fast;
        var writerTools = ToolBroker.Names; var readerTools = writerTools.Where(name => name != "files.write").ToArray();
        var roleSet = new RoleSetDefinition(RoleSetId,
        [
            new("Implementer", [RoleCapability.Read, RoleCapability.Write, RoleCapability.Verify], writerTools, "agent-result-v3", manifest.Model),
            new("Reviewer", [RoleCapability.Read, RoleCapability.Verify], readerTools, "agent-result-v3", manifest.Model),
        ]);
        return manifest with { RoleSets = [roleSet], Graphs = [Definition(fast, heavy)] };
    }
}

public static class GraphExecutorDefaults
{
    public static Task<GraphExecutionResult> ExecuteDefaultAsync(this GraphExecutor executor, Manifest manifest, SpecDefinition spec, CancellationToken ct) =>
        executor.ExecuteAsync(DefaultGraph.ManifestWithDefaults(manifest), DefaultGraph.Id, spec, ct);
}
