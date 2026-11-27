namespace SpecEngine;

public sealed record GraphAgentRequest(string ExecutionId, GraphDefinition Graph, GraphNode Node, RoleDefinition Role, SpecDefinition Spec, string Workspace, decimal RemainingCredits, int Attempt, string Prompt = "");
public interface IGraphAgentRunner { Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct); }
public sealed class GraphExecutor(IAgentRunner agents, IVerifier verifier, IGraphAgentRunner? customAgents = null)
{
 public async Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct)
 {
  GraphValidator.Validate(manifest);
  var graph = (manifest.Graphs ?? []).SingleOrDefault(g => g.Id == graphId) ?? throw new InvalidOperationException($"Grafo nao declarado: {graphId}.");
  var roles = GraphValidator.Roles(manifest, graph.RoleSet); var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
  var store = new Store(manifest.Workspace); var pipeline = LoopMiddlewarePipeline.From(manifest, graph); var runId = Guid.NewGuid().ToString("N");
  var visits = new Dictionary<string, int>(StringComparer.Ordinal); var visited = new List<string>(); var transitions = new List<GraphTransition>(); var results = new List<GraphNodeResult>();
  var remaining = graph.CreditBudget ?? manifest.CreditBudget ?? decimal.MaxValue; var nodeId = graph.EntryNode; AgentResult? lastAgent = null; bool? gateOk = null; int? exitCode = null;
  var maxSteps = graph.MaxVisits.HasValue ? graph.MaxVisits.Value * graph.Nodes.Length : 10_000;
  for (var step = 0; step < maxSteps; step++)
  {
   ct.ThrowIfCancellationRequested(); var node = nodes[nodeId]; var count = visits.GetValueOrDefault(nodeId) + 1; visits[nodeId] = count;
   var limit = node.MaxVisits ?? graph.MaxVisits; if (limit.HasValue && count > limit.Value) throw new InvalidOperationException($"No '{nodeId}' excedeu maxVisits ({limit.Value}) no grafo '{graph.Id}'.");
   visited.Add(nodeId); store.Event(runId, "NodeEntered", new { graph = graph.Id, node = nodeId, visit = count }, spec.Id);
   var context = new LoopContext { Manifest = manifest, Graph = graph, Node = node, Spec = spec, Store = store, RunId = runId, Workspace = manifest.Workspace, RemainingCredits = remaining };
   if (node.Type == GraphNodeType.Agent) context.Role = roles[node.EffectiveRole];
   await pipeline.BeforeAsync(context, ct);
   if (context.Outcome != LoopOutcome.Active)
   {
    var stopped = new GraphNodeResult(node.Id, node.Type, Outcome: context.Outcome); results.Add(stopped);
    store.Event(runId, "NodeCompleted", new { graph = graph.Id, node = nodeId, outcome = context.Outcome }, spec.Id);
    return new(graph.Id, context.Outcome.ToString(), visited.ToArray(), transitions.ToArray(), results.ToArray());
   }
   var result = await ExecuteNode(node, count, context); context.GateResults = result.Commands; context.AgentResult = node.Type == GraphNodeType.Agent ? lastAgent : null;
   await pipeline.AfterAsync(context, ct); lastAgent = context.AgentResult ?? lastAgent;
   var completed = result with { Verdict = node.Type == GraphNodeType.Agent ? lastAgent?.Verdict : result.Verdict, Outcome = context.Outcome }; results.Add(completed);
   store.Event(runId, "NodeCompleted", new { graph = graph.Id, node = nodeId, verdict = completed.Verdict, gateOk = result.GateOk, exitCode = result.ExitCode, outcome = context.Outcome }, spec.Id);
   if (context.Outcome != LoopOutcome.Active) return new(graph.Id, context.Outcome.ToString(), visited.ToArray(), transitions.ToArray(), results.ToArray());
   if (graph.TerminalNodes.Contains(nodeId, StringComparer.Ordinal))
   {
    if ((lastAgent is null || lastAgent.Verdict == Verdict.Pass) && gateOk != false)
     await pipeline.BeforeCommitAsync(context, ct);
    return new(graph.Id, nodeId, visited.ToArray(), transitions.ToArray(), results.ToArray());
   }
   var outgoing = graph.Edges.Where(e => e.From == nodeId).OrderByDescending(e => e.Priority).ToArray();
   var selected = outgoing.FirstOrDefault(e => e.Guard is not null && Matches(e.Guard, count)) ?? outgoing.FirstOrDefault(e => e.Guard is null);
   if (selected is null) throw new InvalidOperationException($"Nenhuma guarda correspondeu a saida do no '{nodeId}' no grafo '{graph.Id}'.");
   transitions.Add(new(nodeId, selected.To, selected.Priority)); store.Event(runId, "EdgeTaken", new { graph = graph.Id, from = selected.From, to = selected.To, selected.Priority }, spec.Id); nodeId = selected.To;
  }
  throw new InvalidOperationException($"Execucao do grafo '{graph.Id}' excedeu o limite deterministico de etapas.");

  async Task<GraphNodeResult> ExecuteNode(GraphNode node, int visit, LoopContext context)
  {
   switch (node.Type)
   {
    case GraphNodeType.Agent:
     var definition = context.Role!; AgentResult agent;
     if (customAgents is not null) agent = await customAgents.RunAsync(new(runId, graph, node, definition, spec, manifest.Workspace, remaining, visit, context.Prompt), ct);
     else
     {
      if (!Enum.TryParse<Role>(definition.Id, true, out var legacy)) throw new InvalidOperationException($"Papel customizado '{definition.Id}' exige IGraphAgentRunner.");
      var broker = new ToolBroker(manifest, spec, legacy, store, runId, maxCalls: manifest.MaxToolCalls)
      {
       Middleware = (tool, arguments, callCt, next) => pipeline.ToolAsync(context, tool, arguments, next, callCt)
      };
      agent = await agents.RunAsync(new(runId, legacy, spec, context.Prompt, manifest.Workspace, Settings: new(legacy, definition.Model, definition.MaxAiCredits, definition.Experimental, definition.Escalation)), broker, ct);
     }
     lastAgent = agent; if (agent.Usage?.AiCredits is { } cost) remaining -= cost; return new(node.Id, node.Type, agent.Verdict);
    case GraphNodeType.Gate:
     var ids = node.VerifyIds!; var stagedManifest = manifest with { Verification = manifest.Verification.Where(v => ids.Contains(v.Id, StringComparer.Ordinal)).ToArray() };
     var commands = await verifier.VerifyAsync(stagedManifest, ct);
     var selected = ids.Select(id => commands.SingleOrDefault(c => c.Id == id) ?? new CommandResult(id, -1, false, "Gate nao retornado pelo verificador.", 0)).ToArray();
     gateOk = selected.All(r => r.ExitCode == 0 && !r.TimedOut);
     exitCode = gateOk.Value ? 0 : selected.First(r => r.ExitCode != 0 || r.TimedOut).ExitCode;
     return new(node.Id, node.Type, GateOk: gateOk, ExitCode: exitCode, Commands: selected);
    case GraphNodeType.Decision: return new(node.Id, node.Type, lastAgent?.Verdict, gateOk, exitCode);
    default: throw new InvalidDataException($"Tipo de no nao executavel: {node.Type}.");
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
