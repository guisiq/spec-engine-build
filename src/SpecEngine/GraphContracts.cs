using System.Text.Json;
using System.Text.Json.Serialization;
namespace SpecEngine;
public enum RoleCapability { Read, Write, Verify, Propose, Meta }
public sealed record RoleDefinition(string Id, RoleCapability[] Capabilities, string[] AllowedTools, string OutputSchemaId, string Model, ModelStep[]? Escalation = null, decimal? MaxAiCredits = null, bool Experimental = false, string? PromptTemplateRef = null, string? BaseRole = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PromptText? Prompt = null)
{
    // Papéis customizados herdam o comportamento de um papel embutido (ferramentas, submissão, prompt base) via baseRole.
    public bool TryLegacy(out Role role) => Enum.TryParse(BaseRole ?? Id, true, out role) && Enum.IsDefined(role);
    /// <summary>Instruções do papel: <c>prompt</c> inline no manifesto ou o arquivo de <c>promptTemplateRef</c> (relativo ao workspace).</summary>
    public string? Instructions(string workspace) => Prompt?.Value ?? (PromptTemplateRef is { } path ? File.ReadAllText(Path.Combine(workspace, path)) : null);
}
public sealed record RoleSetDefinition(string Id, RoleDefinition[] Roles, string? Extends = null);
/// <summary>Contexto entregue ao validador de um schema de saída registrado.</summary>
public sealed record OutputSchemaContext(string Handoff, string Workspace, Manifest? Manifest, GraphDefinition? Graph, SpecDefinition? Spec);

/// <summary>
/// Registro de schemas de saída dos papéis. O schema padrão (<see cref="Default"/>) é validado pelo invariant-verifier;
/// plugins registram schemas adicionais com seu próprio validador sem editar este arquivo.
/// </summary>
public static class OutputSchemaRegistry
{
    public const string Default = "agent-result-v3";
    public const string HarnessProposal = "harness-optimization-proposal-v1";
    private static readonly object Sync = new();
    private static readonly Dictionary<string, Action<OutputSchemaContext>> Validators = new(StringComparer.Ordinal)
    {
        [Default] = _ => { },
        [HarnessProposal] = context => ValidateHarnessProposal(context.Handoff, context.Workspace, context.Manifest, context.Graph, context.Spec),
    };

