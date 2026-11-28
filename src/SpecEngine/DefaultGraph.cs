namespace SpecEngine;

public static class DefaultGraph
{
    public const string Id = "default-flow";
    public const string RoleSetId = "default";

    public static GraphDefinition Definition(string gateId) => Definition([gateId], [gateId]);
    public static GraphDefinition Definition(string[] fastGateIds, string[] heavyGateIds, bool staged = false)
    {
        staged |= !fastGateIds.SequenceEqual(heavyGateIds, StringComparer.Ordinal);
        var fastId = staged ? "fast_verify" : "verify";
        var heavyId = staged ? "heavy_verify" : "final_verify";
        return new(
            Id, RoleSetId, "implement", ["done"],
            [
                new("implement", GraphNodeType.Agent, Role: "Implementer"),
                new(fastId, GraphNodeType.Gate, VerifyIds: fastGateIds),
                new("review", GraphNodeType.Agent, Role: "Reviewer"),
                new(heavyId, GraphNodeType.Gate, VerifyIds: heavyGateIds),
                new("done", GraphNodeType.Decision),
            ],
            [
                new("implement", fastId, 10, new(Verdict: Verdict.Pass)),
                new("implement", "implement", 0),
                new(fastId, "review", 10, new(GateOk: true)),
                new(fastId, "implement", 0),
                new("review", heavyId, 10, new(Verdict: Verdict.Pass)),
                new("review", "implement", 0),
                new(heavyId, "done", 10, new(GateOk: true)),
                new(heavyId, "implement", 0),
            ], MaxVisits: 20);
    }

    public static Manifest ManifestWithDefaults(Manifest manifest) => LegacyManifestAdapter.Adapt(manifest);
}

public static class GraphExecutorDefaults
{
    public static Task<GraphExecutionResult> ExecuteDefaultAsync(this GraphExecutor executor, Manifest manifest, SpecDefinition spec, CancellationToken ct) =>
        executor.ExecuteAsync(DefaultGraph.ManifestWithDefaults(manifest), DefaultGraph.Id, spec, ct);
}
