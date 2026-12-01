using System.Text;

namespace SpecEngine;

/// <summary>
/// Serviços de contrato do manifesto: carga, validação, hash de contrato e validação de handoff.
/// A execução é feita somente por <see cref="GraphExecutor"/>.
/// </summary>
public static class Engine
{
    public const string PolicyVersion = "engine-policy-v3";
    public const int DefaultHandoffMaxBytes = 16 * 1024;

    /// <summary>Limite de handoff efetivo: o do middleware invariant-verifier habilitado do grafo/manifesto, ou o padrão.</summary>
    public static int HandoffMaxBytes(Manifest m, GraphDefinition? graph = null) =>
        (graph?.Middleware ?? m.Middleware)?.FirstOrDefault(d => d.Name == "invariant-verifier" && d.Enabled)?.HandoffMaxBytes ?? DefaultHandoffMaxBytes;

    public static Manifest Load(string path)
    {
        var manifest = ManifestSources.Read(path);
        manifest = manifest with { Workspace = Path.GetFullPath(manifest.Workspace, Path.GetDirectoryName(Path.GetFullPath(path))!) };
        return DefaultGraph.Apply(ManifestComposition.Resolve(manifest));
    }

    public static void Validate(Manifest m) => Validate(m, null);

    internal static void Validate(Manifest m, IReadOnlySet<string>? plannedInputs)
    {
        m = DefaultGraph.Apply(m);
        if (!Directory.Exists(m.Workspace) || m.Specs.Length == 0 || m.AuthorityFiles.Length == 0 || m.ContextChars < 1024 || m.AgentTimeoutSeconds < 1)
            throw new InvalidDataException("Manifesto incompleto ou orçamento inválido.");
        if (m.HandoffHeadings is { } headings && (headings.Any(h => string.IsNullOrWhiteSpace(h) || h != h.Trim() || h.Contains('\r') || h.Contains('\n')) || headings.Distinct(StringComparer.Ordinal).Count() != headings.Length))
            throw new InvalidDataException("handoffHeadings exige títulos únicos, não vazios, de uma linha e sem espaços nas extremidades.");
        var commands = m.Verification.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (commands.Count != m.Verification.Length || !m.Verification.Any(c => c.Required)) throw new InvalidDataException("Gates obrigatórios ausentes/duplicados.");
        foreach (var c in m.Verification) if (string.IsNullOrWhiteSpace(c.FileName) || c.TimeoutSeconds < 1) throw new InvalidDataException("Comando inválido.");
        foreach (var file in m.AuthorityFiles) if (!File.Exists(Paths.Inside(m.Workspace, file))) throw new FileNotFoundException(file);
        RolePolicy.Validate(m); SpecProfilePolicy.Validate(m); RoleRunLimits.Validate(m); ExternalGate.Validate(m); ValidateLocalDecision(m.LocalDecision); McpPolicy.Validate(m); PromptTemplates.Validate(m);
        var external = (m.ExternalPrerequisites ?? []).Select(e => e.SpecId).ToHashSet(StringComparer.Ordinal);
        var byId = m.Specs.ToDictionary(s => s.Id, StringComparer.Ordinal);
        if (byId.Count != m.Specs.Length) throw new InvalidDataException("Spec duplicada.");
        foreach (var spec in m.Specs)
        {
            Paths.Id(spec.Id);
            if (spec.Dependencies.Any(d => d == spec.Id || (!byId.ContainsKey(d) && !external.Contains(d)))) throw new InvalidDataException("Dependência inexistente ou autorreferencial.");
            if (spec.Criteria.Length == 0 || spec.Criteria.Select(c => c.Id).Distinct().Count() != spec.Criteria.Length) throw new InvalidDataException("Critérios ausentes/duplicados.");
            foreach (var c in spec.Criteria)
                if (c.VerifyIds.Length == 0 || c.VerifyIds.Any(id => !m.Verification.Any(v => v.Id == id && v.Required))) throw new InvalidDataException("Critério sem gate obrigatório.");
            foreach (var file in spec.Inputs) if (!File.Exists(Paths.Inside(m.Workspace, file)) && plannedInputs?.Contains(file) != true) throw new FileNotFoundException(file);
            foreach (var root in spec.WritableRoots ?? []) _ = Paths.Inside(m.Workspace, root);
            if (spec.Parent is { } parent && (!byId.TryGetValue(parent, out var parentSpec) || parentSpec.Parent is not null || Array.IndexOf(m.Specs, parentSpec) <= Array.IndexOf(m.Specs, spec)))
                throw new InvalidDataException("Subspec deve preceder uma spec pai sem pai: " + spec.Id);
        }
        ValidateDependencyDag(m.Specs, external);
        foreach (var root in m.WritableRoots) _ = Paths.Inside(m.Workspace, root);
        foreach (var source in m.AppendOnlySources ?? [])
        {
            if (string.IsNullOrWhiteSpace(source) || source != Path.GetRelativePath(m.Workspace, Paths.Inside(m.Workspace, source)).Replace('\\', '/') || source == ".")
                throw new InvalidDataException("appendOnlySources exige caminhos de arquivos relativos normalizados: " + source);
        }
        ValidateExternalModels(m);
        GraphValidator.Validate(m);
        GraphSequence.Validate(m);
        LoopPlanner.Validate(m);
    }

