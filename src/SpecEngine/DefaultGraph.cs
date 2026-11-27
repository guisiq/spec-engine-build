namespace SpecEngine;

public static class DefaultGraph
{
    public const string Id = "default-flow";
    public const string RoleSetId = "default";

    public static GraphDefinition Definition(string gateId) => new(
        Id, RoleSetId, "implement", ["done"],
        [
            new("implement", GraphNodeType.Agent, Role: "Implementer"),
            new("verify", GraphNodeType.Gate, VerifyIds: [gateId]),
            new("review", GraphNodeType.Agent, Role: "Reviewer"),
            new("final_verify", GraphNodeType.Gate, VerifyIds: [gateId]),
            new("done", GraphNodeType.Decision),
        ],
        [
            new("implement", "verify", 10, new(Verdict: Verdict.Pass)),
            new("implement", "implement", 0),
            new("verify", "review", 10, new(GateOk: true)),
            new("verify", "implement", 0),
            new("review", "final_verify", 10, new(Verdict: Verdict.Pass, OpenFindings: null)),
            new("review", "implement", 0),
            new("final_verify", "done", 10, new(GateOk: true)),
            new("final_verify", "implement", 0),
        ], MaxVisits: 20);

    public static Manifest ManifestWithDefaults(Manifest manifest)
    {
        var gate = manifest.Verification.First(v => v.Required).Id;
        var writerTools = ToolBroker.Names;
        var readerTools = ToolBroker.Names.Where(name => name != "files.write").ToArray();
        var roleSet = new RoleSetDefinition(RoleSetId,
        [
            new("Implementer", [RoleCapability.Read, RoleCapability.Write, RoleCapability.Verify], writerTools, "agent-result-v3", manifest.Model),
            new("Reviewer", [RoleCapability.Read, RoleCapability.Verify], readerTools, "agent-result-v3", manifest.Model),
        ]);
        return manifest with { RoleSets = [roleSet], Graphs = [Definition(gate)] };
    }
}

public static class GraphExecutorDefaults
{
    public static Task<GraphExecutionResult> ExecuteDefaultAsync(this GraphExecutor executor, Manifest manifest, SpecDefinition spec, CancellationToken ct) =>
        executor.ExecuteAsync(DefaultGraph.ManifestWithDefaults(manifest), DefaultGraph.Id, spec, ct);
}
