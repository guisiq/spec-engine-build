namespace SpecEngine;

public enum IsolationMode { DisjointRoots, GitWorktree }
public enum FanInMode { All, Quorum, FirstPass }
public sealed record ParallelismDefinition(int MaxConcurrency = 1, IsolationMode IsolationMode = IsolationMode.DisjointRoots, bool FailFast = false);

public sealed record DagBranch<T>(string Id, string[] Dependencies, string[] WritableRoots, Func<CancellationToken, Task<T>> Run);

public sealed class DagScheduler(ParallelismDefinition? settings = null)
{
    private readonly ParallelismDefinition policy = settings ?? new();
    public async Task<IReadOnlyDictionary<string, T>> RunAsync<T>(IEnumerable<DagBranch<T>> source, CancellationToken ct = default)
    {
        var pending = source.ToList(); var all = pending.ToDictionary(x => x.Id, StringComparer.Ordinal);
        if (policy.MaxConcurrency < 1 || all.Count != pending.Count || pending.Any(x => x.Dependencies.Any(d => !all.ContainsKey(d)))) throw new InvalidDataException("DAG invalido.");
        var done = new Dictionary<string, T>(StringComparer.Ordinal); var active = new Dictionary<string, Task<T>>(StringComparer.Ordinal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            while (pending.Count > 0 || active.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var item in pending.ToArray())
                {
                    if (active.Count >= policy.MaxConcurrency || !item.Dependencies.All(done.ContainsKey)) continue;
                    if (policy.IsolationMode == IsolationMode.DisjointRoots && active.Keys.Any(id => RootsOverlap(item.WritableRoots, all[id].WritableRoots))) continue;
                    active[item.Id] = item.Run(stop.Token); pending.Remove(item);
                }
                if (active.Count == 0) throw new InvalidDataException("DAG contem ciclo ou dependencia inexistente.");
                var finished = await Task.WhenAny(active.Values); var pair = active.First(x => ReferenceEquals(x.Value, finished)); active.Remove(pair.Key);
                try { done[pair.Key] = await finished; }
                catch when (policy.FailFast) { stop.Cancel(); await DrainAsync(); throw; }
                catch { await DrainAsync(); throw; }
            }
            return done;
        }
        catch { stop.Cancel(); await DrainAsync(); throw; }

        async Task DrainAsync()
        {
            if (active.Count == 0) return;
            try { await Task.WhenAll(active.Values); } catch { }
            active.Clear();
        }
    }
    public static bool RootsOverlap(IEnumerable<string> left, IEnumerable<string> right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var l = left.Select(Normalize).ToArray(); var r = right.Select(Normalize).ToArray();
        return l.Any(a => r.Any(b => a.Equals(b, comparison) || a.StartsWith(b + Path.DirectorySeparatorChar, comparison) || b.StartsWith(a + Path.DirectorySeparatorChar, comparison)));
    }
    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
