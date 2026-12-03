using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpecEngine;

/// <summary>Validation and runtime resolution of <see cref="McpServerSettings"/>.</summary>
public static partial class McpPolicy
{
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,40}$")] private static partial Regex Name();
    [GeneratedRegex(@"\$\{env:([A-Za-z_][A-Za-z0-9_]*)\}")] private static partial Regex EnvRef();

    public static void Validate(Manifest m)
    {
        foreach (var (name, s) in m.McpServers ?? [])
        {
            if (!Name().IsMatch(name)) throw new InvalidDataException("mcpServers: nome inválido: " + name);
            if (s.Tools is not { Length: > 0 } || s.Tools.Any(t => string.IsNullOrWhiteSpace(t) || t.Contains('*')))
                throw new InvalidDataException($"mcpServers.{name}: tools exige lista explícita, sem curingas.");
            var ok = s.Type switch
            {
                "stdio" => !string.IsNullOrWhiteSpace(s.Command) && s.Url is null,
                "http" => s.Command is null && Uri.TryCreate(s.Url, UriKind.Absolute, out var u) && u.Scheme == "https",
                _ => false,
            };
            if (!ok || s.TimeoutMs is < 1000 or > 600_000) throw new InvalidDataException($"mcpServers.{name}: type stdio (command) ou http (url https), timeoutMs 1000..600000.");
        }
        GraphValidator.Validate(m);
    }

    public static string? Expand(string value, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var missing = false;
        var result = EnvRef().Replace(value, m =>
        {
            if (env(m.Groups[1].Value) is { Length: > 0 } v) return v;
            missing = true; return "";
        });
        return missing ? null : result;
    }

    public static Dictionary<string, string>? ExpandAll(Dictionary<string, string>? values, Func<string, string?>? env = null) =>
        values?.Select(kv => (kv.Key, Value: Expand(kv.Value, env))).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!);
}

