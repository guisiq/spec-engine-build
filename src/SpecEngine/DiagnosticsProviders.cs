using System.Text.Json;

namespace SpecEngine;

/// <summary>Alvo normalizado de <c>diagnostics.run</c>: o provedor decide por extensão/forma do caminho se o atende.</summary>
public sealed record DiagnosticTarget(string Workspace, string Kind, string Full, string Extension, int TimeoutSeconds);

/// <summary>Uma pilha de diagnóstico (comando fixo escolhido pela engine). Novas pilhas entram por <see cref="WorkspaceDiagnostics.Register"/>.</summary>
public interface IDiagnosticsProvider
{
    string Stack { get; }
    /// <summary>Texto usado na mensagem de alvo não suportado.</summary>
    string Accepts { get; }
    bool Handles(DiagnosticTarget target);
    Task<(string Command, CommandResult Result)> RunAsync(DiagnosticTarget target, CancellationToken ct);
}

internal sealed class JsonDiagnosticsProvider : IDiagnosticsProvider
{
    public string Stack => "json";
    public string Accepts => ".json";
    public bool Handles(DiagnosticTarget target) => target.Extension == ".json";

    public async Task<(string Command, CommandResult Result)> RunAsync(DiagnosticTarget target, CancellationToken ct)
    {
        if (target.Kind != "syntax") throw new InvalidDataException("Arquivos .json aceitam apenas kind syntax.");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try { using var _ = JsonDocument.Parse(await File.ReadAllTextAsync(target.Full, ct), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = false }); return ("json-parse", new("diagnostics.run", 0, false, "JSON válido.", watch.ElapsedMilliseconds)); }
        catch (JsonException ex) { return ("json-parse", new("diagnostics.run", 1, false, $"error JSON: {ex.Message}", watch.ElapsedMilliseconds)); }
    }
}

internal sealed class PowerShellDiagnosticsProvider : IDiagnosticsProvider
{
    public string Stack => "powershell";
    public string Accepts => ".ps1";
    public bool Handles(DiagnosticTarget target) => target.Extension is ".ps1" or ".psm1" or ".psd1";

    public async Task<(string Command, CommandResult Result)> RunAsync(DiagnosticTarget target, CancellationToken ct)
    {
        if (target.Kind != "syntax") throw new InvalidDataException("Scripts PowerShell aceitam apenas kind syntax.");
        var script = "$e=$null;[void][System.Management.Automation.Language.Parser]::ParseFile($args[0],[ref]$null,[ref]$e);foreach($x in $e){\"error $($x.Extent.StartLineNumber):$($x.Extent.StartColumnNumber) $($x.Message)\"};if($e.Count){exit 1};'Sintaxe PowerShell válida.'";
        var shell = OperatingSystem.IsWindows() ? "powershell" : "pwsh";
        return ($"{shell} parser {Path.GetFileName(target.Full)}", await WorkspaceDiagnostics.RunProcess(target, new(target.Kind, shell, ["-NoProfile", "-NonInteractive", "-Command", script, target.Full], target.TimeoutSeconds), ct));
    }
}

internal sealed class DotnetDiagnosticsProvider : IDiagnosticsProvider
{
    public string Stack => "dotnet";
    public string Accepts => ".slnx/.sln/.csproj/.cs";
    public bool Handles(DiagnosticTarget target) => Target(target) is not null;

