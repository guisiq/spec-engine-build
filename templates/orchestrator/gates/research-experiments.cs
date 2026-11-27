// Gate base `research`: compila e testa bibliotecas em `lib/dotnet`, executa experimentos com cache determinístico
// (ignorando README.md e projetos *.Tests no hash) e respeita o prazo global com pausa cooperativa (exit code 3).
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

var root = Directory.GetCurrentDirectory();
var researchRoot = Path.GetFullPath(Path.Combine(root, Environment.GetEnvironmentVariable("SPEC_RESEARCH_ROOT") ?? "research/exemplo"));
var runsRoot = Path.Combine(researchRoot, "runs");
Directory.CreateDirectory(runsRoot);

int EnvInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

var budgetSeconds = EnvInt("RESEARCH_GATE_BUDGET_SECONDS", 21600);
var marginSeconds = EnvInt("RESEARCH_GATE_MARGIN_SECONDS", 600);
var minStartSeconds = EnvInt("RESEARCH_GATE_MIN_START_SECONDS", 900);
var gateStarted = Stopwatch.StartNew();

double RemainingBudgetSeconds() =>
    budgetSeconds <= 0 ? double.PositiveInfinity : budgetSeconds - gateStarted.Elapsed.TotalSeconds;

static bool AffectsExperimentHash(string relativePath)
{
    var normalized = relativePath.Replace('\\', '/');
    var fileName = Path.GetFileName(normalized);
    if (fileName.Equals("README.md", StringComparison.OrdinalIgnoreCase)) return false;
    var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (segments.Any(s => s.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
        || s.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
        return false;
    return true;
}

static string ComputeInputKey(string workspaceRoot, string experimentDir, IEnumerable<string> dependsOn)
{
    using var sha = SHA256.Create();
    void Feed(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
    }

    var roots = new[] { experimentDir }.Concat(dependsOn.Select(d => Path.GetFullPath(Path.Combine(workspaceRoot, d))));
    foreach (var dir in roots.Where(Directory.Exists))
    {
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(workspaceRoot, file).Replace('\\', '/');
            if (!AffectsExperimentHash(rel)) continue;
            Feed(rel + "\n");
            var content = File.ReadAllBytes(file);
            sha.TransformBlock(content, 0, content.Length, null, 0);
        }
    }
    sha.TransformFinalBlock([], 0, 0);
    return Convert.ToHexString(sha.Hash!).ToLowerInvariant()[..16];
}

// 1. Build e testes de lib/dotnet
var libRoot = Path.Combine(researchRoot, "lib", "dotnet");
if (Directory.Exists(libRoot))
{
    foreach (var csproj in Directory.EnumerateFiles(libRoot, "*.csproj", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
    {
        var isTest = csproj.EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase);
        string[] args = isTest
            ? ["test", csproj, "-c", "Release", "--nologo", "--blame-hang", "--blame-hang-timeout", "5m"]
            : ["build", csproj, "-c", "Release", "-nologo", "-v", "q"];
        Console.WriteLine("== dotnet " + string.Join(' ', args));
        using var proc = Process.Start(new ProcessStartInfo("dotnet", args) { UseShellExecute = false })!;
        proc.WaitForExit();
        if (proc.ExitCode != 0) return proc.ExitCode;
    }
}

// 2. Execução de experimentos não arquivados com verificação de prazo
var experimentsDir = Path.Combine(researchRoot, "experiments");
var pausedOrDeferred = false;
if (Directory.Exists(experimentsDir))
{
    foreach (var expFile in Directory.EnumerateFiles(experimentsDir, "experiment.json", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(expFile));
        var elem = doc.RootElement;
        if (elem.TryGetProperty("archived", out var arch) && arch.GetBoolean()) continue;

        var id = elem.GetProperty("id").GetString()!;
        var expDir = Path.GetDirectoryName(expFile)!;
        var depends = elem.TryGetProperty("dependsOn", out var depArr)
            ? depArr.EnumerateArray().Select(x => x.GetString()!).ToArray()
            : [];
        var key = ComputeInputKey(root, expDir, depends);
        var outDir = Path.Combine(runsRoot, id, key);
        var resultFile = Path.Combine(outDir, "result.json");
        var progressFile = Path.Combine(outDir, "progress.json");

        if (File.Exists(resultFile))
        {
            if (File.Exists(progressFile))
            {
                using var progDoc = JsonDocument.Parse(File.ReadAllText(progressFile));
                var status = progDoc.RootElement.TryGetProperty("status", out var st) ? st.GetString() : null;
                if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"[INVALID] {id}@{key}: result.json presente mas progress.json indica status='{status}'.");
                    return 1;
                }
            }
            Console.WriteLine($"[CACHE] {id}@{key}");
            continue;
        }

        var remaining = RemainingBudgetSeconds();
        if (remaining < minStartSeconds + marginSeconds)
        {
            Console.WriteLine($"[PRAZO] Adiando {id}@{key}: tempo restante ({remaining:F0}s) insuficiente.");
            pausedOrDeferred = true;
            continue;
        }

        Directory.CreateDirectory(outDir);
        var cmd = elem.GetProperty("command").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var psi = new ProcessStartInfo(cmd[0], cmd.Skip(1))
        {
            WorkingDirectory = expDir,
            UseShellExecute = false
        };
        psi.Environment["DIST_OUT"] = outDir;
        psi.Environment["DIST_CACHE"] = Path.Combine(runsRoot, "cache");
        psi.Environment["DIST_ROOT"] = researchRoot;
        psi.Environment["DIST_RUN_KEY"] = key;

        using var p = Process.Start(psi)!;
        p.WaitForExit();
        if (p.ExitCode == 3)
        {
            Console.WriteLine($"[PRAZO] {id}@{key} pausado cooperativamente com checkpoint preservado.");
            pausedOrDeferred = true;
            continue;
        }
        if (p.ExitCode != 0) return p.ExitCode;
    }
}

return pausedOrDeferred ? 3 : 0;
