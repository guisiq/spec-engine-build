namespace SpecEngine;

public sealed record GraphCompletion(string SpecId, string GraphId, string ContractHash, string Handoff, string AddendaHash, Dictionary<string, string?> Outputs, DateTimeOffset At);

public static class GraphSequence
{
    public const string CompletionFile = "graph-completion.json";
    private const string PendingCompletionFile = "graph-pending-completion.json";
    private sealed record PendingCompletion(string SpecHash, string GraphId, string ContractHash, Dictionary<string, string> Before);

    public static void Validate(Manifest manifest)
    {
        if (manifest.Execution is { } policy && !Enum.IsDefined(policy.ExternalEdits))
            throw new InvalidDataException("execution.externalEdits inválido.");
        if (manifest.Execution is { SubmitReserve: < 0m or >= 1m })
            throw new InvalidDataException("execution.submitReserve deve estar em [0, 1).");
        if (manifest.SpecProfiles?.Values.Any(p => p.AuthorityWrites is { Length: > 0 }) == true)
            throw new InvalidDataException("authorityWrites não é suportado.");
        var executionGraphs = (manifest.SpecProfiles?.Values.Select(p => p.Graph).OfType<string>() ?? [])
            .Concat(manifest.Execution?.DefaultGraph is { } defaultGraph ? [defaultGraph] : [])
            .Distinct(StringComparer.Ordinal);
        var required = LoopMiddlewareRegistry.RequiredForExecution();
        foreach (var graphId in executionGraphs)
        {
            var graph = (manifest.Graphs ?? []).SingleOrDefault(g => g.Id == graphId)
                ?? throw new InvalidDataException("Grafo de execução inexistente: " + graphId);
            if (!graph.TerminalNodes.Contains("done", StringComparer.Ordinal))
                throw new InvalidDataException("Grafo de execução exige terminal de sucesso 'done': " + graphId);
            var middleware = graph.Middleware ?? manifest.Middleware;
            if (middleware is null) continue;
            foreach (var name in required)
                if (!middleware.Any(m => m.Name == name && m.Enabled))
                    throw new InvalidDataException($"Grafo de execução exige {name}: {graphId}");
        }
    }

    public static string GraphFor(Manifest manifest, string specId) =>
        SpecProfilePolicy.Find(manifest, specId)?.Graph ?? manifest.Execution?.DefaultGraph
        ?? throw new InvalidDataException("Grafo de execução não configurado: " + specId);

    private static string Contract(Manifest manifest, SpecDefinition spec)
    {
        var graphId = GraphFor(manifest, spec.Id);
        var profile = SpecProfilePolicy.Find(manifest, spec.Id);
        return Identity.Text(Json.Encode(new
        {
            SpecContract = Engine.ContractHash(manifest, spec),
            Graph = manifest.Graphs!.Single(g => g.Id == graphId),
            manifest.RoleSets,
            manifest.Middleware,
            Profile = profile is null ? null : new { profile.Roles, profile.ContextChars, profile.MaxToolCalls, profile.AuthorityWrites, profile.CreditBudget, profile.Graph },
            Authority = manifest.AuthorityFiles.Select(p => new { Path = p, Hash = Identity.FileHash(Paths.Inside(manifest.Workspace, p)) }),
            Inputs = spec.Inputs.Select(p => new { Path = p, Hash = Identity.FileHash(Paths.Inside(manifest.Workspace, p)) }),
        }));
    }

