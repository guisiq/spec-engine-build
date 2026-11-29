using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpecEngine;

public enum ToolEffect { Read, Compute, Write }
public sealed record ToolDescriptor(string Name, string Args, ToolEffect Effect, string Description, string Version = "1");

public static partial class Redaction
{
    [GeneratedRegex("(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,}|(?i:bearer)\\s+[A-Za-z0-9._~+/\\-]{16,}=*|(?i:(password|secret|token|apikey|api_key))\\s*[=:]\\s*\\S+)")]
    private static partial Regex Secret();
    public static string Apply(string text) => Secret().Replace(text, "[REDACTED]");
    public static string Encode(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, Json.Options)!; Clean(node); return node.ToJsonString(Json.Options);
        static void Clean(System.Text.Json.Nodes.JsonNode node)
        {
            if (node is System.Text.Json.Nodes.JsonObject obj)
                foreach (var key in obj.Select(p => p.Key).ToArray())
                {
                    if (Sensitive(key)) obj[key] = "[REDACTED]";
                    else if (obj[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)) obj[key] = Apply(s);
                    else if (obj[key] is { } child) Clean(child);
                }
            else if (node is System.Text.Json.Nodes.JsonArray array)
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s)) array[i] = Apply(s);
                    else if (array[i] is { } child) Clean(child);
                }
        }
        static bool Sensitive(string key)
        {
            var normalized = new string(key.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            return normalized is "password" or "secret" or "token" or "apikey" or "authorization" or "credential" or "credentials";
        }
    }
}

public sealed class ToolBroker(Manifest manifest, SpecDefinition spec, Role role, Store store, string executionId, ILocalDecisionEngine? decisions = null, MemoryCatalog? memory = null, int maxCalls = 100)
{
    private int calls;
    private readonly ReadLedger? deliveries = ContextSettings.For(manifest).DedupReads ? new ReadLedger() : null;
    private readonly SemaphoreSlim gate = new(1, 1);
    public Func<string, string, CancellationToken, Func<Task<string>>, Task<string>>? Middleware { get; init; }
    private static readonly ToolDescriptor[] All = AgentToolContracts.BrokerDescriptors();
    private bool Available(ToolDescriptor d) => (!d.Name.StartsWith("decision.", StringComparison.Ordinal) || decisions is not null) && (!d.Name.StartsWith("runs.", StringComparison.Ordinal) || role is Role.Analyst or Role.Architect) && (!d.Name.StartsWith("scripts.", StringComparison.Ordinal) || WorkspaceScripts.Roles.Contains(role)) && (!d.Name.StartsWith("diagnostics.", StringComparison.Ordinal) || WorkspaceDiagnostics.Roles.Contains(role));
    public ToolDescriptor[] Catalog => All.Where(Available).Where(d => d.Effect != ToolEffect.Write || role is Role.Implementer or Role.Repairer).ToArray();
    public static readonly string[] Names = All.Select(d => d.Name).ToArray();
    public object Describe() => new { tools = Catalog.Select(d => new { name = d.Name, args = d.Args, effect = d.Effect.ToString().ToLowerInvariant(), d.Description, d.Version }) };
    public ToolDescriptor Descriptor(string name) => All.SingleOrDefault(d => d.Name == name && Available(d)) ?? throw new InvalidDataException("Ferramenta desconhecida ou indisponivel: " + name);
    public void Event(string kind, object data) => store.Event(executionId, kind, data, spec.Id);
    /// <summary>Marca arquivos já embutidos integralmente no prompt (context pack) como entregues, para que files.read os deduplique.</summary>
    public void Preloaded(IEnumerable<string> relatives) { if (deliveries is null) return; foreach (var relative in relatives) { var full = Paths.Inside(manifest.Workspace, relative); deliveries.Reset(relative, Identity.FileHash(full), File.ReadAllText(full).Length); } }

