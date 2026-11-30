using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace SpecEngine;

public sealed record TraceEntry(string RunId, string ObjectiveId, string? SpecId, string? GraphId, string? NodePath, string Kind, DateTimeOffset At, JsonElement Data);
public sealed record TraceRun(string ObjectiveId, string RunId, string SpecId, string GraphId, string? WorkloadProfile, string? TaskFamily, string? ObjectiveRunId, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt = null, string? State = null);
public sealed record TraceFile(string ObjectiveId, string RunId, string Path, string Hash, long Bytes, DateTimeOffset UpdatedAt);
public sealed record TraceSearchHit(string ObjectiveId, string RunId, string Path, int Line, string Text);

/// <summary>
/// Trace = payload e telemetria por execução (corpos redigidos de prompts/ferramentas, uso de créditos, diffs, resumo final), para análise e otimização do harness.
/// O fluxo de controle (nós, arestas, rejeições, invocações, intenção/confirmação de ferramentas com hashes) vive só no journal (<see cref="Store.Event"/>).
/// As duas fontes se ligam por <c>runId</c>/<c>executionId</c>, <c>nodePath</c> e <c>callId</c>; nenhum fato é gravado nos dois.
/// </summary>
public sealed class TraceStore
{
    private static readonly Regex JsonSecret = new(@"(?i)(?<prefix>['""]?(?:password|secret|token|apikey|api_key)['""]?\s*[:=]\s*['""]?)(?<value>[^\s'"",}\]]+)", RegexOptions.Compiled);
    private static readonly JsonSerializerOptions Compact = new(Json.Options) { WriteIndented = false };
    private static readonly ConcurrentDictionary<string, object> AppendGates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentQueue<(DateTimeOffset At, string Line)> buffered = new();
    private readonly ConcurrentDictionary<string, TraceRun> runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, decimal> credits = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> deadlineOutcomes = new(StringComparer.Ordinal);
    private readonly string root;

    public TraceStore(string workspace) { root = Path.Combine(Path.GetFullPath(workspace), ".spec-engine", "traces"); Directory.CreateDirectory(root); }

