using System.Text.Json;
using SpecEngine;
using SpecEngine.Cli;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
try
{
    if (await HarnessMigrationCli.TryRunAsync(args, shutdown.Token)) return Environment.ExitCode;
    if (args.Length == 0) { Help(); return 0; }
    switch (args[0])
    {
        case "gpu":
        {
            var policy = new GpuPolicy();
            var samples = await NvidiaProbe.ReadAsync(shutdown.Token);
            Console.WriteLine(Json.Encode(samples.Select(g => new { gpu = g, policy, availableBudgetBytes = policy.Allowance(g), targetFits = policy.CanLoad(g, policy.TargetBytes) })));
            return 0;
        }
        case "evaluate" when args.Length == 2:
            Console.WriteLine(Json.Encode(OfflineEvaluation.Summarize(Json.Decode<EvaluationRow[]>(File.ReadAllText(args[1]))))); return 0;
        case "split-check" when args.Length == 2:
        {
            var problems = SplitValidator.Check(Json.Decode<EvaluationRow[]>(File.ReadAllText(args[1])));
            Console.WriteLine(Json.Encode(new { ok = problems.Length == 0, problems })); return problems.Length == 0 ? 0 : 1;
        }
        case "compare" when args.Length is 4 or 5:
        {
            var report = ImprovementEvaluator.Compare(Json.Decode<ImprovementProposal>(File.ReadAllText(args[1])),
                args.Length == 5 ? Json.Decode<PromotionPolicy>(File.ReadAllText(args[4])) : new PromotionPolicy(),
                Json.Decode<EvaluationRow[]>(File.ReadAllText(args[2])), Json.Decode<EvaluationRow[]>(File.ReadAllText(args[3])));
            Console.WriteLine(Json.Encode(report)); return report.Promote ? 0 : 1;
        }
        case "probe-inference":
        {
            var separator = Array.IndexOf(args, "--");
            if (separator < 0 || separator == args.Length - 1) { Help(); return 2; }
            var options = args[1..separator];
            long budget = Option(options, "--budget") is { } b ? long.Parse(b, System.Globalization.CultureInfo.InvariantCulture) : InferenceSupervisor.DefaultBudgetBytes;
            int seconds = Option(options, "--timeout") is { } t ? int.Parse(t, System.Globalization.CultureInfo.InvariantCulture) : 300;
            string? stdin = Option(options, "--stdin") is { } s ? File.ReadAllText(s) : null;
            var result = await InferenceSupervisor.RunAsync(args[separator + 1], args[(separator + 2)..], budget, seconds, stdin, shutdown.Token);
            Console.WriteLine(Json.Encode(result)); return result.ExitCode == 0 && !result.BudgetExceeded ? 0 : 1;
        }
    }
    if (args.Length < 2) { Help(); return 2; }
    if (args[0] == "memory" && args.Length >= 4)
    {
        var mm = Engine.Load(args[2]); Engine.Validate(mm);
        var store = new Store(mm.Workspace); using var writer = store.Lock();
        var catalog = new MemoryCatalog(store, mm);
        switch (args[1])
        {
            case "list": Console.WriteLine(Json.Encode(catalog.Records.Where(r => r.SpecId == args[3]).OrderBy(r => r.Id, StringComparer.Ordinal))); return 0;
            case "search" when args.Length == 5: Console.WriteLine(Json.Encode(catalog.Query(args[3], args[4]))); return 0;
            case "promote" when args.Length == 5: Console.WriteLine(Json.Encode(catalog.PromoteLesson(args[3], args[4]))); return 0;
        }
        Help(); return 2;
    }
    if (args[0] == "loop-approve")
    {
        var step = LoopPlanner.Advance(args[1], approve: true);
        Console.WriteLine(Json.Encode(new { step.Outcome, step.Message, step.SpecIds })); return step.Outcome == LoopPlanner.Outcome.Applied ? 0 : 1;
    }
    var manifest = Overrides(Engine.Load(args[1]), args);
    Engine.Validate(manifest);
    switch (args[0])
    {
        case "validate": Console.WriteLine("Manifesto válido. Nenhum agente executado."); return 0;
        case "probe-model" when args.Length == 3: Console.WriteLine(Json.Encode(await CopilotRunner.ProbeModelAsync(manifest, args[2], shutdown.Token))); return 0;
        case "probe-mcp": Console.WriteLine(Json.Encode(await CopilotRunner.ProbeMcpAsync(manifest, shutdown.Token))); return 0;
        case "context" when args.Length == 3:
        {
            var spec = manifest.Specs.Single(s => s.Id == args[2]); var pack = ContextPack.Build(manifest, spec, new Store(manifest.Workspace), "context-preview");
            Console.WriteLine(pack.Stable); Console.WriteLine(pack.Dynamic); Console.Error.WriteLine(Json.Encode(pack.Report)); return 0;
        }
        case "files" when args.Length is >= 3 and <= 5:
        {
            var options = args[3..];
            if (options.Count(option => option == "--json") > 1 || options.Count(option => option != "--json") > 1) { Help(); return 2; }
            var depth = options.FirstOrDefault(option => option != "--json");
            var spec = manifest.Specs[0];
            var json = RepoMap.List(manifest, spec, new Store(manifest.Workspace), args[2], depth is null ? 2 : int.Parse(depth, System.Globalization.CultureInfo.InvariantCulture), true, 32000);
            if (options.Contains("--json")) Console.WriteLine(json);
            else
            {
                using var document = JsonDocument.Parse(json);
                foreach (var property in document.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("tree")) Console.WriteLine("tree:\n" + property.Value.GetString());
                    else if (property.NameEquals("outline"))
                    {
                        Console.WriteLine("outline:");
                        foreach (var line in property.Value.EnumerateArray()) Console.WriteLine(line.GetString());
                    }
                    else Console.WriteLine($"{property.Name}: {(property.Value.ValueKind == JsonValueKind.Null ? "null" : property.Value.ToString())}");
                }
            }
            return 0;
        }
        case "loop-status":
            Console.WriteLine(Json.Encode(new { state = LoopPlanner.State(new Store(manifest.Workspace)), settings = manifest.Loop })); return 0;
        case "credits" when args.Length == 3:
        {
            var store = new Store(manifest.Workspace); var records = store.Lines<CreditRecord>(args[2], CreditLedger.File);
            Console.WriteLine(Json.Encode(new
            {
                spec = args[2], budget = SpecProfilePolicy.For(manifest, args[2]).CreditBudget, spent = records.Sum(r => r.Charged),
                byRole = records.GroupBy(r => r.Role).Select(g => new { role = g.Key, invocations = g.Count(), charged = g.Sum(r => r.Charged), unmeasured = g.Count(r => r.Measured is null) }),
                records = records.TakeLast(20),
            }));
            return 0;
        }
        case "addenda" when args.Length == 3:
        {
            var store = new Store(manifest.Workspace);
            Console.WriteLine(Json.Encode(VerifyAddenda.List(store, args[2]))); return 0;
        }
        case "status":
        {
            var store = new Store(manifest.Workspace);
            Console.WriteLine(Json.Encode(manifest.Specs.Select(s => new { specId = s.Id, graph = GraphSequence.GraphFor(manifest, s.Id), completed = GraphSequence.IsDone(manifest, s), roleRuns = RoleRunLimits.Report(manifest, s, store) })));
            return 0;
        }
        case "journal" when args.Length == 3:
        {
            var store = new Store(manifest.Workspace); var spec = manifest.Specs.Single(s => s.Id == args[2]);
            Console.WriteLine(Json.Encode(new
            {
                completion = store.Read<GraphCompletion>(spec.Id, GraphSequence.CompletionFile),
                unconfirmed = store.Unconfirmed(spec.Id, manifest.Workspace, manifest),
                ledger = new TaskLedger(store, spec).Entries,
            }));
            return 0;
        }
        case "run" when args.Length >= 4:
        {
            await using var decisions = await DecisionBackend.CreateAsync(manifest, Option(args, "--decisions"), args.Contains("--no-local-decision"), shutdown.Token);
            var spec = manifest.Specs.Single(s => s.Id == args[2]);
            if (spec.Scope != args[3]) throw new InvalidOperationException("Scope explícito incompatível com a spec.");
            await RunGraphPlan(spec.Scope, spec.Id, spec.Id, decisions);
            return 0;
        }
        case "run-all" when args.Length >= 3:
            return await RunSequence(manifest, args[2], Option(args, "--from"), Option(args, "--to"));
        case "loop":
        {
            var loop = manifest.Loop ?? throw new InvalidDataException("Manifesto sem seção loop.");
            var pending = LoopPlanner.State(new Store(manifest.Workspace));
            if (pending.PendingProposalHash is not null) { Console.Error.WriteLine("Proposta aguardando aprovação: " + pending.Message + " Use loop-approve."); return 3; }
            while (true)
            {
                var exit = await RunSequence(manifest, loop.Scope, null, null);
                if (exit != 0) return exit;
                var step = LoopPlanner.Advance(args[1]);
                Console.Error.WriteLine(Json.Encode(new { loop = step.Outcome, step.Message, step.SpecIds, decision = step.Proposal?.Decision }));
                switch (step.Outcome)
                {
                    case LoopPlanner.Outcome.Applied: manifest = Overrides(Engine.Load(args[1]), args); Engine.Validate(manifest); continue;
                    case LoopPlanner.Outcome.AwaitingApproval: return 3;
                    case LoopPlanner.Outcome.NoNewProposal: return 1;
                    default: return 0;
                }
            }
        }
    }
    Help(); return 2;

    Task RunGraphPlan(string scope, string? from, string? to, DecisionBackend? decisions = null) =>
        GraphSequence.RunPlanAsync(args[1], scope, from, to,
            m => new GraphExecutor(new CopilotRunner(m, !args.Contains("--no-web")), new ProcessVerifier(), decisions: decisions?.Engine), shutdown.Token,
            m => Overrides(m, args), (spec, result) => Console.WriteLine(Json.Encode(new { spec = spec.Id, skipped = result is null, result })),
            args.Contains("--quiet") ? null : line => Console.Error.WriteLine(line));

    async Task<int> RunSequence(Manifest manifest, string scope, string? from, string? to)
    {
        var plan = SpecSequence.Plan(manifest, scope, from, to);
        var store = new Store(manifest.Workspace);
        Console.Error.WriteLine("Sequência: " + string.Join(" -> ", plan.Select(s => s.Id)));
        foreach (var s in plan)
        {
            var budget = SpecProfilePolicy.For(manifest, s.Id).CreditBudget;
            var runs = string.Concat(RoleRunLimits.Report(manifest, s, store).Select(u => $" {u.Role} {u.Used}/{u.Limit}"));
            Console.Error.WriteLine($"  {s.Id,-45} {(GraphSequence.IsDone(manifest, s) ? "Done" : "Pending"),-8} créditos {CreditLedger.Spent(store, s.Id),8:0.##}/{budget?.ToString("0.##") ?? "-"}{(runs.Length > 0 ? "  execuções" + runs : "")}");
        }
        await using var decisions = await DecisionBackend.CreateAsync(manifest, Option(args, "--decisions"), args.Contains("--no-local-decision"), shutdown.Token);
        await RunGraphPlan(scope, from, to, decisions);
        if (decisions?.Server is { } server)
            Console.Error.WriteLine(Json.Encode(new { localDecisionServer = new { server.Scope, server.BudgetBytes, server.PeakCommittedBytes, server.BudgetExceeded } }));
        return 0;
    }
}
catch (OperationCanceledException) { Console.Error.WriteLine("Execução cancelada."); return 130; }
catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name + ": " + Redaction.Apply(ex.Message)); return 1; }

