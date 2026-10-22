using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace SpecEngine;

public sealed record DecisionRequest(string State, string Question, string[] Options);
public sealed record DecisionResult(string? SelectedOption, double[] Scores, bool Abstained, string ModelId, string? CalibrationVersion, string Reason);
public interface ILocalDecisionEngine { Task<DecisionResult> DecideAsync(DecisionRequest request, CancellationToken ct); }
public sealed class RuleDecisionEngine : ILocalDecisionEngine
{
    public Task<DecisionResult> DecideAsync(DecisionRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Exact identifiers only. Semantic decisions require a calibrated model.
        var match = request.Options.Where(o => request.State.Equals(o, StringComparison.OrdinalIgnoreCase)).ToArray();
        return Task.FromResult(new DecisionResult(match.Length == 1 ? match[0] : null,
            request.Options.Select(o => match.Length == 1 && o == match[0] ? 1.0 : 0.0).ToArray(), match.Length != 1,
            "exact-match-v1", null, match.Length == 1 ? "Identificador exato." : "Abstenção: requer inferência semântica."));
    }
}
public sealed class LocalHttpDecisionEngine : ILocalDecisionEngine, IDisposable
{
    private readonly HttpClient client;
    private readonly Uri endpoint;
    public LocalHttpDecisionEngine(Uri endpoint)
    {
        if (!endpoint.IsLoopback || endpoint.Scheme != "http") throw new ArgumentException("Endpoint precisa ser HTTP loopback.");
        this.endpoint = endpoint;
        client = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 65536 };
    }
    public async Task<DecisionResult> DecideAsync(DecisionRequest request, CancellationToken ct)
    {
        if (request.Options.Length is < 2 or > 32 || request.Options.Distinct().Count() != request.Options.Length || request.State.Length > 16000)
            throw new InvalidDataException("Requisição de decisão inválida.");
        try
        {
            using var response = await client.PostAsJsonAsync(endpoint, request, Json.Options, ct);
            response.EnsureSuccessStatusCode();
            var result = Json.Decode<DecisionResult>(await response.Content.ReadAsStringAsync(ct));
            if (result.Scores.Length != request.Options.Length || result.Scores.Any(x => !double.IsFinite(x) || x < 0 || x > 1) ||
                (!result.Abstained && !request.Options.Contains(result.SelectedOption)) || string.IsNullOrWhiteSpace(result.ModelId))
                throw new InvalidDataException("Resposta de decisão inválida.");
            // A provider without calibrated policy may report scores, never an autonomous selection.
            return result.CalibrationVersion is null ? result with { SelectedOption = null, Abstained = true, Reason = "Scores sem calibração validada." } : result;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException || ex is TaskCanceledException && !ct.IsCancellationRequested)
        { return new(null, new double[request.Options.Length], true, "fallback", null, ex.GetType().Name); }
    }
    public void Dispose() => client.Dispose();
}

public enum DecisionQuestionKind { Binary, Choice, Ordinal }
/// <summary>One named question over a shared state. Ordinal options are listed from lowest to highest.</summary>
public sealed record DecisionQuestion(string Name, DecisionQuestionKind Kind, string Question, string[] Options);
public sealed record DecisionBatch(string State, DecisionQuestion[] Questions, string[] ContextRefs, string PolicyVersion);
public sealed record NamedDecision(string Name, DecisionQuestionKind Kind, DecisionResult Result);
/// <summary>Model identity includes weights hash, quantization, runtime and prompt template; any change invalidates caches and calibration.</summary>
public sealed record ModelIdentity(string ModelId, string WeightsHash, string Quantization, string Runtime, string Template)
{
    [System.Text.Json.Serialization.JsonIgnore] public string Key => Identity.Text(Json.Encode(this));
}

