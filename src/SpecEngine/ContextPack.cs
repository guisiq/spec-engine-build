using System.Text;
using System.Text.Json;

namespace SpecEngine;

/// <summary>Contexto inicial do agente: prefixo estável (contratos + mapa raso) e passagem entre etapas montada pelo motor a partir do journal.</summary>
public sealed record ContextPack(string Stable, string Dynamic, string[] FullContracts, object Report)
{
    private const int MapChars = 4000;
    private const int OutlineLines = 8;

    public static ContextPack Build(Manifest manifest, SpecDefinition spec, Store store, string runId)
    {
        var settings = ContextSettings.For(manifest); var classifier = new FileClassifier(manifest, spec);
        var (stable, full, contracts) = Contracts(manifest, spec, store, classifier, Math.Clamp(settings.ContractChars, 0, 200000));
        var (dynamic, handoff) = Handoff(manifest, spec, store, runId, classifier, settings);
        return new(stable, dynamic, full, new { contracts, handoff, stableChars = stable.Length, handoffChars = dynamic.Length });
    }

    private static (string Text, string[] Full, object[] Report) Contracts(Manifest manifest, SpecDefinition spec, Store store, FileClassifier classifier, int budget)
    {
        var sb = new StringBuilder("CONTEXTO INICIAL (contratos ja carregados; nao releia com files_read)\n"); var full = new List<string>(); var report = new List<object>();
        foreach (var relative in classifier.Contracts)
        {
            string path; try { path = Paths.Inside(manifest.Workspace, relative); } catch (UnauthorizedAccessException) { continue; }
            if (!File.Exists(path)) continue;
            var text = new FileInfo(path).Length <= 2_000_000 ? File.ReadAllText(path) : null;
            if (text is not null && text.Length <= budget)
            {
                sb.Append("\n=== ").Append(relative).Append(" (completo, ").Append(text.Length).Append(" chars) ===\n").Append(text.TrimEnd()).Append('\n');
                budget -= text.Length; full.Add(relative); report.Add(new { path = relative, mode = "full", chars = text.Length });
            }
            else
            {
                var outline = FileOutline.For(store, path, Identity.FileHash(path));
                sb.Append("\n=== ").Append(relative).Append(" (esqueleto; ").Append(RepoMap.Size(new FileInfo(path).Length)).Append(", leia trechos com files_read) ===\n");
                foreach (var line in outline) sb.Append(line).Append('\n');
                report.Add(new { path = relative, mode = "outline", lines = outline.Length });
            }
        }
        var map = JsonDocument.Parse(RepoMap.List(manifest, spec, store, ".", 2, false, MapChars)).RootElement.GetProperty("tree").GetString();
        sb.Append("\n=== mapa do workspace (files_list para detalhar) ===\n").Append(map);
        if (manifest.ExternalRoots is { Length: > 0 } roots)
            sb.Append("\n=== raizes externas (files_list para detalhar) ===\n")
                .Append(string.Join('\n', roots.Select(r => "@" + r.Name + (r.Writable ? " (leitura e escrita por papeis autorizados)" : " (somente leitura)")))).Append('\n');
        return (sb.ToString(), full.ToArray(), report.ToArray());
    }

