namespace SpecEngine;

public sealed record GraphAgentRequest(string ExecutionId, GraphDefinition Graph, GraphNode Node, RoleDefinition Role, SpecDefinition Spec, string Workspace, decimal RemainingCredits, int Attempt, string Prompt = "", string NodePath = "", int? MaxCalls = null);
public interface IGraphAgentRunner { Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct); }

public sealed class GraphExecutor(IAgentRunner agents, IVerifier verifier, IGraphAgentRunner? customAgents = null)
{
    private sealed class Budget(decimal remaining)
    {
        public decimal Remaining { get; private set; } = remaining;
        public void Spend(decimal value)
        {
            if (value < 0 || value > Remaining) throw new InvalidOperationException("Orçamento do grafo excedido.");
            Remaining -= value;
        }
    }

    public async Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct)
    {
        manifest = ManifestComposition.Resolve(manifest);
        GraphValidator.Validate(manifest);
        var root = (manifest.Graphs ?? []).SingleOrDefault(g => g.Id == graphId) ?? throw new InvalidOperationException($"Grafo nao declarado: {graphId}.");
        var budget = new Budget(root.CreditBudget ?? manifest.CreditBudget ?? decimal.MaxValue);
        var calls = new Dictionary<(string, string), int>();
        var store = new Store(manifest.Workspace);
        var runId = Guid.NewGuid().ToString("N");
        var state = new Dictionary<string, string>(StringComparer.Ordinal) { ["spec"] = spec.Id, ["graph"] = root.Id };
        var result = await ExecuteGraphAsync(manifest, root, spec, store, runId, 0, root.Id, state, budget, calls, ct);
        return result with { RemainingCredits = budget.Remaining };
    }

    private async Task<GraphExecutionResult> ExecuteGraphAsync(Manifest manifest, GraphDefinition graph, SpecDefinition spec, Store store, string runId, int depth, string nodePath, Dictionary<string, string> input, Budget parentBudget, Dictionary<(string, string), int> calls, CancellationToken ct)
    {
        if (depth > manifest.MaxSubgraphDepth || depth > (graph.MaxDepth ?? manifest.MaxSubgraphDepth))
            throw new InvalidOperationException($"Profundidade maxima excedida no grafo '{graph.Id}'.");
        var roles = GraphValidator.Roles(manifest, graph.RoleSet);
        var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var pipeline = LoopMiddlewarePipeline.From(manifest, graph);
        var graphLimit = graph.CreditBudget ?? parentBudget.Remaining;
        var budget = new Budget(Math.Min(parentBudget.Remaining, graphLimit));
        var startingBudget = budget.Remaining;
        var visits = new Dictionary<string, int>(StringComparer.Ordinal);
        var visited = new List<string>(); var transitions = new List<GraphTransition>(); var results = new List<GraphNodeResult>();
        var current = graph.EntryNode; Verdict? lastVerdict = null; AgentResult? lastAgent = null; bool? gateOk = null; int? exitCode = null;
        var maxSteps = graph.MaxVisits.HasValue ? checked(graph.MaxVisits.Value * graph.Nodes.Length) : 10_000;
        WriteState(manifest, spec, graph, nodePath, input, depth, budget.Remaining);
        for (var step = 0; step < maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[current];
            var visit = visits.GetValueOrDefault(current) + 1; visits[current] = visit;
            var limit = node.MaxVisits ?? graph.MaxVisits;
            if (limit.HasValue && visit > limit.Value) throw new InvalidOperationException($"No '{current}' excedeu maxVisits ({limit.Value}) no grafo '{graph.Id}'.");
            visited.Add(current);
            store.Event(runId, "NodeEntered", new { graph = graph.Id, node = current, visit, nodePath, depth }, spec.Id);
            var context = new LoopContext { Manifest = manifest, Graph = graph, Node = node, Spec = spec, Store = store, RunId = runId, Workspace = manifest.Workspace, RemainingCredits = budget.Remaining };
            if (node.Type == GraphNodeType.Agent) context.Role = roles[node.EffectiveRole];
            await pipeline.BeforeAsync(context, ct);
            if (context.Outcome != LoopOutcome.Active)
            {
                var stopped = new GraphNodeResult(node.Id, node.Type, Outcome: context.Outcome); results.Add(stopped);
                store.Event(runId, "NodeCompleted", new { graph = graph.Id, node = current, outcome = context.Outcome, nodePath, depth }, spec.Id);
                return Complete(context.Outcome.ToString(), startingBudget, parentBudget, budget, visited, transitions, results, manifest, spec, graph, nodePath, input, depth);
            }
            var result = await ExecuteNodeAsync(node, visit, context);
            context.GateResults = result.Commands;
            context.AgentResult = node.Type == GraphNodeType.Agent ? lastAgent : null;
            await pipeline.AfterAsync(context, ct);
            lastAgent = context.AgentResult ?? lastAgent;
            lastVerdict = node.Type == GraphNodeType.Subgraph ? result.Verdict : node.Type == GraphNodeType.Agent ? lastAgent?.Verdict : lastVerdict;
            PublishOutputs(input, node, lastVerdict, lastAgent, gateOk, exitCode);
            var completed = result with { Verdict = lastVerdict, Outcome = context.Outcome };
            results.Add(completed);
            store.Event(runId, "NodeCompleted", new { graph = graph.Id, node = current, verdict = completed.Verdict, gateOk = result.GateOk, exitCode = result.ExitCode, outcome = context.Outcome, nodePath, depth }, spec.Id);
            if (context.Outcome != LoopOutcome.Active)
                return Complete(context.Outcome.ToString(), startingBudget, parentBudget, budget, visited, transitions, results, manifest, spec, graph, nodePath, input, depth);
            if (graph.TerminalNodes.Contains(current, StringComparer.Ordinal))
            {
                if ((lastVerdict is null || lastVerdict == Verdict.Pass) && gateOk != false) await pipeline.BeforeCommitAsync(context, ct);
                input["terminalNode"] = current;
                return Complete(current, startingBudget, parentBudget, budget, visited, transitions, results, manifest, spec, graph, nodePath, input, depth);
            }
            var outgoing = graph.Edges.Where(e => e.From == current).OrderByDescending(e => e.Priority).ToArray();
            var selected = outgoing.FirstOrDefault(e => e.Guard is not null && Matches(e.Guard, visit)) ?? outgoing.FirstOrDefault(e => e.Guard is null);
            if (selected is null) throw new InvalidOperationException($"Nenhuma guarda correspondeu a saida do no '{current}' no grafo '{graph.Id}'.");
            transitions.Add(new(current, selected.To, selected.Priority));
            store.Event(runId, "EdgeTaken", new { graph = graph.Id, from = selected.From, to = selected.To, priority = selected.Priority, nodePath, depth }, spec.Id);
            current = selected.To;
        }
        throw new InvalidOperationException($"Execucao do grafo '{graph.Id}' excedeu o limite deterministico de etapas.");

        async Task<GraphNodeResult> ExecuteNodeAsync(GraphNode node, int visit, LoopContext context)
        {
            switch (node.Type)
            {
                case GraphNodeType.Agent:
                    var definition = context.Role!;
                    var callKey = (nodePath, node.Id);
                    calls[callKey] = calls.GetValueOrDefault(callKey) + 1;
                    if (node.MaxCalls.HasValue && calls[callKey] > node.MaxCalls.Value) throw new InvalidOperationException($"No '{node.Id}' excedeu maxCalls.");
                    AgentResult agent;
                    if (customAgents is not null)
                        agent = await customAgents.RunAsync(new(runId, graph, node, definition, spec, manifest.Workspace, budget.Remaining, visit, context.Prompt, nodePath, node.MaxCalls), ct);
                    else
                    {
                        if (!Enum.TryParse<Role>(definition.Id, true, out var legacy)) throw new InvalidOperationException($"Papel customizado '{definition.Id}' exige IGraphAgentRunner.");
                        var broker = new ToolBroker(manifest, spec, legacy, store, runId, maxCalls: node.MaxCalls ?? manifest.MaxToolCalls) { Middleware = (tool, arguments, callCt, next) => pipeline.ToolAsync(context, tool, arguments, next, callCt) };
                        agent = await agents.RunAsync(new(runId, legacy, spec, context.Prompt, manifest.Workspace, Settings: new(legacy, definition.Model, definition.MaxAiCredits, definition.Experimental, definition.Escalation)), broker, ct);
                    }
                    lastAgent = agent;
                    if (agent.Usage?.AiCredits is { } cost) budget.Spend(cost);
                    return new(node.Id, node.Type, agent.Verdict);
                case GraphNodeType.Gate:
                    var ids = node.VerifyIds!;
                    var staged = manifest with { Verification = manifest.Verification.Where(v => ids.Contains(v.Id, StringComparer.Ordinal)).ToArray() };
                    var commands = await verifier.VerifyAsync(staged, ct);
                    var selected = ids.Select(id => commands.SingleOrDefault(c => c.Id == id) ?? new CommandResult(id, -1, false, "Gate nao retornado pelo verificador.", 0)).ToArray();
                    gateOk = selected.All(r => r.ExitCode == 0 && !r.TimedOut);
                    exitCode = gateOk.Value ? 0 : selected.First(r => r.ExitCode != 0 || r.TimedOut).ExitCode;
                    return new(node.Id, node.Type, GateOk: gateOk, ExitCode: exitCode, Commands: selected);
                case GraphNodeType.Decision:
                    return new(node.Id, node.Type, lastVerdict, gateOk, exitCode);
                case GraphNodeType.Subgraph:
                    var target = (manifest.Graphs ?? []).Single(g => g.Id == node.EffectiveSubgraph);
                    var childPath = nodePath + "/" + node.Id;
                    var childInput = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var binding in node.InputBindings ?? []) childInput[binding.Key] = input.TryGetValue(binding.Value, out var value) ? value : binding.Value;
                    decimal childLimit = budget.Remaining;
                    if (node.BudgetShare is { } share) childLimit = share <= 1 ? budget.Remaining * share : Math.Min(budget.Remaining, share);
                    childLimit = Math.Min(childLimit, target.CreditBudget ?? childLimit);
                    var childBudget = new Budget(childLimit);
                    var child = await ExecuteGraphAsync(manifest, target, spec, store, runId, depth + 1, childPath, childInput, childBudget, calls, ct);
                    budget.Spend(childLimit - child.RemainingCredits);
                    foreach (var binding in node.OutputBindings ?? [])
                        if (childInput.TryGetValue(binding.Value, out var output)) input[binding.Key] = output;
                    WriteState(manifest, spec, graph, nodePath, input, depth, budget.Remaining);
                    return new(node.Id, node.Type, child.NodeResults.LastOrDefault()?.Verdict, SubgraphResult: child);
                default: throw new InvalidDataException($"Tipo de no nao executavel: {node.Type}.");
            }
        }

        bool Matches(EdgeGuard guard, int fromVisits)
        {
            if (guard.Verdict.HasValue) return lastVerdict == guard.Verdict;
            if (guard.GateOk.HasValue) return gateOk == guard.GateOk;
            if (guard.ExitCode.HasValue) return exitCode == guard.ExitCode;
            if (guard.NodeVisits.HasValue) return fromVisits < guard.NodeVisits.Value;
            if (guard.RemainingCredits.HasValue) return budget.Remaining >= guard.RemainingCredits.Value;
            if (guard.OpenFindings.HasValue) return (lastAgent?.Findings.Length ?? 0) == guard.OpenFindings.Value;
            return false;
        }
    }

    private static void PublishOutputs(Dictionary<string, string> state, GraphNode node, Verdict? verdict, AgentResult? agent, bool? gateOk, int? exitCode)
    {
        state["node"] = node.Id;
        if (verdict is { } value) state["verdict"] = value.ToString();
        if (gateOk is { } ok) state["gateOk"] = ok ? bool.TrueString : bool.FalseString;
        if (exitCode is { } code) state["exitCode"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (agent is null) return;
        state["summary"] = agent.Summary;
        state["handoff"] = agent.Handoff;
        state["coveredCriteria"] = Json.Encode(agent.CoveredCriteria);
        state["findings"] = Json.Encode(agent.Findings);
    }

    private GraphExecutionResult Complete(string terminal, decimal startingBudget, Budget parent, Budget current, List<string> visited, List<GraphTransition> transitions, List<GraphNodeResult> results, Manifest manifest, SpecDefinition spec, GraphDefinition graph, string nodePath, Dictionary<string, string> state, int depth)
    {
        var spent = startingBudget - current.Remaining;
        var result = new GraphExecutionResult(graph.Id, terminal, visited.ToArray(), transitions.ToArray(), results.ToArray(), current.Remaining);
        if (!ReferenceEquals(parent, current)) parent.Spend(spent);
        WriteState(manifest, spec, graph, nodePath, state, depth, current.Remaining);
        return result;
    }

    private static void WriteState(Manifest manifest, SpecDefinition spec, GraphDefinition graph, string nodePath, Dictionary<string, string> state, int depth, decimal remaining)
    {
        var objective = manifest.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal));
        var root = objective is null
            ? Path.Combine(manifest.Workspace, ".spec-engine", "graphs", Paths.Id(spec.Id))
            : Path.Combine(manifest.Workspace, ".spec-engine", "objectives", Paths.Id(objective.Id), Paths.Id(spec.Id));
        foreach (var segment in nodePath.Split('/', StringSplitOptions.RemoveEmptyEntries)) root = Path.Combine(root, Paths.Id(segment));
        Store.Atomic(Path.Combine(root, "state.json"), Json.Encode(new { graph = graph.Id, nodePath, depth, state, remaining }));
    }
}