    /// <summary>Projeto .NET do alvo: solução/projeto informado, o primeiro na pasta, ou o .csproj mais próximo acima de um .cs (senão o .cs file-based).</summary>
    private static string? Target(DiagnosticTarget target)
    {
        var (workspace, full, extension) = (target.Workspace, target.Full, target.Extension);
        if (extension is ".slnx" or ".sln" or ".csproj") return full;
        if (Directory.Exists(full))
            return new[] { "*.slnx", "*.sln", "*.csproj" }.Select(pattern => Directory.EnumerateFiles(full, pattern).OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault()).FirstOrDefault(f => f is not null);
        if (extension != ".cs") return null;
        var root = Path.GetFullPath(workspace).TrimEnd(Path.DirectorySeparatorChar);
        for (var dir = Path.GetDirectoryName(full); dir is not null && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase); dir = Path.GetDirectoryName(dir))
            if (Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault() is { } project) return project;
        return full;
    }

    public async Task<(string Command, CommandResult Result)> RunAsync(DiagnosticTarget target, CancellationToken ct)
    {
        var dotnet = Target(target)!;
        var relative = Path.GetRelativePath(target.Workspace, dotnet).Replace('\\', '/');
        if (target.Kind == "deps")
        {
            if (dotnet.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("deps exige .csproj/.sln/.slnx (arquivo .cs avulso não tem grafo de pacotes).");
            return ($"dotnet list {relative} package --include-transitive", await WorkspaceDiagnostics.RunProcess(target, new(target.Kind, "dotnet", ["list", dotnet, "package", "--include-transitive"], target.TimeoutSeconds), ct));
        }
        // Saída isolada (projeto/.cs): não disputa binários em uso pelo gate ou pelo app em execução.
        var isolated = dotnet.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || dotnet.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? null : Path.Combine(Path.GetTempPath(), "spec-engine-diagnostics", Guid.NewGuid().ToString("N"));
        string[] build = ["build", dotnet, "-nologo", "-v:q", "-clp:NoSummary;ErrorsOnly", .. isolated is null ? Array.Empty<string>() : ["-o", isolated]];
        try { return ($"dotnet build {relative} -v:q -clp:ErrorsOnly{(isolated is null ? "" : " -o <temp>")}", await WorkspaceDiagnostics.RunProcess(target, new(target.Kind, "dotnet", build, target.TimeoutSeconds), ct)); }
        finally { if (isolated is not null) try { Directory.Delete(isolated, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

internal sealed class PythonDiagnosticsProvider : IDiagnosticsProvider
{
    public string Stack => "python";
    public string Accepts => ".py ou pasta Python";
    public bool Handles(DiagnosticTarget target) => target.Extension == ".py" || Directory.Exists(target.Full);

    // Compila em memória (sem gravar __pycache__); build e syntax são equivalentes para Python.
    private const string Compile = "import os,sys\nroot=sys.argv[1];files=[root] if os.path.isfile(root) else [os.path.join(d,f) for d,ds,fs in os.walk(root) if not any(p.startswith('.') or p in('__pycache__','bin','obj','node_modules') for p in os.path.relpath(d,root).split(os.sep) if p!='.') for f in fs if f.endswith('.py')]\nbad=0\nfor f in files:\n  try: compile(open(f,encoding='utf-8').read(),f,'exec')\n  except SyntaxError as e: bad+=1;print(f'error {os.path.relpath(f)}:{e.lineno}:{e.offset} {type(e).__name__}: {e.msg}')\nprint(f'{len(files)} arquivo(s) .py verificados, {bad} com erro.');sys.exit(1 if bad else 0)";

    public async Task<(string Command, CommandResult Result)> RunAsync(DiagnosticTarget target, CancellationToken ct)
    {
        if (Directory.Exists(target.Full) && !Directory.EnumerateFiles(target.Full, "*.py", SearchOption.AllDirectories).Any(f => !f.Contains($"{Path.DirectorySeparatorChar}.", StringComparison.Ordinal)))
            throw new InvalidDataException("Nenhum projeto .NET (.slnx/.sln/.csproj) nem arquivo .py encontrado no alvo; informe path de um projeto ou arquivo.");
        if (target.Kind == "deps") return ("python -m pip check", await WorkspaceDiagnostics.RunProcess(target, new(target.Kind, "python", ["-m", "pip", "check"], target.TimeoutSeconds), ct));
        var label = $"python compile {Path.GetRelativePath(target.Workspace, target.Full).Replace('\\', '/')}";
        return (label, await WorkspaceDiagnostics.RunProcess(target, new(target.Kind, "python", ["-c", Compile, target.Full], target.TimeoutSeconds), ct));
    }
}
