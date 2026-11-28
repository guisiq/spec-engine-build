using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpecEngine;

/// <summary>Model and AI-credit settings per role, with optional repair promotion after repeated failed repairs.</summary>
public static class RolePolicy
{
    public static RoleSettings For(Manifest m, Role role, int attempt, int priorCalls = 0)
    {
        var settings = Find(m, role) ?? role switch
        {
            Role.Repairer => Find(m, Role.Implementer),
            Role.Analyst => Find(m, Role.Architect),
            _ => null,
        } ?? new RoleSettings(role, m.Model);
        settings = settings with { Role = role };
        if (settings.Escalation?.LastOrDefault(s => s.AfterCalls <= priorCalls) is { } step)
            settings = settings with { Model = step.Model, MaxAiCredits = step.MaxAiCredits ?? settings.MaxAiCredits };
        // attempt 1 is the implementer; attempt - 1 repairs have been started including the current one.
        if (role == Role.Repairer && m.RepairPromotionModel is { Length: > 0 } promoted && m.RepairPromotionAfter > 0 && attempt - 1 > m.RepairPromotionAfter)
            settings = settings with { Model = promoted };
        return settings;
    }
    private static RoleSettings? Find(Manifest m, Role role) => m.Roles?.FirstOrDefault(r => r.Role == role);
    /// <summary>Prior invocations that drive escalation; implementer and repairer share one counter when the repairer inherits implementer settings.</summary>
    public static int PriorCalls(Manifest m, Store store, string spec, Role role)
    {
        Role[] counted = role switch
        {
            Role.Repairer when Find(m, Role.Repairer) is null => [Role.Implementer, Role.Repairer],
            Role.Implementer when Find(m, Role.Repairer) is null => [Role.Implementer, Role.Repairer],
            Role.Analyst when Find(m, Role.Analyst) is null => [Role.Architect, Role.Analyst],
            _ => [role],
        };
        return store.Lines<CreditRecord>(spec, CreditLedger.File).Count(r => counted.Contains(r.Role));
    }
    public static void Validate(Manifest m)
    {
        if (m.Roles is { } roles)
        {
            if (roles.Select(r => r.Role).Distinct().Count() != roles.Length) throw new InvalidDataException("Papel duplicado em roles.");
            if (roles.Any(r => string.IsNullOrWhiteSpace(r.Model) || r.MaxAiCredits is <= 0)) throw new InvalidDataException("Papel sem modelo ou com limite de créditos inválido.");
            foreach (var r in roles)
                if (r.Escalation is { } steps && (steps.Any(s => s.AfterCalls < 1 || string.IsNullOrWhiteSpace(s.Model) || s.MaxAiCredits is <= 0)
                    || steps.Zip(steps.Skip(1)).Any(p => p.Second.AfterCalls <= p.First.AfterCalls)))
                    throw new InvalidDataException($"roles[{r.Role}].escalation: afterCalls >= 1 estritamente crescente, modelo e créditos válidos.");
        }
        if (m.CreditBudget is <= 0 || m.AnalyzeEvery < 0 || m.MaxAnalystRuns is < 0 or > 10 || m.AnalystTunedAfter is < 0 or > 10 || m.RepairPromotionAfter < 0 || m.AddendumTimeoutSeconds < 1 || m.MaxToolCalls is < 1 or > 10000)
            throw new InvalidDataException("Orçamento de créditos, analista, promoção, adendos ou ferramentas inválido.");
    }
}

public sealed class CreditBudgetExceededException(string message) : Exception(message);

/// <summary>Validation and application of <see cref="SpecProfile"/> overrides.</summary>
public static class SpecProfilePolicy
{
    public static SpecProfile? Find(Manifest m, string specId) =>
        m.SpecProfiles?.Values.FirstOrDefault(p => p.Specs.Contains(specId, StringComparer.Ordinal));

    /// <summary>Effective manifest for one spec: profile roles replace same-role entries; budgets are overridden when set.</summary>
    public static Manifest For(Manifest m, string specId) => Find(m, specId) is { } p
        ? m with { Roles = Merge(m.Roles, p.Roles), ContextChars = p.ContextChars ?? m.ContextChars, MaxToolCalls = p.MaxToolCalls ?? m.MaxToolCalls,
            CreditBudget = p.CreditBudget ?? m.CreditBudget }
        : m;

