// Gate base `solution`: restore travado, build Release da solução principal e execução dos projetos de teste.
// Ajuste `solutionRelativePath` e `testProjects` conforme a estrutura do repositório consumidor.
// Observabilidade (protocolo.base.md, "Contrato de observabilidade do gate"): este gate não tem raiz de pesquisa própria,
// então só grava gate-events.jsonl em `SPEC_GATE_EVENTS_DIR` (ex.: `research/<projeto>/runs`, para aparecer no painel)
// ou, na ausência dela, em `<cwd>/runs/` quando esse diretório já existir. Sem nenhum dos dois, o registro fica desativado.
using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

var workspace = Directory.GetCurrentDirectory();
var eventsDir = Environment.GetEnvironmentVariable("SPEC_GATE_EVENTS_DIR") is { Length: > 0 } configured
    ? Path.GetFullPath(configured, workspace)
    : Directory.Exists(Path.Combine(workspace, "runs")) ? Path.Combine(workspace, "runs") : null;
GateEvents.Start(eventsDir, workspace, "full", args);

try
{
    var solutionRelativePath = Environment.GetEnvironmentVariable("SPEC_GATE_SOLUTION") ?? Path.Combine("EvoCore", "EvoCore.sln");
    var sln = Path.GetFullPath(Path.Combine(workspace, solutionRelativePath));
    var validation = GateEvents.BeginStep("validation", "solução", ("command", solutionRelativePath));
    if (!File.Exists(sln))
    {
        var missing = $"Solução não encontrada em '{sln}': execute a partir da raiz do workspace.";
        Console.Error.WriteLine(missing);
        validation.End("falhou", errors: [missing]);
        return GateEvents.Exit(2);
    }
    validation.End("ok");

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
        var kind = step[0] switch { "build" => "build", "test" => "test", _ => "command" };
        var gateStep = GateEvents.BeginStep(kind, $"{step[0]} {Path.GetFileName(step[1])}", ("command", "dotnet " + string.Join(' ', step)));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false };
        foreach (var a in step) start.ArgumentList.Add(a);
        using var p = Process.Start(start)!;
        using (gateStep.Heartbeat(p.Id))
            p.WaitForExit();
        gateStep.End(p.ExitCode == 0 ? "ok" : "falhou", p.ExitCode);
        if (p.ExitCode != 0) return GateEvents.Exit(p.ExitCode);
    }
    return GateEvents.Exit(0);
}
catch (Exception error) when (GateEvents.Unhandled(error))
{
    // Inalcançável: o filtro só registra gate-end e devolve false, preservando a falha não tratada original.
    throw;
}

// Contrato de observabilidade do gate: <projeto>/runs/gate-events.jsonl (append-only, UTF-8 sem BOM, uma linha JSON por
// evento, gravada e liberada a cada linha). Falhas de E/S ao registrar eventos são ignoradas e nunca mudam o resultado do gate.
static class GateEvents
{
    static readonly object Sync = new();
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static readonly List<GateStep> OpenSteps = [];
    static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static string? logPath;
    static string? workspaceRoot;
    static int stepCount;
    static bool ended;

    public static string RunId { get; private set; } = "";

    // runsRoot nulo desativa o registro (gate sem convenção de runs/); o gate continua funcionando normalmente.
    public static void Start(string? runsRoot, string? workspace, string mode, string[] args)
    {
        RunId = $"{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}-{Environment.ProcessId}-{mode}";
        if (runsRoot is null)
            return;
        try
        {
            workspaceRoot = workspace is null ? null : Path.GetFullPath(workspace);
            Directory.CreateDirectory(runsRoot);
            logPath = Path.Combine(runsRoot, "gate-events.jsonl");
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Exit(Environment.ExitCode);
        }
        catch (Exception)
        {
            logPath = null;
        }
        Emit("gate-start", null, ("pid", Environment.ProcessId), ("mode", mode), ("args", args));
    }

    public static GateStep BeginStep(string kind, string name, params (string Name, object? Value)[] fields)
    {
        var step = new GateStep($"{Interlocked.Increment(ref stepCount):D3}-{kind}");
        lock (Sync)
            OpenSteps.Add(step);
        Emit("step-start", step.Id, [("kind", kind), ("name", name), .. fields]);
        return step;
    }

    internal static void Closed(GateStep step)
    {
        lock (Sync)
            OpenSteps.Remove(step);
    }

    // Fecha passos ainda abertos (falha/exceção) e registra gate-end; idempotente. Devolve o próprio exit code.
    public static int Exit(int exitCode, Exception? error = null)
    {
        GateStep[] open;
        lock (Sync)
        {
            if (ended)
                return exitCode;
            ended = true;
            open = [.. OpenSteps];
        }
        var status = exitCode switch { 0 => "ok", 3 => "pausado", _ => "falhou" };
        string[]? errors = error is null ? null : [Cut($"{error.GetType().Name}: {error.Message}", 2000)];
        foreach (var step in open)
            step.End(error is TimeoutException ? "timeout" : status, errors: errors);
        Emit("gate-end", null, ("status", status), ("exitCode", exitCode), ("seconds", Clock.Elapsed.TotalSeconds), ("errors", errors));
        return exitCode;
    }

