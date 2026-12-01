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
        var full = Paths.Resolve(manifest, relative);
        if (!File.Exists(full) && !Directory.Exists(full)) throw new FileNotFoundException($"Alvo não encontrado: {relative}. Use files_list para conferir o caminho.");
        var timeout = args.TryGetProperty("timeoutSeconds", out var t) ? t.GetInt32() : 300;
        var maxChars = args.TryGetProperty("maxChars", out var m) ? m.GetInt32() : 12000;

        var id = $"{DateTime.UtcNow:yyyyMMddTHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        var dir = Path.Combine(manifest.Workspace, ".spec-engine", "diagnostics", Paths.Id(spec.Id), Paths.Id(executionId), id);
        Directory.CreateDirectory(dir);
        var external = (manifest.ExternalRoots ?? []).SingleOrDefault(r => relative.Replace('\\', '/').Split('/')[0].Equals("@" + r.Name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        var diagnosticRoot = external is null ? manifest.Workspace : Paths.ExternalDirectory(manifest, external);
        var (stack, command, result) = await Execute(diagnosticRoot, kind, full, timeout, ct);
        var target = external is null ? Rel(full) : "@" + external.Name + (full.Equals(diagnosticRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? "" : "/" + Path.GetRelativePath(diagnosticRoot, full).Replace('\\', '/'));
        var output = Redaction.Apply(result.Output);
        await File.WriteAllTextAsync(Path.Combine(dir, "output.log"), output, CancellationToken.None);
        var errors = output.Replace("\r\n", "\n").Split('\n').Where(l => ErrorLine().IsMatch(l)).Select(l => l.Trim()).Distinct().Take(60).ToArray();
        var receipt = new { id, role, kind, stack, target, command, result.ExitCode, result.TimedOut, result.ElapsedMs, errorCount = errors.Length, at = DateTimeOffset.UtcNow };
        await File.WriteAllTextAsync(Path.Combine(dir, "receipt.json"), Json.Encode(receipt), CancellationToken.None);
        var truncated = output.Length > maxChars;
        var shown = truncated ? output[..(maxChars / 3)] + $"\n[... {output.Length - maxChars} caracteres omitidos; saída integral em {Rel(Path.Combine(dir, "output.log"))} ...]\n" + output[^(maxChars - maxChars / 3)..] : output;
        return Json.Encode(new { kind, stack, target, command, ok = result.ExitCode == 0 && !result.TimedOut, exitCode = result.ExitCode, timedOut = result.TimedOut, elapsedMs = result.ElapsedMs, errors, outputDir = Rel(dir), truncated, output = shown });

        string Rel(string path) => Path.GetRelativePath(manifest.Workspace, path).Replace('\\', '/');
    }

    private static async Task<(string Stack, string Command, CommandResult Result)> Execute(string workspace, string kind, string full, int timeout, CancellationToken ct)
    {
        var target = new DiagnosticTarget(workspace, kind, full, File.Exists(full) ? Path.GetExtension(full).ToLowerInvariant() : "", timeout);
        var providers = All();
        var provider = providers.FirstOrDefault(p => p.Handles(target)) ?? throw new InvalidDataException($"Tipo de alvo não suportado ({target.Extension}). Use {string.Join(", ", providers.Select(p => p.Accepts))}.");
        var (command, result) = await provider.RunAsync(target, ct);
        return (provider.Stack, command, result);
    }

    internal static Task<CommandResult> RunProcess(DiagnosticTarget target, CommandSpec command, CancellationToken ct) =>
        Processes.RunAsync(command, target.Workspace, ct, new Dictionary<string, string> { ["DOTNET_NOLOGO"] = "1", ["PYTHONIOENCODING"] = "utf-8", ["PYTHONDONTWRITEBYTECODE"] = "1" });

    private static readonly object Sync = new();
    private static readonly List<IDiagnosticsProvider> Providers = [new JsonDiagnosticsProvider(), new PowerShellDiagnosticsProvider(), new DotnetDiagnosticsProvider(), new PythonDiagnosticsProvider()];

    /// <summary>Registra (ou substitui pela pilha) um provedor; o primeiro que aceitar o alvo executa, e a ordem é a de registro.</summary>
    public static void Register(IDiagnosticsProvider provider)
    {
        lock (Sync)
        {
            var index = Providers.FindIndex(p => p.Stack == provider.Stack);
            if (index >= 0) Providers[index] = provider; else Providers.Add(provider);
        }
    }

    public static IDiagnosticsProvider[] All() { lock (Sync) return Providers.ToArray(); }

    [GeneratedRegex(@"\berror\b|\bSyntaxError\b|\bIndentationError\b|\bhas requirement\b|\bis not supported\b|\bnot installed\b|\bconflict", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorLine();
}
