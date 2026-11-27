namespace SpecEngine;

public static class ManifestComposition
{
    public static Manifest Resolve(Manifest manifest)
    {
        if (manifest.Imports is not { Length: > 0 }) return manifest;
        var modules = new List<GraphModule>(); var active = new HashSet<string>(StringComparer.Ordinal); var loaded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in manifest.Imports) Load(path);
        var roleSets = (manifest.RoleSets ?? []).ToList(); var graphs = (manifest.Graphs ?? []).ToList(); var middleware = (manifest.Middleware ?? []).ToList();
        foreach (var module in modules)
        {
            Merge(roleSets, module.RoleSets ?? [], x => x.Id, "roleSet");
            Merge(graphs, module.Graphs ?? [], x => x.Id, "grafo");
            Merge(middleware, module.Middleware ?? [], x => x.Name, "middleware");
        }
        var hasMiddleware = manifest.Middleware is not null || modules.Any(m => m.Middleware is not null);
        return manifest with { Imports = [], RoleSets = roleSets.ToArray(), Graphs = graphs.ToArray(), Middleware = hasMiddleware ? middleware.ToArray() : null };
        void Load(string relative)
        {
            var full = Paths.Inside(manifest.Workspace, relative);
            if (!File.Exists(full)) throw new FileNotFoundException("Módulo de composição não encontrado.", relative);
            var canonical = Path.GetFullPath(full);
            if (!active.Add(canonical)) throw new InvalidDataException("Ciclo de imports detectado: " + relative + ".");
            if (!loaded.Add(canonical)) { active.Remove(canonical); return; }
            var module = Json.Decode<GraphModule>(File.ReadAllText(full));
            foreach (var dependency in module.Imports ?? [])
                Load(Path.GetRelativePath(manifest.Workspace, Paths.Inside(Path.GetDirectoryName(full)!, dependency)));
            modules.Add(module); active.Remove(canonical);
        }
    }

    private static void Merge<T>(List<T> target, IEnumerable<T> incoming, Func<T, string> key, string kind)
    {
        var ids = target.Select(key).ToHashSet(StringComparer.Ordinal);
        foreach (var item in incoming)
        {
            if (string.IsNullOrWhiteSpace(key(item)) || !ids.Add(key(item))) throw new InvalidDataException($"Colisão de {kind} importado: {key(item)}.");
            target.Add(item);
        }
    }

    public static void Validate(Manifest manifest)
    {
        if (manifest.MaxSubgraphDepth < 1 || manifest.MaxConsecutiveDiagnosticIterations is <= 0) throw new InvalidDataException("Limite hierárquico ou anti-fragmentação inválido.");
        var specs = manifest.Specs.Select(s => s.Id).ToHashSet(StringComparer.Ordinal); var objectives = manifest.Objectives ?? [];
        if (objectives.Select(o => o.Id).Distinct(StringComparer.Ordinal).Count() != objectives.Length) throw new InvalidDataException("objectives contém identificador duplicado.");
        foreach (var objective in objectives)
        {
            Paths.Id(objective.Id);
            if (string.IsNullOrWhiteSpace(objective.Goal) || objective.Specs.Length == 0 || objective.Specs.Any(id => !specs.Contains(id)) || objective.CreditBudget is <= 0 || objective.MaxWallSeconds is <= 0 || objective.MaxConsecutiveDiagnosticIterations is <= 0)
                throw new InvalidDataException($"Objetivo '{objective.Id}' está incompleto ou possui limite inválido.");
            if (!(manifest.Graphs ?? []).Any(g => g.Id == objective.Graph)) throw new InvalidDataException($"Objetivo '{objective.Id}' referencia grafo inexistente '{objective.Graph}'.");
            if (objective.PostObjectiveGraph is not null && !(manifest.Graphs ?? []).Any(g => g.Id == objective.PostObjectiveGraph)) throw new InvalidDataException($"Objetivo '{objective.Id}' referencia postObjectiveGraph inexistente.");
        }
        if (objectives.SelectMany(o => o.Specs).GroupBy(x => x).Any(g => g.Count() > 1)) throw new InvalidDataException("Uma spec não pode pertencer a mais de um objetivo.");
    }

    public static bool DiagnosticGuardTripped(Manifest manifest, SpecDefinition spec, ProgressRecord[] progress)
    {
        var limit = manifest.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal))?.MaxConsecutiveDiagnosticIterations ?? manifest.MaxConsecutiveDiagnosticIterations;
        return limit is not null && progress.Reverse().TakeWhile(p => p.ChangedFiles.Length == 0 && p.DiscardedHypotheses.Length == 0).Count() >= limit.Value;
    }

    public static string ObjectiveContractHash(ObjectiveDefinition objective) => Identity.Text(Json.Encode(new { objective.Id, objective.Goal, objective.Graph, objective.CreditBudget, objective.MaxWallSeconds, objective.PostObjectiveGraph, objective.MaxConsecutiveDiagnosticIterations, Engine.PolicyVersion }));
}