    /// <summary>Authority files this spec's profile may edit (empty when none).</summary>
    public static string[] AuthorityWrites(Manifest m, string specId) => Find(m, specId)?.AuthorityWrites ?? [];

    /// <summary>Authority files and spec inputs are protected, except authority files released to this spec by its profile.</summary>
    public static bool IsProtected(Manifest m, SpecDefinition spec, string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool Same(string p) => Paths.Inside(m.Workspace, p).Equals(fullPath, comparison);
        if (m.Specs.SelectMany(s => s.Inputs).Any(Same)) return true;
        return m.AuthorityFiles.Any(Same) && !AuthorityWrites(m, spec.Id).Any(Same);
    }

    private static RoleSettings[]? Merge(RoleSettings[]? roles, RoleSettings[]? overrides) => overrides is { Length: > 0 }
        ? (roles ?? []).Where(r => overrides.All(o => o.Role != r.Role)).Concat(overrides).ToArray()
        : roles;

    public static void Validate(Manifest m)
    {
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, p) in m.SpecProfiles ?? [])
        {
            Paths.Id(name);
            if (p.Specs is null || p.Roles is null && p.ContextChars is null && p.MaxToolCalls is null && p.AuthorityWrites is null && p.CreditBudget is null && p.Graph is null)
                throw new InvalidDataException($"specProfiles.{name}: specs e ao menos uma substituição (roles, contextChars, maxToolCalls, authorityWrites, creditBudget) são obrigatórios.");
            if (p.Graph is not null && !(m.Graphs ?? []).Any(g => g.Id == p.Graph))
                throw new InvalidDataException($"specProfiles.{name}: grafo inexistente: {p.Graph}.");
            if (p.ContextChars is < 1024 || p.MaxToolCalls is < 1 or > 10000)
                throw new InvalidDataException($"specProfiles.{name}: contextChars >= 1024 e maxToolCalls 1..10000.");
            foreach (var file in p.AuthorityWrites ?? [])
                if (!m.AuthorityFiles.Contains(file, StringComparer.Ordinal))
                    throw new InvalidDataException($"specProfiles.{name}: authorityWrites só aceita caminhos de authorityFiles: {file}.");
            foreach (var spec in p.Specs)
            {
                if (!m.Specs.Any(s => s.Id == spec)) throw new InvalidDataException($"specProfiles.{name}: spec desconhecida {spec}.");
                if (!assigned.Add(spec)) throw new InvalidDataException($"specProfiles: spec {spec} em mais de um perfil.");
            }
            RolePolicy.Validate(m with { Roles = Merge(m.Roles, p.Roles), CreditBudget = p.CreditBudget ?? m.CreditBudget });
        }
    }
}

/// <summary>Append-only record of AI credits per invocation; unknown usage is charged at the role limit (conservative).</summary>
public static class CreditLedger
{
    public const string File = "credits.jsonl";
    public static decimal Spent(Store store, string spec) => store.Lines<CreditRecord>(spec, File).Sum(c => c.Charged);
    /// <summary>Effective SDK limit for the next invocation: the smaller of the role limit and the remaining spec budget.</summary>
    public static decimal? Limit(Manifest m, RoleSettings role, decimal spent)
    {
        if (m.CreditBudget is { } budget && spent >= budget)
            throw new CreditBudgetExceededException($"Orçamento de créditos da spec esgotado: gasto {spent} de {budget}.");
        var remaining = m.CreditBudget - spent;
        return (role.MaxAiCredits, remaining) switch
        {
            (null, null) => null,
            ({ } r, null) => r,
            (null, { } b) => b,
            ({ } r, { } b) => Math.Min(r, b),
        };
    }
    public static CreditRecord Charge(Store store, string spec, string executionId, RoleSettings role, decimal? limit, AgentUsage? usage)
    {
        var measured = usage?.AiCredits;
        var charged = measured ?? limit ?? 0m;
        var record = new CreditRecord(executionId, role.Role, role.Model, measured, charged, usage?.Source ?? "unavailable",
            measured is null ? usage?.Error ?? "Consumo não informado pelo executor; cobrado o limite do papel." : null, DateTimeOffset.UtcNow);
        store.Append(spec, File, record);
        return record;
    }
}

