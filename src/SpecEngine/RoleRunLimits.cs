using System.Globalization;
using System.Text.Json;

namespace SpecEngine;

public sealed record RoleRunUsage(string Role, int Used, int Limit);

/// <summary>
/// Limite persistente de execuções por papel e spec, válido para qualquer papel declarado em roleSets (embutido ou customizado).
/// Fontes, da menos para a mais específica: <c>execution.maxRoleRuns</c>, <c>specProfiles.*.maxRoleRuns</c> (para as specs do perfil)
/// e <c>--max-role-runs papel=N</c> (substitui as duas). O contador é derivado dos eventos <c>AgentInvoked</c> do journal,
/// portanto sobrevive a novas execuções e retomadas, e não é zerado ao aumentar o limite.
/// </summary>
public static class RoleRunLimits
{
    public const string Option = "--max-role-runs";
    public const string Rule = "maxRoleRuns exige o id de um papel de roleSets e limite >= 1.";

    /// <summary>
    /// Interpreta <c>papel=N[,papel=N]</c> (a opção pode se repetir); o papel é resolvido por <see cref="Override"/>.
    /// Valor vazio, item vazio (<c>"A=1,"</c>) e papel repetido são recusados: nenhum limite pedido pode ser descartado em silêncio.
    /// </summary>
    public static IReadOnlyDictionary<string, int> Parse(IEnumerable<string> values)
    {
        var parsed = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidDataException($"{Option} exige papel=N com N >= 1: valor vazio.");
            foreach (var item in value.Split(',', StringSplitOptions.TrimEntries))
            {
                var parts = item.Split('=', 2, StringSplitOptions.TrimEntries);
                if (parts.Length != 2 || parts[0].Length == 0 || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var limit) || limit < 1)
                    throw new InvalidDataException($"{Option} exige papel=N com N >= 1: '{item}'.");
                if (!parsed.TryAdd(parts[0], limit)) throw new InvalidDataException($"{Option} repete o papel: {parts[0]}.");
            }
        }
        return parsed;
    }

    /// <summary>
    /// Reúne os valores de todas as ocorrências de <c>--max-role-runs</c> em <paramref name="args"/> (vazio quando a opção não foi usada).
    /// A opção sem valor, com valor vazio ou na forma <c>--max-role-runs=...</c> é recusada em vez de ignorada,
    /// para que <c>run</c> não comece sem o teto pedido.
    /// </summary>
    public static IReadOnlyDictionary<string, int> FromArgs(IReadOnlyList<string> args)
    {
        var values = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith(Option + "=", StringComparison.Ordinal))
                throw new InvalidDataException($"{Option} recebe o valor como argumento separado: {Option} papel=N.");
            if (args[i] != Option) continue;
            if (++i == args.Count) throw new InvalidDataException($"{Option} exige papel=N com N >= 1: valor ausente.");
            values.Add(args[i]);
        }
        return Parse(values);
    }

    /// <summary>Aplica limites informados na execução: os papéis são resolvidos (sem diferenciar maiúsculas) e prevalecem sobre os perfis.</summary>
    public static Manifest Override(Manifest manifest, IReadOnlyDictionary<string, int> overrides)
    {
        if (overrides.Count == 0) return manifest;
        manifest = DefaultGraph.Apply(manifest);
        var ids = RoleIds(manifest);
        var limits = new Dictionary<string, int>(manifest.Execution?.MaxRoleRuns ?? [], StringComparer.Ordinal);
        var replaced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, limit) in overrides)
        {
            var id = ids.FirstOrDefault(x => x == name) ?? ids.FirstOrDefault(x => x.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"{Option}: papel inexistente em roleSets: {name}.");
            limits[id] = limit; replaced.Add(id);
        }
        return manifest with
        {
            Execution = (manifest.Execution ?? new()) with { MaxRoleRuns = limits },
            SpecProfiles = manifest.SpecProfiles?.ToDictionary(p => p.Key, p => p.Value.MaxRoleRuns is { } own
                ? p.Value with { MaxRoleRuns = own.Where(item => !replaced.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value) }
                : p.Value),
        };
    }

    /// <summary>Limites do perfil substituem os do manifesto para a mesma chave.</summary>
    public static Dictionary<string, int>? Merge(Dictionary<string, int>? baseLimits, Dictionary<string, int>? overrides)
    {
        if (overrides is not { Count: > 0 }) return baseLimits;
        var merged = new Dictionary<string, int>(baseLimits ?? [], StringComparer.Ordinal);
        foreach (var (role, limit) in overrides) merged[role] = limit;
        return merged;
    }

    public static void Validate(Manifest manifest)
    {
        var roles = RoleIds(manifest).ToHashSet(StringComparer.Ordinal);
        void Check(string path, Dictionary<string, int>? limits)
        {
            foreach (var (role, limit) in limits ?? [])
                if (!roles.Contains(role) || limit < 1) throw new InvalidDataException($"{path}.{role}: {Rule}");
        }
        Check("execution.maxRoleRuns", manifest.Execution?.MaxRoleRuns);
        foreach (var (name, profile) in manifest.SpecProfiles ?? []) Check($"specProfiles.{name}.maxRoleRuns", profile.MaxRoleRuns);
    }

    /// <summary>Limite efetivo do papel no manifesto já ajustado para a spec (<see cref="SpecProfilePolicy.For"/>).</summary>
    public static int? Limit(Manifest manifest, string roleId) =>
        manifest.Execution?.MaxRoleRuns is { } limits && limits.TryGetValue(roleId, out var limit) ? limit : null;

    /// <summary>Execuções já registradas por papel na spec, lidas do journal.</summary>
    public static Dictionary<string, int> Used(Store store, string specId) =>
        store.Journal()
            .Where(entry => entry.SpecId == specId && entry.Kind == "AgentInvoked" && entry.Data.ValueKind == JsonValueKind.Object)
            .Select(entry => entry.Data.TryGetProperty("role", out var role) && role.ValueKind == JsonValueKind.String ? role.GetString()! : "")
            .Where(role => role.Length > 0)
            .GroupBy(role => role, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    /// <summary>Uso x limite dos papéis limitados para a spec; vazio quando nenhum papel tem limite.</summary>
    public static RoleRunUsage[] Report(Manifest manifest, SpecDefinition spec, Store store)
    {
        if (SpecProfilePolicy.For(manifest, spec.Id).Execution?.MaxRoleRuns is not { Count: > 0 } limits) return [];
        var used = Used(store, spec.Id);
        return limits.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => new RoleRunUsage(item.Key, used.GetValueOrDefault(item.Key), item.Value)).ToArray();
    }

    private static string[] RoleIds(Manifest manifest) =>
        (ManifestComposition.Resolve(manifest).RoleSets ?? []).SelectMany(set => set.Roles).Select(role => role.Id).Distinct(StringComparer.Ordinal).ToArray();
}

/// <summary>Reserva execuções de papéis durante uma rodada do grafo, partindo do que o journal já registrou; segura para ramos paralelos.</summary>
public sealed class RoleRunCounter
{
    private readonly Manifest manifest;
    private readonly string specId;
    private readonly Dictionary<string, int> used;
    private readonly object sync = new();

    public RoleRunCounter(Manifest manifest, Store store, string specId)
    {
        this.manifest = manifest; this.specId = specId;
        used = manifest.Execution?.MaxRoleRuns is { Count: > 0 } ? RoleRunLimits.Used(store, specId) : [];
    }

    /// <summary>Conta uma execução do papel; falha antes de invocar o agente quando o limite persistente já foi atingido.</summary>
    public void Reserve(string roleId)
    {
        if (RoleRunLimits.Limit(manifest, roleId) is not { } limit) return;
        lock (sync)
        {
            var count = used.GetValueOrDefault(roleId);
            if (count >= limit)
                throw new InvalidOperationException($"Limite de execuções do papel '{roleId}' esgotado ({count}/{limit}) na spec '{specId}'. O contador persiste entre execuções; aumente com {RoleRunLimits.Option} {roleId}=N ou maxRoleRuns.");
            used[roleId] = count + 1;
        }
    }
}
