// Gate base `research`: compila e testa bibliotecas em `lib/dotnet`, executa experimentos com cache determinístico
// (ignorando README.md e projetos *.Tests no hash) e respeita o prazo global com pausa cooperativa (exit code 3).
// Observabilidade: grava `<SPEC_RESEARCH_ROOT>/runs/gate-events.jsonl` conforme o "Contrato de observabilidade do gate"
// (protocolo.base.md) e a saída padronizada em `<runs>/gates/<gateRun>/` (gate.log, <etapa>.log, summary.json).
// Copie as classes `GateEvents`/`GateStep`/`TeeWriter` do fim deste arquivo para gates próprios.
using System.Buffers;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

var root = Directory.GetCurrentDirectory();
var researchRoot = Path.GetFullPath(Path.Combine(root, Environment.GetEnvironmentVariable("SPEC_RESEARCH_ROOT") ?? "research/exemplo"));
var runsRoot = Path.Combine(researchRoot, "runs");
Directory.CreateDirectory(runsRoot);
GateEvents.Start(runsRoot, root, "full", args);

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

static async Task CopyLines(StreamReader reader, TextWriter console, string path, Action<string>? onLine = null)
{
    await using var file = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read));
    while (await reader.ReadLineAsync() is { } line)
    {
        console.WriteLine(line);
        await file.WriteLineAsync(line);
        await file.FlushAsync();
        onLine?.Invoke(line);
    }
}