    public async Task<string> CallAsync(string name, string arguments, CancellationToken ct, ScriptDeclaration? script = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (++calls > maxCalls) throw new InvalidOperationException("Orcamento de ferramentas esgotado.");
            var descriptor = Descriptor(name);
            if (descriptor.Effect == ToolEffect.Write && role is not (Role.Implementer or Role.Repairer)) throw new UnauthorizedAccessException("Papel somente leitura.");
            if (script is not null && !script.Capabilities.Contains(descriptor.Effect)) throw new UnauthorizedAccessException($"Script {script.Profile} nao declarou capacidade {descriptor.Effect}.");
            var args = Json.Decode<JsonElement>(arguments);
            var callId = Guid.NewGuid().ToString("N");
            var target = args.TryGetProperty("path", out var p) ? p.GetString() : null;
            store.Event(executionId, "ToolIntent", new { callId, name, version = descriptor.Version, effect = descriptor.Effect, target, argsHash = Identity.Text(arguments), arguments = Json.Decode<JsonElement>(Redaction.Encode(args)), role, script = script?.Hash }, spec.Id);
            Telemetry.ToolCalls.Add(1, new KeyValuePair<string, object?>("tool", name)); var watch = Stopwatch.StartNew();
            try
            {
                var result = Middleware is null ? await ExecuteAsync(name, args, ct) : await Middleware(name, arguments, ct, () => ExecuteAsync(name, args, ct));
                store.Event(executionId, "ToolCompleted", new { callId, name, resultHash = Identity.Text(result), elapsedMs = watch.ElapsedMilliseconds }, spec.Id);
                new TraceStore(manifest.Workspace).Tool(manifest, spec, executionId, name, arguments, result, watch.ElapsedMilliseconds, false);
                return result;
            }
            catch (Exception ex)
            {
                Telemetry.ToolFailures.Add(1, new KeyValuePair<string, object?>("tool", name));
                store.Event(executionId, "ToolFailed", new { callId, name, error = Redaction.Apply(ex.Message), elapsedMs = watch.ElapsedMilliseconds }, spec.Id);
                new TraceStore(manifest.Workspace).Tool(manifest, spec, executionId, name, arguments, null, watch.ElapsedMilliseconds, true, ex.Message);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private async Task<string> ExecuteAsync(string name, JsonElement args, CancellationToken ct)
    {
        var traces = new TraceStore(manifest.Workspace);
        switch (name)
        {
            case "traces.list": return Redaction.Encode(traces.List(Optional(args, "objectiveId"), Optional(args, "runId"), Int(args, "skip", 0), Int(args, "limit", 100)));
            case "traces.read": return Json.Encode(new { content = traces.Read(Required(args, "objectiveId"), Required(args, "runId"), Required(args, "path"), Int(args, "offset", 0), Int(args, "limit", 32000)) });
            case "traces.search": return Redaction.Encode(traces.Search(Required(args, "query"), Optional(args, "objectiveId"), Optional(args, "runId"), Int(args, "skip", 0), Int(args, "limit", 50)));
            case "harness.list": return Json.Encode(new HarnessArchive(manifest.Workspace).List(Optional(args, "objectiveId"), Optional(args, "workloadProfile"), Optional(args, "taskFamily")));
            case "harness.read": { var snapshot = new HarnessArchive(manifest.Workspace).Read(Required(args, "harnessHash")); return snapshot is null ? Json.Encode(new { found = false }) : Json.Encode(new { found = true, snapshot }); }
            case "harness.frontier": return Json.Encode(new HarnessArchive(manifest.Workspace).Frontier(Optional(args, "objectiveId"), Optional(args, "workloadProfile"), Optional(args, "taskFamily")));
            case "harness.compare": { var archive = new HarnessArchive(manifest.Workspace); var candidate = archive.Read(Required(args, "candidateHash")) ?? throw new FileNotFoundException("Snapshot candidato inexistente."); var active = archive.Read(Required(args, "activeHash")) ?? throw new FileNotFoundException("Snapshot ativo inexistente."); if (candidate.WorkloadProfile != active.WorkloadProfile || candidate.TaskFamily != active.TaskFamily) throw new InvalidDataException("Comparacao exige o mesmo workloadProfile e taskFamily."); return Json.Encode(archive.Compare(candidate, active)); }
            case "orchestrator.describe": return Redaction.Encode(ExecutionHistory.Describe(manifest, spec, store));
            case "runs.history": { var skip = Int(args, "skip", 0); var limit = Int(args, "limit", 10); if (skip < 0 || limit is < 1 or > 20) throw new InvalidDataException("Paginacao invalida: skip >= 0, limit 1..20."); return Redaction.Encode(ExecutionHistory.History(store, spec.Id, skip, limit)); }
            case "runs.inspect": return Redaction.Encode(ExecutionHistory.Inspect(store, spec.Id, Required(args, "executionId")));
            case "tools.search": { var terms = MemoryCatalog.Terms(Required(args, "query")); return Json.Encode(Catalog.Where(d => terms.Count == 0 || terms.Any(t => (d.Name + " " + d.Description).Contains(t, StringComparison.OrdinalIgnoreCase))).Select(d => new { d.Name, effect = d.Effect.ToString().ToLowerInvariant() })); }
            case "tools.describe": return Json.Encode(this.DescribeStructuredTool(Required(args, "name")));
            case "scripts.run": return await WorkspaceScripts.RunAsync(manifest, spec, executionId, role, args, ct);
            case "diagnostics.run": return await WorkspaceDiagnostics.RunAsync(manifest, spec, executionId, role, args, ct);
            case "verify.last":
            {
                var maxChars = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("maxChars", out var mc) ? Math.Clamp(mc.GetInt32(), 1000, 32000) : 16000; var runs = Path.Combine(store.SpecDir(spec.Id), "runs"); var latest = Directory.Exists(runs) ? Directory.EnumerateFiles(runs, "verification.json", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null; if (latest is null) return Json.Encode(new { found = false }); var results = Json.Decode<CommandResult[]>(File.ReadAllText(latest)); var budget = maxChars / Math.Max(1, results.Length);
                return Json.Encode(new { found = true, at = File.GetLastWriteTimeUtc(latest), results = results.Select(r => { var output = Redaction.Apply(r.Output); var lines = output.Split('\n').Select(l => l.TrimEnd('\r')); var errors = string.Join('\n', lines.Where(l => Regex.IsMatch(l, @"\berror\b|\bFAIL|\bFalh|\bfailed\b|Com falha", RegexOptions.IgnoreCase)).Distinct().Take(80)); if (errors.Length > budget / 2) errors = errors[..(budget / 2)]; var tailLength = Math.Min(output.Length, budget - errors.Length); return new { r.Id, r.ExitCode, r.TimedOut, r.ElapsedMs, errors, tail = output[^tailLength..] }; }) });
            }
            case "decision.decide": { var request = new DecisionRequest(Required(args, "state"), Required(args, "question"), args.GetProperty("options").EnumerateArray().Select(o => o.GetString() ?? "").ToArray()); return Json.Encode(await decisions!.DecideAsync(request, ct)); }
            case "decision.batch":
            {
                var questions = args.GetProperty("questions").EnumerateArray().Select(q => new DecisionQuestion(q.GetProperty("name").GetString() ?? "", Enum.TryParse<DecisionQuestionKind>(q.GetProperty("kind").GetString(), true, out var kind) && Enum.IsDefined(kind) ? kind : throw new InvalidDataException("kind deve ser Binary, Choice ou Ordinal."), q.GetProperty("question").GetString() ?? "", q.GetProperty("options").EnumerateArray().Select(o => o.GetString() ?? "").ToArray())).ToArray();
                var refs = args.TryGetProperty("contextRefs", out var r) ? r.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : []; var policy = args.TryGetProperty("policyVersion", out var pv) ? pv.GetString() ?? "" : ""; return Json.Encode(await decisions!.DecideAllAsync(new DecisionBatch(Required(args, "state"), questions, refs, policy), ct));
            }
            case "memory.search":
            {
                var query = Required(args, "query"); var limit = args.TryGetProperty("limit", out var l) ? Math.Clamp(l.GetInt32(), 1, 16) : 8; var catalog = new MemoryCatalog(manifest.Workspace); for (var i = 0; i < spec.Inputs.Length; i++) { var path = Paths.Inside(manifest.Workspace, spec.Inputs[i]); catalog.Add(new("input-" + i, spec.Id, File.ReadAllText(path), spec.Inputs[i], Identity.FileHash(path), true)); } var hits = (memory?.Query(spec.Id, query, null, limit) ?? []).Concat(catalog.Query(spec.Id, query, null, limit)).OrderByDescending(h => h.Score).Take(limit); return Json.Encode(hits.Select(h => new { h.Record.Id, h.Record.Kind, h.Record.Authority, h.Score, statement = h.Record.Id.StartsWith("input-", StringComparison.Ordinal) ? null : h.Record.Statement, sources = h.Record.Sources }));
            }
        }
        var relative = name == "files.list" ? (Optional(args, "path") is { } listed && !string.IsNullOrWhiteSpace(listed) ? listed : ".") : Required(args, "path"); if (relative.Split('/', '\\').Any(s => (s.StartsWith('.') && s != ".") || s is "bin" or "obj")) throw new UnauthorizedAccessException("Arquivo oculto/gerado nao disponivel."); var full = Paths.Inside(manifest.Workspace, relative);
        if (name == "files.list") return RepoMap.List(manifest, spec, store, relative, Int(args, "depth", 2), Bool(args, "outline", true), Int(args, "maxChars", 16000));
        if (name == "files.read") { if (new FileInfo(full).Length > 2_000_000) throw new InvalidDataException("Arquivo maior que 2 MB; use diagnostico."); var text = File.ReadAllText(full); var offset = Int(args, "offset", 0); var limit = Math.Clamp(Int(args, "limit", 16000), 1, 32000); if (offset < 0 || offset > text.Length) throw new InvalidDataException("Offset invalido."); var hash = Identity.FileHash(full); var length = Math.Min(limit, text.Length - offset); if (deliveries?.Covered(relative, hash, offset, length) == true && !Bool(args, "force", false)) { store.Event(executionId, "ReadDeduplicated", new { path = RepoPaths.Norm(relative), hash, offset, length, role }, spec.Id); return Json.Encode(new { path = relative, hash, totalChars = text.Length, offset, unchanged = true, note = "Conteudo identico ja entregue nesta sessao; reutilize-o. Use force=true somente se ele saiu do seu contexto." }); } deliveries?.Add(relative, hash, offset, length); return Json.Encode(new { path = relative, hash, totalChars = text.Length, offset, content = text.Substring(offset, length) }); }
        if (name == "files.write") { if (role is not (Role.Implementer or Role.Repairer)) throw new UnauthorizedAccessException("Papel somente leitura."); if (!Paths.IsWritable(manifest, spec, full)) throw new UnauthorizedAccessException("Escrita fora das raizes autorizadas."); if (SpecProfilePolicy.IsProtected(manifest, spec, full)) throw new UnauthorizedAccessException("Fonte normativa protegida."); var content = args.GetProperty("content").GetString()!; if (content.Length > 128000) throw new InvalidDataException("Escrita excede orcamento."); if (manifest.AutoCommit) await CompletionCommit.RecordWriteAsync(manifest, spec, store, relative, content, executionId, ct); Store.Atomic(full, content); var written = Identity.FileHash(full); deliveries?.Reset(relative, written, content.Length); return Json.Encode(new { path = relative, hash = written }); }
        throw new InvalidDataException("Ferramenta desconhecida.");
    }
    private static string Required(JsonElement args, string name) => args.GetProperty(name).GetString() ?? throw new InvalidDataException(name + " ausente.");
    private static string? Optional(JsonElement args, string name) => args.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static int Int(JsonElement args, string name, int fallback) => args.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;
    private static bool Bool(JsonElement args, string name, bool fallback) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
}

/// <summary>Trechos de arquivo já entregues ao agente nesta sessão, por hash de conteúdo; evita reenviar texto idêntico.</summary>
public sealed class ReadLedger
{
    private readonly Dictionary<string, (string Hash, List<(int Start, int End)> Ranges)> files = new(RepoPaths.Comparer);
    public bool Covered(string path, string hash, int offset, int length)
    {
        if (!files.TryGetValue(RepoPaths.Norm(path), out var entry) || entry.Hash != hash) return false;
        var position = offset; var end = offset + length;
        foreach (var range in entry.Ranges.OrderBy(r => r.Start)) { if (range.Start > position) break; position = Math.Max(position, range.End); if (position >= end) return true; }
        return position >= end;
    }
    public void Add(string path, string hash, int offset, int length)
    {
        var key = RepoPaths.Norm(path);
        if (!files.TryGetValue(key, out var entry) || entry.Hash != hash) files[key] = entry = (hash, []);
        entry.Ranges.Add((offset, offset + length));
    }
    public void Reset(string path, string hash, int length) => files[RepoPaths.Norm(path)] = (hash, [(0, length)]);
}