    public TraceRun Begin(Manifest manifest, SpecDefinition spec, string graphId, string runId, bool deferWrite = false)
    {
        var objective = manifest.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal)); var graph = (manifest.Graphs ?? []).FirstOrDefault(g => g.Id == graphId); var objectiveId = objective?.Id ?? spec.Id;
        var run = new TraceRun(objectiveId, runId, spec.Id, graphId, objective?.WorkloadProfile ?? graph?.WorkloadProfile, objective?.TaskFamily ?? graph?.TaskFamily, objective?.RunId ?? runId, DateTimeOffset.UtcNow);
        runs[runId] = run;
        if (deferWrite)
        {
            var at = run.StartedAt;
            buffered.Enqueue((at, EncodeLine(objectiveId, runId, "RunStarted", JsonSerializer.Serialize(run, Compact), graphId, spec.Id, null, at)));
        }
        else
        {
            Directory.CreateDirectory(RunDirectory(objectiveId, runId)); WriteAtomicLight(MetadataPath(objectiveId, runId), Redaction.Encode(run)); Append(objectiveId, runId, "RunStarted", run, graphId, spec.Id);
        }
        return run;
    }

    public void AddCredits(string runId, decimal amount) { if (amount != 0) credits.AddOrUpdate(runId, amount, (_, current) => current + amount); }
    public void AddDeadlineOutcome(string runId) => deadlineOutcomes.AddOrUpdate(runId, 1, (_, current) => current + 1);

    public void Buffer(Manifest manifest, SpecDefinition spec, string runId, string kind, object data, string? graphId = null, string? nodePath = null)
    {
        var objective = ObjectiveId(manifest, spec);
        var at = DateTimeOffset.UtcNow;
        var line = EncodeLine(objective, runId, kind, JsonSerializer.Serialize(data, Compact), graphId, spec.Id, nodePath, at);
        buffered.Enqueue((at, line));
    }

    /// <summary>Corpos redigidos de E/S de ferramenta. O journal guarda só os hashes da mesma chamada (<c>callId</c>).</summary>
    public void Tool(Manifest manifest, SpecDefinition spec, string runId, string name, string arguments, string? result, long elapsedMs, bool failed, string? error = null, string? graphId = null, string? nodePath = null, string? callId = null)
    {
        JsonElement parsedArguments; try { parsedArguments = Json.Decode<JsonElement>(arguments); } catch (JsonException) { parsedArguments = Json.Decode<JsonElement>(Json.Encode(new { raw = arguments })); }
        var payload = new { callId, tool = name, arguments = parsedArguments, result = result is null ? null : Sanitize(result), elapsedMs, failed, error = error is null ? null : Sanitize(error) };
        AppendRaw(ObjectiveId(manifest, spec), runId, failed ? "ToolFailed" : "ToolCompleted", JsonSerializer.Serialize(payload, Compact), graphId, spec.Id, nodePath);
    }

    public void Complete(Manifest manifest, SpecDefinition spec, Store store, string runId, string graphId, GraphExecutionResult? result, Exception? failure, long elapsedMs)
    {
        var objective = ObjectiveId(manifest, spec);
        var gateResults = result is null ? [] : GateResults(result.NodeResults).ToArray();
        var llmCredits = credits.TryRemove(runId, out var spent) ? spent : 0m;
        var deadlineOutcomeCount = deadlineOutcomes.TryRemove(runId, out var outcomes) ? outcomes : 0;
        var deadlineCommands = gateResults.Count(g => g.ExitCode == 3 || (g.TimedOut && g.Output.Contains("deadline", StringComparison.OrdinalIgnoreCase)));
        var stopReason = failure is not null ? "Falhou" : AllNodeResults(result?.NodeResults ?? []).Any(n => n.Outcome == LoopOutcome.PausedByDeadline) ? "PausedByDeadline" : result?.TerminalNode ?? "Concluido";
        var entries = new List<(DateTimeOffset At, string Line)>(buffered.Count + 1);
        while (buffered.TryDequeue(out var item)) entries.Add(item);
        var completedAt = DateTimeOffset.UtcNow;
        var completedData = JsonSerializer.Serialize(new { result, error = failure is null ? null : Sanitize(failure.Message), stopReason, elapsedMs, llmCreditsSpent = llmCredits, wallMilliseconds = elapsedMs, gateWallMilliseconds = gateResults.Sum(g => g.ElapsedMs), gateFailures = gateResults.Count(g => g.ExitCode != 0 || g.TimedOut), deadlinePauseMilliseconds = gateResults.Where(g => g.ExitCode == 3).Sum(g => g.ElapsedMs), deadlinePauseCount = deadlineOutcomeCount + deadlineCommands, pausedByDeadline = deadlineOutcomeCount > 0 || deadlineCommands > 0 }, Compact);
        entries.Add((completedAt, EncodeLine(objective, runId, failure is null ? "RunCompleted" : "RunFailed", completedData, graphId, spec.Id, null, completedAt)));
        AppendLines(Path.Combine(RunDirectory(objective, runId), "trace.jsonl"), entries.OrderBy(e => e.At).Select(e => e.Line));
        var metadataPath = MetadataPath(objective, runId);
        if (runs.TryRemove(runId, out var run) || (File.Exists(metadataPath) && (run = Json.Decode<TraceRun>(File.ReadAllText(metadataPath))) is not null))
        {
            var state = failure is not null ? "Falhou" : result?.Split is not null || stopReason == "PausedByDeadline" ? stopReason : "Concluido";
            WriteAtomicLight(metadataPath, Redaction.Encode(run with { FinishedAt = completedAt, State = state }));
        }
    }

    public TraceFile[] List(string? objectiveId = null, string? runId = null, int skip = 0, int limit = 100) { ValidatePagination(skip, limit); return ListCore(objectiveId, runId, skip, limit); }

    public string Read(string objectiveId, string runId, string path, int offset = 0, int limit = 32000)
    {
        ValidateId(objectiveId); ValidateId(runId); var relative = path.Replace('\\', '/'); var prefix = objectiveId + "/" + runId + "/"; if (relative.StartsWith(prefix, StringComparison.Ordinal)) relative = relative[prefix.Length..];
        var directory = Path.GetFullPath(RunDirectory(objectiveId, runId)); var full = Path.GetFullPath(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new UnauthorizedAccessException("Traço fora do diretório da execução."); if (!File.Exists(full)) throw new FileNotFoundException("Traço inexistente.", relative); var text = File.ReadAllText(full); if (offset < 0 || offset > text.Length || limit is < 1 or > 32000) throw new InvalidDataException("Leitura de traço inválida."); return Sanitize(text.Substring(offset, Math.Min(limit, text.Length - offset)));
    }

    public TraceSearchHit[] Search(string query, string? objectiveId = null, string? runId = null, int skip = 0, int limit = 50)
    {
        ValidatePagination(skip, limit); ValidateOptionalId(objectiveId); ValidateOptionalId(runId); if (string.IsNullOrWhiteSpace(query)) return []; var hits = new List<TraceSearchHit>();
        foreach (var file in ListCore(objectiveId, runId, 0, null)) { var full = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar)); foreach (var (line, index) in File.ReadLines(full).Select((line, index) => (line, index))) if (line.Contains(query, StringComparison.OrdinalIgnoreCase)) hits.Add(new(file.ObjectiveId, file.RunId, file.Path, index + 1, Sanitize(line.Length > 2000 ? line[..2000] : line))); }
        return hits.OrderBy(h => h.Path, StringComparer.Ordinal).ThenBy(h => h.Line).Skip(skip).Take(limit).ToArray();
    }

    private TraceFile[] ListCore(string? objectiveId, string? runId, int skip, int? limit)
    {
        ValidateOptionalId(objectiveId); ValidateOptionalId(runId); if (!Directory.Exists(root)) return [];
        var query = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Where(path => !path.EndsWith(".tmp", StringComparison.Ordinal) && !path.EndsWith(".lock", StringComparison.Ordinal)).Select(path => { var relative = Path.GetRelativePath(root, path).Replace('\\', '/'); var parts = relative.Split('/'); return new TraceFile(parts[0], parts[1], relative, Identity.FileHash(path), new FileInfo(path).Length, File.GetLastWriteTimeUtc(path)); }).Where(f => (objectiveId is null || f.ObjectiveId == objectiveId) && (runId is null || f.RunId == runId)).OrderByDescending(f => f.UpdatedAt).ThenBy(f => f.Path, StringComparer.Ordinal).Skip(skip); return (limit.HasValue ? query.Take(limit.Value) : query).ToArray();
    }

    private static string Sanitize(string text) { if (string.IsNullOrWhiteSpace(text)) return text; try { var node = JsonNode.Parse(text); if (node is not null) Clean(node); return node?.ToJsonString(Compact) ?? text; } catch (JsonException) { return SanitizePlain(text); } }
    private static void Clean(JsonNode node)
    {
        if (node is JsonObject obj) foreach (var key in obj.Select(p => p.Key).ToArray()) { if (Sensitive(key)) obj[key] = "[REDACTED]"; else if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text)) obj[key] = SanitizeString(text); else if (obj[key] is { } child) Clean(child); }
        else if (node is JsonArray array) for (var i = 0; i < array.Count; i++) { if (array[i] is JsonValue value && value.TryGetValue<string>(out var text)) array[i] = SanitizeString(text); else if (array[i] is { } child) Clean(child); }
    }
    private static string SanitizeString(string text) { try { var nested = JsonNode.Parse(text); if (nested is not null && nested is JsonObject or JsonArray) { Clean(nested); return nested.ToJsonString(Compact); } } catch (JsonException) { } return SanitizePlain(text); }
    private static string SanitizePlain(string text) => JsonSecret.Replace(Redaction.Apply(text), match => match.Groups["prefix"].Value + "[REDACTED]");
    private static bool Sensitive(string key) { var normalized = new string(key.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()); return normalized is "password" or "secret" or "token" or "apikey" or "authorization" or "credential" or "credentials"; }
    private static string ObjectiveId(Manifest manifest, SpecDefinition spec) => manifest.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal))?.Id ?? spec.Id;
    private string RunDirectory(string objectiveId, string runId) => Path.Combine(root, Paths.Id(objectiveId), Paths.Id(runId));
    private string MetadataPath(string objectiveId, string runId) => Path.Combine(RunDirectory(objectiveId, runId), "run.json");
    private void Append(string objectiveId, string runId, string kind, object data, string? graphId = null, string? specId = null, string? nodePath = null) => AppendRaw(objectiveId, runId, kind, JsonSerializer.Serialize(data, Compact), graphId, specId, nodePath);
    private void AppendRaw(string objectiveId, string runId, string kind, string data, string? graphId = null, string? specId = null, string? nodePath = null) => AppendLine(Path.Combine(RunDirectory(objectiveId, runId), "trace.jsonl"), EncodeLine(objectiveId, runId, kind, data, graphId, specId, nodePath, DateTimeOffset.UtcNow));
    private static string EncodeLine(string objectiveId, string runId, string kind, string data, string? graphId, string? specId, string? nodePath, DateTimeOffset at) { var node = Json.Decode<JsonElement>(Redaction.Encode(Json.Decode<JsonElement>(data))); return JsonSerializer.Serialize(new TraceEntry(runId, objectiveId, specId, graphId, nodePath, kind, at, node), Compact); }
    private static void WriteAtomicLight(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp"; try { File.WriteAllText(temp, text, new UTF8Encoding(false)); var gate = AppendGates.GetOrAdd(Path.GetFullPath(path), _ => new object()); lock (gate) File.Move(temp, path, true); } finally { if (File.Exists(temp)) File.Delete(temp); } }
    private static void AppendLine(string path, string text) => AppendLines(path, [text]);
    private static void AppendLines(string path, IEnumerable<string> lines)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); var values = lines as string[] ?? lines.ToArray(); if (values.Length == 0) return; var gate = AppendGates.GetOrAdd(Path.GetFullPath(path), _ => new object());
        lock (gate) { using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read); using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" }; foreach (var value in values) { writer.Write(value); writer.Write(writer.NewLine); } writer.Flush(); }
    }
    private static IEnumerable<CommandResult> GateResults(GraphNodeResult[] nodes) { foreach (var node in nodes) { foreach (var command in node.Commands ?? []) yield return command; if (node.SubgraphResult is not null) foreach (var command in GateResults(node.SubgraphResult.NodeResults)) yield return command; foreach (var branch in node.BranchResults ?? []) foreach (var command in GateResults(branch.Result.NodeResults)) yield return command; } }
    private static IEnumerable<GraphNodeResult> AllNodeResults(GraphNodeResult[] nodes) { foreach (var node in nodes) { yield return node; if (node.SubgraphResult is not null) foreach (var child in AllNodeResults(node.SubgraphResult.NodeResults)) yield return child; foreach (var branch in node.BranchResults ?? []) foreach (var child in AllNodeResults(branch.Result.NodeResults)) yield return child; } }
    private static void ValidatePagination(int skip, int limit) { if (skip < 0 || limit is < 1 or > 100) throw new InvalidDataException("Paginação inválida."); }
    private static void ValidateOptionalId(string? value) { if (value is not null) ValidateId(value); }
    private static void ValidateId(string value) => Paths.Id(value);
}
