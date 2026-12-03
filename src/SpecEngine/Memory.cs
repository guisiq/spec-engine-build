using System.Text;
using System.Text.RegularExpressions;

namespace SpecEngine;

public sealed record MemoryHit(MemoryRecord Record, double Score);
internal sealed record CheckedMemory(MemoryRecord Record, string[] Errors);

/// <summary>
/// Controller-owned memory. Agents only propose; the catalog validates source identity and decides status.
/// Non-lesson proposals become Verified only when their spec completes with sources unchanged; lessons stay
/// hypotheses until promoted with external evaluation evidence.
/// </summary>
public sealed class MemoryCatalog
{
    public const string FileName = "memory.json";
    internal static string? BatchError(int count) => count > 16 ? "Exige no máximo 16 propostas de memória." : null;
    private readonly string workspace;
    private readonly string? path;
    private readonly Manifest? manifest;
    private readonly List<MemoryRecord> records;
    private readonly object sync = new();

    /// <summary>In-memory catalog (tests and ad hoc search over inputs).</summary>
    public MemoryCatalog(string workspace) { this.workspace = Path.GetFullPath(workspace); records = []; }
    /// <summary>Catalog persisted in the engine store; callers must hold the single-writer lock to mutate it.</summary>
    public MemoryCatalog(Store store, string workspace) : this(workspace)
    {
        path = Path.Combine(store.Root, FileName);
        if (File.Exists(path)) records.AddRange(Json.Decode<MemoryRecord[]>(File.ReadAllText(path)));
    }
    public MemoryCatalog(Store store, Manifest manifest) : this(store, manifest.Workspace) => this.manifest = manifest;
    public IReadOnlyList<MemoryRecord> Records { get { lock (sync) return records.ToArray(); } }

    public void Add(MemoryEntry entry)
    {
        Paths.Id(entry.Id);
        var now = DateTimeOffset.UtcNow;
        lock (sync) Upsert(new MemoryRecord(entry.Id, MemoryKind.Fact, entry.SpecId, entry.Statement, [new(entry.Source, entry.SourceHash)], Authority.CurrentSpec,
            entry.Verified ? MemoryStatus.Verified : MemoryStatus.Proposed, [], entry.Supersedes, "controller", null, null, null, now, now));
    }

    /// <summary>Valida e registra propostas dos agentes. <paramref name="sourceRoot"/> é a raiz onde as fontes existem (worktree isolada de um ramo); o padrão é o workspace do catálogo.</summary>
    public MemoryRecord[] Propose(string specId, Role role, string executionId, IEnumerable<MemoryProposal> proposals, string? sourceRoot = null)
    {
        var batch = proposals.ToArray();
        if (BatchError(batch.Length) is { } error) throw new InvalidDataException(error);
        lock (sync) return Register(Check(specId, role.ToString(), executionId, batch, sourceRoot ?? workspace, new(manifest?.HashIgnore, manifest?.AppendOnlySources, manifest), null));
    }

    internal CheckedMemory[] Check(string specId, string role, string executionId, MemoryProposal[] proposals, string root, SourceValidation policy, string? graph)
    {
        if (proposals.Length == 0) return [];
        var known = Records.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        return proposals.Select(p =>
        {
            // Modelos costumam preencher campo opcional com "null" ou vazio; isso equivale a ausência.
            if (string.IsNullOrWhiteSpace(p.Supersedes) || p.Supersedes.Trim().Equals("null", StringComparison.OrdinalIgnoreCase))
                p = p with { Supersedes = null };
            var now = DateTimeOffset.UtcNow;
            var statement = p.Statement?.Trim() ?? "";
            var id = "M-" + Identity.Text(specId + "\n" + p.Kind + "\n" + Normalize(statement))[..12];
            var sources = p.Sources ?? [];
            var errors = ProposalErrors(p).ToList();
            if (p.Supersedes is not null && !known.Contains(p.Supersedes)) errors.Add("Supersedes referencia memória inexistente: " + p.Supersedes);
            foreach (var source in sources)
                if (policy.Check(root, source) is { } problem) errors.Add(problem);
            var authority = sources.Length > 0 && sources.All(s => s.Path?.StartsWith("evidence/", StringComparison.Ordinal) == true) ? Authority.Evidence : Authority.CurrentSpec;
            known.Add(id);
            return new CheckedMemory(new(id, p.Kind, specId, statement, sources, authority, errors.Count == 0 ? MemoryStatus.Proposed : MemoryStatus.Invalid,
                p.ValidFor ?? [], p.Supersedes, role + ":" + executionId, errors.Count == 0 ? null : string.Join("\n", errors), p.Condition, p.Action, now, now, graph), errors.ToArray());
        }).ToArray();
    }

    internal static IEnumerable<string> ProposalErrors(MemoryProposal p)
    {
        if (string.IsNullOrWhiteSpace(p.Statement) || p.Statement.Length > 2000) yield return "Enunciado vazio ou acima de 2000 caracteres.";
        if (p.Sources is null or { Length: 0 or > 8 }) yield return "Exige de 1 a 8 referências de fonte.";
        if (p.Kind == MemoryKind.Lesson && (string.IsNullOrWhiteSpace(p.Condition) || string.IsNullOrWhiteSpace(p.Action))) yield return "Lição exige condição e ação.";
    }

