using System.Text.Json;

namespace SpecEngine;

public static class AnalystPolicy
{
    public static string Profile(Manifest m, int number) => number > m.AnalystTunedAfter ? "analyst-tuned" : "analyst-standard";

    public static string Instructions(Manifest m, int number) =>
        $"Análise {number}/{m.MaxAnalystRuns}, perfil {Profile(m, number)}. O contador é persistente por spec e independente das tentativas. " +
        "Consulte runs.history e runs.inspect antes de decidir; orchestrator.describe explica as restrições efetivas. " +
        "Compare tentativas, arquivos alterados, falhas recorrentes de ferramentas, gates, findings e créditos. " +
        "Use somente metadados da spec corrente; de dependências use apenas handoffs. Não leia transcripts. " +
        "Pass sem split significa continuar com summary/progress.nextAction concretos; findings serão entregues ao Repairer. " +
        "Blocked interrompe a execução por impedimento demonstrado (inclusive permissões/configuração incompatíveis); não invente lacuna normativa. " +
        "Split exige 2..5 subspecs, métricas e aprovação humana; subspec não pode ser dividida. " +
        (number > m.AnalystTunedAfter
            ? "PERFIL TUNADO: investigue a causa raiz, não repita recomendações anteriores. Inspecione execuções com falhas e as análises anteriores. " +
              "Cruze cada arquivo exigido com writableRoots e fontes protegidas; diferencie caminho incorreto, permissão, defeito de código e lacuna normativa. " +
              "Quantifique repetição, tentativas sem mudança e gasto sem progresso; cite executionIds. " +
              "Se a engine não permite a ação necessária, retorne Blocked com o ajuste operacional necessário, sem alterar permissões ou requisitos. " +
              "Se puder continuar, dê ao reparador uma sequência verificável de arquivos, testes e hipótese nova; nunca apenas 'retentar'."
            : "Identifique a próxima ação verificável, com referências às execuções usadas no diagnóstico.");
}

