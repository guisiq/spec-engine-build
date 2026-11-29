using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpecEngine;

/// <summary>
/// Ferramenta diagnostics.run: build, checagem de sintaxe e análise de dependências com comandos fixos escolhidos pela engine
/// a partir do alvo (.slnx/.sln/.csproj/.cs → dotnet; .py/pasta Python → python; .json → parser interno; .ps1 → parser do PowerShell).
/// Saída integral e recibo ficam em .spec-engine/diagnostics/&lt;spec&gt;/&lt;execução&gt;/&lt;id&gt;/. Não roda o gate nem testes.
/// </summary>
public static partial class WorkspaceDiagnostics
{
    public static readonly Role[] Roles = [Role.Implementer, Role.Repairer, Role.Reviewer, Role.Analyst];
    public static readonly string[] Kinds = ["build", "syntax", "deps"];

    public static async Task<string> RunAsync(Manifest manifest, SpecDefinition spec, string executionId, Role role, JsonElement args, CancellationToken ct)
    {
        var kind = args.GetProperty("kind").GetString()!;
        if (!Kinds.Contains(kind)) throw new InvalidDataException($"kind inválido '{kind}'. Use: {string.Join(", ", Kinds)}.");
        var relative = args.TryGetProperty("path", out var p) && !string.IsNullOrWhiteSpace(p.GetString()) ? p.GetString()! : ".";
        if (relative.Split('/', '\\').Any(s => (s.StartsWith('.') && s is not "." and not "..") || s is "bin" or "obj")) throw new UnauthorizedAccessException("Alvo oculto/gerado não disponível.");
        var full = Paths.Inside(manifest.Workspace, relative);
        if (!File.Exists(full) && !Directory.Exists(full)) throw new FileNotFoundException($"Alvo não encontrado: {relative}. Use files_list para conferir o caminho.");
        var timeout = args.TryGetProperty("timeoutSeconds", out var t) ? t.GetInt32() : 300;
        var maxChars = args.TryGetProperty("maxChars", out var m) ? m.GetInt32() : 12000;

        var id = $"{DateTime.UtcNow:yyyyMMddTHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        var dir = Path.Combine(manifest.Workspace, ".spec-engine", "diagnostics", Paths.Id(spec.Id), Paths.Id(executionId), id);
        Directory.CreateDirectory(dir);
        var (stack, command, result) = await Execute(manifest.Workspace, kind, full, timeout, ct);
        var output = Redaction.Apply(result.Output);
        await File.WriteAllTextAsync(Path.Combine(dir, "output.log"), output, CancellationToken.None);
        var errors = output.Replace("\r\n", "\n").Split('\n').Where(l => ErrorLine().IsMatch(l)).Select(l => l.Trim()).Distinct().Take(60).ToArray();
        var receipt = new { id, role, kind, stack, target = Rel(full), command, result.ExitCode, result.TimedOut, result.ElapsedMs, errorCount = errors.Length, at = DateTimeOffset.UtcNow };
        await File.WriteAllTextAsync(Path.Combine(dir, "receipt.json"), Json.Encode(receipt), CancellationToken.None);
        var truncated = output.Length > maxChars;
        var shown = truncated ? output[..(maxChars / 3)] + $"\n[... {output.Length - maxChars} caracteres omitidos; saída integral em {Rel(Path.Combine(dir, "output.log"))} ...]\n" + output[^(maxChars - maxChars / 3)..] : output;
        return Json.Encode(new { kind, stack, target = Rel(full), command, ok = result.ExitCode == 0 && !result.TimedOut, exitCode = result.ExitCode, timedOut = result.TimedOut, elapsedMs = result.ElapsedMs, errors, outputDir = Rel(dir), truncated, output = shown });

        string Rel(string path) => Path.GetRelativePath(manifest.Workspace, path).Replace('\\', '/');
    }

