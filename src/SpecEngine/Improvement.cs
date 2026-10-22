namespace SpecEngine;

public enum ImprovementTarget { Prompt, Retrieval, Tools, RoleTrigger, LocalModel }
/// <summary>Versioned offline proposal. ChangedKeys names what the candidate alters; protected areas are rejected outright.</summary>
public sealed record ImprovementProposal(string Id, string Version, ImprovementTarget Target, string Description, string[] ChangedKeys);
public sealed record PromotionPolicy(double MinSelectiveAccuracyGain = 0, double MaxCoverageDrop = 0.02, double MaxMacroF1Drop = 0, int MaxNewRegressions = 0);
public sealed record ImprovementReport(string ProposalId, string Version, bool Promote, string[] Reasons, EvaluationSummary BaselineTest,
    EvaluationSummary CandidateTest, int Regressions, int Fixes, string BaselineHash, string CandidateHash, string PolicyHash);

/// <summary>
/// Compares baseline and candidate on the frozen test split only. Development rows exist for tuning and are used here
/// exclusively for leakage checks. Never changes authority, thresholds, seeds or contracts.
/// </summary>
public static class ImprovementEvaluator
{
    private static readonly string[] Protected = ["authority", "constitution", "threshold", "seed", "contract", "gate", "rng", "checkpoint", "done", "spec-status", "layout"];

    public static ImprovementReport Compare(ImprovementProposal proposal, PromotionPolicy policy, EvaluationRow[] baseline, EvaluationRow[] candidate)
    {
        Paths.Id(proposal.Id);
        var reasons = new List<string>();
        foreach (var key in proposal.ChangedKeys.Where(k => Protected.Any(p => k.Contains(p, StringComparison.OrdinalIgnoreCase))))
            reasons.Add("Chave protegida não pode ser alterada por autoaprimoramento: " + key);
        if (proposal.ChangedKeys.Length == 0) reasons.Add("Proposta sem chaves alteradas declaradas.");
        reasons.AddRange(SplitValidator.Check(baseline).Select(p => "baseline: " + p));
        reasons.AddRange(SplitValidator.Check(candidate).Select(p => "candidato: " + p));
        var bt = baseline.Where(r => r.Split == "test").ToArray(); var ct = candidate.Where(r => r.Split == "test").ToArray();
        if (bt.Length == 0) reasons.Add("Conjunto de teste vazio.");
        if (!bt.Select(r => r.Id).Order(StringComparer.Ordinal).SequenceEqual(ct.Select(r => r.Id).Order(StringComparer.Ordinal)))
            reasons.Add("Baseline e candidato devem avaliar exatamente os mesmos casos de teste.");
        var b = OfflineEvaluation.Summarize(bt); var c = OfflineEvaluation.Summarize(ct);
        var bById = bt.ToDictionary(r => r.Id); int regressions = 0, fixes = 0;
        foreach (var r in ct)
        {
            if (!bById.TryGetValue(r.Id, out var o)) continue;
            bool was = !o.Actual.Abstained && o.Actual.SelectedOption == o.Expected, now = !r.Actual.Abstained && r.Actual.SelectedOption == r.Expected;
            // A wrong answer where the baseline abstained is also a regression: abstention is safer than an error.
            if ((was && !now) || (o.Actual.Abstained && !r.Actual.Abstained && !now)) regressions++;
            if (!was && now) fixes++;
        }
        if (c.SelectiveAccuracy < b.SelectiveAccuracy + policy.MinSelectiveAccuracyGain) reasons.Add($"Acurácia seletiva {c.SelectiveAccuracy:F4} < baseline {b.SelectiveAccuracy:F4} + ganho mínimo.");
        if (b.Coverage - c.Coverage > policy.MaxCoverageDrop) reasons.Add($"Queda de cobertura {b.Coverage - c.Coverage:F4} acima do limite.");
        if (b.MacroF1 - c.MacroF1 > policy.MaxMacroF1Drop) reasons.Add($"Queda de macro-F1 {b.MacroF1 - c.MacroF1:F4} acima do limite.");
        if (regressions > policy.MaxNewRegressions) reasons.Add($"{regressions} regressões por caso acima do limite {policy.MaxNewRegressions}.");
        return new(proposal.Id, proposal.Version, reasons.Count == 0, reasons.ToArray(), b, c, regressions, fixes,
            Identity.Text(Json.Encode(baseline)), Identity.Text(Json.Encode(candidate)), Identity.Text(Json.Encode(policy)));
    }
}
