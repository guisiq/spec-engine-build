namespace SpecEngine.Cli;

/// <summary>
/// Reserva parte dos créditos da sessão para o engine_submit. Perto do limite o runtime do Copilot
/// faz a última chamada sem ferramentas, e o agente perde a chance de enviar o resultado.
/// </summary>
public sealed class SubmitGuard(decimal? limit, decimal reserveRatio)
{
    /// <summary>Menor limite aceito pelo runtime do Copilot ("Minimum session limit is 30 AI credits").</summary>
    public const decimal MinimumSessionCredits = 30m;
    private readonly Lock gate = new();
    private readonly decimal? budget = limit;
    private readonly decimal ratio = reserveRatio;
    private decimal spent, largestCall;
    private decimal? sessionLimit = limit is { } value ? Math.Max(value, MinimumSessionCredits) : null;
    private bool reserved;

    public decimal Spent { get { lock (gate) return spent; } }
    public decimal? Limit => budget;
    public double? SessionLimit { get { lock (gate) return sessionLimit is { } value ? (double)value : null; } }

    /// <summary>Soma o custo de uma chamada; devolve true uma única vez, quando o restante deixa de cobrir a reserva.</summary>
    public bool Record(double? nanoAiu)
    {
        if (nanoAiu is not { } nano || !double.IsFinite(nano) || nano < 0) return false;
        lock (gate)
        {
            var credits = (decimal)nano / 1_000_000_000m;
            spent += credits;
            largestCall = Math.Max(largestCall, credits);
            if (reserved || budget is not { } value || ratio <= 0m || value - spent > Reserve(value)) return false;
            return reserved = true;
        }
    }

    /// <summary>Novo limite da sessão para a recuperação, ou null quando o limite atual já cobre a reserva.</summary>
    public double? RecoveryLimit(int attempt)
    {
        lock (gate)
        {
            if (budget is not { } value || sessionLimit is not { } current) return null;
            var needed = spent + Math.Max(Reserve(value), 1m) * Math.Max(attempt, 1);
            if (needed <= current) return null;
            sessionLimit = needed;
            return (double)needed;
        }
    }

    private decimal Reserve(decimal value) => Math.Max(value * ratio, 2 * largestCall);
}