/// <summary>Read-only, spec-scoped execution metadata; never exposes session transcripts or arbitrary state files.</summary>
public static class ExecutionHistory
{
    public static object Describe(Manifest m, SpecDefinition spec, Store store) => new
    {
        spec.Id, spec.Parent,
        attempts = new { m.MaxAttempts, unlimited = m.MaxAttempts == 0 },
        analyst = new { m.AnalyzeEvery, m.MaxAnalystRuns, m.AnalystTunedAfter, runs = store.Read<RunState>(spec.Id, "state.json")?.AnalystRuns ?? 0,
            exhaustion = "Na próxima consulta, bloqueia sem nova chamada; 0 desativa análises." },
        m.CreditBudget, m.AutoCommit, m.MaxToolCalls, m.ContextChars, m.AgentTimeoutSeconds,
        writableRoots = m.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(m, spec.Id)).ToArray(),
        protectedFiles = m.AuthorityFiles.Except(SpecProfilePolicy.AuthorityWrites(m, spec.Id)).Concat(m.Specs.SelectMany(s => s.Inputs)).Distinct().ToArray(),
        permissions = "Somente Implementer/Repairer escrevem, apenas em diretórios de writableRoots (e descendentes) ou em arquivos listados exatamente nelas, nunca fontes protegidas. Scripts não contornam o broker.",
        workflow = "Implementer (tentativa 1) ou Repairer -> gates iniciais -> Reviewer -> gates finais -> commit opcional -> Done. Repair ou cobertura incompleta volta ao reparador.",
        architect = "Só é consultado quando Implementer/Repairer retorna Blocked; a engine registra a decisão e interrompe. Reviewer/Analyst Blocked interrompe diretamente.",
        verification = m.Verification,
        handoff = new { headings = m.HandoffHeadings, maxUtf8Bytes = 16 * 1024 },
        history = "runs.history pagina invocações; runs.inspect mostra resultado, progresso, ferramentas e gates da spec atual. verify.last fornece erros e cauda dos gates."
    };

    public static object? LastAnalysis(Store store, string spec)
    {
        foreach (var e in Envelopes(store, spec).Where(e => e.Role == Role.Analyst).OrderByDescending(e => e.At))
            if (store.Read<AgentResult>(spec, Path.Combine("runs", e.ExecutionId, "result.json")) is { } r)
                return new
                {
                    e.ExecutionId, e.Profile, e.AnalysisNumber, r.Verdict,
                    summary = Clip(r.Summary, 4000),
                    findings = r.Findings.Take(12).Select(f => f with { Description = Clip(f.Description, 1000), Evidence = Clip(f.Evidence, 1000) }),
                    progress = r.Progress is { } p ? new ProgressNote(Clip(p.StopReason, 1000), Clip(p.NextAction, 2000),
                        p.DiscardedHypotheses?.Take(8).Select(h => Clip(h, 500)).ToArray()) : null
                };
        return null;
    }

    public static object History(Store store, string spec, int skip, int limit)
    {
        var all = Envelopes(store, spec).OrderByDescending(e => e.At).ToArray();
        var journal = store.Journal().Where(e => e.SpecId == spec).ToArray();
        var progress = store.Lines<ProgressRecord>(spec, "progress.jsonl");
        var credits = store.Lines<CreditRecord>(spec, CreditLedger.File);
        return new
        {
            total = all.Length, skip, limit,
            recurringErrors = journal.Where(e => e.Kind == "ToolFailed").GroupBy(e => Text(e.Data, "error"))
                .OrderByDescending(g => g.Count()).Take(12).Select(g => new { error = Clip(g.Key, 600), count = g.Count(), executions = g.Select(e => e.ExecutionId).Distinct().TakeLast(6) }),
            attemptsWithoutChanges = progress.Count(p => p.ChangedFiles.Length == 0),
            recentGates = RecentGates(store, spec),
            invocations = all.Skip(skip).Take(limit).Select(e => new
            {
                e.ExecutionId, e.Role, e.Attempt, e.Profile, e.AnalysisNumber, e.At, e.Model,
                credit = credits.FirstOrDefault(c => c.ExecutionId == e.ExecutionId),
                progress = progress.FirstOrDefault(p => p.ExecutionId == e.ExecutionId),
                outcome = journal.LastOrDefault(j => j.ExecutionId == e.ExecutionId && j.Kind == "AgentCompleted")?.Data,
                tools = Metrics(journal.Where(j => j.ExecutionId == e.ExecutionId).ToArray())
            })
        };
    }

    public static object Inspect(Store store, string spec, string executionId)
    {
        Paths.Id(executionId);
        var envelope = Envelopes(store, spec).SingleOrDefault(e => e.ExecutionId == executionId)
            ?? throw new InvalidDataException("Execução não encontrada na spec atual: " + executionId);
        var events = store.Journal().Where(e => e.SpecId == spec && e.ExecutionId == executionId).ToArray();
        return new
        {
            envelope,
            result = store.Read<AgentResult>(spec, Path.Combine("runs", executionId, "result.json")),
            progress = store.Lines<ProgressRecord>(spec, "progress.jsonl").Where(p => p.ExecutionId == executionId),
            tools = Metrics(events),
            failures = events.Where(e => e.Kind == "ToolFailed").TakeLast(30),
            targets = events.Where(e => e.Kind == "ToolIntent").GroupBy(e => new { name = Text(e.Data, "name"), target = Text(e.Data, "target") })
                .OrderByDescending(g => g.Count()).Take(30).Select(g => new { g.Key.name, g.Key.target, count = g.Count() })
        };
    }

    private static ExecutionEnvelope[] Envelopes(Store store, string spec)
    {
        var runs = Path.Combine(store.SpecDir(spec), "runs");
        return Directory.Exists(runs) ? Directory.EnumerateFiles(runs, "envelope.json", SearchOption.AllDirectories)
            .Select(p => Json.Decode<ExecutionEnvelope>(File.ReadAllText(p))).ToArray() : [];
    }

    private static object[] RecentGates(Store store, string spec)
    {
        var runs = Path.Combine(store.SpecDir(spec), "runs");
        return Directory.Exists(runs) ? Directory.EnumerateFiles(runs, "verification.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).Take(10).Select(path => (object)new
            {
                run = Path.GetFileName(Path.GetDirectoryName(path)), at = File.GetLastWriteTimeUtc(path),
                results = Json.Decode<CommandResult[]>(File.ReadAllText(path)).Select(r => new
                {
                    r.Id, r.ExitCode, r.TimedOut, r.ElapsedMs, outputTail = r.Output.Length > 1500 ? r.Output[^1500..] : r.Output
                })
            }).ToArray() : [];
    }

    private static object Metrics(JournalEntry[] events)
    {
        var measured = events.Where(e => e.Kind is "ToolCompleted" or "ToolFailed")
            .Where(e => e.Data.TryGetProperty("elapsedMs", out _)).Select(e => e.Data.GetProperty("elapsedMs").GetInt64()).ToArray();
        return new
        {
            started = events.Count(e => e.Kind == "ToolIntent"),
            completed = events.Count(e => e.Kind == "ToolCompleted"),
            failed = events.Count(e => e.Kind == "ToolFailed"),
            byTool = events.Where(e => e.Kind == "ToolIntent").GroupBy(e => Text(e.Data, "name")).Select(g => new { name = g.Key, count = g.Count() }),
            measuredCalls = measured.Length, elapsedMs = measured.Length > 0 ? (long?)measured.Sum() : null
        };
    }

    private static string Text(JsonElement data, string key) => data.TryGetProperty(key, out var value) ? value.ToString() : "";
    private static string Clip(string text, int max) => text.Length > max ? text[..max] + "[truncado]" : text;
}