public interface IAddendumRunner { Task<CommandResult> RunAsync(string id, string scriptPath, string workspace, int timeoutSeconds, CancellationToken ct); }
public sealed class DotnetAddendumRunner : IAddendumRunner
{
    public Task<CommandResult> RunAsync(string id, string scriptPath, string workspace, int timeoutSeconds, CancellationToken ct) =>
        Processes.RunAsync(new CommandSpec(id, "dotnet", ["run", scriptPath], timeoutSeconds), workspace, ct);
}

/// <summary>
/// Verification addenda: C# file-based scripts registered by reviewer/analyst. The engine owns the copy and its SHA-256,
/// runs every addendum at each verification and treats a missing or altered copy as a failure (exit -2).
/// Addenda only add checks; they never replace or weaken the manifest gates.
/// </summary>
public static partial class VerifyAddenda
{
    public const int MaxBytes = 64 * 1024;
    public const string Prefix = "addendum:";
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,47}$")] private static partial Regex NamePattern();
    public static string Dir(Store store, string spec) { var d = Path.Combine(store.SpecDir(spec), "verify-addenda"); Directory.CreateDirectory(d); return d; }
    public static AddendumRecord[] List(Store store, string spec) => store.Read<AddendumRecord[]>(spec, "verify-addenda.json") ?? [];
    public static string[] Register(Store store, string spec, Role role, string executionId, VerifyAddendumRequest[]? requests)
    {
        if (requests is not { Length: > 0 }) return [];
        if (role is not (Role.Reviewer or Role.Analyst)) return ["Adendos ignorados: somente revisor e analista podem registrar."];
        var records = List(store, spec).ToList(); var messages = new List<string>();
        foreach (var r in requests)
        {
            var bytes = Encoding.UTF8.GetBytes(r.Source ?? "");
            if (!NamePattern().IsMatch(r.Name ?? "") || bytes.Length == 0 || bytes.Length > MaxBytes || string.IsNullOrWhiteSpace(r.Reason))
            { messages.Add($"Adendo '{r.Name}' rejeitado: nome [a-z0-9-], motivo e fonte de 1 B a 64 KiB são obrigatórios."); continue; }
            var path = Path.Combine(Dir(store, spec), r.Name + ".cs");
            Store.Atomic(path, r.Source!);
            records.RemoveAll(x => x.Name == r.Name);
            records.Add(new AddendumRecord(r.Name!, Identity.FileHash(path), r.Reason, role, executionId, DateTimeOffset.UtcNow));
            messages.Add($"Adendo '{r.Name}' registrado por {role}.");
        }
        store.Write(spec, "verify-addenda.json", records.OrderBy(x => x.Name, StringComparer.Ordinal).ToArray());
        store.Event(executionId, "VerifyAddenda", messages, spec);
        return messages.ToArray();
    }
    public static async Task<CommandResult[]> RunAsync(Store store, Manifest m, string spec, IAddendumRunner runner, CancellationToken ct)
    {
        var results = new List<CommandResult>();
        foreach (var a in List(store, spec))
        {
            var path = Path.Combine(Dir(store, spec), a.Name + ".cs");
            if (!File.Exists(path) || Identity.FileHash(path) != a.Sha256)
            { results.Add(new(Prefix + a.Name, -2, false, "Adendo ausente ou adulterado: hash não confere com o registro.", 0)); continue; }
            results.Add(await runner.RunAsync(Prefix + a.Name, path, m.Workspace, m.AddendumTimeoutSeconds, ct));
        }
        return results.ToArray();
    }
}

