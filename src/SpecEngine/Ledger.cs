using System.Text.RegularExpressions;

namespace SpecEngine;

/// <summary>Requirement → finding → evidence trace for one spec. Keys are stable across attempts so repeated findings deduplicate.</summary>
public sealed class TaskLedger
{
    public const string FileName = "ledger.json";
    private readonly Store store;
    private readonly SpecDefinition spec;
    private readonly Dictionary<string, LedgerEntry> entries;

    public TaskLedger(Store store, SpecDefinition spec)
    {
        this.store = store; this.spec = spec;
        entries = (store.Read<LedgerEntry[]>(spec.Id, FileName) ?? []).ToDictionary(e => e.Key, StringComparer.Ordinal);
    }
    public LedgerEntry[] Entries => entries.Values.OrderBy(e => e.Key, StringComparer.Ordinal).ToArray();
    public LedgerEntry[] Open => Entries.Where(e => e.Status == FindingStatus.Open).ToArray();
    public Finding[] OpenFindings => Open.Select(e => new Finding(e.Key, e.CriterionId, e.Description, string.Join(", ", e.EvidenceRefs))).ToArray();

    /// <summary>Normalizes away volatile tokens (numbers, hashes, paths of temp dirs) so the same defect keeps its key.</summary>
    public static string Key(string criterionId, string description)
    {
        var normalized = Regex.Replace(description.ToLowerInvariant(), "[0-9a-f]{12,}|\\d+", "#");
        normalized = Regex.Replace(normalized, "\\s+", " ").Trim();
        return "F-" + Identity.Text(criterionId + "\n" + normalized)[..12];
    }

    /// <summary>Records the complete finding set produced by <paramref name="source"/>. Open entries of that source that were not reported again are resolved.</summary>
    public void Report(string source, IEnumerable<Finding> findings, string evidenceRef)
    {
        var now = DateTimeOffset.UtcNow; var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in findings)
        {
            var criterion = spec.Criteria.Any(c => c.Id == f.CriterionId) ? f.CriterionId : spec.Criteria[0].Id;
            var key = Key(criterion, f.Description); seen.Add(key);
            entries[key] = entries.TryGetValue(key, out var e)
                ? e with { Status = FindingStatus.Open, Occurrences = e.Occurrences + 1, ResolvedBy = null, UpdatedAt = now,
                    AgentIds = e.AgentIds.Append(f.Id).Distinct().ToArray(), EvidenceRefs = e.EvidenceRefs.Append(evidenceRef).Distinct().TakeLast(8).ToArray() }
                : new LedgerEntry(key, source, criterion, f.Description, [f.Id], [evidenceRef], FindingStatus.Open, 1, null, now, now);
        }
        foreach (var e in entries.Values.Where(e => e.Source == source && e.Status == FindingStatus.Open && !seen.Contains(e.Key)).ToArray())
            entries[e.Key] = e with { Status = FindingStatus.Resolved, ResolvedBy = evidenceRef, UpdatedAt = now };
        Save();
    }
    /// <summary>Completion closes every entry with the evidence of the passing review/final verification.</summary>
    public void ResolveAll(string evidenceRef)
    {
        foreach (var e in entries.Values.Where(e => e.Status == FindingStatus.Open).ToArray())
            entries[e.Key] = e with { Status = FindingStatus.Resolved, ResolvedBy = evidenceRef, UpdatedAt = DateTimeOffset.UtcNow };
        Save();
    }
    private void Save() => store.Write(spec.Id, FileName, Entries);
}
