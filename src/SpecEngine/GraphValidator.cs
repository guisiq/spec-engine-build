namespace SpecEngine;

public static class GraphValidator
{
    public static void Validate(Manifest manifest)
    {
        var roleSets = manifest.RoleSets ?? [];
        if (roleSets.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != roleSets.Length)
            throw new InvalidDataException("roleSets contém identificador duplicado.");
        var byId = roleSets.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var resolved = new Dictionary<string, IReadOnlyDictionary<string, RoleDefinition>>(StringComparer.Ordinal);
        foreach (var roleSet in roleSets)
        {
            if (string.IsNullOrWhiteSpace(roleSet.Id)) throw new InvalidDataException("roleSet exige id.");
            Resolve(roleSet, new HashSet<string>(StringComparer.Ordinal));
        }

        ValidateMiddlewares(manifest.Middleware);
        var graphs = manifest.Graphs ?? [];
        if (graphs.Select(g => g.Id).Distinct(StringComparer.Ordinal).Count() != graphs.Length)
            throw new InvalidDataException("graphs contém identificador duplicado.");
        foreach (var graph in graphs) ValidateGraph(graph);
        return;

        IReadOnlyDictionary<string, RoleDefinition> Resolve(RoleSetDefinition set, HashSet<string> path)
        {
            if (resolved.TryGetValue(set.Id, out var found)) return found;
            if (!path.Add(set.Id)) throw new InvalidDataException($"roleSet '{set.Id}' contém ciclo de herança.");
            var roles = new Dictionary<string, RoleDefinition>(StringComparer.Ordinal);
            if (set.Extends is not null)
            {
                if (!byId.TryGetValue(set.Extends, out var parent)) throw new InvalidDataException($"roleSet '{set.Id}' estende conjunto inexistente '{set.Extends}'.");
                foreach (var role in Resolve(parent, path)) roles[role.Key] = role.Value;
            }
            foreach (var role in set.Roles)
            {
                ValidateRole(set.Id, role);
                roles[role.Id] = role;
            }
            path.Remove(set.Id);
            resolved[set.Id] = roles;
            return roles;
        }

        void ValidateRole(string setId, RoleDefinition role)
        {
            if (string.IsNullOrWhiteSpace(role.Id) || string.IsNullOrWhiteSpace(role.Model) || string.IsNullOrWhiteSpace(role.OutputSchemaId) || role.Capabilities.Length == 0)
                throw new InvalidDataException($"Papel '{role.Id}' no roleSet '{setId}' está incompleto.");
            if (role.MaxAiCredits is <= 0) throw new InvalidDataException($"Papel '{role.Id}' possui maxAiCredits inválido.");
            var steps = role.Escalation ?? [];
            if (steps.Select(s => s.AfterCalls).Distinct().Count() != steps.Length || steps.Any(s => s.AfterCalls < 0 || string.IsNullOrWhiteSpace(s.Model) || s.MaxAiCredits is <= 0) ||
                steps.Zip(steps.Skip(1), (a, b) => a.AfterCalls < b.AfterCalls).Any(ok => !ok))
                throw new InvalidDataException($"Papel '{role.Id}' possui escalation inválida.");
            var tools = ToolBroker.Names.ToHashSet(StringComparer.Ordinal);
            foreach (var server in manifest.McpServers ?? []) foreach (var tool in server.Value.Tools) tools.Add(server.Key + "/" + tool);
            foreach (var tool in role.AllowedTools)
                if (!tools.Contains(tool)) throw new InvalidDataException($"Papel '{role.Id}' referencia ferramenta inexistente '{tool}'.");
        }

        void ValidateMiddlewares(LoopMiddlewareDefinition[]? definitions)
        {
            if (definitions is null) return;
            var names = new HashSet<string>(["credit-floor", "minimal-prompt", "tool-compaction", "invariant-verifier", "cooperative-deadline", "clean-worktree"], StringComparer.Ordinal);
            if (definitions.Any(m => !names.Contains(m.Name)) || definitions.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != definitions.Length)
                throw new InvalidDataException("middleware contém nome desconhecido ou duplicado.");
            if (definitions.Any(m => m.CreditFloor <= 0 || m.MaxOutputChars <= 0 || m.HandoffMaxBytes <= 0 || m.HeartbeatTimeoutSeconds <= 0 || m.TargetPaths?.Any(string.IsNullOrWhiteSpace) == true))
                throw new InvalidDataException("middleware contém parâmetro inválido.");
        }

        void ValidateGraph(GraphDefinition graph)
        {
            if (string.IsNullOrWhiteSpace(graph.Id)) throw new InvalidDataException("Grafo exige id.");
            if (!byId.TryGetValue(graph.RoleSet, out var roleSet)) throw new InvalidDataException($"Grafo '{graph.Id}' referencia roleSet inexistente '{graph.RoleSet}'.");
            var roles = Resolve(roleSet, new HashSet<string>(StringComparer.Ordinal));
            ValidateMiddlewares(graph.Middleware);
            var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
            if (nodes.Count != graph.Nodes.Length || graph.Nodes.Any(n => string.IsNullOrWhiteSpace(n.Id)))
                throw new InvalidDataException($"Grafo '{graph.Id}' contém nós vazios ou duplicados.");
            if (!nodes.ContainsKey(graph.EntryNode)) throw new InvalidDataException($"Grafo '{graph.Id}': entryNode '{graph.EntryNode}' inexistente.");
            if (graph.TerminalNodes.Length == 0 || graph.TerminalNodes.Any(id => !nodes.ContainsKey(id)) || graph.TerminalNodes.Distinct(StringComparer.Ordinal).Count() != graph.TerminalNodes.Length)
                throw new InvalidDataException($"Grafo '{graph.Id}' contém terminalNodes inexistentes ou duplicados.");
            if (graph.MaxVisits is <= 0 || graph.CreditBudget is <= 0) throw new InvalidDataException($"Grafo '{graph.Id}' possui limite inválido.");
            var gates = manifest.Verification.Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var node in graph.Nodes)
            {
                if (node.MaxVisits is <= 0) throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' possui maxVisits inválido.");
                switch (node.Type)
                {
                    case GraphNodeType.Agent:
                        if (!roles.ContainsKey(node.EffectiveRole)) throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' referencia papel inexistente '{node.EffectiveRole}'.");
                        break;
                    case GraphNodeType.Gate:
                        if (node.VerifyIds is not { Length: > 0 } || node.VerifyIds.Any(id => !gates.Contains(id)))
                            throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' referencia gate inexistente.");
                        break;
                    case GraphNodeType.Decision:
                        break;
                    case GraphNodeType.Subgraph:
                    case GraphNodeType.FanOut:
                    case GraphNodeType.FanIn:
                        throw new InvalidDataException($"Grafo '{graph.Id}': tipo '{node.Type}' está reservado para uma spec posterior.");
                    default:
                        throw new InvalidDataException($"Grafo '{graph.Id}': tipo de nó inválido em '{node.Id}'.");
                }
                var outgoing = graph.Edges.Where(e => e.From == node.Id).ToArray();
                if (!graph.TerminalNodes.Contains(node.Id) && outgoing.Length == 0)
                    throw new InvalidDataException($"Grafo '{graph.Id}': nó '{node.Id}' não terminal não possui aresta de saída.");
                if (graph.TerminalNodes.Contains(node.Id) && outgoing.Length != 0)
                    throw new InvalidDataException($"Grafo '{graph.Id}': nó terminal '{node.Id}' possui aresta de saída.");
                if (outgoing.Length > 1 && (outgoing.Select(e => e.Priority).Distinct().Count() != outgoing.Length || !outgoing.Any(e => e.Guard is null)))
                    throw new InvalidDataException($"Grafo '{graph.Id}': arestas do nó '{node.Id}' possuem prioridades ambíguas ou não possuem fallback.");
            }
            foreach (var edge in graph.Edges)
            {
                if (!nodes.ContainsKey(edge.From) || !nodes.ContainsKey(edge.To))
                    throw new InvalidDataException($"Grafo '{graph.Id}': aresta '{edge.From}' -> '{edge.To}' referencia nó inexistente.");
                if (edge.Guard is { } guard)
                {
                    var predicates = (guard.Verdict.HasValue ? 1 : 0) + (guard.GateOk.HasValue ? 1 : 0) + (guard.ExitCode.HasValue ? 1 : 0) +
                        (guard.NodeVisits.HasValue ? 1 : 0) + (guard.RemainingCredits.HasValue ? 1 : 0) + (guard.OpenFindings.HasValue ? 1 : 0);
                    if (predicates != 1 || guard.NodeVisits is <= 0 || guard.RemainingCredits is < 0 || guard.OpenFindings is < 0)
                        throw new InvalidDataException($"Grafo '{graph.Id}': guarda da aresta '{edge.From}' -> '{edge.To}' deve conter um único predicado válido.");
                }
            }
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>([graph.EntryNode]);
            while (queue.TryDequeue(out var current)) if (reachable.Add(current))
                foreach (var edge in graph.Edges.Where(e => e.From == current)) queue.Enqueue(edge.To);
            var unreachable = graph.Nodes.Where(n => !reachable.Contains(n.Id)).Select(n => n.Id).ToArray();
            if (unreachable.Length > 0) throw new InvalidDataException($"Grafo '{graph.Id}' contém nó inalcançável '{unreachable[0]}'.");
            if (HasCycle(graph) && graph.MaxVisits is null && graph.CreditBudget is null &&
                !graph.Nodes.Any(n => n.MaxVisits.HasValue) && !graph.Edges.Any(e => e.Guard?.NodeVisits.HasValue == true))
                throw new InvalidDataException($"Grafo '{graph.Id}' contém ciclo sem limite (maxVisits ou creditBudget).");
        }
    }

    public static bool HasCycle(GraphDefinition graph)
    {
        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Visit(string id)
        {
            if (state.TryGetValue(id, out var value)) return value == 1;
            state[id] = 1;
            foreach (var edge in graph.Edges.Where(e => e.From == id)) if (Visit(edge.To)) return true;
            state[id] = 2;
            return false;
        }
        return graph.Nodes.Any(node => state.GetValueOrDefault(node.Id) == 0 && Visit(node.Id));
    }

    public static IReadOnlyDictionary<string, RoleDefinition> Roles(Manifest manifest, string roleSetId)
    {
        var sets = (manifest.RoleSets ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var result = new Dictionary<string, RoleDefinition>(StringComparer.Ordinal);
        void Add(RoleSetDefinition set)
        {
            if (set.Extends is not null) Add(sets[set.Extends]);
            foreach (var role in set.Roles) result[role.Id] = role;
        }
        Add(sets[roleSetId]);
        return result;
    }
}