public static class DecisionBatches
{
    /// <summary>Questions are answered sequentially with an independent budget per question; a failed question abstains without aborting the others.</summary>
    public static async Task<NamedDecision[]> DecideAllAsync(this ILocalDecisionEngine engine, DecisionBatch batch, CancellationToken ct)
    {
        if (batch.Questions.Length is 0 or > 16 || batch.Questions.Select(q => q.Name).Distinct(StringComparer.Ordinal).Count() != batch.Questions.Length)
            throw new InvalidDataException("Lote exige de 1 a 16 perguntas com nomes únicos.");
        var result = new List<NamedDecision>();
        foreach (var q in batch.Questions)
        {
            Paths.Id(q.Name);
            if (q.Kind == DecisionQuestionKind.Binary && q.Options.Length != 2) throw new InvalidDataException("Pergunta binária exige duas opções: " + q.Name);
            if (q.Options.Length < 2) throw new InvalidDataException("Pergunta exige ao menos duas opções: " + q.Name);
            DecisionResult answer;
            try { answer = await engine.DecideAsync(new(batch.State, q.Question, q.Options), ct); }
            catch (InvalidDataException ex) { answer = new(null, new double[q.Options.Length], true, "fallback", null, ex.Message); }
            result.Add(new(q.Name, q.Kind, answer));
        }
        return result.ToArray();
    }
}

/// <summary>Caches by request, model identity and configuration hash. Abstentions caused by fallback are never cached.</summary>
public sealed class CachingDecisionEngine(ILocalDecisionEngine inner, ModelIdentity model, string configHash, string? directory = null) : ILocalDecisionEngine
{
    private readonly Dictionary<string, DecisionResult> memory = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1, 1);
    public int Hits { get; private set; }
    public string KeyFor(DecisionRequest request) => Identity.Text(Json.Encode(request) + "\n" + model.Key + "\n" + configHash);
    public async Task<DecisionResult> DecideAsync(DecisionRequest request, CancellationToken ct)
    {
        var key = KeyFor(request);
        var file = directory is null ? null : Path.Combine(directory, key + ".json");
        await gate.WaitAsync(ct);
        try
        {
            if (memory.TryGetValue(key, out var cached)) { Hits++; return cached; }
            if (file is not null && File.Exists(file)) { cached = Json.Decode<DecisionResult>(File.ReadAllText(file)); memory[key] = cached; Hits++; return cached; }
        }
        finally { gate.Release(); }
        var result = await inner.DecideAsync(request, ct);
        if (result.ModelId == "fallback") return result;
        await gate.WaitAsync(ct);
        try { memory[key] = result; if (file is not null) Store.Atomic(file, Json.Encode(result)); }
        finally { gate.Release(); }
        return result;
    }
}

public sealed record EvaluationRow(string Id, string Expected, DecisionResult Actual, string? Group = null, string? Split = null,
    string[]? Options = null, double? LatencyMs = null, string? Input = null);
public sealed record ClassMetric(string Label, int Support, double Precision, double Recall, double F1);
public sealed record RiskCoveragePoint(double Coverage, double Risk);
public sealed record EvaluationSummary(int Count, int Answered, int Correct, double Coverage, double SelectiveAccuracy,
    double MacroF1 = 0, double? Brier = null, double? LatencyP95Ms = null, ClassMetric[]? Classes = null,
    Dictionary<string, Dictionary<string, int>>? Confusion = null, RiskCoveragePoint[]? RiskCoverage = null);

