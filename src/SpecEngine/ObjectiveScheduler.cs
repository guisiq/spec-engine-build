namespace SpecEngine;

public sealed class ObjectiveScheduler(GraphExecutor executor, ParallelismDefinition? settings = null)
{
    public async Task<IReadOnlyDictionary<string, GraphExecutionResult>> ExecuteAsync(Manifest manifest, string objectiveId, CancellationToken ct)
    {
        manifest = ManifestComposition.Resolve(manifest); GraphValidator.Validate(manifest);
        var objective = (manifest.Objectives ?? []).SingleOrDefault(x => x.Id == objectiveId) ?? throw new InvalidOperationException($"Objetivo nao declarado: {objectiveId}.");
        var specs = manifest.Specs.Where(s => objective.Specs.Contains(s.Id, StringComparer.Ordinal)).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var branches = objective.Specs.Select(id =>
        {
            var spec = specs[id];
            var roots = manifest.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(manifest, id))
                .Distinct(StringComparer.Ordinal).Select(root => Paths.Inside(manifest.Workspace, root))
                .Concat((manifest.ExternalRoots ?? []).Where(root => root.Writable).Select(root => Paths.ExternalDirectory(manifest, root))).ToArray();
            return new DagBranch<GraphExecutionResult>(id, spec.Dependencies.Where(specs.ContainsKey).ToArray(), roots, token => executor.ExecuteAsync(manifest, objective.Graph, spec, token));
        });
        var policy = settings ?? manifest.Parallelism ?? new ParallelismDefinition();
        return await new DagScheduler(policy).RunAsync(branches, ct);
    }
}
