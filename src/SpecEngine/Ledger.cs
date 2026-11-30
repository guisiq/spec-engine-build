using System.Text.RegularExpressions;

namespace SpecEngine;

/// <summary>
/// Fonte única dos achados de uma spec (requisito → achado → evidência). Chaves estáveis entre tentativas deduplicam achados repetidos.
/// Estado, brief do próximo agente, guarda <c>openFindings</c> e conclusão leem daqui; nada duplica achados fora do ledger.
/// </summary>
public sealed class TaskLedger
{
    public const string FileName = "ledger.json";
    private const int EvidenceChars = 4000;
    private readonly object sync = new();
    private readonly Store store;
    private readonly SpecDefinition spec;
    private readonly Dictionary<string, LedgerEntry> entries;

    public TaskLedger(Store store, SpecDefinition spec)
    {
        this.store = store; this.spec = spec;
        entries = (store.Read<LedgerEntry[]>(spec.Id, FileName) ?? []).ToDictionary(e => e.Key, StringComparer.Ordinal);
    }
    public LedgerEntry[] Entries { get { lock (sync) return entries.Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToArray(); } }
    public LedgerEntry[] Open => Entries.Where(e => e.Status == FindingStatus.Open).ToArray();
    /// <summary>Achados abertos cuja última fonte foi <paramref name="source"/>.</summary>
    public LedgerEntry[] OpenBy(string? source) => Open.Where(e => e.Source == source).ToArray();
    public Finding[] OpenFindings => Open.Select(ToFinding).ToArray();
    public static Finding ToFinding(LedgerEntry e) => new(e.Key, e.CriterionId, e.Description, e.Evidence.Length > 0 ? e.Evidence : string.Join(", ", e.EvidenceRefs));

    /// <summary>Normalizes away volatile tokens (numbers, hashes, paths of temp dirs) so the same defect keeps its key.</summary>
    public static string Key(string criterionId, string description)
    {
        var normalized = Regex.Replace(description.ToLowerInvariant(), "[0-9a-f]{12,}|\\d+", "#");
        normalized = Regex.Replace(normalized, "\\s+", " ").Trim();
        return "F-" + Identity.Text(criterionId + "\n" + normalized)[..12];
    }

    /// <summary>
    /// Registra o conjunto completo de achados de <paramref name="source"/>. Achados abertos dessa fonte (ou de <paramref name="alsoResolve"/>,
    /// usado por revisores, cujo relatório vale para quem veio antes) que não foram relatados de novo são resolvidos.
    /// Um achado reenviado com o id que o ledger emitiu reaproveita a mesma entrada.
    /// </summary>
    public void Report(string source, IEnumerable<Finding> findings, string evidenceRef, params string[] alsoResolve)
    {
        lock (sync)
        {
            var now = DateTimeOffset.UtcNow; var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in findings)
            {
                var criterion = spec.Criteria.Any(c => c.Id == f.CriterionId) ? f.CriterionId : spec.Criteria[0].Id;
                var key = source.StartsWith("handoff@", StringComparison.Ordinal) ? "F-" + Identity.Text(source + "\n" + f.Id)[..12]
                    : entries.ContainsKey(f.Id) ? f.Id : Key(criterion, f.Description); seen.Add(key);
                var evidence = Redaction.Apply(f.Evidence); if (evidence.Length > EvidenceChars) evidence = evidence[..EvidenceChars];
                entries[key] = entries.TryGetValue(key, out var e)
                    ? e with { Source = source, Description = f.Description, Evidence = evidence, Status = FindingStatus.Open, Occurrences = e.Occurrences + 1, ResolvedBy = null, UpdatedAt = now,
                        AgentIds = e.AgentIds.Append(f.Id).Distinct().ToArray(), EvidenceRefs = e.EvidenceRefs.Append(evidenceRef).Distinct().TakeLast(8).ToArray() }
                    : new LedgerEntry(key, source, criterion, f.Description, [f.Id], [evidenceRef], FindingStatus.Open, 1, null, now, now, evidence);
            }
            foreach (var e in entries.Values.Where(e => e.Status == FindingStatus.Open && !seen.Contains(e.Key) && (e.Source == source || alsoResolve.Contains(e.Source))).ToArray())
                entries[e.Key] = e with { Status = FindingStatus.Resolved, ResolvedBy = evidenceRef, UpdatedAt = now };
            Save();
        }
    }
    /// <summary>Move os achados abertos de <paramref name="from"/> para <paramref name="to"/>, preservando as chaves, para que o próximo nó do grafo os receba e resolva.</summary>
    public void Transfer(string from, string to, string evidenceRef, string descriptionPrefix = "")
    {
        lock (sync)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var e in entries.Values.Where(e => e.Status == FindingStatus.Open && e.Source == from).ToArray())
                entries[e.Key] = e with { Source = to, Description = descriptionPrefix + e.Description, UpdatedAt = now, EvidenceRefs = e.EvidenceRefs.Append(evidenceRef).Distinct().TakeLast(8).ToArray() };
            Save();
        }
    }
    /// <summary>Completion closes every entry with the evidence of the passing review/final verification.</summary>
    public void ResolveAll(string evidenceRef)
    {
        lock (sync)
        {
            foreach (var e in entries.Values.Where(e => e.Status == FindingStatus.Open).ToArray())
                entries[e.Key] = e with { Status = FindingStatus.Resolved, ResolvedBy = evidenceRef, UpdatedAt = DateTimeOffset.UtcNow };
            Save();
        }
    }
    private void Save() => store.Write(spec.Id, FileName, entries.Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToArray());
}