public static class GraphValidator
{
    public static void Validate(Manifest manifest)
    {
        manifest = ManifestComposition.Resolve(manifest); ManifestComposition.Validate(manifest);
        var roleSets = manifest.RoleSets ?? [];
        if (roleSets.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != roleSets.Length) throw new InvalidDataException("roleSets contém identificador duplicado.");
        var byId = roleSets.ToDictionary(r => r.Id, StringComparer.Ordinal); var resolved = new Dictionary<string, IReadOnlyDictionary<string, RoleDefinition>>(StringComparer.Ordinal);
        foreach (var roleSet in roleSets) Resolve(roleSet, new HashSet<string>(StringComparer.Ordinal));
        ValidateMiddlewares(manifest.Middleware);
        var graphs = manifest.Graphs ?? [];
        if (graphs.Select(g => g.Id).Distinct(StringComparer.Ordinal).Count() != graphs.Length) throw new InvalidDataException("graphs contém identificador duplicado.");
        foreach (var graph in graphs) ValidateGraph(graph);
        ValidateSubgraphs(graphs, manifest.MaxSubgraphDepth);
        return;

        IReadOnlyDictionary<string, RoleDefinition> Resolve(RoleSetDefinition set, HashSet<string> path)
        {
            if (resolved.TryGetValue(set.Id, out var found)) return found;
            if (string.IsNullOrWhiteSpace(set.Id)) throw new InvalidDataException("roleSet exige id.");
            if (!path.Add(set.Id)) throw new InvalidDataException($"roleSet '{set.Id}' contém ciclo de herança.");
            var roles = new Dictionary<string, RoleDefinition>(StringComparer.Ordinal);
            if (set.Extends is not null)
            {
                if (!byId.TryGetValue(set.Extends, out var parent)) throw new InvalidDataException($"roleSet '{set.Id}' estende conjunto inexistente '{set.Extends}'.");
                foreach (var role in Resolve(parent, path)) roles[role.Key] = role.Value;
            }
            foreach (var role in set.Roles) { ValidateRole(set.Id, role); if (roles.ContainsKey(role.Id)) roles[role.Id] = role; else roles.Add(role.Id, role); }
            path.Remove(set.Id); resolved[set.Id] = roles; return roles;
        }

        void ValidateRole(string setId, RoleDefinition role)
        {
            if (string.IsNullOrWhiteSpace(role.Id) || string.IsNullOrWhiteSpace(role.Model) || string.IsNullOrWhiteSpace(role.OutputSchemaId) || role.Capabilities.Length == 0) throw new InvalidDataException($"Papel '{role.Id}' no roleSet '{setId}' está incompleto.");
            if (role.MaxAiCredits is <= 0) throw new InvalidDataException($"Papel '{role.Id}' possui maxAiCredits inválido.");
            var steps = role.Escalation ?? [];
            if (steps.Select(s => s.AfterCalls).Distinct().Count() != steps.Length || steps.Any(s => s.AfterCalls < 0 || string.IsNullOrWhiteSpace(s.Model) || s.MaxAiCredits is <= 0) || steps.Zip(steps.Skip(1), (a, b) => a.AfterCalls < b.AfterCalls).Any(ok => !ok)) throw new InvalidDataException($"Papel '{role.Id}' possui escalation inválida.");
            var tools = ToolBroker.Names.ToHashSet(StringComparer.Ordinal); foreach (var server in manifest.McpServers ?? []) foreach (var tool in server.Value.Tools) tools.Add(server.Key + "/" + tool);
            foreach (var tool in role.AllowedTools) if (!tools.Contains(tool)) throw new InvalidDataException($"Papel '{role.Id}' referencia ferramenta inexistente '{tool}'.");
        }

        void ValidateMiddlewares(LoopMiddlewareDefinition[]? definitions)
        {
            if (definitions is null) return;
            var names = new HashSet<string>(["credit-floor", "minimal-prompt", "tool-compaction", "invariant-verifier", "cooperative-deadline", "clean-worktree"], StringComparer.Ordinal);
            if (definitions.Any(m => !names.Contains(m.Name)) || definitions.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != definitions.Length) throw new InvalidDataException("middleware contém nome desconhecido ou duplicado.");
            if (definitions.Any(m => m.CreditFloor <= 0 || m.MaxOutputChars <= 0 || m.HandoffMaxBytes <= 0 || m.HeartbeatTimeoutSeconds <= 0 || m.TargetPaths?.Any(string.IsNullOrWhiteSpace) == true)) throw new InvalidDataException("middleware contém parâmetro inválido.");
        }

        void ValidateGraph(GraphDefinition graph)
        {
            Paths.Id(graph.Id);
            if (!byId.TryGetValue(graph.RoleSet, out var roleSet)) throw new InvalidDataException($"Grafo '{graph.Id}' referencia roleSet inexistente '{graph.RoleSet}'.");
            var roles = Resolve(roleSet, new HashSet<string>(StringComparer.Ordinal)); ValidateMiddlewares(graph.Middleware);
            if (graph.MaxDepth is <= 0) throw new InvalidDataException($"Grafo '{graph.Id}' possui maxDepth inválido.");
            var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal); if (nodes.Count != graph.Nodes.Length || graph.Nodes.Any(n => string.IsNullOrWhiteSpace(n.Id))) throw new InvalidDataException($"Grafo '{graph.Id}' contém nós vazios ou duplicados.");
            foreach (var nodeId in nodes.Keys) Paths.Id(nodeId);
            if (!nodes.ContainsKey(graph.EntryNode)) throw new InvalidDataException($"Grafo '{graph.Id}': entryNode '{graph.EntryNode}' inexistente.");
            if (graph.TerminalNodes.Length == 0 || graph.TerminalNodes.Any(id => !nodes.ContainsKey(id)) || graph.TerminalNodes.Distinct(StringComparer.Ordinal).Count() != graph.TerminalNodes.Length) throw new InvalidDataException($"Grafo '{graph.Id}' contém terminalNodes inexistentes ou duplicados.");
            if (graph.MaxVisits is <= 0 || graph.CreditBudget is <= 0) throw new InvalidDataException($"Grafo '{graph.Id}' possui limite inválido.");
            var gates = manifest.Verification.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var node in graph.Nodes)
            {
                if (node.MaxVisits is <= 0 || node.MaxCalls is <= 0 || node.BudgetShare is <= 0) throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' possui limite inválido.");
                switch (node.Type)
                {
                    case GraphNodeType.Agent: if (!roles.ContainsKey(node.EffectiveRole)) throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' referencia papel inexistente '{node.EffectiveRole}'."); break;
                    case GraphNodeType.Gate: if (node.VerifyIds is not { Length: > 0 } || node.VerifyIds.Any(id => !gates.Contains(id))) throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' referencia gate inexistente."); break;
                    case GraphNodeType.Decision: break;
                    case GraphNodeType.Subgraph: if (string.IsNullOrWhiteSpace(node.EffectiveSubgraph)) throw new InvalidDataException($"Grafo '{graph.Id}': nó Subgraph '{node.Id}' exige targetGraph."); break;
                    case GraphNodeType.FanOut: case GraphNodeType.FanIn: throw new InvalidDataException($"Grafo '{graph.Id}': tipo '{node.Type}' está reservado para uma spec posterior.");
                    default: throw new InvalidDataException($"Grafo '{graph.Id}': tipo de nó inválido em '{node.Id}'.");
                }
                var outgoing = graph.Edges.Where(e => e.From == node.Id).ToArray();
                if (!graph.TerminalNodes.Contains(node.Id) && outgoing.Length == 0) throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' não terminal não possui aresta de saída.");
                if (graph.TerminalNodes.Contains(node.Id) && outgoing.Length != 0) throw new InvalidDataException($"Grafo '{graph.Id}': nó terminal '{node.Id}' possui aresta de saída.");
                if (outgoing.Length > 1 && (outgoing.Select(e => e.Priority).Distinct().Count() != outgoing.Length || !outgoing.Any(e => e.Guard is null))) throw new InvalidDataException($"Grafo '{graph.Id}': arestas do nó '{node.Id}' possuem prioridades ambíguas ou não possuem fallback.");
            }
            foreach (var edge in graph.Edges)
            {
                if (!nodes.ContainsKey(edge.From) || !nodes.ContainsKey(edge.To)) throw new InvalidDataException($"Grafo '{graph.Id}': aresta '{edge.From}' -> '{edge.To}' referencia nó inexistente.");
                if (edge.Guard is { } guard)
                {
                    var predicates = (guard.Verdict.HasValue ? 1 : 0) + (guard.GateOk.HasValue ? 1 : 0) + (guard.ExitCode.HasValue ? 1 : 0) + (guard.NodeVisits.HasValue ? 1 : 0) + (guard.RemainingCredits.HasValue ? 1 : 0) + (guard.OpenFindings.HasValue ? 1 : 0);
                    if (predicates != 1 || guard.NodeVisits is <= 0 || guard.RemainingCredits is < 0 || guard.OpenFindings is < 0) throw new InvalidDataException($"Grafo '{graph.Id}': guarda da aresta '{edge.From}' -> '{edge.To}' deve conter um único predicado válido.");
                }
            }
            var reachable = new HashSet<string>(StringComparer.Ordinal); var queue = new Queue<string>([graph.EntryNode]);
            while (queue.TryDequeue(out var current)) if (reachable.Add(current)) foreach (var edge in graph.Edges.Where(e => e.From == current)) queue.Enqueue(edge.To);
            var unreachable = graph.Nodes.Where(n => !reachable.Contains(n.Id)).Select(n => n.Id).ToArray(); if (unreachable.Length > 0) throw new InvalidDataException($"Grafo '{graph.Id}' contém nó inalcançável '{unreachable[0]}'.");
            if (HasCycle(graph) && graph.MaxVisits is null && graph.CreditBudget is null && !graph.Nodes.Any(n => n.MaxVisits.HasValue) && !graph.Edges.Any(e => e.Guard?.NodeVisits.HasValue == true)) throw new InvalidDataException($"Grafo '{graph.Id}' contém ciclo sem limite (maxVisits ou creditBudget).");
        }
    }

    private static void ValidateSubgraphs(GraphDefinition[] graphs, int globalMaxDepth)
    {
        var byId = graphs.ToDictionary(g => g.Id, StringComparer.Ordinal); var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var graph in graphs) Visit(graph.Id, 0, [graph.Id]);
        void Visit(string id, int level, List<string> path)
        {
            var graph = byId[id];
            if (level > globalMaxDepth || level > graph.MaxDepth.GetValueOrDefault(globalMaxDepth)) throw new InvalidDataException($"Profundidade de subgrafos excede maxDepth no grafo '{id}'.");
            if (!active.Add(id)) throw new InvalidDataException("Ciclo de Subgraph detectado: " + string.Join(" -> ", path) + ".");
            foreach (var target in graph.Nodes.Where(n => n.Type == GraphNodeType.Subgraph).Select(n => n.EffectiveSubgraph!))
            {
                if (!byId.TryGetValue(target, out _)) throw new InvalidDataException($"Nó Subgraph referencia grafo inexistente '{target}'.");
                path.Add(target); Visit(target, level + 1, path); path.RemoveAt(path.Count - 1);
            }
            active.Remove(id);
        }
    }

    public static bool HasCycle(GraphDefinition graph)
    {
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Visit(string id) { if (state.TryGetValue(id, out var value)) return value == 1; state[id] = 1; foreach (var edge in graph.Edges.Where(e => e.From == id)) if (Visit(edge.To)) return true; state[id] = 2; return false; }
        return graph.Nodes.Any(node => state.GetValueOrDefault(node.Id) == 0 && Visit(node.Id));
    }

    public static IReadOnlyDictionary<string, RoleDefinition> Roles(Manifest manifest, string roleSetId)
    {
        manifest = ManifestComposition.Resolve(manifest); var sets = (manifest.RoleSets ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal); var result = new Dictionary<string, RoleDefinition>(StringComparer.Ordinal);
        void Add(RoleSetDefinition set) { if (set.Extends is not null) Add(sets[set.Extends]); foreach (var role in set.Roles) result[role.Id] = role; }
        Add(sets[roleSetId]); return result;
    }
}