public static class OfflineEvaluation
{
    public const string Abstain = "<abstain>";
    public static EvaluationSummary Summarize(IEnumerable<EvaluationRow> input)
    {
        var rows = input.ToArray();
        if (rows.Select(r => r.Id).Distinct().Count() != rows.Length) throw new InvalidDataException("Casos duplicados.");
        var answered = rows.Count(r => !r.Actual.Abstained); var correct = rows.Count(r => !r.Actual.Abstained && r.Actual.SelectedOption == r.Expected);
        string Predicted(EvaluationRow r) => r.Actual.Abstained ? Abstain : r.Actual.SelectedOption ?? Abstain;
        var labels = rows.Select(r => r.Expected).Concat(rows.Select(Predicted)).Where(l => l != Abstain).Distinct().Order(StringComparer.Ordinal).ToArray();
        var classes = labels.Select(c =>
        {
            int tp = rows.Count(r => r.Expected == c && Predicted(r) == c), fp = rows.Count(r => r.Expected != c && Predicted(r) == c), fn = rows.Count(r => r.Expected == c && Predicted(r) != c);
            double p = tp + fp == 0 ? 0 : (double)tp / (tp + fp), rc = tp + fn == 0 ? 0 : (double)tp / (tp + fn);
            return new ClassMetric(c, tp + fn, p, rc, p + rc == 0 ? 0 : 2 * p * rc / (p + rc));
        }).ToArray();
        var confusion = rows.GroupBy(r => r.Expected, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.GroupBy(Predicted, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => x.Count()));
        // Brier only where scores form a distribution over the presented options; softmax over options is relative to that set.
        var brierRows = rows.Where(r => r.Options is { Length: > 0 } o && r.Actual.Scores.Length == o.Length && Math.Abs(r.Actual.Scores.Sum() - 1) < 1e-6).ToArray();
        double? brier = brierRows.Length == 0 ? null : brierRows.Average(r => r.Options!.Select((o, i) => Math.Pow(r.Actual.Scores[i] - (o == r.Expected ? 1 : 0), 2)).Sum());
        var latencies = rows.Where(r => r.LatencyMs is not null).Select(r => r.LatencyMs!.Value).Order().ToArray();
        double? p95 = latencies.Length == 0 ? null : latencies[Math.Max(0, (int)Math.Ceiling(0.95 * latencies.Length) - 1)];
        var ranked = rows.Where(r => !r.Actual.Abstained).OrderByDescending(r => r.Actual.Scores.DefaultIfEmpty(0).Max()).ThenBy(r => r.Id, StringComparer.Ordinal).ToArray();
        var curve = new List<RiskCoveragePoint>(); var errors = 0;
        for (var k = 1; k <= ranked.Length; k++)
        {
            if (ranked[k - 1].Actual.SelectedOption != ranked[k - 1].Expected) errors++;
            if (k == ranked.Length || k % Math.Max(1, ranked.Length / 20) == 0) curve.Add(new((double)k / rows.Length, (double)errors / k));
        }
        return new(rows.Length, answered, correct, rows.Length == 0 ? 0 : (double)answered / rows.Length, answered == 0 ? 0 : (double)correct / answered,
            classes.Length == 0 ? 0 : classes.Average(c => c.F1), brier, p95, classes, confusion, curve.ToArray());
    }
}

/// <summary>Detects leakage between development and test splits: shared groups (spec/period) and near-duplicate inputs.</summary>
public static class SplitValidator
{
    public static string[] Check(IEnumerable<EvaluationRow> input)
    {
        var rows = input.ToArray(); var problems = new List<string>();
        foreach (var r in rows.Where(r => r.Split is not ("dev" or "test") || string.IsNullOrWhiteSpace(r.Group)))
            problems.Add($"{r.Id}: split deve ser dev|test e group é obrigatório.");
        var valid = rows.Where(r => r.Split is "dev" or "test" && !string.IsNullOrWhiteSpace(r.Group)).ToArray();
        foreach (var g in valid.GroupBy(r => r.Group!, StringComparer.Ordinal).Where(g => g.Select(r => r.Split).Distinct().Count() > 1))
            problems.Add($"Grupo {g.Key} aparece em dev e test.");
        foreach (var d in valid.Where(r => r.Input is not null).GroupBy(r => NearDuplicateKey(r.Input!), StringComparer.Ordinal)
                     .Where(g => g.Select(r => r.Split).Distinct().Count() > 1))
            problems.Add("Quase duplicata entre dev e test: " + string.Join(", ", d.Select(r => r.Id).Order(StringComparer.Ordinal)));
        return problems.ToArray();
    }
    /// <summary>Lowercase, digits/hex collapsed, whitespace collapsed. Catches renumbered copies, not paraphrases.</summary>
    public static string NearDuplicateKey(string text) =>
        Regex.Replace(Regex.Replace(text.ToLowerInvariant(), "[0-9a-f]{8,}|\\d+", "#"), "\\s+", " ").Trim();
}
