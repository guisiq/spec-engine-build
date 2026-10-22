using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace SpecEngine;

public enum ScriptProfile { Diagnostic, ToolComposition }
public enum ScriptOutcome { PropertyPassed, PropertyFailed, InfrastructureFailed, Inconclusive }

/// <summary>Mandatory declaration (plan §10/§15): purpose, falsifiable property and capabilities. The profile caps capabilities; script content cannot raise them.</summary>
public sealed record ScriptDeclaration(string SpecId, string Ticket, string Purpose, string Property, ScriptProfile Profile, ToolEffect[] Capabilities)
{
    [System.Text.Json.Serialization.JsonIgnore] public string Hash => Identity.Text(Json.Encode(this with { Capabilities = Capabilities.Distinct().Order().ToArray() }));
    public void Validate(SpecDefinition spec, Role role)
    {
        if (SpecId != spec.Id) throw new UnauthorizedAccessException("Script declarado para outra spec.");
        if (string.IsNullOrWhiteSpace(Ticket) || string.IsNullOrWhiteSpace(Purpose) || string.IsNullOrWhiteSpace(Property) || Purpose.Length + Property.Length > 4000)
            throw new InvalidDataException("Declaração exige ticket, finalidade e propriedade investigada.");
        if (Capabilities.Length == 0) throw new InvalidDataException("Declare ao menos uma capacidade.");
        if (Profile == ScriptProfile.Diagnostic && Capabilities.Contains(ToolEffect.Write))
            throw new UnauthorizedAccessException("Perfil Diagnostic não pode declarar escrita.");
        if (Capabilities.Contains(ToolEffect.Write) && role is not (Role.Implementer or Role.Repairer))
            throw new UnauthorizedAccessException("Papel somente leitura não pode declarar escrita.");
    }
}
public sealed record ScriptRequest(string SourcePath, ScriptDeclaration Declaration, string Image, int TimeoutSeconds = 120, long RamBytes = 1073741824, int MaxToolCalls = 50);
/// <summary>Written by the script to /output/result.json.</summary>
public sealed record ScriptReport(ScriptOutcome Status, string Summary, string[]? Observations = null, string[]? References = null);
public sealed record ToolReceipt(int Sequence, string Tool, string ArgsHash, string? ResultHash, string? Error, long ElapsedMs);
public sealed record ScriptResult(ScriptOutcome Outcome, int ExitCode, bool TimedOut, string Summary, string Output, string SourceHash,
    string DeclarationHash, string Image, ToolReceipt[] Receipts, ScriptReport? Report, long ElapsedMs);

/// <summary>
/// Docker is mandatory: no unsandboxed fallback. Only script source (read-only) and the designated output directory are mounted;
/// network is disabled, so compilation cannot download dependencies. Tools are reachable only through the broker over stdio.
/// </summary>
public sealed class ScriptHost
{
    public const int ResultLimit = 65536;