    public static void Register(string id, Action<OutputSchemaContext> validator)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("Schema de saida exige identificador.", nameof(id));
        lock (Sync) Validators[id] = validator;
    }

    public static bool Contains(string id) { lock (Sync) return Validators.ContainsKey(id); }

    public static void Validate(string schemaId, string handoff, string workspace, Manifest? manifest = null, GraphDefinition? graph = null, SpecDefinition? spec = null)
    {
        Action<OutputSchemaContext>? validator;
        lock (Sync) Validators.TryGetValue(schemaId, out validator);
        if (validator is null) throw new InvalidDataException($"Schema de saida desconhecido: {schemaId}.");
        validator(new(handoff, workspace, manifest, graph, spec));
    }

    private static void ValidateHarnessProposal(string handoff, string workspace, Manifest? manifest, GraphDefinition? graph, SpecDefinition? spec)
    {
        HarnessOptimizationProposalOutput proposal;
        try { proposal = Json.Decode<HarnessOptimizationProposalOutput>(handoff); }
        catch (JsonException ex) { throw new InvalidDataException("Handoff invalido para harness-optimization-proposal-v1: estrutura ou tipo incompatível.", ex); }
        if (string.IsNullOrWhiteSpace(proposal.WorkloadProfile) || proposal.ExpectedFutureRuns <= 0 || proposal.ExpectedBenefitCredits <= 0 || proposal.EstimatedCostCredits < 0 || proposal.RiskMargin is < 0 or > 1 || string.IsNullOrWhiteSpace(proposal.CandidateConfigurationHash) || string.IsNullOrWhiteSpace(proposal.Justification) || proposal.Evidence is null || proposal.Evidence.Length == 0 || proposal.Evidence.Any(e => string.IsNullOrWhiteSpace(e.Kind) || string.IsNullOrWhiteSpace(e.Reference) || string.IsNullOrWhiteSpace(e.Hash)) || proposal.MutableSurfaces is null || proposal.HumanApprovalRequiredFor is null || (proposal.MutableSurfaces.Length == 0 && proposal.HumanApprovalRequiredFor.Length == 0))
            throw new InvalidDataException("Proposta de otimizacao incompleta ou invalida.");
        if (proposal.MutableSurfaces.Any(string.IsNullOrWhiteSpace) || proposal.MutableSurfaces.Distinct(StringComparer.Ordinal).Count() != proposal.MutableSurfaces.Length)
            throw new InvalidDataException("Proposta possui mutableSurfaces vazio ou duplicado.");
        if (proposal.HumanApprovalRequiredFor.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("Proposta possui humanApprovalRequiredFor invalido.");
        if (manifest is null || proposal.MutableSurfaces.Length == 0) return;
        var allowedSources = graph?.WritableRoots is { Length: > 0 }
            ? graph.WritableRoots
            : manifest.WritableRoots.Concat(spec?.WritableRoots ?? []).Concat(manifest.Specs.SelectMany(s => s.WritableRoots ?? []));
        var allowed = allowedSources.Select(root => Paths.Inside(workspace, root)).ToArray();
        var immutable = manifest.AuthorityFiles.Concat(manifest.Specs.SelectMany(s => s.Inputs)).Concat(spec?.Inputs ?? []).Select(path => Paths.Inside(workspace, path)).ToArray();
        foreach (var surface in proposal.MutableSurfaces)
        {
            string candidate;
            try { candidate = Paths.Inside(workspace, surface); }
            catch (Exception ex) when (ex is InvalidDataException or UnauthorizedAccessException) { throw new InvalidDataException($"Proposta referencia superficie mutavel fora do escopo autorizado: {surface}.", ex); }
            if (immutable.Any(path => IsWithin(candidate, path) || IsWithin(path, candidate)))
                throw new InvalidDataException($"Proposta referencia superficie imutavel: {surface}.");
            if (!allowed.Any(root => IsWithin(root, candidate)))
                throw new InvalidDataException($"Proposta referencia superficie mutavel fora do escopo autorizado: {surface}.");
        }
    }
    private static bool IsWithin(string root, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmed = root.TrimEnd(Path.DirectorySeparatorChar);
        return path.Equals(trimmed, comparison) || path.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison);
    }
}
public enum GraphNodeType { Agent, Gate, Addendum, Decision, Subgraph, FanOut, FanIn }
public sealed record GraphNode(string Id, GraphNodeType Type, string? Role = null, string[]? VerifyIds = null, string? Subgraph = null, int? MaxVisits = null, string? RoleId = null, string? TargetGraph = null, Dictionary<string, string>? InputBindings = null, decimal? BudgetShare = null, int? MaxCalls = null, Dictionary<string, string>? OutputBindings = null, string[]? Branches = null, FanInMode JoinMode = FanInMode.All, int? Quorum = null, string? Compose = null)
{
    [JsonIgnore] public string EffectiveRole => Role ?? RoleId ?? string.Empty;
    [JsonIgnore] public string? EffectiveSubgraph => TargetGraph ?? Subgraph;
}
public sealed record GraphDefinition(string Id, string RoleSet, string EntryNode, string[] TerminalNodes, GraphNode[] Nodes, GraphEdge[] Edges, int? MaxVisits = null, decimal? CreditBudget = null, LoopMiddlewareDefinition[]? Middleware = null, string[]? HashIgnore = null, int? MaxDepth = null, ParallelismDefinition? Parallelism = null, string? WorkloadProfile = null, string? TaskFamily = null, string[]? WritableRoots = null, [property: JsonConverter(typeof(GraphParameterDictionaryConverter))] Dictionary<string, string>? Parameters = null);
public sealed class GraphParameterDictionaryConverter : JsonConverter<Dictionary<string, string>>
{
    public override Dictionary<string, string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("parameters deve ser um objeto.");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) return values;
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException("parameters possui estrutura inválida.");
            var name = reader.GetString()!;
            if (!reader.Read()) throw new JsonException("parameters possui valor ausente.");
            var value = reader.TokenType switch
            {
                JsonTokenType.String => reader.GetString()!,
                JsonTokenType.Number or JsonTokenType.True or JsonTokenType.False => JsonDocument.ParseValue(ref reader).RootElement.GetRawText(),
                _ => throw new JsonException("parameters aceita apenas valores escalares."),
            };
            if (!values.TryAdd(name, value)) throw new JsonException("parameters contém chave duplicada.");
        }
        throw new JsonException("parameters está incompleto.");
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, string> value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        foreach (var item in value) writer.WriteString(item.Key, item.Value);
        writer.WriteEndObject();
    }
}
public sealed record GraphEdge(string From, string To, int Priority = 0, EdgeGuard? Guard = null);
public sealed record EdgeGuard(Verdict? Verdict = null, bool? GateOk = null, int? ExitCode = null, int? NodeVisits = null, decimal? RemainingCredits = null, int? OpenFindings = null);
public sealed record GraphTransition(string From, string To, int Priority);
public sealed record BranchExecutionResult(string BranchId, GraphExecutionResult Result, GitWorktreeLease? Worktree = null);
public sealed record GraphNodeResult(string NodeId, GraphNodeType Type, Verdict? Verdict = null, bool? GateOk = null, int? ExitCode = null, CommandResult[]? Commands = null, LoopOutcome Outcome = LoopOutcome.Active, GraphExecutionResult? SubgraphResult = null, BranchExecutionResult[]? BranchResults = null, string? SelectedBranch = null);
public sealed record GraphExecutionResult(string GraphId, string TerminalNode, string[] VisitedNodes, GraphTransition[] Transitions, GraphNodeResult[] NodeResults, decimal RemainingCredits = decimal.MaxValue, Dictionary<string, string>? State = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GraphNodeResult[]? PriorNodeResults { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SplitProposal? Split { get; init; }
}
public sealed record HarnessOptimizationEvidence(string Kind, string Reference, string Hash);
public sealed record HarnessOptimizationProposalOutput(string WorkloadProfile, string? TaskFamily, int ExpectedFutureRuns, decimal ExpectedBenefitCredits, decimal EstimatedCostCredits, double RiskMargin, string CandidateConfigurationHash, string Justification, HarnessOptimizationEvidence[] Evidence, string[] MutableSurfaces, string[] HumanApprovalRequiredFor);
