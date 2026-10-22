namespace SpecEngine;

/// <summary>Orders the specs of one scope for sequential execution (dependencies first, manifest order as tie-break).</summary>
public static class SpecSequence
{
    public static SpecDefinition[] Plan(Manifest m, string scope, string? from = null, string? to = null)
    {
        var inScope = m.Specs.Where(s => s.Scope == scope).ToArray();
        if (inScope.Length == 0) throw new InvalidOperationException("Nenhuma spec com scope " + scope + " no manifesto.");
        var index = inScope.Select((s, i) => (s.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        var ordered = new List<SpecDefinition>(); var placed = new HashSet<string>(StringComparer.Ordinal);
        while (ordered.Count < inScope.Length)
        {
            var next = inScope.FirstOrDefault(s => !placed.Contains(s.Id) && s.Dependencies.All(d => !index.ContainsKey(d) || placed.Contains(d)))
                ?? throw new InvalidOperationException("Ciclo de dependências entre specs do scope " + scope + ".");
            ordered.Add(next); placed.Add(next.Id);
        }
        var start = from is null ? 0 : ordered.FindIndex(s => s.Id == from);
        var end = to is null ? ordered.Count - 1 : ordered.FindIndex(s => s.Id == to);
        if (start < 0) throw new InvalidOperationException("--from não pertence ao scope: " + from);
        if (end < 0) throw new InvalidOperationException("--to não pertence ao scope: " + to);
        if (end < start) throw new InvalidOperationException("--to precede --from na sequência.");
        return ordered.GetRange(start, end - start + 1).ToArray();
    }

    /// <summary>A spec already concluded with a completion proof is skipped; the engine revalidates it as a dependency.</summary>
    public static bool IsDone(Store store, string specId) =>
        store.Read<RunState>(specId, "state.json")?.Phase == Phase.Done && store.Read<Completion>(specId, "done.json") is not null;
}
