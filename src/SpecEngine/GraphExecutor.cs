using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
namespace SpecEngine;
public sealed record GraphAgentRequest(string ExecutionId, GraphDefinition Graph, GraphNode Node, RoleDefinition Role, SpecDefinition Spec, string Workspace, decimal RemainingCredits, int Attempt, string Prompt = "", string NodePath = "", int? MaxCalls = null);
public interface IGraphAgentRunner { Task<AgentResult> RunAsync(GraphAgentRequest request, CancellationToken ct); }
public sealed class GraphExecutor(IAgentRunner agents, IVerifier verifier, IGraphAgentRunner? customAgents = null, ILocalDecisionEngine? decisions = null, IAddendumRunner? defaultAddendumRunner = null)
{
    private sealed class Budget(decimal remaining) { public decimal Remaining { get; private set; } = remaining; public bool Unlimited => Remaining >= decimal.MaxValue / 2; public void Spend(decimal value) { if (value < 0 || value > Remaining) throw new InvalidOperationException("Orcamento do grafo excedido."); Remaining -= value; } }
    public Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct) =>
        ExecuteAsync(manifest, graphId, spec, ct, false);

    internal async Task<GraphExecutionResult> ExecuteAsync(Manifest manifest, string graphId, SpecDefinition spec, CancellationToken ct, bool allowSplit, bool retainSuccessCheckpoint = false, IAddendumRunner? addendumRunner = null)
    {
        manifest = ManifestComposition.Resolve(manifest); GraphValidator.Validate(manifest);
        manifest = SpecProfilePolicy.For(manifest, spec.Id);
        var root = (manifest.Graphs ?? []).SingleOrDefault(g => g.Id == graphId) ?? throw new InvalidOperationException($"Grafo nao declarado: {graphId}.");
        var store = new Store(manifest.Workspace);
        var available = root.CreditBudget ?? manifest.CreditBudget ?? decimal.MaxValue;
        if (manifest.CreditBudget is { } specBudget) available = Math.Min(available, Math.Max(0, specBudget - CreditLedger.Spent(store, spec.Id)));
        var budget = new Budget(available); var ledger = new TaskLedger(store, spec); var memory = new MemoryCatalog(store, manifest); var roleRuns = new RoleRunCounter(manifest, store, spec.Id); var traces = new TraceStore(manifest.Workspace); var runId = Guid.NewGuid().ToString("N"); var watch = Stopwatch.StartNew(); traces.Begin(manifest, spec, root.Id, runId, deferWrite: true); GraphExecutionResult? completed = null; Exception? failure = null;
        try { completed = await ExecuteGraphAsync(manifest, root, spec, store, traces, runId, 0, root.Id, new(StringComparer.Ordinal) { ["spec"] = spec.Id, ["graph"] = root.Id }, budget, new(), ledger, memory, roleRuns, ct, allowSplit, retainSuccessCheckpoint, addendumRunner ?? defaultAddendumRunner); return completed with { RemainingCredits = budget.Remaining }; }
        catch (Exception ex) { failure = ex; throw; }
        finally { traces.Complete(manifest, spec, store, runId, root.Id, completed, failure, watch.ElapsedMilliseconds); }
    }
    private async Task<GraphExecutionResult> ExecuteGraphAsync(Manifest manifest, GraphDefinition graph, SpecDefinition spec, Store store, TraceStore traces, string runId, int depth, string nodePath, Dictionary<string, string> input, Budget parentBudget, ConcurrentDictionary<(string, string), int> calls, TaskLedger ledger, MemoryCatalog memory, RoleRunCounter roleRuns, CancellationToken ct, bool allowSplit = false, bool retainSuccessCheckpoint = false, IAddendumRunner? addendumRunner = null)
    {
        if (depth > manifest.MaxSubgraphDepth || depth > (graph.MaxDepth ?? manifest.MaxSubgraphDepth)) throw new InvalidOperationException($"Profundidade maxima excedida no grafo '{graph.Id}'.");
        var roles = GraphValidator.Roles(manifest, graph.RoleSet); var nodes = graph.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal); var pipeline = LoopMiddlewarePipeline.From(manifest, graph); var limit = graph.CreditBudget ?? parentBudget.Remaining; var budget = new Budget(Math.Min(parentBudget.Remaining, limit)); var start = budget.Remaining; var visits = new Dictionary<string, int>(StringComparer.Ordinal); var visited = new List<string>(); var transitions = new List<GraphTransition>(); var results = new List<GraphNodeResult>(); BranchExecutionResult[]? branches = null; var leases = new ConcurrentBag<GitWorktreeLease>(); var current = graph.EntryNode; Verdict? verdict = null; AgentResult? agent = null; bool? gateOk = null; int? exitCode = null;
        var resumeFile = Path.Combine(StateRoot(manifest, spec, nodePath), "resume.json"); var specHash = SpecHash(spec); AgentResult? rejectedSubmission = null;
        GraphNodeResult[] priorResults = [];
        var saved = Resume(resumeFile, graph, specHash);
        if (saved is { RestartReason: { } reason })
        {
            store.Event(runId, "GraphRestarted", new { graph = graph.Id, nodePath, interruptedRun = saved.RunId, reason }, spec.Id);
        }
        else if (saved is { } resumed)
        {
            current = resumed.Node; foreach (var pair in resumed.Input) input[pair.Key] = pair.Value; agent = resumed.Agent; verdict = resumed.Verdict; gateOk = resumed.GateOk; exitCode = resumed.ExitCode; rejectedSubmission = resumed.RejectedSubmission;
            priorResults = resumed.Results ?? ResumeResults(store, spec, graph, nodePath, resumed);
            var resumedData = new { graph = graph.Id, node = current, nodePath, depth, interruptedAt = resumed.At, interruptedRun = resumed.RunId }; store.Event(runId, "GraphResumed", resumedData, spec.Id);
        }
        var maxSteps = graph.MaxVisits.HasValue ? checked(graph.MaxVisits.Value * graph.Nodes.Length) : 10000; WriteState(manifest, spec, graph, nodePath, input, depth, budget.Remaining);
        try
        {
            for (var step = 0; step < maxSteps; step++)
            {
                ct.ThrowIfCancellationRequested(); var node = nodes[current]; var visit = visits.GetValueOrDefault(current) + 1; visits[current] = visit;
                if ((node.MaxVisits ?? graph.MaxVisits) is { } visitLimit && visit > visitLimit) throw new InvalidOperationException($"No '{current}' excedeu maxVisits.");
                visited.Add(current); var enteredData = new { graph = graph.Id, node = current, type = node.Type, role = node.Type == GraphNodeType.Agent ? node.EffectiveRole : null, visit, nodePath, depth, input = Compact(input) }; store.Event(runId, "NodeEntered", enteredData, spec.Id);
                Checkpoint();
                var context = new LoopContext { Manifest = manifest, Graph = graph, Node = node, Spec = spec, Store = store, RunId = runId, Workspace = manifest.Workspace, RemainingCredits = budget.Remaining, Catalog = memory };
                if (node.Type == GraphNodeType.Agent)
                {
                    var role = roles[node.EffectiveRole];
                    if (Enum.TryParse<Role>(role.Id, true, out var roleId) &&
                        SpecProfilePolicy.Find(manifest, spec.Id)?.Roles?.FirstOrDefault(r => r.Role == roleId) is { } configured)
                        role = role with { Model = configured.Model, MaxAiCredits = configured.MaxAiCredits, Experimental = configured.Experimental, Escalation = configured.Escalation };
                    context.Role = role;
                }
                try { await pipeline.BeforeAsync(context, ct); }
                catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "before", error = Redaction.Apply(ex.Message), input }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); throw; }
                if (context.Outcome != LoopOutcome.Active)
                {
                    var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "before", outcome = context.Outcome, stopReason = context.Outcome.ToString(), input };
                    store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id);
                    if (context.Outcome == LoopOutcome.PausedByDeadline) traces.AddDeadlineOutcome(runId);
                    results.Add(new(node.Id, node.Type, Outcome: context.Outcome)); return Finish(context.Outcome.ToString());
                }
                if (context.Role?.Id == "Analyst")
                    context.Prompt += allowSplit && spec.Parent is null && !manifest.Specs.Any(s => s.Parent == spec.Id)
                        ? $"\nUma divisão válida será aplicada automaticamente. Proponha 2..5 subspecs com métricas; use IDs como {spec.Id.Split('-')[0]}a-slug."
                        : "\nNão proponha divisão nesta execução. Trabalhe nos critérios da spec e considere os handoffs das dependências.";
                var authorSource = $"handoff@{nodePath}/{node.Id}";
                var pendingCorrections = node.Type == GraphNodeType.Agent ? ledger.OpenBy(authorSource) : [];
                if (pendingCorrections.Length > 0)
                    context.Prompt = "CORRIJA SUA RESPOSTA ANTERIOR. Reenvie engine_submit completo, corrigindo todos os itens abaixo. Não altere arquivos apenas para fazer um hash coincidir.\n"
                        + string.Join('\n', pendingCorrections.Select(f => "- " + f.Description))
                        + (rejectedSubmission is null ? "" : "\nEnvio rejeitado (não é um handoff aprovado):\n" + Json.Encode(rejectedSubmission)) + "\n" + context.Prompt;
                var previousAgent = agent;
                var openBefore = ledger.Open.Select(e => e.Key).ToHashSet(StringComparer.Ordinal); var result = await Node(node, visit, context); context.GateResults = result.Commands; context.AgentResult = node.Type == GraphNodeType.Agent ? agent : null;
                try { await pipeline.AfterAsync(context, ct); }
                catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "after", error = Redaction.Apply(ex.Message), input }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); throw; }
                var retryAuthor = context.AuthorCorrections.Length > 0;
                var evidenceRef = $"{runId}/{nodePath}/{node.Id}#{visit}";
                if (retryAuthor || pendingCorrections.Length > 0)
                    ledger.Report(authorSource, context.AuthorCorrections, evidenceRef);
                if (!retryAuthor && context.AgentResult?.Split is { } proposal)
                {
                    if (context.Role?.Id != "Analyst") throw new InvalidDataException("Somente Analyst pode propor divisão.");
                    if (!allowSplit) throw new InvalidOperationException("Divisão automática exige execução Graph sequencial com execution.autoApproveSplits, fora de um ramo paralelo.");
                    if (context.AgentResult != agent || context.AgentResult.Verdict == Verdict.Blocked)
                        throw new InvalidDataException("Divisão recusada: resultado do Analyst bloqueado ou rejeitado pelo middleware.");
                    var errors = SplitPlanner.Validate(manifest, spec, proposal);
                    if (errors.Length != 0) throw new InvalidDataException("Proposta inválida: " + string.Join("; ", errors));
                    if (manifest.Specs.Any(s => s.Parent == spec.Id)) throw new InvalidDataException("A spec já foi dividida: " + spec.Id);
                }
                if (!retryAuthor && node.Type == GraphNodeType.Agent && context.AgentResult is { } submitted)
                {
                    var (findingSource, supersedes) = FindingSource(context.Role!, depth, nodePath);
                    ledger.Report(findingSource, submitted.Findings, evidenceRef, supersedes); input["findingSource"] = findingSource;
                    if (submitted.VerifyAddenda is { Length: > 0 } && !graph.Nodes.Any(n => n.Type == GraphNodeType.Addendum))
                        throw new InvalidDataException($"O grafo '{graph.Id}' precisa de um nó Addendum para executar adendos da spec '{spec.Id}'.");
                    if (submitted.Memories is { Length: > 0 } proposals)
                    {
                        if (MemoryCatalog.BatchError(proposals.Length) is { } error) throw new InvalidDataException(error);
                        memory.Register(context.CheckMemories(proposals, graph.HashIgnore ?? manifest.HashIgnore));
                    }
                    if (context.Role!.TryLegacy(out var submittedRole))
                    {
                        var messages = VerifyAddenda.Register(store, spec.Id, submittedRole, runId, submitted.VerifyAddenda);
                        if (messages.Any(message => message.Contains("rejeitado", StringComparison.OrdinalIgnoreCase) || message.Contains("ignorados", StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidDataException(string.Join(" ", messages));
                    }
                }
                if (retryAuthor) { rejectedSubmission = agent; agent = previousAgent; verdict = Verdict.Repair; Checkpoint(); }
                else
                {
                    rejectedSubmission = null;
                    agent = context.AgentResult ?? agent; verdict = node.Type == GraphNodeType.Agent ? agent?.Verdict ?? result.Verdict : node.Type is GraphNodeType.Subgraph or GraphNodeType.FanIn ? result.Verdict : verdict;
                    Publish(input, node, verdict, agent, gateOk, exitCode); StepBrief.Publish(input, node, context.Role, node.Type == GraphNodeType.Agent ? context.AgentResult : null, result);
                }
                var openFindings = ledger.Open.Select(e => e.Key).ToArray(); var resolvedFindings = openBefore.Except(openFindings, StringComparer.Ordinal).ToArray();
                var completedNode = result with { Verdict = verdict, Outcome = context.Outcome }; results.Add(completedNode);
                var completedData = new { graph = graph.Id, node = current, verdict, gateOk = result.GateOk, exitCode = result.ExitCode, outcome = context.Outcome, nodePath, depth, input = new Dictionary<string, string>(input, StringComparer.Ordinal), commands = result.Commands?.Select(c => new { c.Id, c.ExitCode, c.TimedOut, c.ElapsedMs }).ToArray(), openFindings, resolvedFindings, stopReason = context.Outcome != LoopOutcome.Active ? context.Outcome.ToString() : null };
                store.Event(runId, "NodeCompleted", completedData, spec.Id);
                if (context.Outcome != LoopOutcome.Active)
                {
                    var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "after", outcome = context.Outcome, stopReason = context.Outcome.ToString() };
                    store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id);
                    if (context.Outcome == LoopOutcome.PausedByDeadline) traces.AddDeadlineOutcome(runId);
                    return Finish(context.Outcome.ToString());
                }
                if (retryAuthor)
                {
                    var exhausted = node.MaxCalls is { } max && calls[(nodePath, node.Id)] >= max ? "maxCalls"
                        : (node.MaxVisits ?? graph.MaxVisits) is { } limitVisits && visit >= limitVisits ? "maxVisits"
                        : node.MaxCalls is null && node.MaxVisits is null && graph.MaxVisits is null && pendingCorrections.Length > 0 ? "tentativa de correção" : null;
                    if (exhausted is null) TakeEdge(new(current, current), "author-correction");
                    else if (NextEdge(visit) is { } fallback && fallback.To != "done")
                    {
                        // Sem nova chamada ao autor, o lote segue pela aresta de Repair do manifesto como achados de domínio do nó.
                        var (findingSource, _) = FindingSource(context.Role!, depth, nodePath);
                        ledger.Transfer(authorSource, findingSource, evidenceRef, $"Handoff de '{current}' rejeitado ({exhausted}): ");
                        input["findingSource"] = findingSource; rejectedSubmission = null; Publish(input, node, verdict, null, gateOk, exitCode);
                        TakeEdge(fallback, "author-correction-limit");
                    }
                    else throw new InvalidOperationException($"No '{current}' atingiu {exhausted} com handoff inválido; correções pendentes no ledger.");
                    continue;
                }
                if ((context.AgentResult?.Split ?? result.SubgraphResult?.Split) is { } split)
                { File.Delete(resumeFile); return Finish("SplitProposed") with { Split = split }; }
                if (graph.TerminalNodes.Contains(current, StringComparer.Ordinal))
                {
                    if ((verdict is null || verdict == Verdict.Pass) && gateOk != false)
                    {
                        try { await pipeline.BeforeCommitAsync(context, ct); }
                        catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = current, nodePath, phase = "commit", error = Redaction.Apply(ex.Message) }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); throw; }
                    }
                    input["terminalNode"] = current;
                    if (!retainSuccessCheckpoint) File.Delete(resumeFile);
                    return Finish(current);
                }
                TakeEdge(NextEdge(visit) ?? throw new InvalidOperationException($"Nenhuma guarda correspondeu no '{current}'."));
            }
            throw new InvalidOperationException($"Execucao do grafo '{graph.Id}' excedeu etapas.");
        }
        finally { foreach (var lease in leases) await lease.DisposeAsync(); }

        void Checkpoint() => Store.Atomic(resumeFile, Json.Encode(new GraphResume(graph.Id, current, DateTimeOffset.UtcNow, runId, specHash, new(input, StringComparer.Ordinal), agent, verdict, gateOk, exitCode, rejectedSubmission, [.. priorResults, .. results])));
        GraphEdge? NextEdge(int visit)
        {
            var outgoing = graph.Edges.Where(e => e.From == current).OrderByDescending(e => e.Priority).ToArray();
            return outgoing.FirstOrDefault(e => e.Guard is not null && Matches(e.Guard, visit)) ?? outgoing.FirstOrDefault(e => e.Guard is null);
        }
        void TakeEdge(GraphEdge edge, string? reason = null)
        {
            transitions.Add(new(current, edge.To, edge.Priority));
            store.Event(runId, "EdgeTaken", new { graph = graph.Id, from = current, to = edge.To, nodePath, depth, reason }, spec.Id);
            current = edge.To;
        }
        GraphExecutionResult Finish(string terminal) { var spent = start - budget.Remaining; if (!ReferenceEquals(parentBudget, budget)) parentBudget.Spend(spent); WriteState(manifest, spec, graph, nodePath, input, depth, budget.Remaining); var execution = new GraphExecutionResult(graph.Id, terminal, visited.ToArray(), transitions.ToArray(), results.ToArray(), budget.Remaining, new(input, StringComparer.Ordinal)) { PriorNodeResults = priorResults.Length == 0 ? null : priorResults }; traces.Buffer(manifest, spec, runId, "GraphStopped", new { graph = graph.Id, nodePath, terminal, stopReason = terminal, remainingCredits = budget.Remaining, state = execution.State, openFindings = ledger.Open.Select(e => e.Key).ToArray(), depth }, graph.Id, nodePath); return execution; }
        bool Matches(EdgeGuard guard, int fromVisits) => guard.Verdict.HasValue ? verdict == guard.Verdict : guard.GateOk.HasValue ? gateOk == guard.GateOk : guard.ExitCode.HasValue ? exitCode == guard.ExitCode : guard.NodeVisits.HasValue ? fromVisits < guard.NodeVisits.Value : guard.RemainingCredits.HasValue ? budget.Remaining >= guard.RemainingCredits.Value : guard.OpenFindings.HasValue ? ledger.OpenBy(input.GetValueOrDefault("findingSource")).Length == guard.OpenFindings.Value : false;
        async Task<GraphNodeResult> Node(GraphNode node, int visit, LoopContext context)
        {
            switch (node.Type)
            {
                case GraphNodeType.Agent:
                {
                    var definition = context.Role!; var key = (nodePath, node.Id); var count = calls.AddOrUpdate(key, 1, (_, old) => old + 1); if (node.MaxCalls is { } max && count > max) throw new InvalidOperationException($"No '{node.Id}' excedeu maxCalls."); roleRuns.Reserve(definition.Id); var nodeWatch = Stopwatch.StartNew(); var canWrite = definition.Capabilities.Contains(RoleCapability.Write); var before = canWrite ? SnapshotWritableRoots(context.Workspace, manifest, spec, graph.HashIgnore ?? manifest.HashIgnore) : null; AgentResult value;
                    var agentId = Guid.NewGuid().ToString("N");
                    var brief = StepBrief.Build(manifest, node, definition, input, visit, spec, ledger.Open.Where(f => !f.Source.StartsWith("handoff@", StringComparison.Ordinal)).ToArray());
                    if (brief.Length > 0) { var briefKey = new { graph = graph.Id, node = node.Id, nodePath, visit, role = definition.Id }; store.Event(runId, "StepInputBuilt", new { briefKey.graph, briefKey.node, briefKey.nodePath, briefKey.visit, briefKey.role, chars = brief.Length, hash = Identity.Text(brief) }, spec.Id); traces.Buffer(manifest, spec, runId, "StepInput", new { briefKey.graph, briefKey.node, briefKey.nodePath, briefKey.visit, briefKey.role, text = brief }, graph.Id, nodePath); }
                    void Invoked(string? model, decimal? maxAiCredits) { var invokedData = new { graph = graph.Id, node = node.Id, nodePath, visit, agentId, role = definition.Id, model, maxAiCredits }; store.Event(runId, "AgentInvoked", invokedData, spec.Id); }
                    if (customAgents is not null) { Invoked(definition.Model, definition.MaxAiCredits); value = await customAgents.RunAsync(new(runId, graph, node, definition, spec, manifest.Workspace, budget.Remaining, visit, brief + context.Prompt, nodePath, node.MaxCalls), ct); }
                    else
                    {
                        if (!definition.TryLegacy(out var legacy)) throw new InvalidOperationException($"Papel customizado '{definition.Id}' exige baseRole ou IGraphAgentRunner.");
                        var broker = new ToolBroker(manifest, spec, legacy, store, runId, decisions, memory, maxCalls: manifest.MaxToolCalls)
                        {
                            Middleware = async (tool, args, callCt, next) =>
                            {
                                try { return await pipeline.ToolAsync(context, tool, args, next, callCt); }
                                catch (Exception ex) { var rejectedData = new { graph = graph.Id, node = node.Id, nodePath, phase = "tool", tool, error = Redaction.Apply(ex.Message) }; store.Event(runId, "MiddlewareRejected", rejectedData, spec.Id); throw; }
                            },
                        };
                        var settings = new RoleSettings(legacy, definition.Model, definition.MaxAiCredits, definition.Experimental, definition.Escalation, definition.BaseRole is null ? null : definition.Id, definition.BaseRole is not null || definition.Prompt is not null ? definition.Instructions(manifest.Workspace) : null);
                        var step = definition.Escalation?.LastOrDefault(s => s.AfterCalls <= count - 1);
                        if (step is not null) settings = settings with { Model = step.Model, MaxAiCredits = step.MaxAiCredits ?? settings.MaxAiCredits };
                        settings = settings with { MaxAiCredits = settings.MaxAiCredits is { } roleLimit ? Math.Min(roleLimit, budget.Remaining) : budget.Unlimited ? null : budget.Remaining };
                        var handoffs = spec.Dependencies.Select(id => GraphSequence.DependencyHandoff(manifest, store, id)).OfType<object>().ToArray();
                        var prompt = context.Prompt + "\nINPUTS\n" + Json.Encode(spec.Inputs) + "\nDEPENDENCIAS\n" + Json.Encode(handoffs) + "\nCONTRATO DO HANDOFF\n" + Engine.HandoffContract(manifest, graph);
                        if (ContextSettings.For(manifest).Pack)
                        {
                            var pack = ContextPack.Build(manifest, spec, store, runId);
                            prompt = pack.Stable + "\n\n" + prompt + pack.Dynamic; broker.Preloaded(pack.FullContracts);
                            traces.Buffer(manifest, spec, runId, "ContextPack", new { graph = graph.Id, node = node.Id, nodePath, role = definition.Id, pack.Report }, graph.Id, nodePath);
                        }
                        prompt = brief + prompt; Invoked(settings.Model, settings.MaxAiCredits);
                        value = await agents.RunAsync(new(runId, legacy, spec, prompt, manifest.Workspace, Settings: settings, ResultCheck: pipeline.ResultCheck(context)), broker, ct);
                        var charge = CreditLedger.Charge(store, spec.Id, agentId, settings, settings.MaxAiCredits, value.Usage); budget.Spend(charge.Charged); traces.AddCredits(runId, charge.Charged);
                    }
                    var after = canWrite ? SnapshotWritableRoots(context.Workspace, manifest, spec, graph.HashIgnore ?? manifest.HashIgnore) : null; var changedFiles = canWrite ? Identity.Changed(before!, after!) : []; var fileDiffs = canWrite ? changedFiles.Select(path => new { path, beforeHash = before!.GetValueOrDefault(path), afterHash = after!.GetValueOrDefault(path) }).ToArray() : [];
                    agent = value; var cost = value.Usage?.AiCredits ?? 0; if (customAgents is not null) { if (cost > 0) budget.Spend(cost); traces.AddCredits(runId, cost); } traces.Buffer(manifest, spec, runId, "AgentUsage", new { graph = graph.Id, node = node.Id, nodePath, elapsedMs = nodeWatch.ElapsedMilliseconds, creditsSpent = cost }, graph.Id, nodePath); traces.Buffer(manifest, spec, runId, "DiffApplied", new { graph = graph.Id, node = node.Id, nodePath, depth, changedFiles, fileDiffs, applied = true }, graph.Id, nodePath); return new(node.Id, node.Type, value.Verdict);
                }
                case GraphNodeType.Gate: var commands = await verifier.VerifyAsync(manifest with { Verification = manifest.Verification.Where(v => node.VerifyIds!.Contains(v.Id, StringComparer.Ordinal)).ToArray() }, ct); var selected = node.VerifyIds!.Select(id => commands.SingleOrDefault(x => x.Id == id) ?? new CommandResult(id, -1, false, "Gate nao retornado.", 0)).ToArray(); gateOk = selected.All(x => x.ExitCode == 0 && !x.TimedOut); exitCode = gateOk.Value ? 0 : selected.First(x => x.ExitCode != 0 || x.TimedOut).ExitCode; return new(node.Id, node.Type, GateOk: gateOk, ExitCode: exitCode, Commands: selected);
                case GraphNodeType.Addendum:
                {
                    var addendumResults = await VerifyAddenda.RunAsync(store, manifest, spec.Id, addendumRunner ?? new DotnetAddendumRunner(), ct);
                    var failedAddenda = addendumResults.Where(x => x.ExitCode != 0 || x.TimedOut).ToArray();
                    gateOk = failedAddenda.Length == 0;
                    exitCode = gateOk.Value ? 0 : failedAddenda[0].ExitCode;
                    return new(node.Id, node.Type, GateOk: gateOk, ExitCode: exitCode, Commands: addendumResults);
                }
                case GraphNodeType.Decision: return new(node.Id, node.Type, verdict, gateOk, exitCode);
                case GraphNodeType.Subgraph: return await Subgraph(node, input, null);
                case GraphNodeType.FanOut: branches = await FanOut(node); return new(node.Id, node.Type, branches.All(b => LastVerdict(b.Result) == Verdict.Pass) ? Verdict.Pass : Verdict.Repair, BranchResults: branches);
                case GraphNodeType.FanIn: if (branches is null) throw new InvalidOperationException("FanIn exige FanOut anterior."); var joined = await Join(node, branches); return joined with { BranchResults = branches };
                default: throw new InvalidDataException("Tipo de no nao executavel.");
            }
        }
        async Task<GraphNodeResult> Subgraph(GraphNode node, Dictionary<string, string> state, GitWorktreeLease? worktree)
        {
            var target = (manifest.Graphs ?? []).Single(g => g.Id == node.EffectiveSubgraph); var childPath = nodePath + "/" + node.Id + (worktree is null ? "" : "/" + worktree.BranchId); var childInput = new Dictionary<string, string>(StringComparer.Ordinal); foreach (var binding in node.InputBindings ?? []) childInput[binding.Key] = state.TryGetValue(binding.Value, out var value) ? value : binding.Value; var share = node.BudgetShare is { } b ? b <= 1 ? budget.Remaining * b : Math.Min(budget.Remaining, b) : budget.Remaining; var childBudget = new Budget(Math.Min(share, target.CreditBudget ?? share)); var childStart = childBudget.Remaining; var childManifest = worktree is null ? manifest : manifest with { Workspace = worktree.Path }; var child = await ExecuteGraphAsync(childManifest, target, spec, store, traces, runId, depth + 1, childPath, childInput, childBudget, calls, ledger, memory, roleRuns, ct, allowSplit, addendumRunner: addendumRunner); budget.Spend(childStart - childBudget.Remaining); foreach (var binding in node.OutputBindings ?? []) if (childInput.TryGetValue(binding.Value, out var output)) state[binding.Key] = output; WriteState(manifest, spec, graph, nodePath, state, depth, budget.Remaining); return new(node.Id, GraphNodeType.Subgraph, LastVerdict(child), SubgraphResult: child);
        }
        async Task<BranchExecutionResult[]> FanOut(GraphNode node)
        {
            var branchIds = (node.Branches is { Length: > 0 } ? node.Branches : [node.EffectiveSubgraph!]); var availableGraphs = (manifest.Graphs ?? []).ToDictionary(g => g.Id, StringComparer.Ordinal); var policy = graph.Parallelism ?? manifest.Parallelism ?? new(); var initial = new ConcurrentDictionary<string, decimal>(StringComparer.Ordinal); var scheduler = new DagScheduler(policy with { IsolationMode = policy.IsolationMode == IsolationMode.GitWorktree ? IsolationMode.GitWorktree : IsolationMode.DisjointRoots });
            var branches = branchIds.Select((id, index) => { var graphTarget = availableGraphs.TryGetValue(id, out var declared) ? declared : roles.TryGetValue(id, out _) ? new GraphDefinition("branch-" + index + "-" + Paths.Id(id), graph.RoleSet, "work", ["work"], [new("work", GraphNodeType.Agent, Role: id)], [], MaxVisits: 1) : throw new InvalidDataException($"Ramo inexistente: {id}."); var writes = GraphHasWrite(manifest, graphTarget); var roots = writes ? manifest.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(manifest, spec.Id)).Distinct(StringComparer.Ordinal).Select(root => Paths.Inside(manifest.Workspace, root)).Concat((manifest.ExternalRoots ?? []).Where(root => root.Writable).Select(root => Paths.ExternalDirectory(manifest, root))).ToArray() : []; var key = id + "-" + index; return new DagBranch<BranchExecutionResult>(key, [], roots, async token => { GitWorktreeLease? lease = null; if (policy.IsolationMode == IsolationMode.GitWorktree) { lease = await new GitWorktreeIsolation().CreateAsync(manifest.Workspace, Paths.Id(key), token); leases.Add(lease); } var isolated = lease is null ? manifest : manifest with { Workspace = lease.Path }; var quota = budget.Remaining / branchIds.Length; var childBudget = new Budget(Math.Min(quota, graphTarget.CreditBudget ?? quota)); initial[key] = childBudget.Remaining; var result = await ExecuteGraphAsync(isolated, graphTarget, spec, store, traces, runId, depth + 1, nodePath + "/" + node.Id + "/" + key, new(input, StringComparer.Ordinal), childBudget, calls, ledger, memory, roleRuns, token, addendumRunner: addendumRunner); if (lease is not null) await new GitWorktreeIsolation().SnapshotAsync(lease, token); return new(id, result, lease); }); }).ToArray();
            var values = await scheduler.RunAsync(branches, ct); var ordered = branches.Select(b => values[b.Id]).ToArray(); budget.Spend(branches.Sum(b => initial.TryGetValue(b.Id, out var allocated) ? allocated - values[b.Id].Result.RemainingCredits : 0)); return ordered;
        }
        async Task<GraphNodeResult> Join(GraphNode node, BranchExecutionResult[] values)
        {
            var passed = values.Where(v => LastVerdict(v.Result) == Verdict.Pass).ToArray(); var ok = node.JoinMode switch { FanInMode.All => passed.Length == values.Length, FanInMode.Quorum => passed.Length >= (node.Quorum ?? values.Length), FanInMode.FirstPass => passed.Length > 0, _ => false }; var winner = passed.FirstOrDefault() ?? values.First(); input["selectedBranch"] = winner.BranchId; input["branchResults"] = Json.Encode(values.Select(value => new { branch = value.BranchId, verdict = LastVerdict(value.Result)?.ToString(), summary = value.Result.State?.GetValueOrDefault("summary"), handoff = value.Result.State?.GetValueOrDefault("handoff"), coveredCriteria = value.Result.State?.GetValueOrDefault("coveredCriteria") }));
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
        Identity.AddExternalSnapshots(entries, manifest, exclude);
        return entries;
    }
    private static bool GraphHasWrite(Manifest manifest, GraphDefinition graph)
    {
        var byId = (manifest.Graphs ?? []).ToDictionary(g => g.Id, StringComparer.Ordinal); var visited = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(GraphDefinition candidate) { if (!visited.Add(candidate.Id)) return false; var candidateRoles = GraphValidator.Roles(manifest, candidate.RoleSet); if (candidate.Nodes.Where(n => n.Type == GraphNodeType.Agent).Any(n => candidateRoles.TryGetValue(n.EffectiveRole, out var role) && role.Capabilities.Contains(RoleCapability.Write))) return true; foreach (var node in candidate.Nodes.Where(n => n.Type is GraphNodeType.Subgraph or GraphNodeType.FanOut or GraphNodeType.FanIn)) foreach (var id in (node.Branches ?? []).Concat(node.EffectiveSubgraph is null ? [] : [node.EffectiveSubgraph!]).Concat(node.Compose is null ? [] : [node.Compose])) if ((byId.TryGetValue(id, out var child) && Visit(child)) || (candidateRoles.TryGetValue(id, out var branchRole) && branchRole.Capabilities.Contains(RoleCapability.Write))) return true; return false; }
        return Visit(graph);
    }
    private static Verdict? LastVerdict(GraphExecutionResult result) => result.NodeResults.LastOrDefault()?.Verdict;
    /// <summary>O journal guarda só o roteamento (chaves curtas como gateOk/verdict); textos longos do estado ficam no trace como StepInput.</summary>
    private static Dictionary<string, string> Compact(Dictionary<string, string> state) =>
        state.ToDictionary(p => p.Key, p => p.Value.Length <= 200 ? p.Value : $"sha256:{Identity.Text(p.Value)[..12]} ({p.Value.Length} chars)", StringComparer.Ordinal);

    private static void Publish(Dictionary<string, string> state, GraphNode node, Verdict? verdict, AgentResult? agent, bool? gateOk, int? exitCode) { state["node"] = node.Id; if (verdict is { } v) state["verdict"] = v.ToString(); if (gateOk is { } g) state["gateOk"] = g.ToString(); if (exitCode is { } code) state["exitCode"] = code.ToString(System.Globalization.CultureInfo.InvariantCulture); if (agent is null) return; state["summary"] = agent.Summary; state["handoff"] = agent.Handoff; state["coveredCriteria"] = Json.Encode(agent.CoveredCriteria); }
    /// <summary>Fonte dos achados no ledger: escritores e revisores relatam em fontes distintas; o relatório do revisor também fecha o dos escritores do mesmo escopo (ramo/subgrafo).</summary>
    private static (string Source, string[] Supersedes) FindingSource(RoleDefinition role, int depth, string nodePath)
    {
        var scope = depth == 0 ? "" : "@" + nodePath;
        return role.Capabilities.Contains(RoleCapability.Write) ? ("write" + scope, []) : ("review" + scope, ["write" + scope]);
    }
    private static string StateRoot(Manifest manifest, SpecDefinition spec, string nodePath) { var objective = manifest.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal)); var root = objective is null ? Path.Combine(manifest.Workspace, ".spec-engine", "graphs", Paths.Id(spec.Id)) : Path.Combine(manifest.Workspace, ".spec-engine", "objectives", Paths.Id(objective.Id), Paths.Id(spec.Id)); foreach (var segment in nodePath.Split('/', StringSplitOptions.RemoveEmptyEntries)) root = Path.Combine(root, Paths.Id(segment)); return root; }
    private static void WriteState(Manifest manifest, SpecDefinition spec, GraphDefinition graph, string nodePath, Dictionary<string, string> state, int depth, decimal remaining) => Store.Atomic(Path.Combine(StateRoot(manifest, spec, nodePath), "state.json"), Json.Encode(new { graph = graph.Id, nodePath, depth, state, remaining }));
    internal static void ClearSequenceCheckpoint(Manifest manifest, SpecDefinition spec, string graphId) =>
        File.Delete(Path.Combine(StateRoot(manifest, spec, graphId), "resume.json"));

    internal static void RestartSequenceCheckpoint(Manifest manifest, SpecDefinition spec, string graphId, string reason)
    {
        var file = Path.Combine(StateRoot(manifest, spec, graphId), "resume.json");
        var checkpoint = Json.Decode<GraphResume>(File.ReadAllText(file));
        Store.Atomic(file, Json.Encode(checkpoint with { RestartReason = reason }));
    }

    private sealed record GraphResume(string Graph, string Node, DateTimeOffset At, string RunId, string SpecHash, Dictionary<string, string> Input, AgentResult? Agent, Verdict? Verdict, bool? GateOk, int? ExitCode, AgentResult? RejectedSubmission = null, GraphNodeResult[]? Results = null, string? RestartReason = null);
    // Checkpoints anteriores guardavam o roteamento, mas não os comprovantes dos gates.
    private static GraphNodeResult[] ResumeResults(Store store, SpecDefinition spec, GraphDefinition graph, string nodePath, GraphResume resume)
    {
        var journal = store.Journal().Where(e => e.SpecId == spec.Id).ToArray();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return Read(resume.RunId, resume.At).ToArray();

        IEnumerable<GraphNodeResult> Read(string runId, DateTimeOffset before)
        {
            if (!seen.Add(runId)) throw new InvalidDataException("Ciclo no histórico de retomada: " + runId);
            var events = journal.Where(e => e.ExecutionId == runId && e.At < before &&
                e.Data.TryGetProperty("graph", out var g) && g.GetString() == graph.Id &&
                e.Data.TryGetProperty("nodePath", out var p) && p.GetString() == nodePath).ToArray();
            var previous = events.FirstOrDefault(e => e.Kind == "GraphResumed");
            if (previous is not null)
                foreach (var result in Read(previous.Data.GetProperty("interruptedRun").GetString()!, previous.Data.GetProperty("interruptedAt").GetDateTimeOffset()))
                    yield return result;
            foreach (var entry in events.Where(e => e.Kind == "NodeCompleted"))
            {
                var data = entry.Data;
                var id = data.GetProperty("node").GetString()!;
                var node = graph.Nodes.SingleOrDefault(n => n.Id == id)
                    ?? throw new InvalidDataException("Nó do histórico de retomada não existe no grafo: " + id);
                var commands = data.TryGetProperty("commands", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c.EnumerateArray().Select(x => new CommandResult(x.GetProperty("id").GetString()!, x.GetProperty("exitCode").GetInt32(),
                        x.GetProperty("timedOut").GetBoolean(), "", x.GetProperty("elapsedMs").GetInt64())).ToArray() : null;
                yield return new(id, node.Type,
                    Verdict: data.TryGetProperty("verdict", out var v) && v.ValueKind != JsonValueKind.Null ? Json.Decode<Verdict>(v.GetRawText()) : null,
                    GateOk: data.TryGetProperty("gateOk", out var ok) && ok.ValueKind != JsonValueKind.Null ? ok.GetBoolean() : null,
                    Commands: commands,
                    Outcome: data.TryGetProperty("outcome", out var o) ? Json.Decode<LoopOutcome>(o.GetRawText()) : LoopOutcome.Active);
            }
        }
    }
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