/// <summary>Analyst-proposed decomposition into a sequential chain of 2..5 subspecs.</summary>
public static partial class SplitPlanner
{
    public const string ProposalFile = "split-proposal.json";
    [GeneratedRegex(@"^R\d+-\d+")] private static partial Regex RepairTag();
    public static string[] Validate(Manifest m, SpecDefinition spec, SplitProposal p)
    {
        var errors = new List<string>();
        if (spec.Parent is not null) errors.Add("Subspecs não podem ser divididas novamente.");
        if (p.Parent != spec.Id) errors.Add("parent deve ser a spec atual.");
        if (string.IsNullOrWhiteSpace(p.Rationale)) errors.Add("rationale obrigatório.");
        if (p.Metrics is not { Length: > 0 } || p.Metrics.Any(string.IsNullOrWhiteSpace)) errors.Add("metrics obrigatórias (justificativa medida).");
        if (p.Subspecs is not { Length: >= 2 and <= 5 }) { errors.Add("Proponha de 2 a 5 subspecs."); return errors.ToArray(); }
        var prefix = Regex.Escape(spec.Id.Split('-')[0]);
        var ids = new HashSet<string>();
        foreach (var s in p.Subspecs)
        {
            if (s is null) { errors.Add("Subspec vazia."); continue; }
            if (!Regex.IsMatch(s.Id ?? "", "^" + prefix + "[a-z]{1,2}-[a-z0-9]+(-[a-z0-9]+)*$") || s.Id!.Length > 80) errors.Add($"{s.Id}: id deve ser {spec.Id.Split('-')[0]}<a-z>{{1,2}}-slug.");
            else if (!ids.Add(s.Id) || m.Specs.Any(x => x.Id == s.Id) || (m.ExternalPrerequisites?.Any(x => x.SpecId == s.Id) ?? false)) errors.Add($"{s.Id}: id duplicado ou existente.");
            if (string.IsNullOrWhiteSpace(s.Title) || string.IsNullOrWhiteSpace(s.Goal)) errors.Add($"{s.Id}: title e goal obrigatórios.");
            if (s.Scope is not { Length: > 0 }) errors.Add($"{s.Id}: scope obrigatório.");
            if (s.Tasks is not { Length: >= 1 and <= 12 }) errors.Add($"{s.Id}: 1 a 12 tasks.");
            if (s.Acceptance is not { Length: > 0 }) errors.Add($"{s.Id}: acceptance obrigatório.");
            if (new[] { s.Scope, s.OutOfScope, s.Tasks, s.Acceptance }.SelectMany(x => x ?? []).Any(x => string.IsNullOrWhiteSpace(x) || RepairTag().IsMatch(x)))
                errors.Add($"{s.Id}: entradas vazias ou que copiam tarefas de reparo (R<n>-<n>) não são permitidas.");
        }
        return errors.ToArray();
    }

    /// <summary>Applies the pending proposal: writes subspec documents, rewrites the manifest and resets the parent state.</summary>
    public static string[] Apply(string manifestPath, string specId)
    {
        var raw = Json.Decode<Manifest>(File.ReadAllText(manifestPath));
        var m = Engine.Load(manifestPath); Engine.Validate(m);
        var parent = m.Specs.SingleOrDefault(s => s.Id == specId) ?? throw new InvalidDataException("Spec desconhecida: " + specId);
        var store = new Store(m.Workspace); using var writer = store.Lock();
        var state = store.Read<RunState>(specId, "state.json");
        var proposalPath = Path.Combine(store.SpecDir(specId), ProposalFile);
        if (state?.PendingSplit is null || !File.Exists(proposalPath)) throw new InvalidOperationException("Nenhuma proposta de divisão pendente para " + specId);
        if (Identity.FileHash(proposalPath) != state.PendingSplit) throw new InvalidDataException("Proposta de divisão alterada após o registro; aprovação recusada.");
        var proposal = Json.Decode<SplitProposal>(File.ReadAllText(proposalPath));
        var ids = Materialize(manifestPath, raw, m, parent, proposal);
        store.Write(specId, "applied-split.json", new { proposal = state.PendingSplit, subspecs = ids, at = DateTimeOffset.UtcNow });
        store.Write(specId, "state.json", state with
        {
            Phase = Phase.Pending, PendingSplit = null, Attempts = 0, LastAnalyzedAttempt = 0, At = DateTimeOffset.UtcNow,
            Message = "Divisão aprovada e aplicada: " + string.Join(", ", ids) + "; esta spec retoma depois delas.",
        });
        store.Event(Guid.NewGuid().ToString("N"), "SplitApplied", new { parent = specId, subspecs = ids }, specId);
        return ids;
    }

