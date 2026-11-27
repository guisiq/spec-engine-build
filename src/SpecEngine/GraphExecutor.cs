namespace SpecEngine;

public sealed record GraphAgentRequest(string ExecutionId, GraphDefinition Graph, GraphNode Node, RoleDefinition Role, SpecDefinition Spec, string Workspace, decimal RemainingCredits, int Attempt);
public interface IGraphAgentRunner { Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct); }

public sealed class GraphExecutor(IAgentRunner agents, IVerifier verifier, IGraphAgentRunner? customAgents = null)
{
    public async Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct)
    {
        GraphValidator.Validate(manifest);
        var graph = (manifest.Graphs ?? []).SingleOrDefault(g => g.Id == graphId) ?? throw new InvalidOperationException($"Grafo não declarado: {graphId}.");
        var roles = GraphValidator.Roles(manifest, graph.RoleSet);
        var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var store = new Store(manifest.Workspace);
        var runId = Guid.NewGuid().ToString("N");
        var visits = new Dictionary<string, int>(StringComparer.Ordinal);
        var visited = new List<string>(); var transitions = new List<GraphTransition>(); var results = new List<GraphNodeResult>();
        var remaining = graph.CreditBudget ?? manifest.CreditBudget ?? decimal.MaxValue;
        var nodeId = graph.EntryNode; AgentResult? lastAgent = null; bool? gateOk = null; int? exitCode = null;
        var maxSteps = graph.MaxVisits.HasValue ? graph.MaxVisits.Value * graph.Nodes.Length : 10_000;
        for (var step = 0; step < maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested(); var node = nodes[nodeId]; var count = visits.GetValueOrDefault(nodeId) + 1; visits[nodeId] = count;
            var limit = node.MaxVisits ?? graph.MaxVisits;
            if (limit.HasValue && count > limit.Value) throw new InvalidOperationException($"Nó '{nodeId}' excedeu maxVisits ({limit.Value}) no grafo '{graph.Id}'.");
            visited.Add(nodeId); store.Event(runId, "NodeEntered", new { graph = graph.Id, node = nodeId, visit = count }, spec.Id);
            var result = await ExecuteNode(node, count); results.Add(result);
            if (result.GateOk.HasValue) gateOk = result.GateOk; if (result.ExitCode.HasValue) exitCode = result.ExitCode;
            store.Event(runId, "NodeCompleted", new { graph = graph.Id, node = nodeId, verdict = result.Verdict, gateOk = result.GateOk, exitCode = result.ExitCode }, spec.Id);
            if (graph.TerminalNodes.Contains(nodeId, StringComparer.Ordinal)) return new(graph.Id, nodeId, visited.ToArray(), transitions.ToArray(), results.ToArray());
            var outgoing = graph.Edges.Where(e => e.From == nodeId).OrderByDescending(e => e.Priority).ToArray();
            var selected = outgoing.FirstOrDefault(e => e.Guard is not null && Matches(e.Guard, count)) ?? outgoing.FirstOrDefault(e => e.Guard is null);
            if (selected is null) throw new InvalidOperationException($"Nenhuma guarda correspondeu à saída do nó '{nodeId}' no grafo '{graph.Id}'.");
            transitions.Add(new(nodeId, selected.To, selected.Priority));
            store.Event(runId, "EdgeTaken", new { graph = graph.Id, from = selected.From, to = selected.To, selected.Priority }, spec.Id); nodeId = selected.To;
        }
        throw new InvalidOperationException($"Execução do grafo '{graph.Id}' excedeu o limite determinístico de etapas.");

        async Task<GraphNodeResult> ExecuteNode(GraphNode node, int visit)
        {
            switch (node.Type)
            {
                case GraphNodeType.Agent:
                    var definition = roles[node.EffectiveRole]; AgentResult agent;
                    if (customAgents is not null) agent = await customAgents.RunAsync(new(runId, graph, node, definition, spec, manifest.Workspace, remaining, visit), ct);
                    else
                    {
                        if (!Enum.TryParse<Role>(definition.Id, true, out var legacy)) throw new InvalidOperationException($"Papel customizado '{definition.Id}' exige IGraphAgentRunner.");
                        var broker = new ToolBroker(manifest, spec, legacy, store, runId, maxCalls: manifest.MaxToolCalls);
                        agent = await agents.RunAsync(new(runId, legacy, spec, string.Empty, manifest.Workspace, Settings: new(legacy, definition.Model, definition.MaxAiCredits, definition.Experimental, definition.Escalation)), broker, ct);
                    }
                    lastAgent = agent; if (agent.Usage?.AiCredits is { } cost) remaining -= cost;
                    return new(node.Id, node.Type, agent.Verdict);
                case GraphNodeType.Gate:
                    var commands = await verifier.VerifyAsync(manifest, ct); var ids = node.VerifyIds!;
                    var selected = ids.Select(id => commands.SingleOrDefault(c => c.Id == id) ?? new CommandResult(id, -1, false, "Gate não retornado pelo verificador.", 0)).ToArray();
                    var ok = selected.All(r => r.ExitCode == 0 && !r.TimedOut);
                    return new(node.Id, node.Type, GateOk: ok, ExitCode: ok ? 0 : selected.First(r => r.ExitCode != 0 || r.TimedOut).ExitCode, Commands: selected);
                case GraphNodeType.Decision: return new(node.Id, node.Type, lastAgent?.Verdict, gateOk, exitCode);
                default: throw new InvalidOperationException($"Tipo de nó não executável nesta versão: {node.Type}.");
            }
        }
        bool Matches(EdgeGuard guard, int fromVisits)
        {
            if (guard.Verdict.HasValue) return lastAgent?.Verdict == guard.Verdict;
            if (guard.GateOk.HasValue) return gateOk == guard.GateOk;
            if (guard.ExitCode.HasValue) return exitCode == guard.ExitCode;
            if (guard.NodeVisits.HasValue) return fromVisits < guard.NodeVisits.Value;
            if (guard.RemainingCredits.HasValue) return remaining >= guard.RemainingCredits.Value;
            if (guard.OpenFindings.HasValue) return (lastAgent?.Findings.Length ?? 0) == guard.OpenFindings.Value; return false;
        }
    }
}
