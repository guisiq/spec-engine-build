using System.Collections.Concurrent;
using System.Diagnostics;
namespace SpecEngine;
public sealed record GraphAgentRequest(string ExecutionId, GraphDefinition Graph, GraphNode Node, RoleDefinition Role, SpecDefinition Spec, string Workspace, decimal RemainingCredits, int Attempt, string Prompt = "", string NodePath = "", int? MaxCalls = null);
public interface IGraphAgentRunner { Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct); }
public sealed class GraphExecutor(IAgentRunner agents, IVerifier verifier, IGraphAgentRunner? customAgents = null)
{
    private sealed class Budget(decimal remaining) { public decimal Remaining { get; private set; } = remaining; public void Spend(decimal value) { if (value < 0 || value > Remaining) throw new InvalidOperationException("Orcamento do grafo excedido."); Remaining -= value; } }
    public Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct) =>
        ExecuteAsync(manifest, graphId, spec, ct, false);

    internal async Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct, bool allowSplit)
    {
        manifest = ManifestComposition.Resolve(manifest); GraphValidator.Validate(manifest);
        if (manifest.Execution?.Mode == ExecutionMode.Graph) manifest = SpecProfilePolicy.For(manifest, spec.Id);
        var root = (manifest.Graphs ?? []).SingleOrDefault(g => g.Id == graphId) ?? throw new InvalidOperationException($"Grafo nao declarado: {graphId}.");
        var store = new Store(manifest.Workspace);
        var available = root.CreditBudget ?? manifest.CreditBudget ?? decimal.MaxValue;
        if (manifest.Execution?.Mode == ExecutionMode.Graph && manifest.CreditBudget is { } specBudget) available = Math.Min(available, Math.Max(0, specBudget - CreditLedger.Spent(store, spec.Id)));
        var budget = new Budget(available); var traces = new TraceStore(manifest.Workspace); var runId = Guid.NewGuid().ToString("N"); var watch = Stopwatch.StartNew(); traces.Begin(manifest, spec, root.Id, runId, deferWrite: true); GraphExecutionResult? completed = null; Exception? failure = null;
        try { completed = await ExecuteGraphAsync(manifest, root, spec, store, traces, runId, 0, root.Id, new(StringComparer.Ordinal) { ["spec"] = spec.Id, ["graph"] = root.Id }, budget, new(), ct, allowSplit); return completed with { RemainingCredits = budget.Remaining }; }
        catch (Exception ex) { failure = ex; throw; }
        finally { traces.Complete(manifest, spec, store, runId, root.Id, completed, failure, watch.ElapsedMilliseconds); }
    }
    private async Task<GraphExecutionResult> ExecuteGraphAsync(Manifest manifest, GraphDefinition graph, SpecDefinition spec, Store store, TraceStore traces, string runId, int depth, string nodePath, Dictionary<string, string> input, Budget parentBudget, ConcurrentDictionary<(string, string), int> calls, CancellationToken ct, bool allowSplit = false)
    {
        if (depth > manifest.MaxSubgraphDepth || depth > (graph.MaxDepth ?? manifest.MaxSubgraphDepth)) throw new InvalidOperationException($"Profundidade maxima excedida no grafo '{graph.Id}'.");
        var roles = GraphValidator.Roles(manifest, graph.RoleSet); var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal); var pipeline = LoopMiddlewarePipeline.From(manifest, graph); var limit = graph.CreditBudget ?? parentBudget.Remaining; var budget = new Budget(Math.Min(parentBudget.Remaining, limit)); var start = budget.Remaining; var visits = new Dictionary<string, int>(StringComparer.Ordinal); var visited = new List<string>(); var transitions = new List<GraphTransition>(); var results = new List<GraphNodeResult>(); BranchExecutionResult[]? branches = null; var leases = new ConcurrentBag<GitWorktreeLease>(); var current = graph.EntryNode; Verdict? verdict = null; AgentResult? agent = null; bool? gateOk = null; int? exitCode = null;
        var resumeFile = Path.Combine(StateRoot(manifest, spec, nodePath), "resume.json"); var specHash = SpecHash(spec);
        if (Resume(resumeFile, graph, specHash) is { } resumed)
        {
            current = resumed.Node; foreach (var pair in resumed.Input) input[pair.Key] = pair.Value; agent = resumed.Agent; verdict = resumed.Verdict; gateOk = resumed.GateOk; exitCode = resumed.ExitCode;
            var resumedData = new { graph = graph.Id, node = current, nodePath, depth, interruptedAt = resumed.At, interruptedRun = resumed.RunId }; store.Event(runId, "GraphResumed", resumedData, spec.Id); traces.Buffer(manifest, spec, runId, "GraphResumed", resumedData, graph.Id, nodePath);
        }
        var maxSteps = graph.MaxVisits.HasValue ? checked(graph.MaxVisits.Value * graph.Nodes.Length) : 10000; WriteState(manifest, spec, graph, nodePath, input, depth, budget.Remaining);
        try
        {
            for (var step = 0; step < maxSteps; step++)
            {
                ct.ThrowIfCancellationRequested(); var node = nodes[current]; var visit = visits.GetValueOrDefault(current) + 1; visits[current] = visit;
                if ((node.MaxVisits ?? graph.MaxVisits) is { } visitLimit && visit > visitLimit) throw new InvalidOperationException($"No '{current}' excedeu maxVisits.");
                visited.Add(current); var enteredData = new { graph = graph.Id, node = current, type = node.Type, role = node.Type == GraphNodeType.Agent ? node.EffectiveRole : null, visit, nodePath, depth, input = new Dictionary<string, string>(input, StringComparer.Ordinal) }; store.Event(runId, "NodeEntered", enteredData, spec.Id); traces.Buffer(manifest, spec, runId, "NodeEntered", enteredData, graph.Id, nodePath);
                Store.Atomic(resumeFile, Json.Encode(new GraphResume(graph.Id, current, DateTimeOffset.UtcNow, runId, specHash, new(input, StringComparer.Ordinal), agent, verdict, gateOk, exitCode)));
                var context = new LoopContext { Manifest = manifest, Graph = graph, Node = node, Spec = spec, Store = store, RunId = runId, Workspace = manifest.Workspace, RemainingCredits = budget.Remaining };
                if (node.Type == GraphNodeType.Agent)
                {
                    var role = roles[node.EffectiveRole];
                    if (manifest.Execution?.Mode == ExecutionMode.Graph && Enum.TryParse<Role>(role.Id, true, out var roleId) &&
                        SpecProfilePolicy.Find(manifest, spec.Id)?.Roles?.FirstOrDefault(r => r.Role == roleId) is { } configured)
                        role = role with { Model = configured.Model, MaxAiCredits = configured.MaxAiCredits, Experimental = configured.Experimental, Escalation = configured.Escalation };
                    context.Role = role;
                }
                try { await pipeline.BeforeAsync(context, ct); }
                catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "before", error = Redaction.Apply(ex.Message), input }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); traces.Buffer(manifest, spec, runId, "MiddlewareRejected", rejectedData, graph.Id, nodePath); throw; }
                if (context.Outcome != LoopOutcome.Active)
                {
                    var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "before", outcome = context.Outcome, stopReason = context.Outcome.ToString(), input };
                    store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); traces.Buffer(manifest, spec, runId, "MiddlewareRejected", rejectedData, graph.Id, nodePath);
                    if (context.Outcome == LoopOutcome.PausedByDeadline) traces.AddDeadlineOutcome(runId);
                    results.Add(new(node.Id, node.Type, Outcome: context.Outcome)); return Finish(context.Outcome.ToString());
                }
                if (context.Role?.Id == "Analyst")
                    context.Prompt += allowSplit && spec.Parent is null && !manifest.Specs.Any(s => s.Parent == spec.Id)
                        ? $"\nUma divisão válida será aplicada automaticamente. Proponha 2..5 subspecs com métricas; use IDs como {spec.Id.Split('-')[0]}a-slug."
                        : "\nNão proponha divisão nesta execução. Trabalhe nos critérios da spec e considere os handoffs das dependências.";
                var previousFindings = agent?.Findings ?? []; var result = await Node(node, visit, context); context.GateResults = result.Commands; context.AgentResult = node.Type == GraphNodeType.Agent ? agent : null;
                try { await pipeline.AfterAsync(context, ct); }
                catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "after", error = Redaction.Apply(ex.Message), input }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); traces.Buffer(manifest, spec, runId, "MiddlewareRejected", rejectedData, graph.Id, nodePath); throw; }
                if (context.AgentResult?.Split is { } proposal)
                {
                    if (context.Role?.Id != "Analyst") throw new InvalidDataException("Somente Analyst pode propor divisão.");
                    if (!allowSplit) throw new InvalidOperationException("Divisão automática exige execução Graph sequencial com execution.autoApproveSplits, fora de um ramo paralelo.");
                    if (context.AgentResult != agent || context.AgentResult.Verdict == Verdict.Blocked)
                        throw new InvalidDataException("Divisão recusada: resultado do Analyst bloqueado ou rejeitado pelo middleware.");
                    var errors = SplitPlanner.Validate(manifest, spec, proposal);
                    if (errors.Length != 0) throw new InvalidDataException("Proposta inválida: " + string.Join("; ", errors));
                    if (manifest.Specs.Any(s => s.Parent == spec.Id)) throw new InvalidDataException("A spec já foi dividida: " + spec.Id);
                }
                if (manifest.Execution?.Mode == ExecutionMode.Graph && node.Type == GraphNodeType.Agent && context.AgentResult is { } submitted && context.Role!.TryLegacy(out var submittedRole))
                {
                    new MemoryCatalog(store, manifest.Workspace).Propose(spec.Id, submittedRole, runId, submitted.Memories ?? []);
                    var messages = VerifyAddenda.Register(store, spec.Id, submittedRole, runId, submitted.VerifyAddenda);
                    if (messages.Any(message => message.Contains("rejeitado", StringComparison.OrdinalIgnoreCase) || message.Contains("ignorados", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException(string.Join(" ", messages));
                }
                agent = context.AgentResult ?? agent; verdict = node.Type == GraphNodeType.Agent ? agent?.Verdict ?? result.Verdict : node.Type is GraphNodeType.Subgraph or GraphNodeType.FanIn ? result.Verdict : verdict; Publish(input, node, verdict, agent, gateOk, exitCode); StepBrief.Publish(input, node, context.Role, node.Type == GraphNodeType.Agent ? context.AgentResult : null, result);
                var openFindings = agent?.Findings ?? []; var resolvedFindings = previousFindings.Where(previous => !openFindings.Any(open => open.Id == previous.Id)).ToArray();
                var completedNode = result with { Verdict = verdict, Outcome = context.Outcome }; results.Add(completedNode);
                var completedData = new { graph = graph.Id, node = current, verdict, gateOk = result.GateOk, exitCode = result.ExitCode, outcome = context.Outcome, nodePath, depth, input = new Dictionary<string, string>(input, StringComparer.Ordinal), result, openFindings, resolvedFindings, stopReason = context.Outcome != LoopOutcome.Active ? context.Outcome.ToString() : null };
                store.Event(runId, "NodeCompleted", completedData, spec.Id); traces.Buffer(manifest, spec, runId, "NodeCompleted", completedData, graph.Id, nodePath);
                if (context.Outcome != LoopOutcome.Active)
                {
                    var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "after", outcome = context.Outcome, stopReason = context.Outcome.ToString() };
                    store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); traces.Buffer(manifest, spec, runId, "MiddlewareRejected", rejectedData, graph.Id, nodePath);
                    if (context.Outcome == LoopOutcome.PausedByDeadline) traces.AddDeadlineOutcome(runId);
                    return Finish(context.Outcome.ToString());
                }
                if ((context.AgentResult?.Split ?? result.SubgraphResult?.Split) is { } split)
                { File.Delete(resumeFile); return Finish("SplitProposed") with { Split = split }; }
                if (graph.TerminalNodes.Contains(current, StringComparer.Ordinal))
                {
                    if ((verdict is null || verdict == Verdict.Pass) && gateOk != false)
                    {
                        try { await pipeline.BeforeCommitAsync(context, ct); }
                        catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "commit", error = Redaction.Apply(ex.Message) }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); traces.Buffer(manifest, spec, runId, "MiddlewareRejected", rejectedData, graph.Id, nodePath); throw; }
                    }
                    input["terminalNode"] = current; File.Delete(resumeFile); return Finish(current);
                }
                var outgoing = graph.Edges.Where(e => e.From == current).OrderByDescending(e => e.Priority).ToArray(); var selected = outgoing.FirstOrDefault(e => e.Guard is not null && Matches(e.Guard, visit)) ?? outgoing.FirstOrDefault(e => e.Guard is null) ?? throw new InvalidOperationException($"Nenhuma guarda correspondeu no '{current}'."); transitions.Add(new(current, selected.To, selected.Priority)); var edgeData = new { graph = graph.Id, from = current, to = selected.To, nodePath, depth }; store.Event(runId, "EdgeTaken", edgeData, spec.Id); traces.Buffer(manifest, spec, runId, "EdgeTaken", edgeData, graph.Id, nodePath); current = selected.To;
            }
            throw new InvalidOperationException($"Execucao do grafo '{graph.Id}' excedeu etapas.");
        }
        finally { foreach (var lease in leases) await lease.DisposeAsync(); }

        GraphExecutionResult Finish(string terminal) { var spent = start - budget.Remaining; if (!ReferenceEquals(parentBudget, budget)) parentBudget.Spend(spent); WriteState(manifest, spec, graph, nodePath, input, depth, budget.Remaining); var execution = new GraphExecutionResult(graph.Id, terminal, visited.ToArray(), transitions.ToArray(), results.ToArray(), budget.Remaining, new(input, StringComparer.Ordinal)); traces.Buffer(manifest, spec, runId, "GraphStopped", new { graph = graph.Id, nodePath, terminal, stopReason = terminal, remainingCredits = budget.Remaining, state = execution.State, openFindings = agent?.Findings ?? [], depth }, graph.Id, nodePath); return execution; }
        bool Matches(EdgeGuard guard, int fromVisits) => guard.Verdict.HasValue ? verdict == guard.Verdict : guard.GateOk.HasValue ? gateOk == guard.GateOk : guard.ExitCode.HasValue ? exitCode == guard.ExitCode : guard.NodeVisits.HasValue ? fromVisits < guard.NodeVisits.Value : guard.RemainingCredits.HasValue ? budget.Remaining >= guard.RemainingCredits.Value : guard.OpenFindings.HasValue ? (agent?.Findings.Length ?? 0) == guard.OpenFindings.Value : false;
        async Task<GraphNodeResult> Node(GraphNode node, int visit, LoopContext context)
        {
            switch (node.Type)
            {
                case GraphNodeType.Agent:
                {
                    var definition = context.Role!; var key = (nodePath, node.Id); var count = calls.AddOrUpdate(key, 1, (_, old) => old + 1); if (node.MaxCalls is { } max && count > max) throw new InvalidOperationException($"No '{node.Id}' excedeu maxCalls."); var nodeWatch = Stopwatch.StartNew(); var canWrite = definition.Capabilities.Contains(RoleCapability.Write); var before = canWrite ? SnapshotWritableRoots(context.Workspace, manifest, spec, graph.HashIgnore ?? manifest.HashIgnore) : null; AgentResult value;
                    var agentId = Guid.NewGuid().ToString("N");
                    var brief = StepBrief.Build(manifest, node, definition, input, visit, spec);
                    if (brief.Length > 0) { var briefData = new { graph = graph.Id, node = node.Id, nodePath, visit, role = definition.Id, chars = brief.Length, text = brief }; store.Event(runId, "StepInputBuilt", briefData, spec.Id); traces.Buffer(manifest, spec, runId, "StepInputBuilt", briefData, graph.Id, nodePath); }
                    void Invoked(string? model, decimal? maxAiCredits) { var invokedData = new { graph = graph.Id, node = node.Id, nodePath, visit, agentId, role = definition.Id, model, maxAiCredits }; store.Event(runId, "AgentInvoked", invokedData, spec.Id); traces.Buffer(manifest, spec, runId, "AgentInvoked", invokedData, graph.Id, nodePath); }
                    if (customAgents is not null) { Invoked(definition.Model, definition.MaxAiCredits); value = await customAgents.RunAsync(new(runId, graph, node, definition, spec, manifest.Workspace, budget.Remaining, visit, brief + context.Prompt, nodePath, node.MaxCalls), ct); }
                    else { if (!definition.TryLegacy(out var legacy)) throw new InvalidOperationException($"Papel customizado '{definition.Id}' exige baseRole ou IGraphAgentRunner."); var broker = new ToolBroker(manifest, spec, legacy, store, runId, maxCalls: manifest.MaxToolCalls) { Middleware = async (tool, args, callCt, next) => { try { return await pipeline.ToolAsync(context, tool, args, next, callCt); } catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = node.Id, nodePath, phase = "tool", tool, error = Redaction.Apply(ex.Message) }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); traces.Buffer(manifest, spec, runId, "MiddlewareRejected", rejectedData, graph.Id, nodePath); throw; } } }; var settings = new RoleSettings(legacy, definition.Model, definition.MaxAiCredits, definition.Experimental, definition.Escalation, definition.BaseRole is null ? null : definition.Id, definition.BaseRole is not null || definition.Prompt is not null ? definition.Instructions(manifest.Workspace) : null); if (manifest.Execution?.Mode == ExecutionMode.Graph) { var step = definition.Escalation?.LastOrDefault(s => s.AfterCalls <= count - 1); if (step is not null) settings = settings with { Model = step.Model, MaxAiCredits = step.MaxAiCredits ?? settings.MaxAiCredits }; settings = settings with { MaxAiCredits = Math.Min(settings.MaxAiCredits ?? budget.Remaining, budget.Remaining) }; } var prompt = context.Prompt; if (manifest.Execution?.Mode == ExecutionMode.Graph) { var handoffs = spec.Dependencies.Select(id => store.Read<GraphCompletion>(id, "graph-completion.json")).Where(c => c is not null).Select(c => new { c!.SpecId, c.Handoff }); prompt += "\nINPUTS\n" + Json.Encode(spec.Inputs) + "\nDEPENDENCIAS\n" + Json.Encode(handoffs); if (ContextSettings.For(manifest).Pack) { var pack = ContextPack.Build(manifest, spec, store, runId); prompt = pack.Stable + "\n\n" + prompt + pack.Dynamic; broker.Preloaded(pack.FullContracts); var packData = new { graph = graph.Id, node = node.Id, nodePath, role = definition.Id, pack.Report }; store.Event(runId, "ContextPackBuilt", packData, spec.Id); traces.Buffer(manifest, spec, runId, "ContextPackBuilt", packData, graph.Id, nodePath); } } prompt = brief + prompt; Invoked(settings.Model, settings.MaxAiCredits); value = await agents.RunAsync(new(runId, legacy, spec, prompt, manifest.Workspace, Settings: settings), broker, ct); if (manifest.Execution?.Mode == ExecutionMode.Graph) { var charge = CreditLedger.Charge(store, spec.Id, agentId, settings, settings.MaxAiCredits, value.Usage); budget.Spend(charge.Charged); traces.AddCredits(runId, charge.Charged); } }
                    var after = canWrite ? SnapshotWritableRoots(context.Workspace, manifest, spec, graph.HashIgnore ?? manifest.HashIgnore) : null; var changedFiles = canWrite ? Identity.Changed(before!, after!) : []; var fileDiffs = canWrite ? changedFiles.Select(path => new { path, beforeHash = before!.GetValueOrDefault(path), afterHash = after!.GetValueOrDefault(path) }).ToArray() : [];
                    agent = value; var cost = value.Usage?.AiCredits ?? 0; if (manifest.Execution?.Mode != ExecutionMode.Graph || customAgents is not null) { if (cost > 0) budget.Spend(cost); traces.AddCredits(runId, cost); } traces.Buffer(manifest, spec, runId, "AgentUsage", new { graph = graph.Id, node = node.Id, nodePath, elapsedMs = nodeWatch.ElapsedMilliseconds, creditsSpent = cost }, graph.Id, nodePath); traces.Buffer(manifest, spec, runId, "DiffApplied", new { graph = graph.Id, node = node.Id, nodePath, depth, changedFiles, fileDiffs, applied = true }, graph.Id, nodePath); return new(node.Id, node.Type, value.Verdict);
                }
                case GraphNodeType.Gate: var commands = await verifier.VerifyAsync(manifest with { Verification = manifest.Verification.Where(v => node.VerifyIds!.Contains(v.Id, StringComparer.Ordinal)).ToArray() }, ct); var selected = node.VerifyIds!.Select(id => commands.SingleOrDefault(x => x.Id == id) ?? new CommandResult(id, -1, false, "Gate nao retornado.", 0)).ToArray(); gateOk = selected.All(x => x.ExitCode == 0 && !x.TimedOut); exitCode = gateOk.Value ? 0 : selected.First(x => x.ExitCode != 0 || x.TimedOut).ExitCode; return new(node.Id, node.Type, GateOk: gateOk, ExitCode: exitCode, Commands: selected);
                case GraphNodeType.Decision: return new(node.Id, node.Type, verdict, gateOk, exitCode);
                case GraphNodeType.Subgraph: return await Subgraph(node, input, null);
                case GraphNodeType.FanOut: branches = await FanOut(node); return new(node.Id, node.Type, branches.All(b => LastVerdict(b.Result) == Verdict.Pass) ? Verdict.Pass : Verdict.Repair, BranchResults: branches);
                case GraphNodeType.FanIn: if (branches is null) throw new InvalidOperationException("FanIn exige FanOut anterior."); var joined = await Join(node, branches); return joined with { BranchResults = branches };
                default: throw new InvalidDataException("Tipo de no nao executavel.");
            }
        }
        async Task<GraphNodeResult> Subgraph(GraphNode node, Dictionary<string, string> state, GitWorktreeLease? worktree)
        {
            var target = (manifest.Graphs ?? []).Single(g => g.Id == node.EffectiveSubgraph); var childPath = nodePath + "/" + node.Id + (worktree is null ? "" : "/" + worktree.BranchId); var childInput = new Dictionary<string, string>(StringComparer.Ordinal); foreach (var binding in node.InputBindings ?? []) childInput[binding.Key] = state.TryGetValue(binding.Value, out var value) ? value : binding.Value; var share = node.BudgetShare is { } b ? b <= 1 ? budget.Remaining * b : Math.Min(budget.Remaining, b) : budget.Remaining; var childBudget = new Budget(Math.Min(share, target.CreditBudget ?? share)); var childStart = childBudget.Remaining; var childManifest = worktree is null ? manifest : manifest with { Workspace = worktree.Path }; var child = await ExecuteGraphAsync(childManifest, target, spec, store, traces, runId, depth + 1, childPath, childInput, childBudget, calls, ct, allowSplit); budget.Spend(childStart - childBudget.Remaining); foreach (var binding in node.OutputBindings ?? []) if (childInput.TryGetValue(binding.Value, out var output)) state[binding.Key] = output; WriteState(manifest, spec, graph, nodePath, state, depth, budget.Remaining); return new(node.Id, GraphNodeType.Subgraph, LastVerdict(child), SubgraphResult: child);
        }
        async Task<BranchExecutionResult[]> FanOut(GraphNode node)
        {
            var branchIds = (node.Branches is { Length: > 0 } ? node.Branches : [node.EffectiveSubgraph!]); var availableGraphs = (manifest.Graphs ?? []).ToDictionary(g => g.Id, StringComparer.Ordinal); var policy = graph.Parallelism ?? manifest.Parallelism ?? new(); var initial = new ConcurrentDictionary<string, decimal>(StringComparer.Ordinal); var scheduler = new DagScheduler(policy with { IsolationMode = policy.IsolationMode == IsolationMode.GitWorktree ? IsolationMode.GitWorktree : IsolationMode.DisjointRoots });
            var branches = branchIds.Select((id, index) => { var graphTarget = availableGraphs.TryGetValue(id, out var declared) ? declared : roles.TryGetValue(id, out _) ? new GraphDefinition("branch-" + index + "-" + Paths.Id(id), graph.RoleSet, "work", ["work"], [new("work", GraphNodeType.Agent, Role: id)], [], MaxVisits: 1) : throw new InvalidDataException($"Ramo inexistente: {id}."); var writes = GraphHasWrite(manifest, graphTarget); var roots = writes ? manifest.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(manifest, spec.Id)).Distinct(StringComparer.Ordinal).Select(root => Paths.Inside(manifest.Workspace, root)).ToArray() : []; var key = id + "-" + index; return new DagBranch<BranchExecutionResult>(key, [], roots, async token => { GitWorktreeLease? lease = null; if (policy.IsolationMode == IsolationMode.GitWorktree) { lease = await new GitWorktreeIsolation().CreateAsync(manifest.Workspace, Paths.Id(key), token); leases.Add(lease); } var isolated = lease is null ? manifest : manifest with { Workspace = lease.Path }; var quota = budget.Remaining / branchIds.Length; var childBudget = new Budget(Math.Min(quota, graphTarget.CreditBudget ?? quota)); initial[key] = childBudget.Remaining; var result = await ExecuteGraphAsync(isolated, graphTarget, spec, store, traces, runId, depth + 1, nodePath + "/" + node.Id + "/" + key, new(input, StringComparer.Ordinal), childBudget, calls, token); if (lease is not null) await new GitWorktreeIsolation().SnapshotAsync(lease, token); return new(id, result, lease); }); }).ToArray();
            var values = await scheduler.RunAsync(branches, ct); var ordered = branches.Select(b => values[b.Id]).ToArray(); budget.Spend(branches.Sum(b => initial.TryGetValue(b.Id, out var allocated) ? allocated - values[b.Id].Result.RemainingCredits : 0)); return ordered;
        }
        async Task<GraphNodeResult> Join(GraphNode node, BranchExecutionResult[] values)
        {
            var passed = values.Where(v => LastVerdict(v.Result) == Verdict.Pass).ToArray(); var ok = node.JoinMode switch { FanInMode.All => passed.Length == values.Length, FanInMode.Quorum => passed.Length >= (node.Quorum ?? values.Length), FanInMode.FirstPass => passed.Length > 0, _ => false }; var winner = passed.FirstOrDefault() ?? values.First(); input["selectedBranch"] = winner.BranchId; input["branchResults"] = Json.Encode(values.Select(value => new { branch = value.BranchId, verdict = LastVerdict(value.Result)?.ToString(), summary = value.Result.State?.GetValueOrDefault("summary"), handoff = value.Result.State?.GetValueOrDefault("handoff"), coveredCriteria = value.Result.State?.GetValueOrDefault("coveredCriteria"), findings = value.Result.State?.GetValueOrDefault("findings") }));
            if (ok)
            {
                var worktrees = (node.JoinMode == FanInMode.All ? passed : [winner]).Where(v => v.Worktree is not null).Select(v => v.Worktree!).ToArray();
                if (worktrees.Length > 0) await new GitWorktreeIsolation().IntegrateAllAsync(worktrees, ct);
                traces.Buffer(manifest, spec, runId, "DiffsIntegrated", new { graph = graph.Id, node = node.Id, nodePath, selectedBranches = worktrees.Select(v => v.BranchId).Concat(node.JoinMode != FanInMode.All ? [winner.BranchId] : []).Distinct(StringComparer.Ordinal).ToArray(), commits = worktrees.Where(v => v.Commit.Length > 0).Select(v => new { branch = v.BranchId, v.Commit }).ToArray(), applied = true }, graph.Id, nodePath);
                if (node.Compose is not null) { var composeBindings = new Dictionary<string, string>(node.InputBindings ?? new Dictionary<string, string>(StringComparer.Ordinal), StringComparer.Ordinal); composeBindings.TryAdd("selectedBranch", "selectedBranch"); composeBindings.TryAdd("branchResults", "branchResults"); var composeNode = node with { Type = GraphNodeType.Subgraph, TargetGraph = node.Compose, InputBindings = composeBindings }; var composed = await Subgraph(composeNode, input, null); return new(node.Id, GraphNodeType.FanIn, composed.Verdict, SubgraphResult: composed.SubgraphResult, SelectedBranch: winner.BranchId); }
            }
            return new(node.Id, GraphNodeType.FanIn, ok ? Verdict.Pass : Verdict.Repair, SelectedBranch: winner.BranchId);
        }
    }
    private static SortedDictionary<string, string> SnapshotWritableRoots(string workspace, Manifest manifest, SpecDefinition spec, IReadOnlyCollection<string>? exclude)
    {
        var fullWorkspace = Path.GetFullPath(workspace); var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; var trimmedWorkspace = fullWorkspace.TrimEnd(Path.DirectorySeparatorChar);
        var skip = (exclude ?? []).Select(e => e.Replace('\\', '/').Trim('/')).Where(e => e.Length > 0).ToHashSet(StringComparer.Ordinal);
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in manifest.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(manifest, spec.Id)))
        {
            var full = Paths.Inside(fullWorkspace, relative);
            if (full.TrimEnd(Path.DirectorySeparatorChar).Equals(trimmedWorkspace, comparison)) { foreach (var entry in Identity.Snapshot(fullWorkspace, exclude)) entries[entry.Key] = entry.Value; continue; }
            if (File.Exists(full))
            {
                if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Link no snapshot: " + full);
                var rel = Path.GetRelativePath(fullWorkspace, full).Replace('\\', '/'); if (!skip.Contains(rel)) entries[rel] = Identity.FileHash(full);
            }
            else if (Directory.Exists(full))
            {
                var prefix = Path.GetRelativePath(fullWorkspace, full).Replace('\\', '/') + "/";
                if (skip.Contains(prefix.TrimEnd('/'))) continue;
                var dirSkip = skip.Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).Select(s => s[prefix.Length..]).ToArray();
                foreach (var entry in Identity.Snapshot(full, dirSkip)) entries[prefix + entry.Key] = entry.Value;
            }
        }
        return entries;
    }
    private static bool GraphHasWrite(Manifest manifest, GraphDefinition graph)
    {
        var byId = (manifest.Graphs ?? []).ToDictionary(g => g.Id, StringComparer.Ordinal); var visited = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(GraphDefinition candidate) { if (!visited.Add(candidate.Id)) return false; var candidateRoles = GraphValidator.Roles(manifest, candidate.RoleSet); if (candidate.Nodes.Where(n => n.Type == GraphNodeType.Agent).Any(n => candidateRoles.TryGetValue(n.EffectiveRole, out var role) && role.Capabilities.Contains(RoleCapability.Write))) return true; foreach (var node in candidate.Nodes.Where(n => n.Type is GraphNodeType.Subgraph or GraphNodeType.FanOut or GraphNodeType.FanIn)) foreach (var id in (node.Branches ?? []).Concat(node.EffectiveSubgraph is null ? [] : [node.EffectiveSubgraph!]).Concat(node.Compose is null ? [] : [node.Compose])) if ((byId.TryGetValue(id, out var child) && Visit(child)) || (candidateRoles.TryGetValue(id, out var branchRole) && branchRole.Capabilities.Contains(RoleCapability.Write))) return true; return false; }
        return Visit(graph);
    }
    private static Verdict? LastVerdict(GraphExecutionResult result) => result.NodeResults.LastOrDefault()?.Verdict;
    private static void Publish(Dictionary<string, string> state, GraphNode node, Verdict? verdict, AgentResult? agent, bool? gateOk, int? exitCode) { state["node"] = node.Id; if (verdict is { } v) state["verdict"] = v.ToString(); if (gateOk is { } g) state["gateOk"] = g.ToString(); if (exitCode is { } code) state["exitCode"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture); if (agent is null) return; state["summary"] = agent.Summary; state["handoff"] = agent.Handoff; state["coveredCriteria"] = Json.Encode(agent.CoveredCriteria); state["findings"] = Json.Encode(agent.Findings); }
    private static string StateRoot(Manifest manifest, SpecDefinition spec, string nodePath) { var objective = manifest.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal)); var root = objective is null ? Path.Combine(manifest.Workspace, ".spec-engine", "graphs", Paths.Id(spec.Id)) : Path.Combine(manifest.Workspace, ".spec-engine", "objectives", Paths.Id(objective.Id), Paths.Id(spec.Id)); foreach (var segment in nodePath.Split('/', StringSplitOptions.RemoveEmptyEntries)) root = Path.Combine(root, Paths.Id(segment)); return root; }
    private static void WriteState(Manifest manifest, SpecDefinition spec, GraphDefinition graph, string nodePath, Dictionary<string, string> state, int depth, decimal remaining) => Store.Atomic(Path.Combine(StateRoot(manifest, spec, nodePath), "state.json"), Json.Encode(new { graph = graph.Id, nodePath, depth, state, remaining }));
    private sealed record GraphResume(string Graph, string Node, DateTimeOffset At, string RunId, string SpecHash, Dictionary<string, string> Input, AgentResult? Agent, Verdict? Verdict, bool? GateOk, int? ExitCode);
    private static string SpecHash(SpecDefinition spec) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Json.Encode(spec))));
    // Execução que não chegou a um nó terminal (falha, limite, processo encerrado) retoma no nó em que parou, com o estado de entrada dele; mudar a spec descarta a retomada.
    private static GraphResume? Resume(string file, GraphDefinition graph, string specHash)
    {
        var legacy = Path.Combine(Path.GetDirectoryName(file)!, "gate-resume.json"); if (File.Exists(legacy)) File.Delete(legacy);
        if (!File.Exists(file)) return null;
        try { var resume = Json.Decode<GraphResume>(File.ReadAllText(file)); if (resume.Graph == graph.Id && resume.SpecHash == specHash && graph.Nodes.Any(n => n.Id == resume.Node)) return resume; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { }
        File.Delete(file); return null;
    }
}