    internal const string GraphCheckpoint = "graph-split.json";
    internal sealed record GraphSplit(SplitProposal Proposal, string ManifestHash, string ContractHash, Dictionary<string, string?> Outputs, DateTimeOffset At);

    internal static void ApplyGraph(string path, Manifest manifest, SpecDefinition parent, Store store, GraphSplit split, bool recovering)
    {
        using var writer = store.Lock();
        if (manifest.Execution is not { Mode: ExecutionMode.Graph, AutoApproveSplits: true })
            throw new InvalidOperationException("Manifesto ou política de divisão mudou durante a execução: " + parent.Id);
        var manifestHash = Identity.FileHash(path);
        if (manifestHash != split.ManifestHash && !ExternalEdits.Accept(manifest, store, "split-manifest", parent.Id, split.ManifestHash, manifestHash, parent.Id))
            throw new InvalidOperationException("Manifesto ou política de divisão mudou durante a execução: " + parent.Id);
        if (manifest.Specs.Any(s => s.Parent == parent.Id)) throw new InvalidDataException("A spec já foi dividida: " + parent.Id);
        var raw = Json.Decode<Manifest>(File.ReadAllText(path));
        var ids = Materialize(path, raw, manifest, parent, split.Proposal, recovering,
            () => store.Write(parent.Id, GraphCheckpoint, split));
        store.Event(Guid.NewGuid().ToString("N"), "SplitApplied", new { parent = parent.Id, subspecs = ids, automatic = true }, parent.Id);
    }

    private static string[] Materialize(string manifestPath, Manifest raw, Manifest m, SpecDefinition parent, SplitProposal proposal, bool recovering = false, Action? beforeWrite = null)
    {
        var errors = Validate(m, parent, proposal);
        if (errors.Length > 0) throw new InvalidDataException("Proposta inválida: " + string.Join("; ", errors));

        var parentSpecFile = parent.Inputs.LastOrDefault(i => Path.GetFileName(i) == "spec.md");
        var root = parentSpecFile is null ? "changes/splits" : Path.GetDirectoryName(Path.GetDirectoryName(parentSpecFile.Replace('\\', '/'))) ?? "";
        var verifyIds = parent.Criteria.SelectMany(c => c.VerifyIds).Distinct().ToArray();
        var created = new List<SpecDefinition>();
        var documents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var s in proposal.Subspecs)
        {
            var relative = (root.Length == 0 ? s.Id : root.Replace('\\', '/') + "/" + s.Id) + "/spec.md";
            var full = Paths.Inside(m.Workspace, relative);
            var document = Document(parent, proposal, s);
            if (Directory.Exists(full) || File.Exists(full) && (!recovering || File.ReadAllText(full) != document))
                throw new InvalidOperationException("Documento de subspec já existe: " + relative);
            if (File.Exists(Path.GetDirectoryName(full))) throw new IOException("O diretório da subspec é um arquivo: " + s.Id);
            documents.Add(relative, document);
            created.Add(new SpecDefinition(s.Id, parent.Scope, created.Count == 0 ? parent.Dependencies : [created[^1].Id],
                parent.Inputs.Append(relative).ToArray(), s.Acceptance.Select((a, i) => new Criterion($"{s.Id}-A{i + 1}", a, verifyIds)).ToArray(),
                parent.Id, parent.WritableRoots));
        }
        var newParent = parent with { Dependencies = parent.Dependencies.Concat(created.Select(c => c.Id)).Distinct().ToArray() };
        var specs = raw.Specs.SelectMany(s => s.Id == parent.Id ? created.Append(newParent) : [s]).ToArray();
        var ids = created.Select(c => c.Id).ToArray();
        string[] IncludeChildren(string[] members) => members.Contains(parent.Id, StringComparer.Ordinal) ? [.. members, .. ids] : members;
        var updated = raw with { Specs = specs };
        if (m.Execution?.Mode == ExecutionMode.Graph)
            updated = updated with
            {
                SpecProfiles = raw.SpecProfiles?.ToDictionary(kv => kv.Key, kv => kv.Value with { Specs = IncludeChildren(kv.Value.Specs) }),
                Objectives = raw.Objectives?.Select(o => o with { Specs = IncludeChildren(o.Specs) }).ToArray(),
            };
        Engine.Validate(ManifestComposition.Resolve(updated with { Workspace = m.Workspace }), documents.Keys.ToHashSet(StringComparer.Ordinal));
        beforeWrite?.Invoke();
        foreach (var (relative, document) in documents)
        {
            var full = Paths.Inside(m.Workspace, relative);
            if (recovering && File.Exists(full) && File.ReadAllText(full) == document) continue;
            Store.Atomic(full, document, overwrite: false);
        }
        Store.Atomic(Path.GetFullPath(manifestPath), JsonSerializer.Serialize(updated, Compact));
        return ids;
    }
    public static void Discard(Manifest m, string specId)
    {
        var store = new Store(m.Workspace); using var writer = store.Lock();
        var state = store.Read<RunState>(specId, "state.json");
        if (state?.PendingSplit is null) throw new InvalidOperationException("Nenhuma proposta de divisão pendente para " + specId);
        store.Write(specId, "state.json", state with { PendingSplit = null, At = DateTimeOffset.UtcNow, Message = "Proposta de divisão descartada explicitamente." });
        store.Event(Guid.NewGuid().ToString("N"), "SplitDiscarded", new { parent = specId, proposal = state.PendingSplit }, specId);
    }
    private static readonly JsonSerializerOptions Compact = new(Json.Options) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    private static string Document(SpecDefinition parent, SplitProposal p, SubspecProposal s)
    {
        static string List(IEnumerable<string>? items) => string.Join('\n', (items ?? []).Select(i => "- " + i));
        return $"""
            # Subspec: {s.Title}

            **Feature ID:** {s.Id}
            **Parent:** {parent.Id} (executa antes da spec pai)

            ## Goal

            {s.Goal}

            ## Scope

            {List(s.Scope)}

            ## Out of scope

            {List(s.OutOfScope)}

            ## Tasks

            {List(s.Tasks)}

            ## Acceptance

            {List(s.Acceptance)}

            ## Rationale

            {p.Rationale}

            Métricas: {string.Join("; ", p.Metrics)}

            """;
    }
}

