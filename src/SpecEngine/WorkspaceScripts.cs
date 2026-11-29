using System.Text.Json;

namespace SpecEngine;

/// <summary>
/// Ferramenta scripts.run: executa no host um script C# (file-based, `dotnet run`) ou Python com o workspace como diretório
/// de trabalho, para análises estatísticas (Analyst) e diagnósticos/scripts auxiliares (Implementer/Repairer).
/// Cada execução grava fonte, saída integral e recibo em .spec-engine/scripts/&lt;spec&gt;/&lt;execução&gt;/&lt;id&gt;/; arquivos
/// alterados no Git durante o script são devolvidos em changedFiles (papéis somente leitura devem gravar só em SCRIPT_OUT).
/// </summary>
public static class WorkspaceScripts
{
    public static readonly Role[] Roles = [Role.Analyst, Role.Implementer, Role.Repairer, Role.Reviewer];

    public static async Task<string> RunAsync(Manifest manifest, SpecDefinition spec, string executionId, Role role, JsonElement args, CancellationToken ct)
    {
        var language = args.TryGetProperty("language", out var l) ? l.GetString()! : "python";
        var purpose = args.GetProperty("purpose").GetString()!;
        var source = args.TryGetProperty("source", out var s) ? s.GetString() : null;
        var path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
        if ((source is null) == (path is null)) throw new InvalidDataException("Informe exatamente um de 'source' (código inline) ou 'path' (arquivo do workspace).");
        if (source is { Length: > 128000 }) throw new InvalidDataException("Script excede 128000 caracteres.");
        var extension = language == "csharp" ? ".cs" : ".py";
        var timeout = args.TryGetProperty("timeoutSeconds", out var t) ? t.GetInt32() : 120;
        var maxChars = args.TryGetProperty("maxChars", out var m) ? m.GetInt32() : 12000;
        var extra = args.TryGetProperty("args", out var a) ? a.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];

        var id = $"{DateTime.UtcNow:yyyyMMddTHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        var dir = Path.Combine(manifest.Workspace, ".spec-engine", "scripts", Paths.Id(spec.Id), Paths.Id(executionId), id);
        Directory.CreateDirectory(dir);
        string file;
        if (source is not null) { file = Path.Combine(dir, "script" + extension); await File.WriteAllTextAsync(file, source, ct); }
        else
        {
            file = Paths.Inside(manifest.Workspace, path!);
            if (!File.Exists(file)) throw new FileNotFoundException($"Script não encontrado: {path}. Use files_list para conferir o caminho.");
            if (!string.Equals(Path.GetExtension(file), extension, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"language '{language}' exige arquivo {extension}.");
        }
        string[] arguments = language == "csharp" ? ["run", file, "--", .. extra] : [file, .. extra];
        var command = new CommandSpec("scripts.run", language == "csharp" ? "dotnet" : "python", arguments, timeout);
        var environment = new Dictionary<string, string> { ["SCRIPT_OUT"] = dir, ["SPEC_ID"] = spec.Id, ["SPEC_WORKSPACE"] = manifest.Workspace, ["PYTHONIOENCODING"] = "utf-8", ["DOTNET_NOLOGO"] = "1" };
        var before = await GitStatus(manifest.Workspace, ct);
        var result = await Processes.RunAsync(command, manifest.Workspace, ct, environment);
        var after = await GitStatus(manifest.Workspace, ct);
        var changed = after.Except(before, StringComparer.Ordinal).Where(x => !x.Contains("/.spec-engine/", StringComparison.Ordinal) && !x.StartsWith(".spec-engine/", StringComparison.Ordinal)).Take(50).ToArray();
        var output = Redaction.Apply(result.Output);
        await File.WriteAllTextAsync(Path.Combine(dir, "output.log"), output, CancellationToken.None);
        var receipt = new { id, role, language, purpose, script = Rel(file), args = extra, result.ExitCode, result.TimedOut, result.ElapsedMs, changedFiles = changed, at = DateTimeOffset.UtcNow };
        await File.WriteAllTextAsync(Path.Combine(dir, "receipt.json"), Json.Encode(receipt), CancellationToken.None);
        var truncated = output.Length > maxChars;
        var shown = truncated ? output[..(maxChars / 3)] + $"\n[... {output.Length - maxChars} caracteres omitidos; saída integral em {Rel(Path.Combine(dir, "output.log"))} ...]\n" + output[^(maxChars - maxChars / 3)..] : output;
        string? warning = changed.Length == 0 ? null : role is Role.Implementer or Role.Repairer
            ? "O script alterou arquivos do workspace; confirme que as mudanças são intencionais e estão em raízes graváveis."
            : "Papel somente leitura: o script alterou arquivos do workspace. Grave saídas apenas em SCRIPT_OUT e relate esta violação.";
        return Json.Encode(new { exitCode = result.ExitCode, timedOut = result.TimedOut, elapsedMs = result.ElapsedMs, outputDir = Rel(dir), truncated, output = shown, changedFiles = changed, warning });

        string Rel(string full) => Path.GetRelativePath(manifest.Workspace, full).Replace('\\', '/');
    }

    private static async Task<string[]> GitStatus(string workspace, CancellationToken ct)
    {
        try
        {
            var status = await Processes.RunAsync(new("git-status", "git", ["status", "--porcelain", "--untracked-files=all"], 60), workspace, ct);
            return status.ExitCode != 0 ? [] : status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd('\r')).Where(x => x.Length > 3).Select(x => x[3..].Trim('"')).ToArray();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return []; }
    }
}