static string? Option(string[] a, string name) { var i = Array.IndexOf(a, name); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }
static Manifest Overrides(Manifest manifest, string[] args)
{
    if (Option(args, "--credit-budget") is { } cb)
    {
        manifest = manifest with { CreditBudget = decimal.Parse(cb, System.Globalization.CultureInfo.InvariantCulture) };
        if (manifest.SpecProfiles is { } profiles)
            manifest = manifest with { SpecProfiles = profiles.ToDictionary(p => p.Key, p => p.Value with { CreditBudget = manifest.CreditBudget }) };
    }
    manifest = RoleRunLimits.Override(manifest, RoleRunLimits.FromArgs(args));
    if (args.Contains("--auto-commit") && args.Contains("--no-auto-commit"))
        throw new InvalidDataException("--auto-commit e --no-auto-commit são incompatíveis.");
    if (args.Contains("--auto-commit")) manifest = manifest with { AutoCommit = true };
    if (args.Contains("--no-auto-commit")) manifest = manifest with { AutoCommit = false };
    return manifest;
}
static void Help() => Console.WriteLine("""
SpecEngine
  graph-validate <manifest.json>
  run-objective <manifest.json> <objective-id> [--no-web]
  harness-archive <manifest.json> [list|frontier|rollback <hash>]
  reconcile-writes <manifest.json> <spec-id>
  validate <manifest.json>
  status <manifest.json>                         grafo efetivo e conclusão de cada spec
  run <manifest.json> <spec-id> <scope> [--no-web] [--decisions rules|http://127.0.0.1:PORT/decide] [--no-local-decision]
      sem --decisions, usa "localDecision" do manifesto (servidor supervisionado < 2 GB, só para ferramentas decision.*)
  run-all <manifest.json> <scope> [--from <spec-id>] [--to <spec-id>] [--no-web] [--decisions ...] [--no-local-decision]
      executa as specs do scope pelo grafo em ordem de dependência, pula as já concluídas e para na primeira que falhar
  loop <manifest.json> [opções de run-all]     run-all do loop.scope; ao concluir aplica a proposta da análise e repete
      saída 0 = parada decidida/limite, 1 = spec não concluída ou sem nova proposta, 3 = aguarda loop-approve
  loop-approve <manifest.json>                   aplica a proposta pendente (decisões que exigem aprovação humana)
  loop-status <manifest.json>                    iteração atual, proposta aplicada/pendente
  probe-model <manifest.json> <modelo>           testa inferência, streaming e ferramenta (pode gerar cobrança)
  probe-mcp <manifest.json>                      lista ferramentas MCP vistas pela sessão (sem prompt)
  context <manifest.json> <spec-id>              mostra o pacote de contexto inicial e a passagem entre etapas (sem agente)
  files <manifest.json> <path> [depth] [--json]  mostra o mapa enriquecido de files_list (sem agente)
      por padrão exibe quebras de linha; --json preserva a saída JSON para automação
  --quiet (run/run-all)                          não exibe o status em tempo real (stderr)
  --credit-budget <N> (run/run-all)              sobrescreve "creditBudget" (créditos de IA por spec) nesta execução
  --max-role-runs <papel>=<N>[,<papel>=<N>] (run/run-all)
                                                 limite persistente de execuções por papel e spec (qualquer papel de roleSets; repetível);
                                                 sobrescreve execution.maxRoleRuns e specProfiles.*.maxRoleRuns; uso/limite aparece em status e na sequência
  --auto-commit | --no-auto-commit              commit controlado após revisão e gates finais (nunca push/amend)
  journal <manifest.json> <spec-id>              conclusão, operações não confirmadas e ledger de achados
  credits <manifest.json> <spec-id>              créditos de IA medidos/cobrados por papel
  addenda <manifest.json> <spec-id>              adendos de verificação registrados (nome, SHA-256, autor)
  memory list|search|promote <manifest.json> <spec-id|memory-id> [query|evaluation-ref]
  evaluate <evaluation-rows.json>
  split-check <evaluation-rows.json>
  compare <proposal.json> <baseline-rows.json> <candidate-rows.json> [policy.json]
  probe-inference [--budget BYTES] [--timeout S] [--stdin FILE] -- <exe> [args...]
  gpu
Cada run executa exatamente uma spec. Autentique o Copilot CLI previamente.
""");

