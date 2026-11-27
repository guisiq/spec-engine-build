// Gate base `solution`: restore travado, build Release da solução principal e execução dos projetos de teste.
// Ajuste `solutionRelativePath` e `testProjects` conforme a estrutura do repositório consumidor.
using System.Diagnostics;

var solutionRelativePath = Environment.GetEnvironmentVariable("SPEC_GATE_SOLUTION") ?? Path.Combine("EvoCore", "EvoCore.sln");
var sln = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), solutionRelativePath));
if (!File.Exists(sln))
{
    Console.Error.WriteLine($"Solução não encontrada em '{sln}': execute a partir da raiz do workspace.");
    return 2;
}

var solutionDir = Path.GetDirectoryName(sln)!;
string[] testProjects = (Environment.GetEnvironmentVariable("SPEC_GATE_TESTS") ?? "Evo.Core.Tests,Evo.Cli.Tests")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

string[][] steps =
[
    ["restore", sln, "--locked-mode", "-nologo"],
    ["build", sln, "-c", "Release", "--no-restore", "-nologo", "-v", "q"],
    .. testProjects.Select(t => new[]
    {
        "test",
        Path.Combine(solutionDir, "tests", t, t + ".csproj"),
        "-c", "Release", "--no-build", "--nologo", "--blame-hang", "--blame-hang-timeout", "10m"
    }),
];

foreach (var step in steps)
{
    Console.WriteLine("== dotnet " + string.Join(' ', step));
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
    foreach (var a in step) start.ArgumentList.Add(a);
    using var p = Process.Start(start)!;
    p.WaitForExit();
    if (p.ExitCode != 0) return p.ExitCode;
}
return 0;