    public static bool IsDone(Manifest manifest, SpecDefinition spec)
    {
        var store = new Store(manifest.Workspace);
        var verified = new HashSet<string>(StringComparer.Ordinal);
        if (!CheckProof(spec)) return false;
        ValidateOutputs(manifest, store);
        return true;

        bool CheckProof(SpecDefinition candidate)
        {
            if (verified.Contains(candidate.Id)) return true;
            var completion = store.Read<GraphCompletion>(candidate.Id, CompletionFile);
            if (completion is null) return false;
            if (completion.SpecId != candidate.Id || completion.GraphId != GraphFor(manifest, candidate.Id) || completion.AddendaHash != AddendaHash(store, candidate.Id))
                throw new InvalidOperationException("Conclusão de grafo incompatível com o contrato atual: " + candidate.Id);
            var current = Contract(manifest, candidate);
            if (completion.ContractHash != current && !ExternalEdits.Accept(manifest, store, "contract", candidate.Id, completion.ContractHash, current, candidate.Id))
                throw new InvalidOperationException("Conclusão de grafo incompatível com o contrato atual: " + candidate.Id);
            foreach (var dependency in candidate.Dependencies)
            {
                if (ExternalGate.Find(manifest, dependency) is { } external) { ExternalGate.Check(manifest, external); continue; }
                if (!CheckProof(manifest.Specs.Single(s => s.Id == dependency)))
                    throw new InvalidOperationException("Dependência sem conclusão de grafo válida: " + dependency);
            }
            verified.Add(candidate.Id);
            return true;
        }
    }

    /// <summary>Handoff de uma dependência: o do prerequisito externo (arquivo legado) ou o do <see cref="GraphCompletion"/> da spec.</summary>
    internal static object? DependencyHandoff(Manifest manifest, Store store, string id)
    {
        if (ExternalGate.Find(manifest, id) is { } external)
            return external.Handoff is null ? null : new { SpecId = id, Handoff = File.ReadAllText(Paths.Inside(manifest.Workspace, external.Handoff)) };
        return store.Read<GraphCompletion>(id, CompletionFile) is { } completion ? new { completion.SpecId, completion.Handoff } : null;
    }

    public static async Task<GraphExecutionResult?> RunAsync(Manifest manifest, SpecDefinition spec, GraphExecutor executor, CancellationToken ct, IAddendumRunner? addendumRunner = null)
    {
        var store = new Store(manifest.Workspace);
        using var sequenceWriter = store.Lock("graph-sequence");
        return await RunSpecAsync(manifest, spec, executor, store, ct, addendumRunner);
    }