    private static void ValidateDependencyDag(SpecDefinition[] specs, HashSet<string> external)
    {
        var byId = specs.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var state = new Dictionary<string, byte>(StringComparer.Ordinal);
        foreach (var spec in specs) Visit(spec.Id);
        void Visit(string id)
        {
            if (external.Contains(id)) return;
            if (state.TryGetValue(id, out var marker)) { if (marker == 1) throw new InvalidDataException("Ciclo de dependências entre specs."); return; }
            state[id] = 1;
            foreach (var dependency in byId[id].Dependencies) Visit(dependency);
            state[id] = 2;
        }
    }

    private static void ValidateLocalDecision(LocalDecisionSettings? d)
    {
        if (d is null) return;
        if (!Uri.TryCreate(d.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != "http" || !uri.IsLoopback) throw new InvalidDataException("localDecision.endpoint precisa ser HTTP loopback.");
        if (d.Command is not null && (string.IsNullOrWhiteSpace(d.Command) || d.BudgetBytes is < 16 * 1024 * 1024 or > InferenceSupervisor.DefaultBudgetBytes || d.StartupSeconds is < 1 or > 600))
            throw new InvalidDataException("localDecision: comando, orçamento (16 MiB..2.000.000.000 bytes) ou inicialização (1..600 s) inválidos.");
        if (d.Model is { } model && new[] { model.ModelId, model.WeightsHash, model.Quantization, model.Runtime, model.Template }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("localDecision.model exige modelId, weightsHash, quantization, runtime e template.");
    }

    private static void ValidateExternalModels(Manifest m)
    {
        foreach (var (name, model) in m.ExternalModels ?? [])
        {
            if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("externalModels: nome inválido.");
            if (string.IsNullOrWhiteSpace(model.Provider) || string.IsNullOrWhiteSpace(model.ModelId) || string.IsNullOrWhiteSpace(model.Endpoint))
                throw new InvalidDataException($"externalModels.{name}: provider, modelId e endpoint são obrigatórios.");
            if (!Uri.TryCreate(model.Endpoint, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") || uri.UserInfo.Length != 0)
                throw new InvalidDataException($"externalModels.{name}: endpoint precisa ser HTTP/HTTPS, sem credenciais na URL.");
            if (model.Runtime is not null && string.IsNullOrWhiteSpace(model.Runtime))
                throw new InvalidDataException($"externalModels.{name}: runtime não pode ser vazio se definido.");
        }
    }

    public static string ContractHash(Manifest m, SpecDefinition spec)
    {
        var referenced = spec.Criteria.SelectMany(c => c.VerifyIds).ToHashSet(StringComparer.Ordinal);
        var verification = m.Verification.Where(v => referenced.Contains(v.Id)).ToArray();
        var contract = Identity.Text(Json.Encode(new { m.AuthorityFiles, Verification = verification, m.WritableRoots, m.HandoffHeadings, m.HashIgnore, spec, PolicyVersion }));
        if (m.AppendOnlySources is { Length: > 0 } paths) contract = Identity.Text(contract + "\n" + Json.Encode(paths.Order(StringComparer.Ordinal)));
        return m.ExternalRoots is { Length: > 0 } roots ? Identity.Text(contract + "\n" + Json.Encode(roots)) : contract;
    }

    /// <summary>Instrução do contrato do handoff que entra no prompt dos agentes; os mesmos limites são aplicados por <see cref="ValidateHandoff"/>.</summary>
    public static string HandoffContract(Manifest m, GraphDefinition? graph = null) =>
        $"Até {HandoffMaxBytes(m, graph)} bytes UTF-8. " + (m.HandoffHeadings is { Length: > 0 } headings
            ? "Inclua cada título de handoffHeadings como uma linha exata; não traduza nem altere os títulos. O conteúdo livre deve ser em português do Brasil.\nhandoffHeadings: " + Json.Encode(headings)
            : "Estrutura livre: handoffHeadings está ausente, nulo ou vazio; não há títulos obrigatórios. Escreva em português do Brasil.");

    /// <summary>Limite de bytes e títulos obrigatórios do handoff; o limite padrão é o mesmo do middleware invariant-verifier.</summary>
    public static void ValidateHandoff(string text, string[]? headings = null, int maxBytes = DefaultHandoffMaxBytes)
    {
        var errors = HandoffErrors(text, headings, maxBytes).ToArray();
        if (errors.Length > 0) throw new InvalidDataException(string.Join("\n", errors));
    }

    internal static IEnumerable<string> HandoffErrors(string text, string[]? headings, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetByteCount(text); if (bytes > maxBytes) yield return $"Handoff excede o limite de {maxBytes / 1024} KiB ({maxBytes} bytes UTF-8): {bytes} bytes.";
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal); var missing = (headings ?? []).Where(h => !lines.Contains(h)).ToArray();
        if (missing.Length > 0) yield return "Handoff inválido: títulos obrigatórios ausentes (handoffHeadings): " + string.Join(", ", missing);
    }
}
