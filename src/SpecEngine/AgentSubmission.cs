using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpecEngine;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AgentSubmission(
    [property: JsonRequired, JsonConverter(typeof(JsonStringEnumConverter<Verdict>))] Verdict Verdict,
    [property: JsonRequired] string Summary,
    [property: JsonRequired] string[] CoveredCriteria,
    [property: JsonRequired] Finding[] Findings,
    [property: JsonRequired] string Handoff,
    MemoryProposal[]? Memories = null,
    ProgressNote? Progress = null,
    VerifyAddendumRequest[]? VerifyAddenda = null,
    SplitProposal? Split = null)
{
    public AgentResult Validate(SpecDefinition spec, Role role, bool allowPartialPass = false)
    {
        var result = TypedResult(role);
        var errors = ResultErrors(spec, result, !(allowPartialPass && (role is Role.Architect or Role.Analyst))).ToList();
        if (Memories is { } proposals)
        {
            if (MemoryCatalog.BatchError(proposals.Length) is { } limit) errors.Add(limit);
            for (var i = 0; i < proposals.Length; i++)
            {
                var proposal = proposals[i];
                errors.AddRange(MemoryCatalog.ProposalErrors(proposal).Select(error => $"memories[{i}]: {error}"));
            }
        }
        if (errors.Count != 0) throw new InvalidDataException(string.Join("\n", errors.Distinct()));
        return result;
    }

    private AgentResult TypedResult(Role role)
    {
        if (Summary is null || Handoff is null || CoveredCriteria is null || Findings is null || Findings.Any(f => f is null)
            || Memories?.Any(p => p is null || p.Sources?.Any(s => s is null) == true) == true)
            throw new InvalidDataException("engine_submit contém campo obrigatório ou item de coleção nulo.");
        if (VerifyAddenda is { Length: > 0 } && role is not (Role.Reviewer or Role.Analyst)) throw new InvalidDataException("verifyAddenda só pode ser enviado por Reviewer ou Analyst.");
        if (Split is not null && role != Role.Analyst) throw new InvalidDataException("split só pode ser enviado por Analyst.");
        return new(Verdict, Summary, CoveredCriteria, Findings, Handoff, Memories, Progress, VerifyAddenda, Split);
    }

    internal static IEnumerable<string> ResultErrors(SpecDefinition spec, AgentResult result, bool requireCoverage)
    {
        if (string.IsNullOrWhiteSpace(result.Summary)) yield return "summary é obrigatório.";
        if (string.IsNullOrWhiteSpace(result.Handoff)) yield return "handoff é obrigatório.";
        if (result.Verdict == Verdict.Pass && result.Findings.Length > 0) yield return "verdict Pass não pode conter findings.";
        var valid = spec.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var group in result.CoveredCriteria.GroupBy(id => id, StringComparer.Ordinal))
        {
            if (!valid.Contains(group.Key)) yield return "Critério desconhecido em coveredCriteria: " + group.Key;
            if (group.Count() > 1) yield return "Critério duplicado em coveredCriteria: " + group.Key;
        }
        foreach (var f in result.Findings)
        {
            if (string.IsNullOrWhiteSpace(f.Id) || string.IsNullOrWhiteSpace(f.Description) || string.IsNullOrWhiteSpace(f.Evidence))
                yield return "Cada finding exige id, criterionId, description e evidence não vazios.";
            if (!valid.Contains(f.CriterionId)) yield return $"Finding {f.Id} referencia criterionId inexistente: {f.CriterionId}";
        }
        var missing = valid.Except(result.CoveredCriteria).ToArray();
        if (requireCoverage && result.Verdict == Verdict.Pass && missing.Length > 0) yield return "Pass exige cobertura de todos os critérios; faltam: " + string.Join(", ", missing);
    }

    public static AgentResult Parse(JsonElement value, SpecDefinition spec, Role role, bool allowPartialPass = false, bool graphValidatesResult = false)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("engine_submit exige um objeto result.");
        AgentSubmission submission;
        try { submission = JsonSerializer.Deserialize<AgentSubmission>(value, Json.Options) ?? throw new InvalidDataException("Resultado vazio."); }
        catch (JsonException ex) { throw new InvalidDataException("Resultado inválido: " + SafeJsonError(ex)); }
        return graphValidatesResult ? submission.TypedResult(role) : submission.Validate(spec, role, allowPartialPass);
    }

    private static string SafeJsonError(JsonException ex)
    {
        var message = Redaction.Apply(ex.Message);
        if (!string.IsNullOrWhiteSpace(message)) return message;
        return string.IsNullOrWhiteSpace(ex.Path)
            ? "estrutura ou tipo incompatível."
            : "campo " + Redaction.Apply(ex.Path) + " com estrutura ou tipo incompatível.";
    }
}
