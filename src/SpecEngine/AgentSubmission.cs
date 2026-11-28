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
        if (string.IsNullOrWhiteSpace(Summary)) throw new InvalidDataException("summary é obrigatório.");
        if (string.IsNullOrWhiteSpace(Handoff)) throw new InvalidDataException("handoff é obrigatório.");
        if (CoveredCriteria is null || Findings is null) throw new InvalidDataException("coveredCriteria e findings são obrigatórios.");
        var criteria = spec.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var unknown = CoveredCriteria.Where(id => !criteria.Contains(id)).Distinct(StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0) throw new InvalidDataException("Critério desconhecido em coveredCriteria: " + string.Join(", ", unknown));
        if (CoveredCriteria.Distinct(StringComparer.Ordinal).Count() != CoveredCriteria.Length)
            throw new InvalidDataException("coveredCriteria não pode conter duplicatas.");
        foreach (var finding in Findings)
        {
            if (string.IsNullOrWhiteSpace(finding.Id) || string.IsNullOrWhiteSpace(finding.Description) || string.IsNullOrWhiteSpace(finding.Evidence))
                throw new InvalidDataException("Cada finding exige id, criterionId, description e evidence não vazios.");
            if (!criteria.Contains(finding.CriterionId))
                throw new InvalidDataException("Critério desconhecido em finding: " + finding.CriterionId);
        }
        if (Verdict == Verdict.Pass && Findings.Length > 0) throw new InvalidDataException("verdict Pass não pode conter findings.");
        if (Verdict == Verdict.Pass && !(allowPartialPass && (role is Role.Architect or Role.Analyst)) && !spec.Criteria.All(c => CoveredCriteria.Contains(c.Id, StringComparer.Ordinal)))
            throw new InvalidDataException("verdict Pass exige cobertura de todos os critérios da spec.");
        if (VerifyAddenda is { Length: > 0 } && role is not (Role.Reviewer or Role.Analyst))
            throw new InvalidDataException("verifyAddenda só pode ser enviado por Reviewer ou Analyst.");
        if (Split is not null && role != Role.Analyst) throw new InvalidDataException("split só pode ser enviado por Analyst.");
        if (Memories?.Any(m => string.IsNullOrWhiteSpace(m.Statement) || m.Sources is null || m.Sources.Length == 0 ||
                m.Kind == MemoryKind.Lesson && (string.IsNullOrWhiteSpace(m.Condition) || string.IsNullOrWhiteSpace(m.Action))) == true)
            throw new InvalidDataException("Memórias exigem statement e sources; lições exigem condition e action.");
        return new(Verdict, Summary, CoveredCriteria, Findings, Handoff, Memories, Progress, VerifyAddenda, Split);
    }

    public static AgentResult Parse(JsonElement value, SpecDefinition spec, Role role, bool allowPartialPass = false)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("engine_submit exige um objeto result.");
        AgentSubmission submission;
        try { submission = JsonSerializer.Deserialize<AgentSubmission>(value, Json.Options) ?? throw new InvalidDataException("Resultado vazio."); }
        catch (JsonException ex) { throw new InvalidDataException("Resultado inválido: " + SafeJsonError(ex)); }
        return submission.Validate(spec, role, allowPartialPass);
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