    // Usado como filtro de exceção: registra a falha não tratada e devolve false para não alterar a propagação.
    public static bool Unhandled(Exception error)
    {
        Exit(OperatingSystem.IsWindows() ? unchecked((int)0xE0434352) : 134, error);
        return false;
    }

    public static string WorkspacePath(string path) => (workspaceRoot is null
        ? Path.GetFullPath(path) : Path.GetRelativePath(workspaceRoot, Path.GetFullPath(path))).Replace('\\', '/');

    public static string[] LastLines(string text, int count) => text.Split('\n')
        .Select(line => line.Trim()).Where(line => line.Length > 0).TakeLast(count).Select(line => Cut(line, 500)).ToArray();

    public static async Task<string> ReadObservedAsync(StreamReader reader, GateStep step)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            text.Append(buffer, 0, read);
            step.ObserveChunk(buffer.AsSpan(0, read));
        }
        step.FlushPartial();
        return text.ToString();
    }

    internal static string Cut(string text, int max) => text.Length > max ? text[..max] : text;

    public static void Emit(string eventName, string? step, params (string Name, object? Value)[] fields)
    {
        if (logPath is null)
            return;
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var json = new Utf8JsonWriter(buffer, WriterOptions))
            {
                json.WriteStartObject();
                json.WriteString("gateRun", RunId);
                if (step is not null)
                    json.WriteString("step", step);
                json.WriteString("event", eventName);
                json.WriteString("at", DateTime.UtcNow.ToString("O"));
                foreach (var (name, value) in fields)
                {
                    switch (value)
                    {
                        case null: break;
                        case string text: json.WriteString(name, text); break;
                        case int number: json.WriteNumber(name, number); break;
                        case long number: json.WriteNumber(name, number); break;
                        case double number: json.WriteNumber(name, Math.Round(number, 3)); break;
                        case bool flag: json.WriteBoolean(name, flag); break;
                        case IEnumerable<string> items:
                            json.WriteStartArray(name);
                            foreach (var item in items)
                                json.WriteStringValue(item);
                            json.WriteEndArray();
                            break;
                        default: json.WriteString(name, value.ToString()); break;
                    }
                }
                json.WriteEndObject();
            }
            buffer.Write("\n"u8);
            lock (Sync)
            {
                using var stream = new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(buffer.WrittenSpan);
                stream.Flush();
            }
        }
        catch (Exception)
        {
            // Instrumentação nunca altera o resultado do gate.
        }
    }
}

sealed class GateStep(string id)
{
    static readonly Regex ProgressPattern = new(@"\[PROGRESSO\]\s*(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    readonly Stopwatch watch = Stopwatch.StartNew();
    readonly object sync = new();
    readonly StringBuilder partial = new();
    TimeSpan lastProgress = TimeSpan.FromSeconds(-10);
    volatile bool ended;

    public string Id { get; } = id;
    public int Lines { get; private set; }
    public string? LastLine { get; private set; }

    public void ObserveLine(string line)
    {
        (string Name, object? Value)[]? progress = null;
        lock (sync)
        {
            Lines++;
            if (!string.IsNullOrWhiteSpace(line))
                LastLine = GateEvents.Cut(line.Trim(), 500);
            var match = ProgressPattern.Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var done) && int.TryParse(match.Groups[2].Value, out var total)
                && (watch.Elapsed - lastProgress >= TimeSpan.FromSeconds(5) || done >= total))
            {
                lastProgress = watch.Elapsed;
                progress = [("line", LastLine), ("lines", Lines), ("done", done), ("total", total)];
            }
        }
        if (progress is not null && !ended)
            GateEvents.Emit("step-progress", Id, progress);
    }

    public void ObserveChunk(ReadOnlySpan<char> chunk)
    {
        foreach (var character in chunk)
        {
            if (character != '\n')
            {
                partial.Append(character);
                continue;
            }
            ObserveLine(partial.ToString().TrimEnd('\r'));
            partial.Clear();
        }
    }

    public void FlushPartial()
    {
        if (partial.Length == 0)
            return;
        ObserveLine(partial.ToString().TrimEnd('\r'));
        partial.Clear();
    }

    public IDisposable Heartbeat(int childPid) => new Timer(_ =>
    {
        if (!ended)
            GateEvents.Emit("step-heartbeat", Id, ("line", LastLine), ("lines", Lines), ("childPid", childPid));
    }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    public void End(string status, int? exitCode = null, IEnumerable<string>? errors = null, string? summary = null)
    {
        lock (sync)
        {
            if (ended)
                return;
            ended = true;
        }
        GateEvents.Closed(this);
        GateEvents.Emit("step-end", Id, ("status", status), ("seconds", watch.Elapsed.TotalSeconds), ("exitCode", exitCode),
            ("errors", errors?.ToArray()), ("summary", summary), ("lines", Lines > 0 ? Lines : null));
    }
}