    private static (string Text, object[] Report) Handoff(Manifest manifest, SpecDefinition spec, Store store, string runId, FileClassifier classifier, ContextSettings settings)
    {
        var journal = store.Journal().Where(e => e.SpecId == spec.Id && e.Kind == "ToolIntent").ToArray();
        var previous = journal.Where(e => e.ExecutionId != runId).GroupBy(e => e.ExecutionId).OrderByDescending(g => g.Max(e => e.At)).Take(Math.Max(0, settings.HandoffRuns)).Select(g => g.Key);
        var executions = previous.Append(runId).ToHashSet(StringComparer.Ordinal);
        var touches = journal.Where(e => executions.Contains(e.ExecutionId)).Select(e => (Name: Text(e.Data, "name"), Path: Text(e.Data, "target"))).Where(t => t.Path is not null && t.Name is "files.read" or "files.write")
            .GroupBy(t => RepoPaths.Norm(t.Path!), RepoPaths.Comparer).Select(g => (Path: g.Key, Reads: g.Count(t => t.Name == "files.read"), Writes: g.Count(t => t.Name == "files.write"))).ToArray();
        var candidates = new List<(string Path, string Kind, int Reads, int Writes, FileRole Role)>();
        foreach (var touch in touches)
        {
            string full; try { full = Paths.Resolve(manifest, touch.Path); } catch (UnauthorizedAccessException) { continue; }
            if (!File.Exists(full)) continue;
            var role = classifier.Of(touch.Path);
            if (role == FileRole.Contract) continue;
            var kind = role == FileRole.Evidence ? "evidence" : touch.Writes > 0 ? "written" : touch.Reads >= 2 ? "reread" : null;
            if (kind is not null) candidates.Add((touch.Path, kind, touch.Reads, touch.Writes, role));
        }
        if (candidates.Count == 0) return ("", []);
        var numstat = NumStat(manifest.Workspace, candidates.Where(c => c.Writes > 0).Select(c => c.Path).ToArray());
        var hashes = ContentHashes.For(manifest.Workspace, ".");
        var sb = new StringBuilder("\nPASSAGEM ENTRE ETAPAS (gerada pelo motor a partir do journal; arquivos lidos uma vez e contratos omitidos)\n");
        var budget = Math.Max(0, settings.HandoffChars) - sb.Length; var report = new List<object>(); var omitted = 0;
        foreach (var c in candidates.OrderBy(c => c.Kind switch { "written" => 0, "reread" => 1, _ => 2 }).ThenByDescending(c => c.Writes).ThenByDescending(c => c.Reads).ThenBy(c => c.Path, StringComparer.Ordinal))
        {
            var full = Paths.Resolve(manifest, c.Path);
            var block = new StringBuilder("- ").Append(c.Path).Append(" [").Append(c.Kind).Append(", ").Append(RepoMap.Size(new FileInfo(full).Length));
            var external = manifest.ExternalRoots is { Length: > 0 } && c.Path.StartsWith('@');
            if (c.Writes > 0) block.Append(", escrito ").Append(c.Writes).Append("x").Append(numstat.TryGetValue(c.Path, out var diff) ? ", diff " + diff : external ? "" : ", sem diff no HEAD");
            if (c.Reads > 0) block.Append(", lido ").Append(c.Reads).Append('x');
            block.Append("]\n");
            var lines = c.Role == FileRole.Evidence ? Evidence(full) : FileOutline.For(store, full, external ? Identity.FileHash(full) : hashes.Of(c.Path)).Take(OutlineLines);
            foreach (var line in lines) block.Append("    ").Append(line).Append('\n');
            if (block.Length > budget) { omitted++; continue; }
            sb.Append(block); budget -= block.Length; report.Add(new { path = c.Path, kind = c.Kind, reads = c.Reads, writes = c.Writes });
        }
        if (omitted > 0) sb.Append("(+").Append(omitted).Append(" arquivos omitidos pelo orcamento handoffChars)\n");
        return (report.Count == 0 ? "" : sb.ToString(), report.ToArray());
    }

    private static Dictionary<string, string> NumStat(string workspace, string[] paths)
    {
        var result = new Dictionary<string, string>(RepoPaths.Comparer);
        if (paths.Length == 0 || Git.Run(workspace, null, ["diff", "--relative", "--numstat", "-z", "HEAD", "--", .. paths]) is not { } output) return result;
        foreach (var record in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = record.Split('\t'); if (parts.Length < 3) continue;
            result[RepoPaths.Norm(parts[2])] = parts[0] == "-" ? "binario" : "+" + parts[0] + "/-" + parts[1];
        }
        foreach (var untracked in (Git.Run(workspace, null, ["ls-files", "-z", "-o", "--exclude-standard", "--", .. paths]) ?? "").Split('\0', StringSplitOptions.RemoveEmptyEntries)) result.TryAdd(RepoPaths.Norm(untracked), "novo");
        return result;
    }

    private static IEnumerable<string> Evidence(string full)
    {
        if (new FileInfo(full).Length > 1_000_000) return ["(grande; leia trechos com files_read offset/limit)"];
        if (Path.GetExtension(full).Equals(".json", StringComparison.OrdinalIgnoreCase)) return FileOutline.Extract(full).Take(OutlineLines);
        var lines = File.ReadAllLines(full).Where(l => l.Trim().Length > 0).ToArray();
        if (Path.GetExtension(full).Equals(".csv", StringComparison.OrdinalIgnoreCase)) return lines.Length == 0 ? [] : [Short(lines[0]), $"({lines.Length - 1} linhas de dados)"];
        return lines.TakeLast(5).Select(l => Short(Redaction.Apply(l.Trim())));
        static string Short(string text) => text.Length <= 200 ? text : text[..199] + "…";
    }

    private static string? Text(JsonElement data, string name) => data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
