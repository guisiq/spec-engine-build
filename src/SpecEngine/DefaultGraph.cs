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
                new("addenda", GraphNodeType.Addendum),
                new("done", GraphNodeType.Decision),
            ],
            [
                new("implement", fastId, 10, new(Verdict: Verdict.Pass)),
                new("implement", "implement", 0),
                new(fastId, "review", 10, new(GateOk: true)),
                new(fastId, "implement", 0),
                new("review", heavyId, 10, new(Verdict: Verdict.Pass)),
                new("review", "implement", 0),
                new(heavyId, "addenda", 10, new(GateOk: true)),
                new(heavyId, "implement", 0),
                new("addenda", "done", 10, new(GateOk: true)),
                new("addenda", "implement", 0),
            ], MaxVisits: 20);
    }

    /// <summary>Manifesto sem roleSets, grafos ou objetivos declarados: o fluxo padrão embutido é usado.</summary>
    public static bool IsImplicit(Manifest manifest) =>
        (manifest.RoleSets is null or { Length: 0 }) &&
        (manifest.Graphs is null or { Length: 0 }) &&
        (manifest.Objectives is null or { Length: 0 });

    /// <summary>Completa o manifesto com o papel/grafo/middleware padrão quando ele não declara os seus; idempotente.</summary>
    public static Manifest Apply(Manifest manifest)
    {
        if (!IsImplicit(manifest)) return manifest;
        var writerTools = ToolBroker.Names;
        var readerTools = writerTools.Where(name => name != "files.write").ToArray();
        var roles = manifest.Roles?.GroupBy(role => role.Role).ToDictionary(group => group.Key, group => group.First()) ?? [];
        RoleDefinition CreateRole(Role id, RoleCapability[] capabilities, string[] tools)
        {
            var direct = roles.GetValueOrDefault(id);
            var fallback = id switch { Role.Repairer => roles.GetValueOrDefault(Role.Implementer), Role.Analyst => roles.GetValueOrDefault(Role.Architect), _ => null };
            var settings = direct ?? fallback;
            var model = settings?.Model;
            if (string.IsNullOrWhiteSpace(model)) model = manifest.Model;
            if (string.IsNullOrWhiteSpace(model)) model = "mai-code-2";
            return new(id.ToString(), capabilities, tools, OutputSchemaRegistry.Default, model,
                settings?.Escalation, settings?.MaxAiCredits, settings?.Experimental ?? false);
        }

        var roleSet = new RoleSetDefinition(RoleSetId,
        [
            CreateRole(Role.Implementer, [RoleCapability.Read, RoleCapability.Write, RoleCapability.Verify], writerTools),
            CreateRole(Role.Repairer, [RoleCapability.Read, RoleCapability.Write, RoleCapability.Verify], writerTools),
            CreateRole(Role.Reviewer, [RoleCapability.Read, RoleCapability.Verify], readerTools),
            CreateRole(Role.Architect, [RoleCapability.Read, RoleCapability.Propose], readerTools),
            CreateRole(Role.Analyst, [RoleCapability.Read, RoleCapability.Propose], readerTools),
        ]);
        var required = manifest.Verification.Where(item => item.Required).ToArray();
        var fast = required.Where(item => item.Stage == GateStage.Fast).Select(item => item.Id).ToArray();
        var declaredHeavy = required.Where(item => item.Stage == GateStage.Heavy).Select(item => item.Id).ToArray();
        if (fast.Length == 0) fast = required.Select(item => item.Id).ToArray();
        var heavy = declaredHeavy.Length == 0 ? fast : declaredHeavy;
        return manifest with
        {
            RoleSets = [roleSet],
            Graphs = [Definition(fast, heavy, declaredHeavy.Length > 0)],
            Middleware = manifest.Middleware ?? LoopMiddlewareRegistry.DefaultDefinitions(),
            Execution = (manifest.Execution ?? new()) with { DefaultGraph = manifest.Execution?.DefaultGraph ?? Id },
        };
    }
}

public static class GraphExecutorDefaults
{
    public static Task<GraphExecutionResult> ExecuteDefaultAsync(this GraphExecutor executor, Manifest manifest, SpecDefinition spec, CancellationToken ct) =>
        executor.ExecuteAsync(DefaultGraph.Apply(manifest), DefaultGraph.Id, spec, ct);
}