try
{
    // 1. Build e testes de lib/dotnet
    var libRoot = Path.Combine(researchRoot, "lib", "dotnet");
    if (Directory.Exists(libRoot))
    {
        foreach (var csproj in Directory.EnumerateFiles(libRoot, "*.csproj", SearchOption.AllDirectories).OrderBy(p => p, StringComparer.Ordinal))
        {
            var isTest = csproj.EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase);
            string[] dotnetArgs = isTest
                ? ["test", csproj, "-c", "Release", "--nologo", "--blame-hang", "--blame-hang-timeout", "5m"]
                : ["build", csproj, "-c", "Release", "-nologo", "-v", "q"];
            Console.WriteLine("== dotnet " + string.Join(' ', dotnetArgs));
            var step = GateEvents.BeginStep(isTest ? "test" : "build", $"{dotnetArgs[0]} {Path.GetFileName(csproj)}",
                ("command", "dotnet " + string.Join(' ', dotnetArgs)));
            // Saída redirecionada: vai para o console (gate.log) e para o log da etapa (runs/gates/<gateRun>/<etapa>.log).
            using var proc = Process.Start(new ProcessStartInfo("dotnet", dotnetArgs) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            string stdout, stderr;
            using (step.Heartbeat(proc.Id))
            {
                var errTask = proc.StandardError.ReadToEndAsync();
                stdout = await GateEvents.ReadObservedAsync(proc.StandardOutput, step);
                stderr = await errTask;
                if (stderr.Length > 0) step.Output("\n[stderr]\n" + stderr);
                await proc.WaitForExitAsync();
            }
            Console.Write(stdout);
            if (stderr.Length > 0) Console.Error.Write(stderr);
            step.End(proc.ExitCode == 0 ? "ok" : "falhou", proc.ExitCode,
                proc.ExitCode == 0 ? null : GateEvents.LastLines(stdout + "\n" + stderr, 20));
            if (proc.ExitCode != 0) return GateEvents.Exit(proc.ExitCode);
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
            var stdoutLog = Path.Combine(outDir, "stdout.log");
            var cmd = elem.GetProperty("command").EnumerateArray().Select(x => x.GetString()!).ToArray();
            GateStep ExperimentStep(string source) => GateEvents.BeginStep("experiment", id,
                ("experiment", id), ("key", key),
                ("workload", elem.TryGetProperty("workload", out var w) ? w.GetString() : null),
                ("experimentKind", elem.TryGetProperty("kind", out var k) ? k.GetString() : null),
                ("timeoutSeconds", elem.TryGetProperty("timeoutSeconds", out var t) && t.TryGetInt32(out var s) ? s : null),
                ("command", string.Join(' ', cmd)),
                ("log", source == "run" || File.Exists(stdoutLog) ? GateEvents.WorkspacePath(stdoutLog) : null), ("source", source));

            if (File.Exists(resultFile))
            {
                var cacheStep = ExperimentStep("cache");
                if (File.Exists(progressFile))
                {
                    using var progDoc = JsonDocument.Parse(File.ReadAllText(progressFile));
                    var status = progDoc.RootElement.TryGetProperty("status", out var st) ? st.GetString() : null;
                    if (!string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
                    {
                        var invalid = $"{id}@{key}: result.json presente mas progress.json indica status='{status}'.";
                        Console.Error.WriteLine($"[INVALID] {invalid}");
                        cacheStep.End("falhou", errors: [invalid]);
                        return GateEvents.Exit(1);
                    }
                }
                Console.WriteLine($"[CACHE] {id}@{key}");
                cacheStep.End("cache", summary: $"servido do cache: {GateEvents.WorkspacePath(resultFile)}");
                continue;
            }

            var remaining = RemainingBudgetSeconds();
            if (remaining < minStartSeconds + marginSeconds)
            {
                Console.WriteLine($"[PRAZO] Adiando {id}@{key}: tempo restante ({remaining:F0}s) insuficiente.");
                ExperimentStep("run").End("pausado", summary: $"adiado: tempo restante ({remaining:F0}s) insuficiente");
                pausedOrDeferred = true;
                continue;
            }

            Directory.CreateDirectory(outDir);
            var experimentStep = ExperimentStep("run");
            var psi = new ProcessStartInfo(cmd[0], cmd.Skip(1))
            {
                WorkingDirectory = expDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["DIST_OUT"] = outDir;
            psi.Environment["DIST_CACHE"] = Path.Combine(runsRoot, "cache");
            psi.Environment["DIST_ROOT"] = researchRoot;
            psi.Environment["DIST_RUN_KEY"] = key;

            using var p = Process.Start(psi)!;
            var copyOut = CopyLines(p.StandardOutput, Console.Out, stdoutLog, experimentStep.ObserveLine);
            var copyErr = CopyLines(p.StandardError, Console.Error, Path.Combine(outDir, "stderr.log"));
            using (experimentStep.Heartbeat(p.Id))
            {
                p.WaitForExit();
                await Task.WhenAll(copyOut, copyErr);
            }
            if (p.ExitCode == 3)
            {
                Console.WriteLine($"[PRAZO] {id}@{key} pausado cooperativamente com checkpoint preservado.");
                experimentStep.End("pausado", 3, summary: "pausa cooperativa; checkpoint preservado");
                pausedOrDeferred = true;
                continue;
            }
            experimentStep.End(p.ExitCode == 0 ? "ok" : "falhou", p.ExitCode,
                p.ExitCode == 0 ? null : [$"{id}@{key} encerrou com exit code {p.ExitCode}"]);
            if (p.ExitCode != 0) return GateEvents.Exit(p.ExitCode);
        }
    }

    return GateEvents.Exit(pausedOrDeferred ? 3 : 0);
}
catch (Exception error) when (GateEvents.Unhandled(error))
{
    // Inalcançável: o filtro só registra gate-end e devolve false, preservando a falha não tratada original.
    throw;
}

// Contrato de observabilidade do gate: <projeto>/runs/gate-events.jsonl (append-only, UTF-8 sem BOM, uma linha JSON por
// evento, gravada e liberada a cada linha). Falhas de E/S ao registrar eventos são ignoradas e nunca mudam o resultado do gate.
// Padrão de saída: <projeto>/runs/gates/<gateRun>/ com gate.log (console completo do gate), <step>.log (saída integral de cada
// passo; experimentos apontam para runs/<exp>/<chave>/stdout.log) e summary.json (status final e passos) gravado no gate-end.
static class GateEvents
{
    const int KeptGateRuns = 60;
    static readonly object Sync = new();
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static readonly List<GateStep> OpenSteps = [];
    static readonly List<Dictionary<string, object?>> StepRecords = [];
    static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static string? logPath;
    static string? workspaceRoot;
    static string? mode;
    static int stepCount;
    static bool ended;

    public static string RunId { get; private set; } = "";
    public static string? OutputDir { get; private set; }

    // runsRoot nulo desativa o registro (gate sem convenção de runs/); o gate continua funcionando normalmente.
    public static void Start(string? runsRoot, string? workspace, string mode, string[] args)
    {
        RunId = $"{DateTime.UtcNow:yyyyMMdd'T'HHmmss'Z'}-{Environment.ProcessId}-{mode}";
        GateEvents.mode = mode;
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
        try
        {
            var gates = Path.Combine(runsRoot, "gates");
            OutputDir = Path.Combine(gates, RunId);
            Directory.CreateDirectory(OutputDir);
            foreach (var old in Directory.GetDirectories(gates).Order(StringComparer.Ordinal).SkipLast(KeptGateRuns))
                try { Directory.Delete(old, true); } catch (Exception) { }
            var file = new StreamWriter(new FileStream(Path.Combine(OutputDir, "gate.log"), FileMode.Create, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(new TeeWriter(Console.Out, file, ""));
            Console.SetError(new TeeWriter(Console.Error, file, "[stderr] "));
        }
        catch (Exception)
        {
            OutputDir = null;
        }
        Emit("gate-start", null, ("pid", Environment.ProcessId), ("mode", mode), ("args", args),
            ("logDir", OutputDir is null ? null : WorkspacePath(OutputDir)), ("log", OutputPath("gate.log")));
    }

    // Caminho relativo ao workspace de um arquivo da pasta de saída desta execução (null se a pasta não existir).
    public static string? OutputPath(string file) => OutputDir is null ? null : WorkspacePath(Path.Combine(OutputDir, file));

    public static GateStep BeginStep(string kind, string name, params (string Name, object? Value)[] fields)
    {
        var id = $"{Interlocked.Increment(ref stepCount):D3}-{kind}";
        var log = fields.FirstOrDefault(field => field.Name == "log").Value as string;
        var step = new GateStep(id, OutputDir is null ? null : Path.Combine(OutputDir, id + ".log"), mirrorOutput: log is null);
        var record = new Dictionary<string, object?> { ["step"] = id, ["kind"] = kind, ["name"] = name, ["log"] = log, ["stepLog"] = OutputPath(id + ".log") };
        lock (Sync)
        {
            OpenSteps.Add(step);
            StepRecords.Add(record);
        }
        step.Record = record;
        step.Write($"# {id} {kind} — {name}\n# início {DateTime.UtcNow:O}\n" + string.Concat(fields.Where(field => field.Value is not null)
            .Select(field => $"# {field.Name}: {(field.Value is string text ? text : field.Value is IEnumerable<string> items ? string.Join(' ', items) : field.Value)}\n")));
        Emit("step-start", step.Id, [("kind", kind), ("name", name), .. fields, ("stepLog", record["stepLog"])]);
        return step;
    }

    internal static void Closed(GateStep step)
    {
        lock (Sync)
            OpenSteps.Remove(step);
    }

    static void WriteSummary(string status, int exitCode, string[]? errors)
    {
        if (OutputDir is null)
            return;
        try
        {
            Dictionary<string, object?>[] steps;
            lock (Sync)
                steps = [.. StepRecords];
            var buffer = new ArrayBufferWriter<byte>();
            using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                json.WriteStartObject();
                WriteFields(json, [("gateRun", RunId), ("mode", mode), ("status", status), ("exitCode", exitCode),
                    ("seconds", Clock.Elapsed.TotalSeconds), ("endedAt", DateTime.UtcNow.ToString("O")), ("errors", errors),
                    ("log", OutputPath("gate.log"))]);
                json.WriteStartArray("steps");
                foreach (var record in steps)
                {
                    json.WriteStartObject();
                    WriteFields(json, record.Select(pair => (pair.Key, pair.Value)));
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }
            File.WriteAllBytes(Path.Combine(OutputDir, "summary.json"), buffer.WrittenSpan.ToArray());
        }
        catch (Exception)
        {
            // Instrumentação nunca altera o resultado do gate.
        }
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
        Console.WriteLine($"[GATE] {RunId} {status} (exit {exitCode}) em {Clock.Elapsed.TotalSeconds:0.0}s");
        WriteSummary(status, exitCode, errors);
        Emit("gate-end", null, ("status", status), ("exitCode", exitCode), ("seconds", Clock.Elapsed.TotalSeconds), ("errors", errors),
            ("log", OutputPath("gate.log")), ("summary", OutputDir is null ? null : OutputPath("summary.json")));
        Console.Out.Flush();
        return exitCode;
    }

    // Usado como filtro de exceção: registra a falha não tratada e devolve false para não alterar a propagação.
    public static bool Unhandled(Exception error)
    {
        Console.Error.WriteLine($"[FALHA NÃO TRATADA] {error}");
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
            step.Output(new string(buffer, 0, read));
            step.ObserveChunk(buffer.AsSpan(0, read));
        }
        step.FlushPartial();
        return text.ToString();
    }

    internal static string Cut(string text, int max) => text.Length > max ? text[..max] : text;

    static void WriteFields(Utf8JsonWriter json, IEnumerable<(string Name, object? Value)> fields)
    {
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
    }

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
                WriteFields(json, fields);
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

sealed class GateStep(string id, string? logFile = null, bool mirrorOutput = true)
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
    internal Dictionary<string, object?>? Record { get; set; }

    // Acrescenta texto ao <step>.log da execução; falhas de E/S são ignoradas.
    public void Write(string text)
    {
        if (logFile is null || text.Length == 0)
            return;
        try
        {
            lock (sync)
                File.AppendAllText(logFile, text, new UTF8Encoding(false));
        }
        catch (Exception)
        {
        }
    }

    // Saída bruta do comando do passo; não é duplicada quando o passo já tem log próprio (stdout.log do experimento).
    public void Output(string text)
    {
        if (mirrorOutput)
            Write(text);
    }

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
        var errorList = errors?.ToArray();
        if (Record is not null)
        {
            Record["status"] = status;
            Record["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 3);
            Record["exitCode"] = exitCode;
            Record["summary"] = summary;
            Record["errors"] = errorList;
        }
        Write($"\n# fim {DateTime.UtcNow:O} status={status} exit={exitCode?.ToString() ?? "-"} segundos={watch.Elapsed.TotalSeconds:0.0}\n"
            + (summary is null ? "" : $"# resumo: {summary}\n") + string.Concat((errorList ?? []).Select(error => $"# erro: {error}\n")));
        GateEvents.Emit("step-end", Id, ("status", status), ("seconds", watch.Elapsed.TotalSeconds), ("exitCode", exitCode),
            ("errors", errorList), ("summary", summary), ("lines", Lines > 0 ? Lines : null), ("stepLog", Record?["stepLog"]));
    }
}

// Duplica o console do gate em runs/gates/<gateRun>/gate.log sem alterar a saída original lida pelo SpecEngine.
sealed class TeeWriter(TextWriter primary, TextWriter copy, string prefix) : TextWriter
{
    static readonly object Sync = new();
    bool lineStart = true;
    public override Encoding Encoding => primary.Encoding;

    public override void Write(char value)
    {
        primary.Write(value);
        Copy(value.ToString());
    }

    public override void Write(string? value)
    {
        primary.Write(value);
        if (value is not null)
            Copy(value);
    }

    public override void WriteLine(string? value)
    {
        primary.WriteLine(value);
        Copy((value ?? "") + "\n");
    }

    public override void Flush()
    {
        primary.Flush();
        try { copy.Flush(); } catch (Exception) { }
    }

    void Copy(string text)
    {
        try
        {
            lock (Sync)
            {
                foreach (var line in text.Split('\n').Select((part, index) => (part, index)))
                {
                    if (line.index > 0)
                    {
                        copy.Write('\n');
                        lineStart = true;
                    }
                    if (line.part.Length == 0)
                        continue;
                    if (lineStart)
                        copy.Write(prefix);
                    copy.Write(line.part.TrimEnd('\r'));
                    lineStart = false;
                }
            }
        }
        catch (Exception)
        {
            // Instrumentação nunca altera o resultado do gate.
        }
    }
}