    private static async Task<(string Stack, string Command, CommandResult Result)> Execute(string workspace, string kind, string full, int timeout, CancellationToken ct)
    {
        var extension = File.Exists(full) ? Path.GetExtension(full).ToLowerInvariant() : "";
        if (extension == ".json")
        {
            if (kind != "syntax") throw new InvalidDataException("Arquivos .json aceitam apenas kind syntax.");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try { using var _ = JsonDocument.Parse(await File.ReadAllTextAsync(full, ct), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = false }); return ("json", "json-parse", new("diagnostics.run", 0, false, "JSON válido.", watch.ElapsedMilliseconds)); }
            catch (JsonException ex) { return ("json", "json-parse", new("diagnostics.run", 1, false, $"error JSON: {ex.Message}", watch.ElapsedMilliseconds)); }
        }
        if (extension is ".ps1" or ".psm1" or ".psd1")
        {
            if (kind != "syntax") throw new InvalidDataException("Scripts PowerShell aceitam apenas kind syntax.");
            var script = "$e=$null;[void][System.Management.Automation.Language.Parser]::ParseFile($args[0],[ref]$null,[ref]$e);foreach($x in $e){\"error $($x.Extent.StartLineNumber):$($x.Extent.StartColumnNumber) $($x.Message)\"};if($e.Count){exit 1};'Sintaxe PowerShell válida.'";
            var shell = OperatingSystem.IsWindows() ? "powershell" : "pwsh";
            return ("powershell", $"{shell} parser {Path.GetFileName(full)}", await Run(new(kind, shell, ["-NoProfile", "-NonInteractive", "-Command", script, full], timeout)));
        }
        var dotnet = DotnetTarget(workspace, full, extension);
        if (dotnet is not null)
        {
            if (kind == "deps" && dotnet.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("deps exige .csproj/.sln/.slnx (arquivo .cs avulso não tem grafo de pacotes).");
            if (kind == "deps")
            {
                string[] list = ["list", dotnet, "package", "--include-transitive"];
                return ("dotnet", $"dotnet list {Path.GetRelativePath(workspace, dotnet).Replace('\\', '/')} package --include-transitive", await Run(new(kind, "dotnet", list, timeout)));
            }
            // Saída isolada (projeto/.cs): não disputa binários em uso pelo gate ou pelo app em execução.
            var isolated = dotnet.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || dotnet.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? null : Path.Combine(Path.GetTempPath(), "spec-engine-diagnostics", Guid.NewGuid().ToString("N"));
            string[] build = ["build", dotnet, "-nologo", "-v:q", "-clp:NoSummary;ErrorsOnly", .. isolated is null ? Array.Empty<string>() : ["-o", isolated]];
            try { return ("dotnet", $"dotnet build {Path.GetRelativePath(workspace, dotnet).Replace('\\', '/')} -v:q -clp:ErrorsOnly{(isolated is null ? "" : " -o <temp>")}", await Run(new(kind, "dotnet", build, timeout))); }
            finally { if (isolated is not null) try { Directory.Delete(isolated, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
        if (extension == ".py" || Directory.Exists(full))
        {
            if (Directory.Exists(full) && !Directory.EnumerateFiles(full, "*.py", SearchOption.AllDirectories).Any(f => !f.Contains($"{Path.DirectorySeparatorChar}.", StringComparison.Ordinal)))
                throw new InvalidDataException("Nenhum projeto .NET (.slnx/.sln/.csproj) nem arquivo .py encontrado no alvo; informe path de um projeto ou arquivo.");
            if (kind == "deps") return ("python", "python -m pip check", await Run(new(kind, "python", ["-m", "pip", "check"], timeout)));
            var label = $"python compile {Path.GetRelativePath(workspace, full).Replace('\\', '/')}";
            return ("python", label, await Run(new(kind, "python", ["-c", PythonCompile, full], timeout)));
        }
        throw new InvalidDataException($"Tipo de alvo não suportado ({extension}). Use .slnx/.sln/.csproj/.cs, .py ou pasta Python, .json ou .ps1.");

        Task<CommandResult> Run(CommandSpec command) => Processes.RunAsync(command, workspace, ct, new Dictionary<string, string> { ["DOTNET_NOLOGO"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" });
    }

    // Compila em memória (sem gravar __pycache__); build e syntax são equivalentes para Python.
    private const string PythonCompile = "import os,sys\nroot=sys.argv[1];files=[root] if os.path.isfile(root) else [os.path.join(d,f) for d,ds,fs in os.walk(root) if not any(p.startswith('.') or p in('__pycache__','bin','obj','node_modules') for p in os.path.relpath(d,root).split(os.sep) if p!='.') for f in fs if f.endswith('.py')]\nbad=0\nfor f in files:\n  try: compile(open(f,encoding='utf-8').read(),f,'exec')\n  except SyntaxError as e: bad+=1;print(f'error {os.path.relpath(f)}:{e.lineno}:{e.offset} {type(e).__name__}: {e.msg}')\nprint(f'{len(files)} arquivo(s) .py verificados, {bad} com erro.');sys.exit(1 if bad else 0)";

    /// <summary>Projeto .NET do alvo: solução/projeto informado, o primeiro na pasta, ou o .csproj mais próximo acima de um .cs (senão o .cs file-based).</summary>
    private static string? DotnetTarget(string workspace, string full, string extension)
    {
        if (extension is ".slnx" or ".sln" or ".csproj") return full;
        if (Directory.Exists(full))
            return new[] { "*.slnx", "*.sln", "*.csproj" }.Select(pattern => Directory.EnumerateFiles(full, pattern).OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault()).FirstOrDefault(f => f is not null);
        if (extension != ".cs") return null;
        var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar);
        for (var dir = Path.GetDirectoryName(full); dir is not null && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase); dir = Path.GetDirectoryName(dir))
            if (Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault() is { } project) return project;
        return full;
    }

    [GeneratedRegex(@"\berror\b|\bSyntaxError\b|\bIndentationError\b|\bhas requirement\b|\bis not supported\b|\bnot installed\b|\bconflict", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();
}