    internal MemoryRecord[] Register(CheckedMemory[] proposals)
    {
        if (proposals.Length == 0) return [];
        var created = new List<MemoryRecord>();
        lock (sync)
        {
            foreach (var (record, errors) in proposals)
            {
                var existing = records.FirstOrDefault(r => r.Id == record.Id);
                if (existing is { Status: MemoryStatus.Verified } && errors.Length == 0) { created.Add(existing); continue; }
                Upsert(record); created.Add(record);
            }
            Save();
        }
        return created.ToArray();
    }
    /// <summary>Called by the controller after DONE: proposals whose sources are unchanged become verified; superseded records are retired.</summary>
    public int PromoteOnCompletion(string specId, string evidenceRef)
    {
        lock (sync)
        {
            var promoted = 0;
            foreach (var r in records.Where(r => r.SpecId == specId && r.Status == MemoryStatus.Proposed && r.Kind != MemoryKind.Lesson).ToArray())
            {
                if (!SourcesValid(r)) { Upsert(r with { Status = MemoryStatus.Invalid, StatusReason = "Fonte alterada antes da conclusão.", UpdatedAt = DateTimeOffset.UtcNow }); continue; }
                Upsert(r with { Status = MemoryStatus.Verified, StatusReason = "Conclusão " + evidenceRef, UpdatedAt = DateTimeOffset.UtcNow }); promoted++;
                Retire(r);
            }
            Save(); return promoted;
        }
    }
    /// <summary>Lesson promotion happens offline and requires an evaluation artifact inside the workspace.</summary>
    public MemoryRecord PromoteLesson(string id, string evaluationRef)
    {
        lock (sync)
        {
            var r = records.SingleOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException(id);
            if (r.Kind != MemoryKind.Lesson || r.Status != MemoryStatus.Proposed) throw new InvalidOperationException("Somente lições propostas podem ser promovidas.");
            if (!File.Exists(Paths.Inside(workspace, evaluationRef))) throw new FileNotFoundException(evaluationRef);
            if (!SourcesValid(r)) throw new InvalidOperationException("Fontes da lição mudaram; reavalie.");
            var promoted = r with { Status = MemoryStatus.Verified, StatusReason = "Avaliação " + evaluationRef + " " + Identity.FileHash(Paths.Inside(workspace, evaluationRef)), UpdatedAt = DateTimeOffset.UtcNow };
            Upsert(promoted); Retire(promoted); Save(); return promoted;
        }
    }
    private void Retire(MemoryRecord r)
    {
        if (r.Supersedes is null) return;
        var old = records.FirstOrDefault(x => x.Id == r.Supersedes);
        if (old is not null) Upsert(old with { Status = MemoryStatus.Superseded, StatusReason = "Substituída por " + r.Id, UpdatedAt = DateTimeOffset.UtcNow });
    }

    /// <summary>Structured filter, then lexical ranking weighted by authority; stale sources are excluded and duplicates collapsed.</summary>
    public MemoryHit[] Query(string specId, string query, MemoryKind[]? kinds = null, int limit = 8)
    {
        var terms = Terms(query);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return Records.Where(r => r.SpecId == specId && r.Status == MemoryStatus.Verified && (kinds is null || kinds.Contains(r.Kind)) && SourcesValid(r))
            .Select(r =>
            {
                var text = Terms(r.Statement + " " + string.Join(' ', r.Sources.Select(s => s.Path)) + " " + string.Join(' ', r.ValidFor) + " " + r.Condition);
                var hits = terms.Count(text.Contains);
                return new MemoryHit(r, hits == 0 ? 0 : hits + (4 - (int)r.Authority) * 0.25 + (r.Kind == MemoryKind.Decision ? 0.5 : 0));
            })
            .Where(h => h.Score > 0 || terms.Count == 0)
            .OrderByDescending(h => h.Score).ThenByDescending(h => h.Record.UpdatedAt).ThenBy(h => h.Record.Id, StringComparer.Ordinal)
            .Where(h => seen.Add(Normalize(h.Record.Statement)))
            .Take(Math.Clamp(limit, 1, 64)).ToArray();
    }
    public MemoryRecord[] Search(string specId, string query, int limit = 8) => Query(specId, query, null, limit).Select(h => h.Record).ToArray();
    public MemoryRecord[] ActiveDecisions(string specId) => Records
        .Where(r => r.SpecId == specId && r.Kind == MemoryKind.Decision && r.Status == MemoryStatus.Verified && SourcesValid(r))
        .OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();

    private bool SourcesValid(MemoryRecord r)
    {
        var graph = manifest?.Graphs?.FirstOrDefault(g => g.Id == r.SourceGraph);
        var policy = new SourceValidation(graph?.HashIgnore ?? manifest?.HashIgnore, manifest?.AppendOnlySources, manifest);
        return r.Sources.Length > 0 && r.Sources.All(s => policy.Check(workspace, s) is null);
    }
    private void Upsert(MemoryRecord r)
    {
        var i = records.FindIndex(x => x.Id == r.Id);
        if (i >= 0) records[i] = r with { CreatedAt = records[i].CreatedAt }; else records.Add(r);
    }
    private void Save() { if (path is not null) Store.Atomic(path, Json.Encode(records.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray())); }
    public static HashSet<string> Terms(string text) => Regex.Split(text.ToLowerInvariant(), "[^\\p{L}\\p{Nd}_-]+")
        .Where(t => t.Length >= 3).ToHashSet(StringComparer.Ordinal);
    private static string Normalize(string s) => Regex.Replace(s.ToLowerInvariant(), "\\s+", " ").Trim();
}

/// <summary>Legacy input shape kept for callers that index raw files.</summary>
public sealed record MemoryEntry(string Id, string SpecId, string Statement, string Source, string SourceHash, bool Verified, string? Supersedes = null);
