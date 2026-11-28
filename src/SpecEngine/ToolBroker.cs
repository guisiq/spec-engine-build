using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpecEngine;

public enum ToolEffect { Read, Compute, Write }
public sealed record ToolDescriptor(string Name, string Args, ToolEffect Effect, string Description, string Version = "1");

public static partial class Redaction
{
    [GeneratedRegex("(gh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|sk-[A-Za-z0-9_-]{20,}|(?i:bearer)\\s+[A-Za-z0-9._~+/-]{16,}=*|(?i:(password|secret|token|apikey|api_key))\\s*[=:]\\s*\\S+)")]
    private static partial Regex Secret();
    public static string Apply(string text) => Secret().Replace(text, "[REDACTED]");
    public static string Encode(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, Json.Options)!;
        Clean(node);
        return node.ToJsonString(Json.Options);
        static void Clean(JsonNode node)
        {
            if (node is JsonObject obj)
                foreach (var key in obj.Select(p => p.Key).ToArray())
                {
                    if (Sensitive(key)) obj[key] = "[REDACTED]";
                    else if (obj[key] is JsonValue v && v.TryGetValue<string>(out var s)) obj[key] = Apply(s);
                    else if (obj[key] is { } child) Clean(child);
                }
            else if (node is JsonArray array)
                for (var i = 0; i < array.Count; i++)
                {
                    if (array[i] is JsonValue v && v.TryGetValue<string>(out var s)) array[i] = Apply(s);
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

public sealed class ToolBroker(Manifest manifest, SpecDefinition spec, Role role, Store store, string executionId,
    ILocalDecisionEngine? decisions = null, MemoryCatalog? memory = null, int maxCalls = 100)
{
    private int calls;
    private readonly SemaphoreSlim gate = new(1, 1);
    public Func<string, string, CancellationToken, Func<Task<string>>, Task<string>>? Middleware { get; init; }
    private static readonly ToolDescriptor[] All =
    [
        new("files.list", "{path: relative directory}", ToolEffect.Read, "Lista entradas visíveis de um diretório do workspace."),
        new("files.read", "{path: relative file, offset?: character offset, limit?: max 32000}", ToolEffect.Read, "Lê trecho de arquivo com hash do conteúdo."),
        new("files.write", "{path: relative file, content: string}", ToolEffect.Write, "Substitui o arquivo inteiro (atômico) em raiz autorizada; apenas implementer/repairer. Leia antes e envie o conteúdo completo final; nunca grave conteúdo de teste ou placeholder para sondar permissão."),
        new("memory.search", "{query: string, limit?: 1..16}", ToolEffect.Read, "Busca memórias verificadas da spec atual e entradas da spec."),
        new("tools.search", "{query: string}", ToolEffect.Read, "Descobre ferramentas por nome/descrição."),
        new("tools.describe", "{name: string}", ToolEffect.Read, "Retorna contrato de uma ferramenta."),
        new("traces.list", "{objectiveId?: string, runId?: string, skip?: int, limit?: 1..100}", ToolEffect.Read, "Lista arquivos de traços brutos com paginação e metadados redigidos."),
        new("traces.read", "{objectiveId: string, runId: string, path: string, offset?: int, limit?: 1..32000}", ToolEffect.Read, "Lê seletivamente um traço bruto, sem escapar do diretório da execução."),
        new("traces.search", "{query: string, objectiveId?: string, runId?: string, skip?: int, limit?: 1..100}", ToolEffect.Read, "Pesquisa texto em traços com paginação e redação obrigatória."),
        new("verify.last", "{maxChars?: 1000..32000}", ToolEffect.Read, "Saída (redigida) da última execução dos gates de verificação desta spec: id, exitCode, linhas de erro e cauda da saída. Use para reparar falhas de build/teste."),
        new("orchestrator.describe", "{}", ToolEffect.Read, "Regras efetivas da engine: limites de tentativas/análises, permissões, fontes protegidas, gates e escalonamento."),
        new("runs.history", "{skip?: 0.., limit?: 1..20}", ToolEffect.Read, "Metadados paginados da spec atual: invocações, progresso, créditos, ferramentas e erros recorrentes. Não contém transcripts."),
        new("runs.inspect", "{executionId: string}", ToolEffect.Read, "Inspeciona uma execução da spec atual: envelope, resultado, progresso, alvos e falhas de ferramentas. Sem acesso a outras specs."),
        new("decision.decide", "{state: string, question: string, options: string[]}", ToolEffect.Compute, "Decisão local tipada; pergunta e opções em português do Brasil; pode abster-se; nunca autoriza gates, permissões ou conclusão."),
        new("decision.batch", "{state: string, questions: [{name: id, kind: Binary|Choice|Ordinal, question: string, options: string[]}] (1..16), contextRefs?: string[], policyVersion?: string}", ToolEffect.Compute, "Várias perguntas nomeadas (redigidas em português do Brasil) sobre um estado compartilhado; orçamento e abstenção independentes por pergunta; ordinal lista opções da menor para a maior; nunca autoriza gates, permissões ou conclusão."),
    ];
    private bool Available(ToolDescriptor d) => (!d.Name.StartsWith("decision.", StringComparison.Ordinal) || decisions is not null) && (!d.Name.StartsWith("runs.", StringComparison.Ordinal) || role is Role.Analyst or Role.Architect);
    public ToolDescriptor[] Catalog => All.Where(Available).Where(d => d.Effect != ToolEffect.Write || role is Role.Implementer or Role.Repairer).ToArray();
    public static readonly string[] Names = All.Select(d => d.Name).ToArray();
    public object Describe() => new { tools = Catalog.Select(d => new { name = d.Name, args = d.Args, effect = d.Effect.ToString().ToLowerInvariant(), d.Description, d.Version }) };
    public ToolDescriptor Descriptor(string name) => All.SingleOrDefault(d => d.Name == name && Available(d)) ?? throw new InvalidDataException("Ferramenta desconhecida ou indisponível: " + name);

    public async Task<string> CallAsync(string name, string arguments, CancellationToken ct, ScriptDeclaration? script = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (++calls > maxCalls) throw new InvalidOperationException("Orçamento de ferramentas esgotado.");
            var descriptor = Descriptor(name);
            if (descriptor.Effect == ToolEffect.Write && role is not (Role.Implementer or Role.Repairer)) throw new UnauthorizedAccessException("Papel somente leitura.");
            if (script is not null && !script.Capabilities.Contains(descriptor.Effect)) throw new UnauthorizedAccessException($"Script {script.Profile} não declarou capacidade {descriptor.Effect}.");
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
            case "orchestrator.describe": return Redaction.Encode(ExecutionHistory.Describe(manifest, spec, store));
            case "runs.history": { var skip = Int(args, "skip", 0); var limit = Int(args, "limit", 10); if (skip < 0 || limit is < 1 or > 20) throw new InvalidDataException("Paginação inválida: skip >= 0, limit 1..20."); return Redaction.Encode(ExecutionHistory.History(store, spec.Id, skip, limit)); }
            case "runs.inspect": return Redaction.Encode(ExecutionHistory.Inspect(store, spec.Id, Required(args, "executionId")));
            case "tools.search": { var terms = MemoryCatalog.Terms(Required(args, "query")); return Json.Encode(Catalog.Where(d => terms.Count == 0 || terms.Any(t => (d.Name + " " + d.Description).Contains(t, StringComparison.OrdinalIgnoreCase))).Select(d => new { d.Name, effect = d.Effect.ToString().ToLowerInvariant() })); }
            case "tools.describe": return Json.Encode(Descriptor(Required(args, "name")));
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
        var relative = Required(args, "path"); if (relative.Split('/', '\\').Any(s => (s.StartsWith('.') && s != ".") || s is "bin" or "obj")) throw new UnauthorizedAccessException("Arquivo oculto/gerado não disponível."); var full = Paths.Inside(manifest.Workspace, relative);
        if (name == "files.list") return Json.Encode(Directory.EnumerateFileSystemEntries(full).Where(p => !Path.GetFileName(p).StartsWith('.')).Take(200).Select(p => Path.GetRelativePath(manifest.Workspace, p)));
        if (name == "files.read") { if (new FileInfo(full).Length > 2_000_000) throw new InvalidDataException("Arquivo maior que 2 MB; use diagnóstico."); var text = File.ReadAllText(full); var offset = Int(args, "offset", 0); var limit = Math.Clamp(Int(args, "limit", 16000), 1, 32000); if (offset < 0 || offset > text.Length) throw new InvalidDataException("Offset inválido."); return Json.Encode(new { path = relative, hash = Identity.FileHash(full), totalChars = text.Length, offset, content = text.Substring(offset, Math.Min(limit, text.Length - offset)) }); }
        if (name == "files.write") { if (role is not (Role.Implementer or Role.Repairer)) throw new UnauthorizedAccessException("Papel somente leitura."); if (!Paths.IsWritable(manifest, spec, full)) throw new UnauthorizedAccessException("Escrita fora das raízes autorizadas."); if (SpecProfilePolicy.IsProtected(manifest, spec, full)) throw new UnauthorizedAccessException("Fonte normativa protegida."); var content = args.GetProperty("content").GetString()!; if (content.Length > 128000) throw new InvalidDataException("Escrita excede orçamento."); if (manifest.AutoCommit) await CompletionCommit.RecordWriteAsync(manifest, spec, store, relative, content, executionId, ct); Store.Atomic(full, content); return Json.Encode(new { path = relative, hash = Identity.FileHash(full) }); }
        throw new InvalidDataException("Ferramenta desconhecida.");
    }
    private static string Required(JsonElement args, string name) => args.GetProperty(name).GetString() ?? throw new InvalidDataException(name + " ausente.");
    private static string? Optional(JsonElement args, string name) => args.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static int Int(JsonElement args, string name, int fallback) => args.TryGetProperty(name, out var value) ? value.GetInt32() : fallback;
}
