using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpecEngine;

/// <summary>Dependências que um handler de ferramenta pode usar; montado pelo <see cref="ToolBroker"/> a cada papel/execução.</summary>
public sealed record ToolContext(Manifest Manifest, SpecDefinition Spec, Role Role, Store Store, string ExecutionId, ToolBroker Broker, ILocalDecisionEngine? Decisions, MemoryCatalog? Memory, ReadLedger? Deliveries);

public delegate Task<string> ToolHandler(ToolContext context, JsonElement args, CancellationToken ct);

public static class ToolArgs
{
    public static string Required(JsonElement args, string name) => args.GetProperty(name).GetString() ?? throw new InvalidDataException(name + " ausente.");
    public static string? Optional(JsonElement args, string name) => args.TryGetProperty(name, out var value) ? value.GetString() : null;
    public static int Int(JsonElement args, string name, int fallback) => args.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;
    public static bool Bool(JsonElement args, string name, bool fallback) => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;

    /// <summary>Caminho absoluto no workspace ou em raiz externa declarada; recusa segmentos ocultos e gerados.</summary>
    public static string Visible(ToolContext context, string relative)
    {
        if (relative.Split('/', '\\').Any(s => (s.StartsWith('.') && s != ".") || s is "bin" or "obj")) throw new UnauthorizedAccessException("Arquivo oculto/gerado nao disponivel.");
        return Paths.Resolve(context.Manifest, relative);
    }
}

/// <summary>
/// Registro dos handlers de ferramenta: nome → handler e regra de disponibilidade por papel/contexto.
/// O contrato (descritor + schema) fica em <see cref="AgentToolContracts"/>; o <see cref="ToolBroker"/> exige um handler para cada contrato.
/// Um plugin registra aqui o handler de uma nova ferramenta sem editar o broker.
/// </summary>
public static class ToolHandlerRegistry
{
    public sealed record Registration(string Name, ToolHandler Handle, Func<ToolContext, bool>? Available = null);

    private static readonly object Sync = new();
    private static readonly Dictionary<string, Registration> Items = new(StringComparer.Ordinal);

