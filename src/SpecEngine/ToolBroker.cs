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
    private static readonly ToolDescriptor[] All = Descriptors();
    private ToolContext? context;
    private ToolContext Context => context ??= new(manifest, spec, role, store, executionId, this, decisions, memory, deliveries);
    private static ToolDescriptor[] Descriptors()
    {
        var descriptors = AgentToolContracts.BrokerDescriptors(); var missing = descriptors.Where(d => !ToolHandlerRegistry.Contains(d.Name)).Select(d => d.Name).ToArray();
        return missing.Length == 0 ? descriptors : throw new InvalidOperationException("Ferramentas sem handler registrado: " + string.Join(", ", missing));
    }
    private bool Available(ToolDescriptor d) => ToolHandlerRegistry.IsAvailable(d.Name, Context);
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
                new TraceStore(manifest.Workspace).Tool(manifest, spec, executionId, name, arguments, result, watch.ElapsedMilliseconds, false, callId: callId);
                return result;
            }
            catch (Exception ex)
            {
                Telemetry.ToolFailures.Add(1, new KeyValuePair<string, object?>("tool", name));
                store.Event(executionId, "ToolFailed", new { callId, name, error = Redaction.Apply(ex.Message), elapsedMs = watch.ElapsedMilliseconds }, spec.Id);
                new TraceStore(manifest.Workspace).Tool(manifest, spec, executionId, name, arguments, null, watch.ElapsedMilliseconds, true, ex.Message, callId: callId);
                throw;
            }
        }
        finally { gate.Release(); }
    }

    private Task<string> ExecuteAsync(string name, JsonElement args, CancellationToken ct) => ToolHandlerRegistry.InvokeAsync(name, Context, args, ct);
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
