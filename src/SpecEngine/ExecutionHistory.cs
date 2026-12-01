using System.Text.Json;

namespace SpecEngine;

/// <summary>
/// Metadados de execução somente leitura, restritos à spec corrente, derivados do journal, do ledger de créditos e dos
/// artefatos por invocação (<c>runs/&lt;id&gt;/result.json</c>, <c>verification.json</c>). Nunca expõe transcripts nem arquivos de estado arbitrários.
/// Uma "execução" é uma rodada do grafo (ExecutionId do journal).
/// </summary>
public static class ExecutionHistory
{
    public static object Describe(Manifest m, SpecDefinition spec, Store store)
    {
        var graphId = SpecProfilePolicy.Find(m, spec.Id)?.Graph ?? m.Execution?.DefaultGraph;
        var graph = (m.Graphs ?? []).FirstOrDefault(g => g.Id == graphId);
        var authorityWrites = SpecProfilePolicy.AuthorityWrites(m, spec.Id);
        return new
        {
            spec.Id, spec.Parent,
            graph = graph is null ? null : new
            {
                graph.Id, graph.EntryNode, graph.TerminalNodes, graph.MaxVisits,
                nodes = graph.Nodes.Select(n => new { n.Id, n.Type, role = n.Type == GraphNodeType.Agent ? n.EffectiveRole : null, gates = n.VerifyIds, n.MaxVisits }),
                edges = graph.Edges.Select(e => new { e.From, e.To, e.Priority, e.Guard }),
            },
            m.CreditBudget, creditsSpent = CreditLedger.Spent(store, spec.Id), roleRuns = RoleRunLimits.Report(m, spec, store), m.AutoCommit, m.MaxToolCalls, m.ContextChars, m.AgentTimeoutSeconds,
            writableRoots = m.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(authorityWrites).ToArray(),
            externalRoots = (m.ExternalRoots ?? []).Select(r => new { path = "@" + r.Name, r.Writable }).ToArray(),
            protectedFiles = m.AuthorityFiles.Except(authorityWrites).Concat(m.Specs.SelectMany(s => s.Inputs)).Distinct().ToArray(),
            permissions = "files.write exige papel com escrita e raiz autorizada, inclusive raiz externa com writable=true; fontes protegidas permanecem imutáveis. scripts.run executa no host e não é sandbox.",
            verification = m.Verification,
            handoff = new { headings = m.HandoffHeadings, maxUtf8Bytes = Engine.HandoffMaxBytes(m, graph) },
            openFindings = new TaskLedger(store, spec).OpenFindings,
            history = "runs.history pagina as rodadas do grafo; runs.inspect mostra nós, arestas, resultados, ferramentas e gates de uma rodada da spec atual. verify.last fornece erros e cauda dos gates."
        };
    }

    public static object History(Store store, string spec, int skip, int limit)
    {
        var journal = store.Journal().Where(e => e.SpecId == spec).ToArray();
        var credits = store.Lines<CreditRecord>(spec, CreditLedger.File);
        var runs = journal.Where(e => e.Kind == "NodeEntered").GroupBy(e => e.ExecutionId)
            .Select(g => (Id: g.Key, Events: journal.Where(e => e.ExecutionId == g.Key).ToArray()))
            .OrderByDescending(run => run.Events.First().At).ToArray();
        return new
        {
            total = runs.Length, skip, limit,
            recurringErrors = journal.Where(e => e.Kind == "ToolFailed").GroupBy(e => Text(e.Data, "error"))
                .OrderByDescending(g => g.Count()).Take(12).Select(g => new { error = Clip(g.Key, 600), count = g.Count(), executions = g.Select(e => e.ExecutionId).Distinct().TakeLast(6) }),
            recentGates = RecentGates(store, spec),
            runs = runs.Skip(skip).Take(limit).Select(run => new
            {
                executionId = run.Id, startedAt = run.Events.First().At, lastEventAt = run.Events.Last().At,
                nodesCompleted = run.Events.Count(e => e.Kind == "NodeCompleted"),
                lastVerdict = run.Events.LastOrDefault(e => e.Kind == "NodeCompleted") is { } last ? Text(last.Data, "verdict") : null,
                agents = run.Events.Where(e => e.Kind == "AgentInvoked").Select(e => new { node = Text(e.Data, "node"), role = Text(e.Data, "role"), model = Text(e.Data, "model"), agentId = Text(e.Data, "agentId") }),
                credits = credits.Where(c => run.Events.Any(e => e.Kind == "AgentInvoked" && Text(e.Data, "agentId") == c.ExecutionId)),
                tools = Metrics(run.Events),
            })
        };
    }

    public static object Inspect(Store store, string spec, string executionId)
    {
        Paths.Id(executionId);
        var events = store.Journal().Where(e => e.SpecId == spec && e.ExecutionId == executionId).ToArray();
        if (events.Length == 0) throw new InvalidDataException("Execução não encontrada na spec atual: " + executionId);
        return new
        {
            nodes = events.Where(e => e.Kind == "NodeCompleted").Select(e => new { node = Text(e.Data, "node"), verdict = Text(e.Data, "verdict"), gateOk = Text(e.Data, "gateOk"), outcome = Text(e.Data, "outcome"), e.At }),
            edges = events.Where(e => e.Kind == "EdgeTaken").Select(e => new { from = Text(e.Data, "from"), to = Text(e.Data, "to") }),
            agents = events.Where(e => e.Kind == "AgentInvoked").Select(e =>
            {
                var agentId = Text(e.Data, "agentId");
                return new { node = Text(e.Data, "node"), role = Text(e.Data, "role"), agentId, result = store.Read<AgentResult>(spec, Path.Combine("runs", agentId, "result.json")) };
            }),
            tools = Metrics(events),
            failures = events.Where(e => e.Kind == "ToolFailed").TakeLast(30),
            targets = events.Where(e => e.Kind == "ToolIntent").GroupBy(e => new { name = Text(e.Data, "name"), target = Text(e.Data, "target") })
                .OrderByDescending(g => g.Count()).Take(30).Select(g => new { g.Key.name, g.Key.target, count = g.Count() })
        };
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

    private static string Text(JsonElement data, string key) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "";
    private static string Clip(string text, int max) => text.Length > max ? text[..max] + "[truncado]" : text;
}