    public async Task<ScriptResult> RunAsync(ScriptRequest request, ToolBroker broker, string outputDirectory, CancellationToken ct)
    {
        if (!request.Image.Contains("@sha256:", StringComparison.Ordinal) || request.TimeoutSeconds is < 1 or > 1200 || request.RamBytes < 134217728 || request.MaxToolCalls is < 0 or > 200)
            throw new InvalidDataException("Imagem precisa estar fixada por digest e limites válidos.");
        var source = File.ReadAllText(request.SourcePath);
        if (source.Length > 128000) throw new InvalidDataException("Script excede orçamento.");
        var hash = Identity.Text(source); var run = "spec-script-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(outputDirectory);
        var input = Path.Combine(outputDirectory, "input"); var resultDir = Path.Combine(outputDirectory, "output");
        Directory.CreateDirectory(input); Directory.CreateDirectory(resultDir);
        await File.WriteAllTextAsync(Path.Combine(input, "Program.cs"), source, ct);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "declaration.json"), Json.Encode(new { request.Declaration, hash = request.Declaration.Hash, sourceHash = hash, request.Image }), ct);
        var start = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        string[] args = ["run", "--pull=never", "--rm", "--name", run, "-i", "--network=none", "--read-only", "--cap-drop=ALL", "--security-opt=no-new-privileges", "--pids-limit=128", "--memory=" + request.RamBytes, "--memory-swap=" + request.RamBytes,
            "--cpus=2", "--tmpfs", "/tmp:rw,nosuid,size=536870912", "--env", "DOTNET_CLI_HOME=/tmp", "--env", "DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1",
            "--env", "DOTNET_CLI_TELEMETRY_OPTOUT=1", "--env", "DOTNET_NOLOGO=1", "--mount", "type=bind,source=" + Path.GetFullPath(input) + ",target=/input,readonly",
            "--mount", "type=bind,source=" + Path.GetFullPath(resultDir) + ",target=/output", request.Image,
            "sh", "-c", "cp /input/Program.cs /tmp/Program.cs && dotnet run --file /tmp/Program.cs --verbosity quiet"];
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        var output = new StringBuilder(); var sync = new object(); var receipts = new List<ToolReceipt>(); var watch = Stopwatch.StartNew();
        var timedOut = false; var exitCode = -1;
        process.Start();
        var stderr = DrainErrors();
        try
        {
            try
            {
                while (await ReadLimitedLine(process.StandardOutput, timeout.Token) is { } line)
                {
                    if (line.StartsWith("TOOL ", StringComparison.Ordinal))
                    {
                        if (receipts.Count >= request.MaxToolCalls) throw new InvalidDataException("Script excedeu limite de chamadas.");
                        var call = Json.Decode<JsonElement>(line[5..]); var name = call.GetProperty("name").GetString()!;
                        var arguments = call.GetProperty("arguments").GetRawText(); var callWatch = Stopwatch.StartNew();
                        string response;
                        try
                        {
                            response = await broker.CallAsync(name, arguments, timeout.Token, request.Declaration);
                            receipts.Add(new(receipts.Count + 1, name, Identity.Text(arguments), Identity.Text(response), null, callWatch.ElapsedMilliseconds));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            response = Json.Encode(new { error = Redaction.Apply(ex.Message) });
                            receipts.Add(new(receipts.Count + 1, name, Identity.Text(arguments), null, Redaction.Apply(ex.Message), callWatch.ElapsedMilliseconds));
                        }
                        // One JSON value per line; never interpolate it into shell source.
                        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(Json.Decode<JsonElement>(response)).AsMemory(), timeout.Token);
                        await process.StandardInput.FlushAsync(timeout.Token);
                    }
                    else lock (sync) { if (output.Length + line.Length > 128000) throw new InvalidDataException("Saída excede limite."); output.AppendLine(line); }
                }
                await process.WaitForExitAsync(timeout.Token); await stderr; exitCode = process.ExitCode;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { timedOut = true; }
        }
        finally
        {
            // The container is owned by this invocation. Killing docker.exe alone is insufficient.
            await Processes.RunAsync(new("stop-container", "docker", ["rm", "-f", run], 15), Environment.CurrentDirectory, CancellationToken.None);
            if (!process.HasExited) process.Kill(true);
        }
        var resultPath = Path.Combine(resultDir, "result.json");
        string? reportJson = null;
        if (File.Exists(resultPath) && !File.GetAttributes(resultPath).HasFlag(FileAttributes.ReparsePoint) && new FileInfo(resultPath).Length <= ResultLimit)
            reportJson = await File.ReadAllTextAsync(resultPath, CancellationToken.None);
        var (outcome, report, summary) = Classify(exitCode, timedOut, reportJson);
        var result = new ScriptResult(outcome, exitCode, timedOut, summary, Redaction.Apply(output.ToString()), hash, request.Declaration.Hash, request.Image,
            receipts.ToArray(), report, watch.ElapsedMilliseconds);
        await File.WriteAllTextAsync(Path.Combine(outputDirectory, "receipt.json"), Json.Encode(result with { Output = "" }), CancellationToken.None);
        return result;

        async Task DrainErrors()
        {
            var buffer = new char[2048]; int n;
            while ((n = await process.StandardError.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
                lock (sync) { if (output.Length < 128000) output.Append(buffer, 0, Math.Min(n, 128000 - output.Length)); }
        }
    }

    /// <summary>Exit code zero is necessary for a passed property but never sufficient: a valid report must assert it.</summary>
    public static (ScriptOutcome Outcome, ScriptReport? Report, string Summary) Classify(int exitCode, bool timedOut, string? reportJson)
    {
        if (timedOut) return (ScriptOutcome.Inconclusive, null, "Tempo esgotado; nenhuma conclusão sobre a propriedade.");
        if (exitCode is 125 or 126 or 127) return (ScriptOutcome.InfrastructureFailed, null, $"Falha do runtime de contêiner (exit {exitCode}).");
        ScriptReport? report = null;
        if (reportJson is not null)
            try { report = Json.Decode<ScriptReport>(reportJson); } catch (Exception ex) when (ex is JsonException or InvalidDataException) { }
        if (report is null || string.IsNullOrWhiteSpace(report.Summary))
            return (ScriptOutcome.Inconclusive, null, $"result.json ausente ou inválido (exit {exitCode}).");
        return report.Status switch
        {
            ScriptOutcome.PropertyPassed when exitCode == 0 => (ScriptOutcome.PropertyPassed, report, report.Summary),
            ScriptOutcome.PropertyPassed => (ScriptOutcome.Inconclusive, report, $"Relato de aprovação contradiz exit {exitCode}."),
            _ => (report.Status, report, report.Summary),
        };
    }
    private static async Task<string?> ReadLimitedLine(StreamReader reader, CancellationToken ct)
    {
        var line = new StringBuilder(); var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), ct) != 0)
        { if (buffer[0] == '\n') return line.ToString().TrimEnd('\r'); if (line.Length >= 65536) throw new InvalidDataException("Linha excede limite."); line.Append(buffer[0]); }
        return line.Length == 0 ? null : line.ToString();
    }
}
