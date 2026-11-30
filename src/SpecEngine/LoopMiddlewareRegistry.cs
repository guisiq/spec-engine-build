namespace SpecEngine;

/// <summary>
/// Registro dos middlewares do loop: nome → fábrica, participação no pipeline padrão e obrigatoriedade nos grafos de execução.
/// É o ponto de extensão: um plugin registra seu middleware aqui e ele passa a valer no manifesto (validação, pipeline e padrão)
/// sem editar listas fixas.
/// </summary>
public static class LoopMiddlewareRegistry
{
    public sealed record Environment(string[]? HashIgnore);
    public sealed record Registration(string Name, Func<LoopMiddlewareDefinition, Environment, ILoopMiddleware> Create, bool InDefaultPipeline = true, bool RequiredForExecution = false);

    private static readonly object Sync = new();
    private static readonly List<Registration> Items = [];

    static LoopMiddlewareRegistry()
    {
        Register(new("credit-floor", (d, _) => new CreditFloorGuardMiddleware(d)));
        Register(new("minimal-prompt", (d, _) => new MinimalPromptAssemblerMiddleware(d)));
        Register(new("tool-compaction", (d, _) => new ToolOutputCompactionMiddleware(d)));
        Register(new("invariant-verifier", (d, e) => new InvariantVerifierMiddleware(d, e.HashIgnore), RequiredForExecution: true));
        Register(new("cooperative-deadline", (d, _) => new CooperativeDeadlineMiddleware(d)));
        Register(new("clean-worktree", (d, _) => new CleanWorktreePreCommitMiddleware(d)));
    }

    /// <summary>Registra (ou substitui, mantendo a posição) um middleware; a ordem de registro é a ordem do pipeline padrão.</summary>
    public static void Register(Registration registration)
    {
        lock (Sync)
        {
            var index = Items.FindIndex(item => item.Name == registration.Name);
            if (index >= 0) Items[index] = registration; else Items.Add(registration);
        }
    }

    public static Registration[] All() { lock (Sync) return Items.ToArray(); }
    public static bool Contains(string name) => All().Any(item => item.Name == name);

    public static ILoopMiddleware Create(LoopMiddlewareDefinition definition, Environment environment) =>
        All().FirstOrDefault(item => item.Name == definition.Name)?.Create(definition, environment)
        ?? throw new InvalidDataException("middleware desconhecido: " + definition.Name);

    public static LoopMiddlewareDefinition[] DefaultDefinitions() => All().Where(item => item.InDefaultPipeline).Select(item => new LoopMiddlewareDefinition(item.Name)).ToArray();

    public static string[] RequiredForExecution() => All().Where(item => item.RequiredForExecution).Select(item => item.Name).ToArray();

    public static void Validate(LoopMiddlewareDefinition[]? definitions)
    {
        if (definitions is null) return;
        if (definitions.Any(m => !Contains(m.Name)) || definitions.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != definitions.Length
            || definitions.Any(m => m.CreditFloor <= 0 || m.MaxOutputChars <= 0 || m.HandoffMaxBytes <= 0 || m.HeartbeatTimeoutSeconds <= 0 || m.TargetPaths?.Any(string.IsNullOrWhiteSpace) == true))
            throw new InvalidDataException("middleware invalido.");
    }

    /// <summary>Middlewares efetivos de um grafo (definições do grafo, do manifesto ou o padrão registrado), precedidos da allowlist de ferramentas.</summary>
    public static IEnumerable<ILoopMiddleware> Build(Manifest manifest, GraphDefinition? graph)
    {
        var definitions = (graph?.Middleware ?? manifest.Middleware ?? DefaultDefinitions()).Where(m => m.Enabled);
        var environment = new Environment(graph?.HashIgnore ?? manifest.HashIgnore);
        return definitions.Select(definition => Create(definition, environment)).Prepend(new RoleToolAllowlistMiddleware());
    }
}