    public static async Task RunPlanAsync(string manifestPath, string scope, string? from, string? to,
        Func<Manifest, GraphExecutor> createExecutor, CancellationToken ct, Func<Manifest, Manifest>? configure = null,
        Action<SpecDefinition, GraphExecutionResult?>? report = null, Action<string>? log = null)
    {
        var workspace = Engine.Load(manifestPath).Workspace;
        var store = new Store(workspace);
        using var sequenceWriter = store.Lock("graph-sequence");
        var reported = new HashSet<string>(StringComparer.Ordinal);
        (SpecDefinition Spec, string GraphId)? previous = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var hash = ManifestSources.Hash(manifestPath);
            var loaded = Engine.Load(manifestPath);
            var manifest = configure?.Invoke(loaded) ?? loaded;
            Engine.Validate(manifest);
            if (manifest.Workspace != workspace)
                throw new InvalidOperationException("Workspace mudou durante a sequência Graph.");
            var range = SpecSequence.Plan(manifest, scope, from, to);
            var selected = range.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
            // A range starting at the parent must still finish its split after a restart.
            var plan = from is null ? range : SpecSequence.Plan(manifest, scope).Where(s => selected.Contains(s.Id) ||
                range.Any(parent => parent.Id == s.Parent && parent.Dependencies.Contains(s.Id, StringComparer.Ordinal)));
            var executor = createExecutor(manifest);
            ValidateOutputs(manifest, store);
            var replan = false;
            foreach (var spec in plan.Where(s => !reported.Contains(s.Id)))
            {
                ct.ThrowIfCancellationRequested();
                if (!manifest.Specs.Any(s => s.Parent == spec.Id) && store.Read<SplitPlanner.GraphSplit>(spec.Id, SplitPlanner.GraphCheckpoint) is { } pending)
                {
                    using var writer = store.Lock("spec/" + spec.Id);
                    var resumed = Contract(manifest, spec);
                    if (pending.ContractHash != resumed && !ExternalEdits.Accept(manifest, store, "split-contract", spec.Id, pending.ContractHash, resumed, spec.Id))
                        throw new InvalidOperationException("Contrato da spec mudou antes de retomar a divisão: " + spec.Id);
                    SplitPlanner.ApplyGraph(manifestPath, manifest, spec, store, pending, recovering: true);
                    replan = true;
                    break;
                }
                log?.Invoke("Executando " + spec.Id + " pelo grafo " + GraphFor(manifest, spec.Id) + "...");
                if (previous is { } completed && completed.Spec.Id != spec.Id)
                {
                    GraphExecutor.ClearSequenceCheckpoint(manifest, completed.Spec, completed.GraphId);
                    File.Delete(Path.Combine(store.SpecDir(completed.Spec.Id), PendingCompletionFile));
                    previous = null;
                }
                var result = await RunSpecAsync(manifest, spec, executor, store, ct, null, manifestPath, hash);
                report?.Invoke(spec, result);
                if (result?.Split is not null) { replan = true; break; }
                reported.Add(spec.Id);
                previous = (spec, GraphFor(manifest, spec.Id));
            }
            if (!replan) return;
        }
    }

    private static async Task<GraphExecutionResult?> RunSpecAsync(Manifest manifest, SpecDefinition spec, GraphExecutor executor, Store store,
        CancellationToken ct, IAddendumRunner? addendumRunner, string? manifestPath = null, string? manifestHash = null)
    {
        using var writer = store.Lock("spec/" + spec.Id);
        if (IsDone(manifest, spec)) return null;
        var unconfirmed = store.Unconfirmed(spec.Id, manifest.Workspace, manifest);
        if (unconfirmed.Length > 0)
        {
            if (!ExternalEdits.Tolerated(manifest))
                throw new InvalidOperationException("Há operações de ferramenta não confirmadas; revise a recuperação antes de retomar: " + spec.Id);
            foreach (var operation in unconfirmed)
                store.Event(operation.ExecutionId, "ToolFailed", new { callId = operation.CallId, name = operation.Tool, error = "Operação interrompida sem confirmação; aceita por execution.externalEdits=Warn.", elapsedMs = 0, abandoned = true, target = operation.Target, currentHash = operation.CurrentHash }, spec.Id);
            store.Event(Guid.NewGuid().ToString("N"), "ExternalEditAccepted", new { kind = "unconfirmed-tool", key = spec.Id, operations = unconfirmed, policy = nameof(ExternalEditPolicy.Warn) }, spec.Id);
        }
        foreach (var dependency in spec.Dependencies)
        {
            if (ExternalGate.Find(manifest, dependency) is { } external) { ExternalGate.Check(manifest, external); continue; }
            var required = manifest.Specs.Single(s => s.Id == dependency);
            if (!IsDone(manifest, required)) throw new InvalidOperationException("Dependência sem conclusão de grafo válida: " + dependency);
        }
        var graphId = GraphFor(manifest, spec.Id);
        var graph = manifest.Graphs!.Single(g => g.Id == graphId);
        if (VerifyAddenda.List(store, spec.Id).Length > 0 && !graph.Nodes.Any(n => n.Type == GraphNodeType.Addendum))
            throw new InvalidOperationException($"O grafo '{graphId}' precisa de um nó Addendum para executar os adendos da spec '{spec.Id}'.");
        var excluded = manifest.HashIgnore ?? [];
        var specHash = Identity.Text(Json.Encode(spec));
        var pendingCompletion = store.Read<PendingCompletion>(spec.Id, PendingCompletionFile);
        if (pendingCompletion is null || pendingCompletion.SpecHash != specHash || pendingCompletion.GraphId != graphId)
        {
            var snapshot = Identity.Snapshot(manifest.Workspace, excluded);
            Identity.AddExternalSnapshots(snapshot, manifest, excluded);
            pendingCompletion = new(specHash, graphId, Contract(manifest, spec), new(snapshot, StringComparer.Ordinal));
            store.Write(spec.Id, PendingCompletionFile, pendingCompletion);
        }
        var contract = pendingCompletion.ContractHash;
        var before = pendingCompletion.Before;
        var result = await executor.ExecuteAsync(manifest, graphId, spec, ct, manifestPath is not null && manifest.Execution?.AutoApproveSplits == true, retainSuccessCheckpoint: true, addendumRunner: addendumRunner);
        if (result.Split is { } proposal)
        {
            contract = Sealed("Contrato da spec mudou antes da divisão: ");
            if (manifestPath is null || manifestHash is null) throw new InvalidOperationException("Divisão exige um manifesto persistente.");
            var checkpoint = new SplitPlanner.GraphSplit(proposal, manifestHash, contract, Outputs(), DateTimeOffset.UtcNow);
            SplitPlanner.ApplyGraph(manifestPath, manifest, spec, store, checkpoint, recovering: false);
            return result;
        }
        try { EnsureSucceeded(manifest, store, spec, result); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            GraphExecutor.RestartSequenceCheckpoint(manifest, spec, graphId, ex.Message);
            throw;
        }
        contract = Sealed("Contrato, arquivo de autoridade ou entrada da spec foi alterado durante a execução: ");
        // Achados e memória são fechados antes da prova de conclusão: ambos são idempotentes e uma retomada após falha não perde a promoção.
        var evidence = graphId + ":" + contract[..12];
        new TaskLedger(store, spec).ResolveAll(evidence);
        var promoted = new MemoryCatalog(store, manifest).PromoteOnCompletion(spec.Id, evidence);
        var handoff = CompletionHandoff(result.State!);
        store.Write(spec.Id, CompletionFile, new GraphCompletion(spec.Id, graphId, contract, handoff, AddendaHash(store, spec.Id), Outputs(), DateTimeOffset.UtcNow));
        store.Event(Guid.NewGuid().ToString("N"), "GraphSpecCompleted", new { spec = spec.Id, graph = graphId, promotedMemories = promoted }, spec.Id);
        return result;

        string Sealed(string message)
        {
            var current = Contract(manifest, spec);
            if (current != contract && !ExternalEdits.Accept(manifest, store, "contract", spec.Id, contract, current, spec.Id))
                throw new InvalidOperationException(message + spec.Id);
            return current;
        }

        Dictionary<string, string?> Outputs()
        {
            var after = Identity.Snapshot(manifest.Workspace, excluded);
            Identity.AddExternalSnapshots(after, manifest, excluded);
            return Identity.Changed(before, after).ToDictionary(path => path, path => after.GetValueOrDefault(path), StringComparer.Ordinal);
        }
    }

    private static void ValidateOutputs(Manifest manifest, Store store)
    {
        var latest = new Dictionary<string, (string? Hash, string SpecId)>(StringComparer.Ordinal);
        var completions = manifest.Specs.Select(s => store.Read<GraphCompletion>(s.Id, CompletionFile)).OfType<GraphCompletion>()
            .Select(c => (c.SpecId, c.At, c.Outputs));
        var splits = manifest.Specs.Select(s => store.Read<SplitPlanner.GraphSplit>(s.Id, SplitPlanner.GraphCheckpoint)).OfType<SplitPlanner.GraphSplit>()
            .Select(s => (SpecId: s.Proposal.Parent, s.At, s.Outputs));
        foreach (var proof in completions.Concat(splits).OrderBy(p => p.At))
        {
            if (proof.Outputs is null) throw new InvalidDataException("Conclusão de grafo sem hashes de saída: " + proof.SpecId);
            foreach (var output in proof.Outputs) latest[output.Key] = (output.Value, proof.SpecId);
        }
        foreach (var (relative, (expected, owner)) in latest)
        {
            var path = Paths.Resolve(manifest, relative);
            var actual = File.Exists(path) ? Identity.FileHash(path) : null;
            if (actual != expected && !ExternalEdits.Accept(manifest, store, "output", relative, expected, actual, owner))
                throw new InvalidOperationException("Saída de grafo alterada após a conclusão: " + relative);
        }
    }

    private static string AddendaHash(Store store, string specId)
    {
        var records = VerifyAddenda.List(store, specId);
        foreach (var record in records)
        {
            var path = Path.Combine(VerifyAddenda.Dir(store, specId), record.Name + ".cs");
            if (!File.Exists(path) || Identity.FileHash(path) != record.Sha256)
                throw new InvalidDataException("Adendo ausente ou adulterado: " + record.Name);
        }
        return Identity.Text(Json.Encode(records));
    }

    /// <summary>O handoff da conclusão é o de quem escreveu por último; um revisor só o substitui quando nenhum papel com escrita rodou.</summary>
    private static string CompletionHandoff(Dictionary<string, string> state) => state.GetValueOrDefault("writerHandoff") ?? state["handoff"];

    private static void EnsureSucceeded(Manifest manifest, Store store, SpecDefinition spec, GraphExecutionResult result)
    {
        if (result.TerminalNode != "done" || result.NodeResults.LastOrDefault() is not { Verdict: Verdict.Pass, Outcome: LoopOutcome.Active })
            throw new InvalidOperationException("Grafo não concluiu com sucesso: " + spec.Id + " (" + result.TerminalNode + ").");
        if (result.State is null || !result.State.TryGetValue("coveredCriteria", out var coveredJson) ||
            !result.State.TryGetValue("findingSource", out var findingSource) || !result.State.ContainsKey("handoff"))
            throw new InvalidDataException("Grafo não produziu resultado completo para " + spec.Id);
        var handoff = CompletionHandoff(result.State);
        var covered = Json.Decode<string[]>(coveredJson);
        if (spec.Criteria.Any(c => !covered.Contains(c.Id, StringComparer.Ordinal)) || new TaskLedger(store, spec).OpenBy(findingSource).Length != 0)
            throw new InvalidDataException("Resultado de grafo sem cobertura completa ou com findings: " + spec.Id);
        var graph = manifest.Graphs!.Single(g => g.Id == result.GraphId);
        Engine.ValidateHandoff(handoff, manifest.HandoffHeadings, Engine.HandoffMaxBytes(manifest, graph));
        var roles = GraphValidator.Roles(manifest, graph.RoleSet);
        GraphNodeResult[] history = [.. result.PriorNodeResults ?? [], .. result.NodeResults];
        var lastWrite = Array.FindLastIndex(history, n => graph.Nodes.FirstOrDefault(x => x.Id == n.NodeId) is { Type: GraphNodeType.Agent } node && roles[node.EffectiveRole].Capabilities.Contains(RoleCapability.Write));
        if (VerifyAddenda.List(store, spec.Id).Length > 0)
        {
            var lastAddendum = Array.FindLastIndex(history, n => n.Type == GraphNodeType.Addendum);
            if (lastAddendum <= lastWrite || history[lastAddendum].GateOk != true)
                throw new InvalidDataException("Adendo de verificação ausente ou sem aprovação após a última escrita: " + spec.Id);
        }
        var gates = history.Skip(lastWrite + 1).SelectMany(n => n.Commands ?? []).GroupBy(c => c.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        foreach (var id in spec.Criteria.SelectMany(c => c.VerifyIds).Distinct(StringComparer.Ordinal))
            if (!gates.TryGetValue(id, out var gate) || gate.ExitCode != 0 || gate.TimedOut)
                throw new InvalidDataException("Gate obrigatório ausente ou falhou após a última escrita: " + id);
    }
}
