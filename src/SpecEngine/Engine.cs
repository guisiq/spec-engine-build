using System.Text;

namespace SpecEngine;

public sealed class Engine(IAgentRunner agents, IVerifier verifier, ILocalDecisionEngine? decisions = null, IAddendumRunner? addenda = null)
{
    private readonly IAddendumRunner addendumRunner = addenda ?? new DotnetAddendumRunner();
    public Action<string>? Log { get; init; }

    public static Manifest Load(string path)
    {
        var manifest = ManifestSources.Read(path);
        manifest = manifest with { Workspace = Path.GetFullPath(manifest.Workspace, Path.GetDirectoryName(Path.GetFullPath(path))!) };
        return ManifestComposition.Resolve(manifest);
    }

    public static void Validate(Manifest m) => Validate(m, null);

    internal static void Validate(Manifest m, IReadOnlySet<string>? plannedInputs)
    {
        if (!Directory.Exists(m.Workspace) || m.Specs.Length == 0 || m.AuthorityFiles.Length == 0 || m.MaxAttempts is < 0 or > 20 || m.ContextChars < 1024 || m.AgentTimeoutSeconds < 1)
            throw new InvalidDataException("Manifesto incompleto ou orçamento inválido.");
        if (m.MaxAttempts == 0 && m.CreditBudget is null) throw new InvalidDataException("maxAttempts 0 (tentativas ilimitadas) exige creditBudget por spec.");
        if (m.HandoffHeadings is { } headings && (headings.Any(h => string.IsNullOrWhiteSpace(h) || h != h.Trim() || h.Contains('\r') || h.Contains('\n')) || headings.Distinct(StringComparer.Ordinal).Count() != headings.Length))
            throw new InvalidDataException("handoffHeadings exige títulos únicos, não vazios, de uma linha e sem espaços nas extremidades.");
        var commands = m.Verification.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        if (commands.Count != m.Verification.Length || !m.Verification.Any(c => c.Required)) throw new InvalidDataException("Gates obrigatórios ausentes/duplicados.");
        foreach (var c in m.Verification) if (string.IsNullOrWhiteSpace(c.FileName) || c.TimeoutSeconds < 1) throw new InvalidDataException("Comando inválido.");
        foreach (var file in m.AuthorityFiles) if (!File.Exists(Paths.Inside(m.Workspace, file))) throw new FileNotFoundException(file);
        RolePolicy.Validate(m); SpecProfilePolicy.Validate(m); ExternalGate.Validate(m); ValidateLocalDecision(m.LocalDecision); McpPolicy.Validate(m); PromptTemplates.Validate(m);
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

    public static string ContractHash(Manifest m, SpecDefinition spec)
    {
        var referenced = spec.Criteria.SelectMany(c => c.VerifyIds).ToHashSet(StringComparer.Ordinal);
        var verification = m.Verification.Where(v => referenced.Contains(v.Id)).ToArray();
        return Identity.Text(Json.Encode(new { m.AuthorityFiles, Verification = verification, m.WritableRoots, m.HandoffHeadings, m.HashIgnore, spec, PolicyVersion }));
    }

    /// <summary>Checks the current contract or the pre-H2 v3 format when new policy fields retain legacy semantics.</summary>
    public static bool MatchesContractHash(Manifest m, SpecDefinition spec, string recordedHash)
    {
        if (recordedHash == ContractHash(m, spec)) return true;
        if (PolicyVersion != "engine-policy-v3" || m.HashIgnore is { Length: > 0 } || m.Verification.Any(v => v.Stage != GateStage.Fast)) return false;
        var verification = m.Verification.Select(v => new { v.Id, v.FileName, v.Arguments, v.TimeoutSeconds, v.Required }).ToArray();
        var legacyHash = Identity.Text(Json.Encode(new { m.AuthorityFiles, Verification = verification, m.WritableRoots, m.HandoffHeadings, spec, PolicyVersion }));
        return recordedHash == legacyHash;
    }

    public const string PolicyVersion = "engine-policy-v3";
    private static readonly Phase[] Interruptible = [Phase.Implementing, Phase.Verifying, Phase.Reviewing, Phase.FinalVerification];
    private static string[] ContentExclusions(Manifest manifest)
    {
        var exclusions = new List<string>();
        exclusions.AddRange(manifest.SnapshotExclude ?? []);
        exclusions.AddRange(manifest.HashIgnore ?? []);
        return exclusions.ToArray();
    }

    public async Task<RunState> RunAsync(Manifest m, string specId, string scope, CancellationToken ct)
    {
        Validate(m);
        m = ManifestComposition.Resolve(m);
        var spec = m.Specs.SingleOrDefault(s => s.Id == specId) ?? throw new InvalidOperationException("Spec não declarada no manifesto: " + specId);
        if (spec.Scope != scope) throw new InvalidOperationException("Scope explícito incompatível com a spec.");
        var store = new Store(m.Workspace);
        var objective = m.Objectives?.FirstOrDefault(o => o.Specs.Contains(spec.Id, StringComparer.Ordinal));
        using var singleWriter = store.Lock(objective is null ? $"spec/{spec.Id}" : $"{objective.Id}/{spec.Id}");
        if (store.Read<GraphCompletion>(spec.Id, "graph-completion.json") is not null)
            throw new InvalidOperationException("A spec possui conclusão do modo Graph; o modo Standard não pode reutilizá-la: " + spec.Id);
        var manifestHash = ContractHash(m, spec);
        m = SpecProfilePolicy.For(m, spec.Id);
        foreach (var dep in spec.Dependencies)
        {
            if (ExternalGate.Find(m, dep) is { } external) { ExternalGate.Check(m, external); continue; }
            var state = store.Read<RunState>(dep, "state.json"); var done = store.Read<Completion>(dep, "done.json");
            var dependency = m.Specs.Single(s => s.Id == dep);
            var handoff = Path.Combine(store.SpecDir(dep), "handoff.md");
            if (state?.Phase != Phase.Done || done is null || !File.Exists(handoff) || done.HandoffHash != Identity.FileHash(handoff) || !MatchesContractHash(m, dependency, done.ManifestHash))
                throw new InvalidOperationException("Dependência não concluída ou prova inválida: " + dep);
            RecordLegacyCompletion(dependency, done);
        }
        var old = store.Read<RunState>(spec.Id, "state.json");
        if (old?.PendingSplit is not null) throw new InvalidOperationException("Divisão proposta pendente: aprove com approve-split ou descarte com discard-split antes de executar " + spec.Id);
        if (old?.Phase == Phase.Done)
        {
            var done = store.Read<Completion>(spec.Id, "done.json"); var handoff = Path.Combine(store.SpecDir(spec.Id), "handoff.md");
            if (done is null || done.ContentHash != Identity.Workspace(m.Workspace, ContentExclusions(m)) || !File.Exists(handoff) || done.HandoffHash != Identity.FileHash(handoff) || !MatchesContractHash(m, spec, done.ManifestHash))
                throw new InvalidOperationException("Conclusão antiga não corresponde ao conteúdo atual; requer nova revisão explícita.");
            RecordLegacyCompletion(spec, done);
            return old;
        }
        void RecordLegacyCompletion(SpecDefinition completedSpec, Completion proof)
        {
            var currentHash = ContractHash(m, completedSpec);
            if (proof.ManifestHash == currentHash) return;
            store.Event(Guid.NewGuid().ToString("N"), "LegacyCompletionContractAccepted", new { completedSpec.Id, proof.ManifestHash, currentHash, format = "pre-h2-engine-policy-v3" }, completedSpec.Id);
            Log?.Invoke($"{completedSpec.Id}: prova validada no formato legado compatível; comprovante original preservado.");
        }
        using var activity = Telemetry.Source.StartActivity("spec.run"); activity?.SetTag("spec", spec.Id);
        var memory = new MemoryCatalog(store, m.Workspace); var ledger = new TaskLedger(store, spec);
        var findings = ledger.OpenFindings.Length > 0 ? ledger.OpenFindings : old?.Findings ?? [];
        var attempts = old?.Attempts ?? 0; var analystRuns = old?.AnalystRuns ?? 0; var lastAnalyzed = old?.LastAnalyzedAttempt ?? 0;
        string? pendingSplit = null, lastAnalysis = null; var execution = Guid.NewGuid().ToString("N");
        var lastProgress = store.Lines<ProgressRecord>(spec.Id, "progress.jsonl").LastOrDefault();
        var evidence = new List<string>(); UnconfirmedOperation[] unconfirmed = [];
        if (old is not null && Interruptible.Contains(old.Phase))
        {
            unconfirmed = store.Unconfirmed(spec.Id, m.Workspace);
            var report = new RecoveryReport(spec.Id, old.Phase, unconfirmed, DateTimeOffset.UtcNow);
            store.Write(spec.Id, "recovery.json", report); store.Event(execution, "Recovered", report, spec.Id); Telemetry.Recoveries.Add(1);
        }
        store.Event(execution, "RunStarted", new { spec.Id, scope, manifestHash, previous = old?.Phase, policy = PolicyVersion }, spec.Id);
        RunState Set(Phase phase, string message, string? hash = null, string? review = null)
        {
            var state = new RunState(spec.Id, phase, attempts, hash, review, findings, message, DateTimeOffset.UtcNow, analystRuns, lastAnalyzed, CreditLedger.Spent(store, spec.Id), pendingSplit);
            store.Event(execution, "StateTransition", state, spec.Id); store.Write(spec.Id, "state.json", state); Say(phase + (findings.Length > 0 ? $" ({findings.Length} findings abertos)" : "") + ": " + message); return state;
        }
        void Say(string text)
        {
            if (Log is null) return; var max = m.MaxAttempts == 0 ? "∞" : m.MaxAttempts.ToString(); var budget = m.CreditBudget is { } b ? b.ToString("0.##") : "-";
            if (text.Length > 400) text = text[..400] + "…"; Log($"[{DateTime.Now:HH:mm:ss}] {spec.Id} | tentativa {attempts}/{max} | créditos {CreditLedger.Spent(store, spec.Id):0.##}/{budget} | {text}");
        }
        try
        {
            while (m.MaxAttempts == 0 || attempts < m.MaxAttempts)
            {
                ct.ThrowIfCancellationRequested();
                if (ManifestComposition.DiagnosticGuardTripped(m, spec, store.Lines<ProgressRecord>(spec.Id, "progress.jsonl")))
                    return Set(Phase.Blocked, "Guarda anti-fragmentação atingida; diagnóstico consolidado ou decisão humana necessários antes de nova tentativa.");
                if (attempts > 0 && m.AnalyzeEvery > 0 && m.MaxAnalystRuns > 0 && attempts % m.AnalyzeEvery == 0 && lastAnalyzed != attempts)
                    if (await Analyze($"Análise periódica após {attempts} tentativas sem conclusão.") is { } split) return split;
                attempts++; Set(Phase.Implementing, "Tentativa iniciada; estado reconciliado com arquivos atuais.");
                var role = attempts == 1 ? Role.Implementer : Role.Repairer; var before = Identity.Snapshot(m.Workspace, ContentExclusions(m));
                var (implId, impl) = await Invoke(role); unconfirmed = []; var after = Identity.Snapshot(m.Workspace, ContentExclusions(m));
                var diagnostics = new List<DiagnosticRecord>(); memory.Propose(spec.Id, role, implId, impl.Memories ?? []);
                void Record(string stop) { Say($"Resultado da tentativa: {stop}"); lastProgress = Progress(store, spec, attempts, implId, role, before, after, diagnostics, impl, stop, findings, execution); }
                if (impl.Verdict == Verdict.Blocked)
                {
                    var (architectId, architectural) = await Invoke(Role.Architect); store.Artifact(spec.Id, architectId, "decision", Json.Encode(architectural));
                    Record("Bloqueio declarado; arquiteto consultado."); return Set(Phase.Blocked, "Lacuna normativa: " + architectural.Summary);
                }
                var implRef = RunRef(implId);
                if (impl.Verdict != Verdict.Pass || impl.Findings.Length > 0 || !Coverage(impl))
                {
                    ledger.Report("agent", impl.Findings.Length > 0 ? impl.Findings : [new("coverage", spec.Criteria[0].Id, "Cobertura incompleta.", impl.Summary)], implRef);
                    findings = ledger.OpenFindings; Record("Implementação sem cobertura completa."); continue;
                }
                ledger.Report("agent", [], implRef); Set(Phase.Verifying, "Verificação obrigatória.");
                var checks = await Verify("initial", diagnostics);
                if (!Passed(checks)) { ledger.Report("verify", Failures(checks), evidence[^1]); findings = ledger.OpenFindings; Record("Gate inicial falhou."); continue; }
                ledger.Report("verify", [], evidence[^1]); findings = ledger.OpenFindings; var reviewedHash = Identity.Workspace(m.Workspace, ContentExclusions(m)); var reviewId = Guid.NewGuid().ToString("N");
                Set(Phase.Reviewing, "Revisão independente.", reviewedHash, reviewId); var (_, review) = await Invoke(Role.Reviewer, reviewId);
                if (Identity.Workspace(m.Workspace, ContentExclusions(m)) != reviewedHash) { Record("Revisor alterou conteúdo."); return Set(Phase.Blocked, "Revisor alterou conteúdo; prova invalidada."); }
                memory.Propose(spec.Id, Role.Reviewer, reviewId, review.Memories ?? []); VerifyAddenda.Register(store, spec.Id, Role.Reviewer, reviewId, review.VerifyAddenda);
                if (review.Verdict == Verdict.Blocked) { Record("Revisor declarou bloqueio."); return Set(Phase.Blocked, review.Summary); }
                if (review.Verdict != Verdict.Pass || review.Findings.Length > 0 || !Coverage(review))
                {
                    ledger.Report("review", review.Findings.Length > 0 ? review.Findings : [new("review-coverage", spec.Criteria[0].Id, "Revisão sem cobertura completa.", review.Summary)], RunRef(reviewId));
                    findings = ledger.OpenFindings; Record("Revisão pediu reparo."); continue;
                }
                ledger.Report("review", [], RunRef(reviewId)); Set(Phase.FinalVerification, "Verificação final da identidade revisada.", reviewedHash, reviewId);
                checks = await Verify("final", diagnostics);
                if (!Passed(checks)) { ledger.Report("verify", Failures(checks), evidence[^1]); findings = ledger.OpenFindings; Record("Gate final falhou."); continue; }
                if (Identity.Workspace(m.Workspace, ContentExclusions(m)) != reviewedHash) { Record("Verificação alterou conteúdo."); return Set(Phase.Blocked, "Verificação modificou conteúdo revisado."); }
                ValidateHandoff(impl.Handoff, m.HandoffHeadings);
                if (m.AutoCommit)
                {
                    Say("Revisão e gates finais aprovados; commit das alterações registradas."); var commits = await CompletionCommit.ApplyAsync(m, spec, store, execution, ct);
                    foreach (var commit in commits) Say($"Commit {commit.Commit} em {commit.Repository} ({commit.Paths.Length} arquivos).");
                    if (Identity.Workspace(m.Workspace, ContentExclusions(m)) != reviewedHash) { Record("Commit alterou conteúdo."); return Set(Phase.Blocked, "Commit modificou conteúdo revisado; conclusão não emitida."); }
                }
                Store.Atomic(Path.Combine(store.SpecDir(spec.Id), "handoff.md"), impl.Handoff); ledger.ResolveAll(RunRef(reviewId)); findings = []; memory.PromoteOnCompletion(spec.Id, RunRef(reviewId));
                store.Write(spec.Id, "done.json", new Completion(spec.Id, reviewedHash, manifestHash, Identity.FileHash(Path.Combine(store.SpecDir(spec.Id), "handoff.md")), reviewId, DateTimeOffset.UtcNow));
                Record("Concluída."); return Set(Phase.Done, "Todos os critérios verificados e revisados.", reviewedHash, reviewId);
            }
            string? analysisSummary = null;
            if (lastAnalyzed != attempts && m.MaxAnalystRuns > 0) { if (await Analyze("Orçamento de tentativas esgotado.") is { } split) return split; analysisSummary = lastAnalysis; }
            return Set(Phase.Blocked, "Orçamento de tentativas esgotado. " + analysisSummary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Set(Phase.Blocked, ex.GetType().Name + ": " + Redaction.Apply(ex.Message)); }
        catch (OperationCanceledException) { Set(Phase.Blocked, "Cancelado; alterações existentes preservadas e nenhuma conclusão emitida."); throw; }

        string RunRef(string id) => ".spec-engine/specs/" + spec.Id + "/runs/" + id;
        bool Coverage(AgentResult r) => spec.Criteria.All(c => r.CoveredCriteria.Contains(c.Id));
        bool Passed(CommandResult[] r) => m.Verification.Where(c => c.Required).All(c => r.Any(x => x.Id == c.Id && x.ExitCode == 0 && !x.TimedOut)) && r.Where(x => x.Id.StartsWith(VerifyAddenda.Prefix, StringComparison.Ordinal)).All(x => x.ExitCode == 0 && !x.TimedOut);
        Finding[] Failures(CommandResult[] r) => r.Where(x => x.ExitCode != 0 || x.TimedOut).Select(x =>
        {
            if (x.Id.StartsWith(VerifyAddenda.Prefix, StringComparison.Ordinal)) { var name = x.Id[VerifyAddenda.Prefix.Length..]; return new Finding("addendum-" + name, spec.Criteria[0].Id, $"Fazer o adendo de verificação '{name}' passar sem enfraquecê-lo.", Redaction.Apply(x.Output)); }
            return m.Verification.Single(c => c.Id == x.Id).Required ? new Finding("verify-" + x.Id, spec.Criteria.FirstOrDefault(c => c.VerifyIds.Contains(x.Id))?.Id ?? spec.Criteria[0].Id, "Falha no gate " + x.Id, Redaction.Apply(x.Output)) : null;
        }).OfType<Finding>().ToArray();
        async Task<CommandResult[]> Verify(string stage, List<DiagnosticRecord> diagnostics)
        {
            var result = (await verifier.VerifyAsync(m, ct)).Concat(await VerifyAddenda.RunAsync(store, m, spec.Id, addendumRunner, ct)).ToArray();
            var id = execution + "-" + attempts + "-" + stage; store.Artifact(spec.Id, id, "verification", Json.Encode(result));
            var reference = RunRef(id) + "/verification.json"; evidence.Add(reference); diagnostics.AddRange(result.Select(r => new DiagnosticRecord(r.Id, r.ExitCode, r.TimedOut, r.ElapsedMs, reference)));
            if (!Passed(result)) Telemetry.GateFailures.Add(1, new KeyValuePair<string, object?>("stage", stage));
            Say($"Gates ({stage}): " + string.Join(", ", result.Select(r => $"{r.Id}={(r.TimedOut ? "timeout" : r.ExitCode == 0 ? "ok" : "falhou(" + r.ExitCode + " )") } {r.ElapsedMs / 1000.0:0}s"))); return result;
        }
        async Task<RunState?> Analyze(string reason)
        {
            if (analystRuns >= m.MaxAnalystRuns) return Set(Phase.Blocked, $"Limite de análises da spec esgotado ({analystRuns}/{m.MaxAnalystRuns}); próxima consulta seria a {analystRuns + 1}ª. Tentativas e créditos não reiniciam esse contador.");
            _ = CreditLedger.Limit(m, RolePolicy.For(m, Role.Analyst, attempts), CreditLedger.Spent(store, spec.Id)); analystRuns++; lastAnalyzed = attempts;
            Set(Phase.Pending, $"Analista consultado ({AnalystPolicy.Profile(m, analystRuns)}, análise {analystRuns}/{m.MaxAnalystRuns}): " + reason); var (analystId, a) = await Invoke(Role.Analyst); lastAnalysis = a.Summary;
            VerifyAddenda.Register(store, spec.Id, Role.Analyst, analystId, a.VerifyAddenda);
            if (a.Verdict == Verdict.Blocked) return Set(Phase.Blocked, "Analyst identificou impedimento: " + a.Summary);
            if (a.Findings.Length > 0) { ledger.Report("analyst", a.Findings, RunRef(analystId)); findings = ledger.OpenFindings; }
            if (a.Split is null) { store.Event(analystId, "AnalystContinue", new { reason, a.Summary }, spec.Id); return null; }
            var errors = SplitPlanner.Validate(m, spec, a.Split);
            if (errors.Length > 0) { store.Event(analystId, "SplitRejected", errors, spec.Id); return null; }
            store.Write(spec.Id, SplitPlanner.ProposalFile, a.Split); pendingSplit = Identity.FileHash(Path.Combine(store.SpecDir(spec.Id), SplitPlanner.ProposalFile));
            store.Event(analystId, "SplitProposed", new { subspecs = a.Split.Subspecs.Select(s => s.Id), hash = pendingSplit }, spec.Id);
            return Set(Phase.Blocked, $"Divisão proposta pelo analista ({string.Join(", ", a.Split.Subspecs.Select(s => s.Id))}): revise .spec-engine/specs/{spec.Id}/{SplitPlanner.ProposalFile} e aprove com approve-split ou descarte com discard-split.");
        }
        async Task<(string Id, AgentResult Result)> Invoke(Role role, string? id = null)
        {
            id ??= Guid.NewGuid().ToString("N"); var settings = RolePolicy.For(m, role, attempts, RolePolicy.PriorCalls(m, store, spec.Id, role)); var limit = CreditLedger.Limit(m, settings, CreditLedger.Spent(store, spec.Id)); settings = settings with { MaxAiCredits = limit };
            var package = ContextAssembler.Package(m, spec, store, new(role, attempts, findings, lastProgress, unconfirmed, evidence.TakeLast(6).ToArray(), memory, role == Role.Analyst ? analystRuns : 0));
            var broker = new ToolBroker(m, spec, role, store, id, decisions, memory, m.MaxToolCalls);
            var envelope = new ExecutionEnvelope(id, role, spec.Id, spec.Scope, attempts, spec.Criteria.Select(c => c.Id).ToArray(), Identity.Workspace(m.Workspace, ContentExclusions(m)), manifestHash, ContextAssembler.PromptVersion, PolicyVersion, ContextAssembler.ResultSchemaVersion, package.MemoryIds, package.Hash, new(m.AgentTimeoutSeconds, m.MaxToolCalls, m.ContextChars), broker.Catalog.Select(t => t.Name).ToArray(), DateTimeOffset.UtcNow, settings.Model, limit, role == Role.Analyst ? AnalystPolicy.Profile(m, analystRuns) : null, role == Role.Analyst ? analystRuns : null);
            var request = new AgentRequest(id, role, spec, package.Text, m.Workspace, envelope, settings); store.Artifact(spec.Id, id, "envelope", Json.Encode(envelope)); store.Artifact(spec.Id, id, "request", Json.Encode(request));
            using var span = Telemetry.Source.StartActivity("agent." + role.ToString().ToLowerInvariant()); span?.SetTag("execution", id); span?.SetTag("context.chars", package.Text.Length); Telemetry.AgentInvocations.Add(1, new KeyValuePair<string, object?>("role", role.ToString())); Telemetry.ContextChars.Record(package.Text.Length);
            var watch = System.Diagnostics.Stopwatch.StartNew(); using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(m.AgentTimeoutSeconds));
            Say($"{role} iniciado ({settings.Model}{(envelope.Profile is null ? "" : ", " + envelope.Profile)}, limite {limit?.ToString("0.##") ?? "-"} créditos).");
            var result = await agents.RunAsync(request, broker, timeout.Token); Telemetry.AgentSeconds.Record(watch.Elapsed.TotalSeconds, new KeyValuePair<string, object?>("role", role.ToString()));
            var credit = CreditLedger.Charge(store, spec.Id, id, settings, limit, result.Usage); Say($"{role} terminou: {result.Verdict}, {result.Findings.Length} findings, {credit.Charged:0.##} créditos, {watch.Elapsed.TotalSeconds:0.000}s.");
            store.Artifact(spec.Id, id, "result", Json.Encode(result)); store.Event(id, "AgentCompleted", new { role, result.Verdict, result.CoveredCriteria, settings.Model, credit.Charged }, spec.Id); return (id, result);
        }
    }

    private static ProgressRecord Progress(Store store, SpecDefinition spec, int attempt, string executionId, Role role, IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after, List<DiagnosticRecord> diagnostics, AgentResult result, string stop, Finding[] open, string runId)
    {
        var next = result.Progress?.NextAction is { Length: > 0 } n ? n : open.Length > 0 ? "Resolver achados: " + string.Join(", ", open.Select(f => f.Id).Take(8)) : "Nenhuma.";
        var record = new ProgressRecord(spec.Id, attempt, executionId, role, Identity.Of(before), Identity.Of(after), Identity.Changed(before, after), diagnostics.ToArray(), stop + (result.Progress?.StopReason is { Length: > 0 } s ? " Agente: " + s : ""), result.Progress?.DiscardedHypotheses ?? [], next, DateTimeOffset.UtcNow);
        store.Append(spec.Id, "progress.jsonl", record); store.Event(runId, "Progress", new { attempt, executionId, stop, changed = record.ChangedFiles.Length }, spec.Id); return record;
    }

    public static void ValidateHandoff(string text, string[]? headings = null)
    {
        var bytes = Encoding.UTF8.GetByteCount(text); if (bytes > 16 * 1024) throw new InvalidDataException($"Handoff excede o limite de 16 KiB (16384 bytes UTF-8): {bytes} bytes.");
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal); var missing = (headings ?? []).Where(h => !lines.Contains(h)).ToArray();
        if (missing.Length > 0) throw new InvalidDataException("Handoff inválido: títulos obrigatórios ausentes (handoffHeadings): " + string.Join(", ", missing));
    }
}
