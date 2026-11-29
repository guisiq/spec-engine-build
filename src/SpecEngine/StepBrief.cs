using System.Text;
using System.Text.Json;

namespace SpecEngine;

/// <summary>
/// Passagem entre etapas do grafo: o que o nó anterior entregou (resultado do engine_submit, falhas do gate, achados)
/// vira a primeira seção do prompt do próximo agente, com a tarefa específica do papel.
/// </summary>
public static class StepBrief
{
    private const int OutputTailChars = 3000;
    private const int OutputTailLines = 40;
    private const int TextChars = 4000;
    private const int FindingChars = 800;

    /// <summary>Atualiza o estado do grafo com o que o próximo agente precisa receber do nó que acabou de terminar.</summary>
    public static void Publish(Dictionary<string, string> state, GraphNode node, RoleDefinition? role, AgentResult? submitted, GraphNodeResult result)
    {
        if (node.Type == GraphNodeType.Agent && submitted is not null && role is not null)
        {
            state["agentNode"] = node.Id; state["agentRole"] = role.Id; state["agentVerdict"] = submitted.Verdict.ToString();
            if (submitted.Progress is { } progress)
            {
                state["stopReason"] = progress.StopReason;
                state["nextAction"] = progress.NextAction;
                state["discardedHypotheses"] = Json.Encode(progress.DiscardedHypotheses ?? []);
            }
            else { state.Remove("stopReason"); state.Remove("nextAction"); state.Remove("discardedHypotheses"); }
            Set(state, "memories", submitted.Memories is { Length: > 0 } memories ? Json.Encode(memories) : null);
            Set(state, "verifyAddenda", submitted.VerifyAddenda is { Length: > 0 } addenda ? Json.Encode(addenda) : null);
            Set(state, "split", submitted.Split is { } split ? Json.Encode(split) : null);
            if (submitted.Findings.Length > 0) { state["raisedFindings"] = Json.Encode(submitted.Findings); state["raisedBy"] = $"{node.Id} ({role.Id})"; }
            else if (!role.Capabilities.Contains(RoleCapability.Write)) { state.Remove("raisedFindings"); state.Remove("raisedBy"); }
        }
        if (node.Type == GraphNodeType.Gate)
        {
            var failed = (result.Commands ?? []).Where(c => c.ExitCode != 0 || c.TimedOut).ToArray();
            if (result.GateOk == true || failed.Length == 0) { state.Remove("gateFailures"); state.Remove("gateNode"); }
            else
            {
                state["gateNode"] = node.Id;
                state["gateFailures"] = Json.Encode(failed.Select(c => new GateFailure(c.Id, c.ExitCode, c.TimedOut, Tail(Redaction.Apply(c.Output)))).ToArray());
            }
            state["gatePassed"] = string.Join(", ", (result.Commands ?? []).Where(c => c.ExitCode == 0 && !c.TimedOut).Select(c => c.Id));
        }
    }