public static partial class LoopPlanner
{
    public const string StateFile = "loop.json";
    [GeneratedRegex(@"^[a-z0-9]+(-[a-z0-9]+)*$")] private static partial Regex Slug();
    private static readonly JsonSerializerOptions Compact = new(Json.Options) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
    public static void Validate(Manifest m)
    {
        if (m.Loop is not { } l) return;
        if (!m.Specs.Any(s => s.Scope == l.Scope)) throw new InvalidDataException("loop.scope sem specs no manifesto.");
        Paths.Id(l.IdPrefix + "01a-x");
        foreach (var file in l.CommonInputs.Append(l.AnalysisTemplate)) if (!File.Exists(Paths.Inside(m.Workspace, file))) throw new FileNotFoundException(file);
        _ = Paths.Inside(m.Workspace, l.ProposalFile); _ = Paths.Inside(m.Workspace, l.SpecRoot);
        if (l.VerifyIds.Length == 0 || l.VerifyIds.Any(id => !m.Verification.Any(v => v.Id == id && v.Required))) throw new InvalidDataException("loop.verifyIds exige gates obrigatórios.");
        if (l.AnalysisAcceptance.Length == 0 || l.MaxIterations is < 1 or > 99) throw new InvalidDataException("loop: analysisAcceptance obrigatório e maxIterations 1..99.");
    }
    public static LoopState State(Store store) => File.Exists(Path.Combine(store.Root, StateFile))
        ? Json.Decode<LoopState>(File.ReadAllText(Path.Combine(store.Root, StateFile)))
        : new(0, null, null, [], "Nenhuma iteração aplicada.", DateTimeOffset.MinValue);
    private static void Save(Store store, LoopState state) => Store.Atomic(Path.Combine(store.Root, StateFile), Json.Encode(state));
    public static string[] Check(LoopSettings l, LoopProposal p, int expectedIteration)
    {
        var errors = new List<string>();
        if (p.Iteration != expectedIteration) errors.Add($"iteration deve ser {expectedIteration}.");
        if (string.IsNullOrWhiteSpace(p.Rationale)) errors.Add("rationale obrigatório.");
        if (p.Evidence is not { Length: > 0 } || p.Evidence.Any(string.IsNullOrWhiteSpace)) errors.Add("evidence obrigatória (referências a runs/registro/análise).");
        if (p.Decision == LoopDecision.Stop) return errors.ToArray();
        if (p.Specs is not { Length: >= 1 and <= 4 }) { errors.Add("Proponha de 1 a 4 specs."); return errors.ToArray(); }
        if (p.Specs.Any(s => s is null)) { errors.Add("specs não pode conter itens nulos."); return errors.ToArray(); }
        if (p.Specs.Select(s => s.Slug).Distinct().Count() != p.Specs.Length) errors.Add("slugs duplicados.");
        foreach (var s in p.Specs)
        {
            if (!Slug().IsMatch(s.Slug ?? "") || s.Slug!.Length > 40) errors.Add($"{s.Slug}: slug kebab-case até 40 caracteres.");
            if (string.IsNullOrWhiteSpace(s.Title) || string.IsNullOrWhiteSpace(s.Goal)) errors.Add($"{s.Slug}: title e goal obrigatórios.");
            if (s.Scope is not { Length: > 0 }) errors.Add($"{s.Slug}: scope obrigatório.");
            if (s.Tasks is not { Length: >= 1 and <= 12 }) errors.Add($"{s.Slug}: 1 a 12 tasks.");
            if (s.Acceptance is not { Length: >= 1 and <= 8 }) errors.Add($"{s.Slug}: 1 a 8 critérios de aceite.");
            if (new[] { s.Scope, s.OutOfScope, s.Tasks, s.Acceptance }.SelectMany(x => x ?? []).Any(string.IsNullOrWhiteSpace)) errors.Add($"{s.Slug}: entradas vazias.");
        }
        return errors.ToArray();
    }
    internal static LoopProposal ParseAndValidateProposal(string content, Manifest manifest, int expectedIteration)
    {
        var loop = manifest.Loop ?? throw new InvalidOperationException("Manifesto sem seção loop.");
        LoopProposal proposal;
        try { proposal = Json.Decode<LoopProposal>(content); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException)
        { throw new InvalidDataException("Proposta do loop inválida: JSON fora do esquema esperado. " + ex.Message, ex); }
        var errors = Check(loop, proposal, expectedIteration)
            .Concat((proposal.Specs ?? []).Where(s => s is not null).Select(s => s.Profile).Append(proposal.AnalysisProfile).OfType<string>()
                .Where(name => manifest.SpecProfiles?.ContainsKey(name) != true).Distinct().Select(name => $"perfil desconhecido em specProfiles: {name}.")).ToArray();
        if (errors.Length > 0) throw new InvalidDataException("Proposta do loop inválida: " + string.Join("; ", errors));
        return proposal;
    }
    internal static string[] SubmissionErrors(LoopContext context)
    {
        var loop = context.Manifest.Loop;
        if (loop is null) return [];
        var journal = context.Store.Journal().Where(e => e.ExecutionId == context.RunId && e.SpecId == context.Spec.Id).ToArray();
        var completedWrites = journal.Where(e => e.Kind == "ToolCompleted" && e.Data.ValueKind == System.Text.Json.JsonValueKind.Object &&
            e.Data.TryGetProperty("name", out var name) && name.GetString() == "files.write" &&
            e.Data.TryGetProperty("callId", out var callId) && callId.ValueKind == System.Text.Json.JsonValueKind.String)
            .Select(e => e.Data.GetProperty("callId").GetString()).ToHashSet(StringComparer.Ordinal);
        var proposalPath = RepoPaths.Norm(loop.ProposalFile);
        var wroteProposal = journal.Any(e => e.Kind == "ToolIntent" && e.Data.ValueKind == System.Text.Json.JsonValueKind.Object &&
            e.Data.TryGetProperty("name", out var name) && name.GetString() == "files.write" &&
            e.Data.TryGetProperty("target", out var target) && target.ValueKind == System.Text.Json.JsonValueKind.String &&
            RepoPaths.Comparer.Equals(RepoPaths.Norm(target.GetString()!), proposalPath) &&
            e.Data.TryGetProperty("callId", out var callId) && callId.ValueKind == System.Text.Json.JsonValueKind.String &&
            completedWrites.Contains(callId.GetString()));
        if (!wroteProposal) return [];
        var path = Paths.Inside(context.Workspace, loop.ProposalFile);
        if (!File.Exists(path)) return [$"Arquivo de proposta do loop ausente após a escrita: {loop.ProposalFile}."];
        try { ParseAndValidateProposal(File.ReadAllText(path), context.Manifest, State(context.Store).Iteration + 1); }
        catch (InvalidDataException ex) { return [ex.Message]; }
        return [];
    }
    public enum Outcome { Applied, Stopped, AwaitingApproval, NoNewProposal, LimitReached }
    public sealed record Step(Outcome Outcome, string Message, string[] SpecIds, LoopProposal? Proposal = null);
    public static Step Advance(string manifestPath, bool approve = false)
    {
        var m = Engine.Load(manifestPath); Engine.Validate(m);
        var l = m.Loop ?? throw new InvalidOperationException("Manifesto sem seção loop.");
        var store = new Store(m.Workspace); using var writer = store.Lock();
        var state = State(store); var path = Paths.Inside(m.Workspace, l.ProposalFile);
        if (!File.Exists(path)) return new(Outcome.NoNewProposal, "Arquivo de proposta ausente: " + l.ProposalFile, []);
        var hash = Identity.FileHash(path);
        if (hash == state.AppliedProposalHash) return new(Outcome.NoNewProposal, "A proposta atual já foi aplicada; a última análise não gerou nova proposta.", []);
        if (approve && state.PendingProposalHash != hash) throw new InvalidOperationException("Nenhuma proposta pendente idêntica ao arquivo atual para aprovar.");
        var proposal = ParseAndValidateProposal(File.ReadAllText(path), m, state.Iteration + 1);
        if (proposal.Decision == LoopDecision.Stop)
        { Save(store, state with { AppliedProposalHash = hash, PendingProposalHash = null, Message = "Parada decidida: " + proposal.Rationale, At = DateTimeOffset.UtcNow }); return new(Outcome.Stopped, proposal.Rationale, [], proposal); }
        if (state.Iteration >= l.MaxIterations) return new(Outcome.LimitReached, $"Limite de {l.MaxIterations} iterações atingido.", [], proposal);
        if (!approve && (l.ApprovalRequiredFor ?? [LoopDecision.ScaleUp]).Contains(proposal.Decision))
        { Save(store, state with { PendingProposalHash = hash, Message = $"Decisão {proposal.Decision} aguarda aprovação humana.", At = DateTimeOffset.UtcNow }); return new(Outcome.AwaitingApproval, $"Decisão {proposal.Decision} exige aprovação: revise {l.ProposalFile} e execute loop-approve.", [], proposal); }
        var ids = Apply(manifestPath, m, l, proposal);
        Save(store, new(proposal.Iteration, hash, null, ids, $"Iteração {proposal.Iteration} aplicada ({proposal.Decision}).", DateTimeOffset.UtcNow));
        store.Event(Guid.NewGuid().ToString("N"), "LoopIterationApplied", new { proposal.Iteration, proposal.Decision, ids, hash }, ids[0]);
        return new(Outcome.Applied, $"Iteração {proposal.Iteration} ({proposal.Decision}): " + string.Join(", ", ids), ids, proposal);
    }
    private static string[] Apply(string manifestPath, Manifest m, LoopSettings l, LoopProposal p)
    {
        var raw = ManifestSources.Read(manifestPath); var created = new List<SpecDefinition>();
        var previous = m.Specs[^1].Id; var iteration = p.Iteration.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
        var docs = new List<string>(); var profiled = new List<(string Profile, string SpecId)>();
        SpecDefinition Add(string id, string document, string[] acceptance, string[] extraInputs, string? profile)
        {
            if (m.Specs.Any(s => s.Id == id)) throw new InvalidOperationException("Spec já existe: " + id);
            var relative = l.SpecRoot.Replace('\\', '/').TrimEnd('/') + "/" + id + "/spec.md"; var full = Paths.Inside(m.Workspace, relative);
            if (File.Exists(full)) throw new InvalidOperationException("Documento de spec já existe: " + relative); Store.Atomic(full, document);
            var spec = new SpecDefinition(id, l.Scope, [previous], l.CommonInputs.Concat(extraInputs).Append(relative).Distinct().ToArray(), acceptance.Select((a, i) => new Criterion($"A{i + 1}", a, l.VerifyIds)).ToArray());
            created.Add(spec); previous = id; docs.Add(relative); if (profile is not null) profiled.Add((profile, id)); return spec;
        }
        for (var i = 0; i < p.Specs.Length; i++) { var s = p.Specs[i]; Add(Paths.Id($"{l.IdPrefix}{iteration}{(char)('a' + i)}-{s.Slug}"), Document(p, s), s.Acceptance, [], s.Profile); }
        var analysisId = Paths.Id($"{l.IdPrefix}{iteration}z-analise");
        var template = File.ReadAllText(Paths.Inside(m.Workspace, l.AnalysisTemplate)).Replace("{{ITERATION}}", p.Iteration.ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("{{NEXT_ITERATION}}", (p.Iteration + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)).Replace("{{SPEC_ID}}", analysisId).Replace("{{ITERATION_SPECS}}", string.Join('\n', created.Select(c => "- " + c.Id))).Replace("{{PROPOSAL_FILE}}", l.ProposalFile);
        Add(analysisId, template, l.AnalysisAcceptance, docs.ToArray(), p.AnalysisProfile);
        var profiles = raw.SpecProfiles?.ToDictionary(kv => kv.Key, kv => kv.Value with { Specs = kv.Value.Specs.Concat(profiled.Where(x => x.Profile == kv.Key).Select(x => x.SpecId)).ToArray() });
        var updated = raw with { Specs = raw.Specs.Concat(created).ToArray(), SpecProfiles = profiles };
        Engine.Validate(updated with { Workspace = m.Workspace }); ManifestSources.Save(manifestPath, raw, updated, Compact);
        return created.Select(c => c.Id).ToArray();
    }
    private static string Document(LoopProposal p, LoopSpecProposal s)
    {
        static string List(IEnumerable<string>? items) => string.Join('\n', (items ?? []).Select(i => "- " + i));
        return $"""
            # Iteração {p.Iteration}: {s.Title}

            **Decisão que originou esta spec:** {p.Decision}

            ## Goal

            {s.Goal}

            ## Scope

            {List(s.Scope)}

            ## Out of scope

            {List(s.OutOfScope)}

            ## Tasks

            {List(s.Tasks)}

            ## Acceptance

            {List(s.Acceptance)}

            ## Rationale

            {p.Rationale}

            Evidências: {string.Join("; ", p.Evidence)}

            ## Carry-forward

            {List(p.CarryForward)}

            """;
    }
}