/// <summary>Read-only bridge to specs completed outside this engine (legacy orchestrator markers).</summary>
public static class ExternalGate
{
    public static ExternalPrerequisite? Find(Manifest m, string id) => m.ExternalPrerequisites?.FirstOrDefault(e => e.SpecId == id);
    public static void Check(Manifest m, ExternalPrerequisite e)
    {
        var status = Paths.Inside(m.Workspace, e.StatusFile);
        var statePath = Paths.Inside(m.Workspace, e.StateFile);
        if (!File.Exists(status) || !File.Exists(statePath)) throw new InvalidOperationException("Pré-requisito externo sem marcador de conclusão: " + e.SpecId);
        using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
        string? Get(string name) => doc.RootElement.EnumerateObject().FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.String } p ? p.Value.GetString() : null;
        if (!string.Equals(Get("phase"), "DONE", StringComparison.OrdinalIgnoreCase) || Get("spec") is { } spec && spec != e.SpecId)
            throw new InvalidOperationException("Pré-requisito externo não está DONE: " + e.SpecId);
        if (e.Handoff is not null && !File.Exists(Paths.Inside(m.Workspace, e.Handoff))) throw new InvalidOperationException("Handoff externo ausente: " + e.SpecId);
    }
    public static void Validate(Manifest m)
    {
        var ids = new HashSet<string>();
        foreach (var e in m.ExternalPrerequisites ?? [])
        {
            Paths.Id(e.SpecId);
            if (!ids.Add(e.SpecId) || m.Specs.Any(s => s.Id == e.SpecId)) throw new InvalidDataException("Pré-requisito externo duplicado: " + e.SpecId);
            _ = Paths.Inside(m.Workspace, e.StatusFile); _ = Paths.Inside(m.Workspace, e.StateFile);
            if (e.Handoff is not null) _ = Paths.Inside(m.Workspace, e.Handoff);
        }
    }
}