    static ToolHandlerRegistry()
    {
        var analystOrArchitect = (ToolContext c) => c.Role is Role.Analyst or Role.Architect;
        Register("traces.list", (c, a) => Redaction.Encode(new TraceStore(c.Manifest.Workspace).List(ToolArgs.Optional(a, "objectiveId"), ToolArgs.Optional(a, "runId"), ToolArgs.Int(a, "skip", 0), ToolArgs.Int(a, "limit", 100))));
        Register("traces.read", (c, a) => Json.Encode(new { content = new TraceStore(c.Manifest.Workspace).Read(ToolArgs.Required(a, "objectiveId"), ToolArgs.Required(a, "runId"), ToolArgs.Required(a, "path"), ToolArgs.Int(a, "offset", 0), ToolArgs.Int(a, "limit", 32000)) }));
        Register("traces.search", (c, a) => Redaction.Encode(new TraceStore(c.Manifest.Workspace).Search(ToolArgs.Required(a, "query"), ToolArgs.Optional(a, "objectiveId"), ToolArgs.Optional(a, "runId"), ToolArgs.Int(a, "skip", 0), ToolArgs.Int(a, "limit", 50))));
        Register("harness.list", (c, a) => Json.Encode(new HarnessArchive(c.Manifest.Workspace).List(ToolArgs.Optional(a, "objectiveId"), ToolArgs.Optional(a, "workloadProfile"), ToolArgs.Optional(a, "taskFamily"))));
        Register("harness.read", (c, a) => { var snapshot = new HarnessArchive(c.Manifest.Workspace).Read(ToolArgs.Required(a, "harnessHash")); return snapshot is null ? Json.Encode(new { found = false }) : Json.Encode(new { found = true, snapshot }); });
        Register("harness.frontier", (c, a) => Json.Encode(new HarnessArchive(c.Manifest.Workspace).Frontier(ToolArgs.Optional(a, "objectiveId"), ToolArgs.Optional(a, "workloadProfile"), ToolArgs.Optional(a, "taskFamily"))));
        Register("harness.compare", (c, a) =>
        {
            var archive = new HarnessArchive(c.Manifest.Workspace);
            var candidate = archive.Read(ToolArgs.Required(a, "candidateHash")) ?? throw new FileNotFoundException("Snapshot candidato inexistente.");
            var active = archive.Read(ToolArgs.Required(a, "activeHash")) ?? throw new FileNotFoundException("Snapshot ativo inexistente.");
            if (candidate.WorkloadProfile != active.WorkloadProfile || candidate.TaskFamily != active.TaskFamily) throw new InvalidDataException("Comparacao exige o mesmo workloadProfile e taskFamily.");
            return Json.Encode(archive.Compare(candidate, active));
        });
        Register("orchestrator.describe", (c, _) => Redaction.Encode(ExecutionHistory.Describe(c.Manifest, c.Spec, c.Store)));
        Register("runs.history", (c, a) =>
        {
            var skip = ToolArgs.Int(a, "skip", 0); var limit = ToolArgs.Int(a, "limit", 10);
            if (skip < 0 || limit is < 1 or > 20) throw new InvalidDataException("Paginacao invalida: skip >= 0, limit 1..20.");
            return Redaction.Encode(ExecutionHistory.History(c.Store, c.Spec.Id, skip, limit));
        }, analystOrArchitect);
        Register("runs.inspect", (c, a) => Redaction.Encode(ExecutionHistory.Inspect(c.Store, c.Spec.Id, ToolArgs.Required(a, "executionId"))), analystOrArchitect);
        Register("tools.search", (c, a) =>
        {
            var terms = MemoryCatalog.Terms(ToolArgs.Required(a, "query"));
            return Json.Encode(c.Broker.Catalog.Where(d => terms.Count == 0 || terms.Any(t => (d.Name + " " + d.Description).Contains(t, StringComparison.OrdinalIgnoreCase))).Select(d => new { d.Name, effect = d.Effect.ToString().ToLowerInvariant() }));
        });
        Register("tools.describe", (c, a) => Json.Encode(c.Broker.DescribeStructuredTool(ToolArgs.Required(a, "name"))));
        Register("scripts.run", (c, a, ct) => WorkspaceScripts.RunAsync(c.Manifest, c.Spec, c.ExecutionId, c.Role, a, ct), c => WorkspaceScripts.Roles.Contains(c.Role));
        Register("diagnostics.run", (c, a, ct) => WorkspaceDiagnostics.RunAsync(c.Manifest, c.Spec, c.ExecutionId, c.Role, a, ct), c => WorkspaceDiagnostics.Roles.Contains(c.Role));
        Register("verify.last", (c, a) => VerifyLast(c, a));
        Register("decision.decide", async (c, a, ct) =>
        {
            var request = new DecisionRequest(ToolArgs.Required(a, "state"), ToolArgs.Required(a, "question"), a.GetProperty("options").EnumerateArray().Select(o => o.GetString() ?? "").ToArray());
            return Json.Encode(await c.Decisions!.DecideAsync(request, ct));
        }, c => c.Decisions is not null);
        Register("decision.batch", async (c, a, ct) =>
        {
            var questions = a.GetProperty("questions").EnumerateArray().Select(q => new DecisionQuestion(q.GetProperty("name").GetString() ?? "", Enum.TryParse<DecisionQuestionKind>(q.GetProperty("kind").GetString(), true, out var kind) && Enum.IsDefined(kind) ? kind : throw new InvalidDataException("kind deve ser Binary, Choice ou Ordinal."), q.GetProperty("question").GetString() ?? "", q.GetProperty("options").EnumerateArray().Select(o => o.GetString() ?? "").ToArray())).ToArray();
            var refs = a.TryGetProperty("contextRefs", out var r) ? r.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : []; var policy = a.TryGetProperty("policyVersion", out var pv) ? pv.GetString() ?? "" : "";
            return Json.Encode(await c.Decisions!.DecideAllAsync(new DecisionBatch(ToolArgs.Required(a, "state"), questions, refs, policy), ct));
        }, c => c.Decisions is not null);
        Register("memory.search", (c, a) => MemorySearch(c, a));
        Register("files.list", (c, a) =>
        {
            var relative = ToolArgs.Optional(a, "path") is { } listed && !string.IsNullOrWhiteSpace(listed) ? listed : "."; ToolArgs.Visible(c, relative);
            return RepoMap.List(c.Manifest, c.Spec, c.Store, relative, ToolArgs.Int(a, "depth", 2), ToolArgs.Bool(a, "outline", true), ToolArgs.Int(a, "maxChars", 16000));
        });
        Register("files.read", (c, a) => FileRead(c, a));
        Register("files.write", (c, a, ct) => FileWrite(c, a, ct));
    }

    /// <summary>Registra (ou substitui) um handler assíncrono.</summary>
    public static void Register(string name, ToolHandler handler, Func<ToolContext, bool>? available = null)
    {
        lock (Sync) Items[name] = new(name, handler, available);
    }

    /// <summary>Registra (ou substitui) um handler síncrono.</summary>
    public static void Register(string name, Func<ToolContext, JsonElement, string> handler, Func<ToolContext, bool>? available = null) =>
        Register(name, (c, a, _) => Task.FromResult(handler(c, a)), available);

    public static bool Contains(string name) { lock (Sync) return Items.ContainsKey(name); }
    public static bool IsAvailable(string name, ToolContext context) { Registration? item; lock (Sync) Items.TryGetValue(name, out item); return item is not null && (item.Available?.Invoke(context) ?? true); }
    public static Task<string> InvokeAsync(string name, ToolContext context, JsonElement args, CancellationToken ct)
    {
        Registration? item; lock (Sync) Items.TryGetValue(name, out item);
        return (item ?? throw new InvalidDataException("Ferramenta desconhecida.")).Handle(context, args, ct);
    }

