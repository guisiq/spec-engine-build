using System.Collections.Concurrent;
using System.Text.Json;

namespace SpecEngine;

public sealed record HarnessMetrics(double PassRate, decimal CreditsSpent, int TotalRetries, double WallSeconds, int GateFailures);
public sealed record HarnessCandidateCost(decimal CreationCredits = 0, double CreationWallSeconds = 0, decimal ValidationCredits = 0, double ValidationWallSeconds = 0);
public sealed record HarnessObservation(string RunId, string ObjectiveId, string? WorkloadProfile, string? TaskFamily, HarnessMetrics Metrics, DateTimeOffset At, bool Reused = false);
public sealed record HarnessSnapshot(string HarnessHash, string? ParentHarnessHash, string ObjectiveId, string? WorkloadProfile, string? TaskFamily, HarnessMetrics Metrics, HarnessCandidateCost CandidateCost, HarnessObservation[] Observations, DateTimeOffset CreatedAt, string ConfigurationHash)
{
    public string Version => HarnessHash;
    public bool Equals(HarnessSnapshot? other) => other is not null && HarnessHash == other.HarnessHash && ParentHarnessHash == other.ParentHarnessHash && ObjectiveId == other.ObjectiveId && WorkloadProfile == other.WorkloadProfile && TaskFamily == other.TaskFamily && Metrics == other.Metrics && CandidateCost == other.CandidateCost && Observations.SequenceEqual(other.Observations) && CreatedAt == other.CreatedAt && ConfigurationHash == other.ConfigurationHash;
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(HarnessHash, StringComparer.Ordinal); hash.Add(ParentHarnessHash, StringComparer.Ordinal); hash.Add(ObjectiveId, StringComparer.Ordinal); hash.Add(WorkloadProfile, StringComparer.Ordinal); hash.Add(TaskFamily, StringComparer.Ordinal); hash.Add(Metrics); hash.Add(CandidateCost);
        foreach (var observation in Observations) hash.Add(observation);
        hash.Add(CreatedAt); hash.Add(ConfigurationHash, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
public sealed record ParetoRegression(bool PassRateRegression, bool Dominated, string[] DominatedBy, HarnessMetrics Baseline, HarnessMetrics Candidate);

public static class ParetoFrontier
{
    public static HarnessSnapshot[] Calculate(IEnumerable<HarnessSnapshot> snapshots)
    {
        var values = snapshots.ToArray();
        return values.Where(candidate => !values.Any(other => !ReferenceEquals(candidate, other) && other.HarnessHash != candidate.HarnessHash && Dominates(other.Metrics, candidate.Metrics)))
            .OrderBy(s => s.HarnessHash, StringComparer.Ordinal).ToArray();
    }

    public static bool Dominates(HarnessMetrics left, HarnessMetrics right)
    {
        var noWorse = left.PassRate >= right.PassRate && left.CreditsSpent <= right.CreditsSpent && left.TotalRetries <= right.TotalRetries && left.WallSeconds <= right.WallSeconds && left.GateFailures <= right.GateFailures;
        var strictlyBetter = left.PassRate > right.PassRate || left.CreditsSpent < right.CreditsSpent || left.TotalRetries < right.TotalRetries || left.WallSeconds < right.WallSeconds || left.GateFailures < right.GateFailures;
        return noWorse && strictlyBetter;
    }

    public static ParetoRegression Compare(HarnessSnapshot candidate, HarnessSnapshot active, IEnumerable<HarnessSnapshot> archive)
    {
        var values = archive.Concat([candidate, active]).GroupBy(s => s.HarnessHash, StringComparer.Ordinal).Select(g => g.Last()).ToArray();
        var dominators = values.Where(x => x.HarnessHash != candidate.HarnessHash && Dominates(x.Metrics, candidate.Metrics)).Select(x => x.HarnessHash).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new(candidate.Metrics.PassRate < active.Metrics.PassRate, dominators.Length > 0, dominators, active.Metrics, candidate.Metrics);
    }
}

public sealed class HarnessArchive
{
    private static readonly JsonSerializerOptions Compact = new(Json.Options) { WriteIndented = false };
    private static readonly ConcurrentDictionary<string, object> AppendGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly string root;
    public HarnessArchive(string workspace)
    {
        root = Path.Combine(Path.GetFullPath(workspace), ".spec-engine", "harness-archive");
        Directory.CreateDirectory(Path.Combine(root, "snapshots"));
    }

    public static string ConfigurationHash(Manifest manifest, string graphId)
    {
        manifest = ManifestComposition.Resolve(manifest);
        GraphValidator.Validate(manifest);
        var graph = (manifest.Graphs ?? []).Single(g => g.Id == graphId);
        var roleSet = (manifest.RoleSets ?? []).Single(r => r.Id == graph.RoleSet);
        var roles = roleSet.Roles.Where(r => graph.Nodes.Where(n => n.Type == GraphNodeType.Agent).Any(n => n.EffectiveRole == r.Id)).OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
        var value = new { graph, roles, middleware = graph.Middleware ?? manifest.Middleware, loop = manifest.Loop, parallelism = graph.Parallelism ?? manifest.Parallelism, scripts = manifest.SandboxImage, imports = manifest.Imports };
        return Identity.Text(Json.Encode(value) + (manifest.Prompts is { Count: > 0 } prompts ? Json.Encode(prompts.OrderBy(p => p.Key, StringComparer.Ordinal).ToDictionary()) : ""));
    }

    public HarnessSnapshot Snapshot(Manifest manifest, string graphId, string objectiveId, HarnessMetrics metrics, string? parentHarnessHash = null, string? workloadProfile = null, string? taskFamily = null, HarnessCandidateCost? candidateCost = null, HarnessObservation[]? observations = null)
    {
        ValidateMetrics(metrics);
        var cost = candidateCost ?? new();
        var evidence = observations ?? [];
        ValidateCost(cost);
        var configurationHash = ConfigurationHash(manifest, graphId);
        var hashInput = new { configurationHash, objectiveId = Paths.Id(objectiveId), workloadProfile, taskFamily, parentHarnessHash, metrics, cost, observations = evidence };
        var hash = Identity.Text(Json.Encode(hashInput));
        return new(hash, parentHarnessHash, Paths.Id(objectiveId), workloadProfile, taskFamily, metrics, cost, evidence, DateTimeOffset.UtcNow, configurationHash);
    }

    public HarnessSnapshot Append(HarnessSnapshot snapshot)
    {
        Paths.Id(snapshot.ObjectiveId);
        ValidateMetrics(snapshot.Metrics);
        ValidateCost(snapshot.CandidateCost);
        if (!IsHash(snapshot.HarnessHash) || !IsHash(snapshot.ConfigurationHash)) throw new InvalidDataException("Hash de harness inválido.");
        if (snapshot.ParentHarnessHash is not null && Read(snapshot.ParentHarnessHash) is null) throw new InvalidDataException("Snapshot pai inexistente.");
        foreach (var observation in snapshot.Observations)
        {
            if (string.IsNullOrWhiteSpace(observation.RunId) || string.IsNullOrWhiteSpace(observation.ObjectiveId)) throw new InvalidDataException("Observação de harness inválida.");
            ValidateMetrics(observation.Metrics);
        }
        var encoded = Json.Encode(snapshot);
        var path = SnapshotPath(snapshot.HarnessHash);
        lock (AppendGates.GetOrAdd(Path.GetFullPath(path), _ => new object()))
        {
            if (File.Exists(path))
            {
                if (File.ReadAllText(path) != encoded) throw new InvalidOperationException("Arquivo de harness é append-only; o hash existente não pode ser substituído.");
                return snapshot;
            }
            Store.Atomic(path, encoded);
            AppendLine(Path.Combine(root, "archive.jsonl"), JsonSerializer.Serialize(new { snapshot.HarnessHash, snapshot.ParentHarnessHash, snapshot.ObjectiveId, snapshot.WorkloadProfile, snapshot.TaskFamily, snapshot.CandidateCost, snapshot.CreatedAt }, Compact));
        }
        return snapshot;
    }

    public HarnessSnapshot[] List(string? objectiveId = null, string? workloadProfile = null, string? taskFamily = null)
    {
        if (objectiveId is not null) Paths.Id(objectiveId);
        return Directory.EnumerateFiles(Path.Combine(root, "snapshots"), "*.json")
            .Select(path => Json.Decode<HarnessSnapshot>(File.ReadAllText(path)))
            .Where(s => (objectiveId is null || s.ObjectiveId == objectiveId) && (workloadProfile is null || s.WorkloadProfile == workloadProfile) && (taskFamily is null || s.TaskFamily == taskFamily))
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.HarnessHash, StringComparer.Ordinal).ToArray();
    }

    public HarnessSnapshot? Read(string harnessHash)
    {
        if (!IsHash(harnessHash)) throw new InvalidDataException("Hash de harness inválido.");
        var path = SnapshotPath(harnessHash);
        return File.Exists(path) ? Json.Decode<HarnessSnapshot>(File.ReadAllText(path)) : null;
    }

    public HarnessSnapshot[] Frontier(string? objectiveId = null, string? workloadProfile = null, string? taskFamily = null) => ParetoFrontier.Calculate(List(objectiveId, workloadProfile, taskFamily));
    public ParetoRegression Compare(HarnessSnapshot candidate, HarnessSnapshot active) => ParetoFrontier.Compare(candidate, active, List(workloadProfile: candidate.WorkloadProfile, taskFamily: candidate.TaskFamily));
    public HarnessSnapshot[] ComparableEvidence(string workloadProfile, string? taskFamily = null) => List(workloadProfile: workloadProfile, taskFamily: taskFamily);

    private string SnapshotPath(string hash) => Path.Combine(root, "snapshots", hash + ".json");
    private static bool IsHash(string value) => value.Length is >= 8 and <= 128 && value.All(char.IsLetterOrDigit);
    private static void ValidateMetrics(HarnessMetrics metrics)
    {
        if (double.IsNaN(metrics.PassRate) || double.IsInfinity(metrics.PassRate) || metrics.PassRate is < 0 or > 1 || metrics.CreditsSpent < 0 || metrics.TotalRetries < 0 || double.IsNaN(metrics.WallSeconds) || double.IsInfinity(metrics.WallSeconds) || metrics.WallSeconds < 0 || metrics.GateFailures < 0) throw new InvalidDataException("Métricas do harness inválidas.");
    }
    private static void ValidateCost(HarnessCandidateCost cost)
    {
        if (cost.CreationCredits < 0 || cost.ValidationCredits < 0 || double.IsNaN(cost.CreationWallSeconds) || double.IsInfinity(cost.CreationWallSeconds) || cost.CreationWallSeconds < 0 || double.IsNaN(cost.ValidationWallSeconds) || double.IsInfinity(cost.ValidationWallSeconds) || cost.ValidationWallSeconds < 0) throw new InvalidDataException("Custos do candidato inválidos.");
    }
    private static void AppendLine(string path, string text)
    {
        var gate = AppendGates.GetOrAdd(Path.GetFullPath(path), _ => new object());
        lock (gate)
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)) { NewLine = "\n" };
            writer.Write(text); writer.Write(writer.NewLine); writer.Flush(); stream.Flush(true);
        }
    }
}