/// <summary>Local typed-decision backend for the decision.* broker tools. Never an agent role.</summary>
sealed class DecisionBackend : IAsyncDisposable
{
    private readonly IDisposable? client;
    public ILocalDecisionEngine Engine { get; }
    public SupervisedDecisionServer? Server { get; }
    private DecisionBackend(ILocalDecisionEngine engine, IDisposable? client, SupervisedDecisionServer? server) { Engine = engine; this.client = client; Server = server; }

    public static async Task<DecisionBackend?> CreateAsync(Manifest manifest, string? option, bool disableLocal, CancellationToken ct)
    {
        if (option == "rules") return new(new RuleDecisionEngine(), null, null);
        if (option is not null) { var c = new LocalHttpDecisionEngine(new Uri(option)); return new(c, c, null); }
        if (disableLocal || manifest.LocalDecision is not { } d) return null;
        var server = d.Command is null ? null : await SupervisedDecisionServer.StartAsync(d.Command, d.Arguments ?? [], manifest.Workspace,
            new Uri(d.Endpoint), d.BudgetBytes, d.StartupSeconds, ct);
        var http = new LocalHttpDecisionEngine(new Uri(d.Endpoint));
        ILocalDecisionEngine engine = d.Model is { } model
            ? new CachingDecisionEngine(http, model, Identity.Text(Json.Encode(d)), Path.Combine(manifest.Workspace, ".spec-engine", "decision-cache"))
            : http;
        if (d.Model is not null) Directory.CreateDirectory(Path.Combine(manifest.Workspace, ".spec-engine", "decision-cache"));
        return new(engine, http, server);
    }
    public async ValueTask DisposeAsync()
    {
        client?.Dispose();
        if (Server is not null) await Server.DisposeAsync();
    }
}