    /// <summary>Seção "ENTRADA DESTA ETAPA" para o agente que vai rodar em <paramref name="node"/>; vazia na primeira etapa.</summary>
    public static string Build(Manifest manifest, GraphNode node, RoleDefinition role, IReadOnlyDictionary<string, string> state, int visit, SpecDefinition? spec = null)
    {
        if (!state.TryGetValue("node", out var from)) return "";
        var gate = new StringBuilder();
        if (state.TryGetValue("gateFailures", out var failuresJson) && Decode<GateFailure[]>(failuresJson) is { Length: > 0 } failures)
        {
            gate.Append($"FALHAS DO GATE '{state.GetValueOrDefault("gateNode", "gate")}' (comandos com exit != 0; saída final redigida)\n");
            foreach (var f in failures)
                gate.Append($"- {f.Id}: exit {f.ExitCode}{(f.TimedOut ? " (timeout)" : "")}\n").Append(Indent(f.Tail)).Append('\n');
            if (state.GetValueOrDefault("gatePassed") is { Length: > 0 } passed) gate.Append("Comandos que passaram: ").Append(passed).Append('\n');
            gate.Append('\n');
        }
        var findings = Findings("ACHADOS ABERTOS DO ÚLTIMO AGENTE", state.GetValueOrDefault("findings"));
        var raised = state.GetValueOrDefault("raisedBy") is { } raisedBy && state.GetValueOrDefault("raisedFindings") != state.GetValueOrDefault("findings")
            ? Findings($"ACHADOS LEVANTADOS ANTES POR {raisedBy} (ainda não confirmados como resolvidos por um revisor)", state.GetValueOrDefault("raisedFindings"))
            : "";
        var previous = new StringBuilder();
        if (state.TryGetValue("agentNode", out var agentNode))
        {
            previous.Append($"ÚLTIMO AGENTE: {agentNode} ({state.GetValueOrDefault("agentRole")}), verdict {state.GetValueOrDefault("agentVerdict", state.GetValueOrDefault("verdict", "?"))}\n");
            if (state.GetValueOrDefault("summary") is { Length: > 0 } summary) previous.Append("Resumo: ").Append(Cut(summary)).Append('\n');
            if (Decode<string[]>(state.GetValueOrDefault("coveredCriteria")) is { } covered)
            {
                previous.Append("Critérios declarados cobertos: ").Append(covered.Length == 0 ? "nenhum" : string.Join(", ", covered));
                var missing = (spec?.Criteria ?? []).Select(c => c.Id).Except(covered, StringComparer.Ordinal).ToArray();
                previous.Append(missing.Length > 0 ? "; ainda não cobertos: " + string.Join(", ", missing) : "").Append('\n');
            }
            if (state.GetValueOrDefault("handoff") is { Length: > 0 } handoff) previous.Append("Handoff:\n").Append(Indent(Cut(handoff))).Append('\n');
            if (state.GetValueOrDefault("stopReason") is { Length: > 0 } stop) previous.Append("Motivo de parada: ").Append(Cut(stop)).Append('\n');
            if (state.GetValueOrDefault("nextAction") is { Length: > 0 } next) previous.Append("Próxima ação sugerida: ").Append(Cut(next)).Append('\n');
            if (Decode<string[]>(state.GetValueOrDefault("discardedHypotheses")) is { Length: > 0 } discarded)
                previous.Append("Hipóteses já descartadas (não repita):\n").Append(string.Join('\n', discarded.Select(d => "- " + Cut(d)))).Append('\n');
            if (Decode<MemoryProposal[]>(state.GetValueOrDefault("memories")) is { Length: > 0 } memories)
                previous.Append("Memórias propostas (decisões/fatos com fonte; não contradiga sem nova evidência):\n")
                    .Append(string.Join('\n', memories.Select(m => $"- {m.Kind}: {Cut(m.Statement, FindingChars)}" + (m.Sources.Length > 0 ? " [fontes: " + string.Join(", ", m.Sources.Select(s => s.Path)) + "]" : "") + (m.Condition is { Length: > 0 } c ? $" (condição: {Cut(c, FindingChars)})" : "") + (m.Action is { Length: > 0 } a ? $" (ação: {Cut(a, FindingChars)})" : "")))).Append('\n');
            if (Decode<VerifyAddendumRequest[]>(state.GetValueOrDefault("verifyAddenda")) is { Length: > 0 } addenda)
                previous.Append("Adendos de verificação registrados (passam a fazer parte do gate):\n")
                    .Append(string.Join('\n', addenda.Select(a => $"- {a.Name} ({a.Source}): {Cut(a.Reason, FindingChars)}"))).Append('\n');
            if (Decode<SplitProposal>(state.GetValueOrDefault("split")) is { } split)
                previous.Append($"Divisão proposta de {split.Parent}: {Cut(split.Rationale, FindingChars)}; subspecs: {string.Join(", ", split.Subspecs.Select(s => s.Id))}\n");
            previous.Append('\n');
        }
        var gateState = state.GetValueOrDefault("gateOk") is { } ok ? $", gateOk {ok}" : "";
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["node"] = node.Id, ["visit"] = visit.ToString(System.Globalization.CultureInfo.InvariantCulture), ["from"] = from + gateState,
            ["gate"] = gate.ToString(), ["findings"] = findings, ["raised"] = raised, ["previous"] = previous.ToString(),
            ["role"] = role.BaseRole ?? role.Id, ["roleId"] = role.Id,
        };
        // Papel customizado usa stepTask.<id> do manifesto ou o fallback; não herda a tarefa do baseRole (ela contradiria suas instruções).
        string?[] scope = [role.Id];
        values["task"] = PromptTemplates.Render(manifest, "stepTask", values, scope);
        return PromptTemplates.Render(manifest, "stepInput", values, scope).Trim() + "\n\n";
    }

    private sealed record GateFailure(string Id, int ExitCode, bool TimedOut, string Tail);

    private static void Set(Dictionary<string, string> state, string key, string? value) { if (value is null) state.Remove(key); else state[key] = value; }

    private static string Findings(string title, string? json)
    {
        if (Decode<Finding[]>(json) is not { Length: > 0 } items) return "";
        var sb = new StringBuilder(title).Append('\n');
        foreach (var f in items) sb.Append($"- [{f.Id}] critério {f.CriterionId}: {Cut(f.Description, FindingChars)}\n  evidência: {Cut(f.Evidence, FindingChars)}\n");
        return sb.Append('\n').ToString();
    }

    private static string Tail(string output)
    {
        var lines = output.Replace("\r\n", "\n").TrimEnd().Split('\n');
        var tail = string.Join('\n', lines.TakeLast(OutputTailLines));
        if (tail.Length > OutputTailChars) tail = "…" + tail[^OutputTailChars..];
        return lines.Length > OutputTailLines ? $"(… {lines.Length - OutputTailLines} linhas anteriores; verify_last mostra mais)\n" + tail : tail;
    }

    private static string Cut(string text, int max = TextChars) => text.Length <= max ? text : text[..max] + $"… [+{text.Length - max} chars]";
    private static string Indent(string text) => string.Join('\n', text.Split('\n').Select(l => "    " + l));
    private static T? Decode<T>(string? json) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return Json.Decode<T>(json); } catch (JsonException) { return null; } catch (InvalidDataException) { return null; }
    }
}