    private static string VerifyLast(ToolContext c, JsonElement args)
    {
        var maxChars = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("maxChars", out var mc) ? Math.Clamp(mc.GetInt32(), 1000, 32000) : 16000; var runs = Path.Combine(c.Store.SpecDir(c.Spec.Id), "runs"); var latest = Directory.Exists(runs) ? Directory.EnumerateFiles(runs, "verification.json", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() : null; if (latest is null) return Json.Encode(new { found = false }); var results = Json.Decode<CommandResult[]>(File.ReadAllText(latest)); var budget = maxChars / Math.Max(1, results.Length);
        return Json.Encode(new { found = true, at = File.GetLastWriteTimeUtc(latest), results = results.Select(r => { var output = Redaction.Apply(r.Output); var lines = output.Split('\n').Select(l => l.TrimEnd('\r')); var errors = string.Join('\n', lines.Where(l => Regex.IsMatch(l, @"\berror\b|\bFAIL|\bFalh|\bfailed\b|Com falha", RegexOptions.IgnoreCase)).Distinct().Take(80)); if (errors.Length > budget / 2) errors = errors[..(budget / 2)]; var tailLength = Math.Min(output.Length, budget - errors.Length); return new { r.Id, r.ExitCode, r.TimedOut, r.ElapsedMs, errors, tail = output[^tailLength..] }; }) });
    }

    private static string MemorySearch(ToolContext c, JsonElement args)
    {
        var query = ToolArgs.Required(args, "query"); var limit = args.TryGetProperty("limit", out var l) ? Math.Clamp(l.GetInt32(), 1, 16) : 8;
        var catalog = new MemoryCatalog(c.Manifest.Workspace);
        for (var i = 0; i < c.Spec.Inputs.Length; i++) { var path = Paths.Inside(c.Manifest.Workspace, c.Spec.Inputs[i]); catalog.Add(new("input-" + i, c.Spec.Id, File.ReadAllText(path), c.Spec.Inputs[i], Identity.FileHash(path), true)); }
        var hits = (c.Memory?.Query(c.Spec.Id, query, null, limit) ?? []).Concat(catalog.Query(c.Spec.Id, query, null, limit)).OrderByDescending(h => h.Score).Take(limit);
        return Json.Encode(hits.Select(h => new { h.Record.Id, h.Record.Kind, h.Record.Authority, h.Score, statement = h.Record.Id.StartsWith("input-", StringComparison.Ordinal) ? null : h.Record.Statement, sources = h.Record.Sources }));
    }

    private static string FileRead(ToolContext c, JsonElement args)
    {
        var relative = ToolArgs.Required(args, "path"); var full = ToolArgs.Visible(c, relative);
        if (new FileInfo(full).Length > 2_000_000) throw new InvalidDataException("Arquivo maior que 2 MB; use diagnostico.");
        var text = File.ReadAllText(full); var offset = ToolArgs.Int(args, "offset", 0); var limit = Math.Clamp(ToolArgs.Int(args, "limit", 16000), 1, 32000);
        if (offset < 0 || offset > text.Length) throw new InvalidDataException("Offset invalido.");
        var hash = Identity.FileHash(full); var length = Math.Min(limit, text.Length - offset);
        if (c.Deliveries?.Covered(relative, hash, offset, length) == true && !ToolArgs.Bool(args, "force", false))
        {
            c.Store.Event(c.ExecutionId, "ReadDeduplicated", new { path = RepoPaths.Norm(relative), hash, offset, length, role = c.Role }, c.Spec.Id);
            return Json.Encode(new { path = relative, hash, totalChars = text.Length, offset, unchanged = true, note = "Conteudo identico ja entregue nesta sessao; reutilize-o. Use force=true somente se ele saiu do seu contexto." });
        }
        c.Deliveries?.Add(relative, hash, offset, length);
        return Json.Encode(new { path = relative, hash, totalChars = text.Length, offset, content = text.Substring(offset, length) });
    }

    private static async Task<string> FileWrite(ToolContext c, JsonElement args, CancellationToken ct)
    {
        var relative = ToolArgs.Required(args, "path"); var full = ToolArgs.Visible(c, relative);
        if (c.Role is not (Role.Implementer or Role.Repairer)) throw new UnauthorizedAccessException("Papel somente leitura.");
        if (!Paths.IsWritable(c.Manifest, c.Spec, full)) throw new UnauthorizedAccessException("Escrita fora das raizes autorizadas.");
        if (SpecProfilePolicy.IsProtected(c.Manifest, c.Spec, full)) throw new UnauthorizedAccessException("Fonte normativa protegida.");
        var content = args.GetProperty("content").GetString()!; if (content.Length > 128000) throw new InvalidDataException("Escrita excede orcamento.");
        if (c.Manifest.AutoCommit) await CompletionCommit.RecordWriteAsync(c.Manifest, c.Spec, c.Store, relative, content, c.ExecutionId, ct);
        Store.Atomic(full, content); var written = Identity.FileHash(full); c.Deliveries?.Reset(relative, written, content.Length);
        return Json.Encode(new { path = relative, hash = written });
    }
}
