using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace ReportServer;

public sealed record ControlResult(bool Started, int? ProcessId, int? ExitCode, string Summary, string LogPath);
public sealed partial class ControlRunner(string workspace, string cli, string manifest)
{
 private static readonly HashSet<string> RunCommands = ["run", "run-all", "run-objective", "loop"];
 private readonly ConcurrentDictionary<int, Process> _processes = new();
 private readonly SemaphoreSlim _auditLock = new(1, 1);
 public async Task<ControlResult> ExecuteAsync(string action, JsonElement body, CancellationToken cancellationToken)
 {
  try
  {
   var allowed = action switch
   {
    "run" => new[] { "command", "specId", "scope", "objectiveId", "from", "to", "noWeb" }, "stop" => new[] { "pid", "processId" }, "approve-loop" => Array.Empty<string>(),
    "split" => new[] { "action", "specId" }, "reconcile-writes" => new[] { "specId" }, "authority-amendment" => new[] { "action", "proposalId" }, "harness-rollback" => new[] { "hash" },
    _ => throw new ArgumentException("Acao de controle desconhecida.")
   };
   var values = ReadBody(body, allowed);
   if (action == "run")
   {
    var command = Required(values, "command"); if (!RunCommands.Contains(command)) throw new ArgumentException("Subcomando de execucao nao permitido.");
    var started = await StartAsync(action, values, BuildRun(command, values), cancellationToken);
    await AuditAsync(action, values, null, $"Processo {started.ProcessId} iniciado; log {started.LogPath}", cancellationToken); return started;
   }
   if (action == "stop")
   {
    var pid = int.Parse(Required(values, values.ContainsKey("pid") ? "pid" : "processId"));
    if (!_processes.TryGetValue(pid, out var process) || process.HasExited) throw new ArgumentException("PID nao pertence a um processo iniciado por este ReportServer.");
    process.CloseMainWindow();
    try { await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (TimeoutException) { if (!process.HasExited) process.Kill(entireProcessTree: false); }
    await AuditAsync(action, values, process.HasExited ? process.ExitCode : 130, "Sinal de parada enviado ao PID rastreado.", cancellationToken);
    return new(false, pid, process.HasExited ? process.ExitCode : 130, "Sinal de parada enviado.", "");
   }
   var arguments = action switch
   {
    "approve-loop" => new[] { "loop-approve", manifest }, "split" => SplitArguments(values),
    "reconcile-writes" => ["reconcile-writes", manifest, Identifier(values, "specId")],
    "authority-amendment" => AuthorityArguments(values), "harness-rollback" => ["harness-archive", manifest, "rollback", Identifier(values, "hash")],
    _ => throw new ArgumentException("Acao de controle desconhecida.")
   };
   var result = await RunToCompletionAsync(arguments, cancellationToken); await AuditAsync(action, values, result.ExitCode, result.Summary, cancellationToken); return result;
  }
  catch (Exception error) when (error is ArgumentException or FormatException or InvalidDataException)
  {
   var parameters = new Dictionary<string, string>();
   if (body.ValueKind == JsonValueKind.Object) foreach (var property in body.EnumerateObject()) parameters[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.GetRawText();
   await AuditAsync(action, parameters, 400, error.Message, cancellationToken); throw new ArgumentException(error.Message, error);
  }
 }
 private string[] SplitArguments(Dictionary<string, string> values) { var operation = Required(values, "action"); if (operation is not ("approve" or "discard")) throw new ArgumentException("Acao de split deve ser approve ou discard."); return [operation == "approve" ? "approve-split" : "discard-split", manifest, Identifier(values, "specId")]; }
 private string[] AuthorityArguments(Dictionary<string, string> values) { var operation = Required(values, "action"); if (operation is not ("approve" or "reject")) throw new ArgumentException("Acao deve ser approve ou reject."); return ["authority-amendment", manifest, operation, Identifier(values, "proposalId")]; }
 private string[] BuildRun(string command, Dictionary<string, string> values)
 {
  var args = new List<string> { command, manifest };
  switch (command) { case "run": args.Add(Identifier(values, "specId")); args.Add(Identifier(values, "scope")); break; case "run-all": args.Add(Identifier(values, "scope")); if (values.ContainsKey("from")) args.AddRange(["--from", Identifier(values, "from")]); if (values.ContainsKey("to")) args.AddRange(["--to", Identifier(values, "to")]); break; case "run-objective": args.Add(Identifier(values, "objectiveId")); break; }
  if (values.TryGetValue("noWeb", out var noWeb)) { if (!bool.TryParse(noWeb, out var disabled)) throw new ArgumentException("noWeb deve ser booleano."); if (disabled) args.Add("--no-web"); }
  return [.. args];
 }
 private async Task<ControlResult> StartAsync(string action, Dictionary<string, string> parameters, string[] arguments, CancellationToken cancellationToken)
 {
  var directory = Path.Combine(workspace, ".spec-engine", "control-logs"); Directory.CreateDirectory(directory);
  var log = Path.Combine(directory, $"{DateTimeOffset.UtcNow:yyyyMMddTHHmmssfffffff}-{Guid.NewGuid():N}.log"); await File.WriteAllTextAsync(log, "", cancellationToken);
  var process = Process.Start(StartInfo(arguments)) ?? throw new InvalidOperationException("Nao foi possivel iniciar a CLI."); _processes[process.Id] = process;
  _ = ObserveAsync(action, parameters, process, log, process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
  return new(true, process.Id, null, "Processo iniciado e supervisionado por PID.", Path.GetRelativePath(workspace, log).Replace('\\', '/'));
 }
 private async Task ObserveAsync(string action, Dictionary<string, string> parameters, Process process, string log, Task<string> stdout, Task<string> stderr)
 {
  try { await process.WaitForExitAsync(); var text = await stdout + "\n" + await stderr; await File.WriteAllTextAsync(log, text, new UTF8Encoding(false)); await AuditAsync(action + ":completed", parameters, process.ExitCode, "Processo rastreado encerrado.", CancellationToken.None); }
  finally { _processes.TryRemove(process.Id, out _); process.Dispose(); }
 }
 private async Task<ControlResult> RunToCompletionAsync(string[] arguments, CancellationToken cancellationToken)
 {
  using var process = Process.Start(StartInfo(arguments)) ?? throw new InvalidOperationException("Nao foi possivel iniciar a CLI."); var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken); var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
  await process.WaitForExitAsync(cancellationToken); var output = ((await stdout) + "\n" + (await stderr)).Trim(); return new(false, process.Id, process.ExitCode, output.Length > 2000 ? output[^2000..] : output, "");
 }
 private ProcessStartInfo StartInfo(string[] arguments) { var info = new ProcessStartInfo("dotnet") { WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }; info.ArgumentList.Add(cli); foreach (var argument in arguments) info.ArgumentList.Add(argument); return info; }
 private async Task AuditAsync(string action, Dictionary<string, string> parameters, int? exitCode, string summary, CancellationToken cancellationToken)
 {
  var path = Path.Combine(workspace, ".spec-engine", "control-audit.jsonl"); Directory.CreateDirectory(Path.GetDirectoryName(path)!); var row = JsonSerializer.Serialize(new { timestamp = DateTimeOffset.UtcNow, action, parameters, exitCode, summary });
  await _auditLock.WaitAsync(cancellationToken); try { await File.AppendAllTextAsync(path, row + Environment.NewLine, new UTF8Encoding(false), cancellationToken); } finally { _auditLock.Release(); }
 }
 private static Dictionary<string, string> ReadBody(JsonElement body, string[] allowed)
 {
  if (body.ValueKind != JsonValueKind.Object) throw new ArgumentException("Corpo JSON deve ser um objeto."); var result = new Dictionary<string, string>(StringComparer.Ordinal);
  foreach (var property in body.EnumerateObject()) { if (!allowed.Contains(property.Name, StringComparer.Ordinal)) throw new ArgumentException("Parametro nao permitido: " + property.Name); var value = property.Value.ValueKind switch { JsonValueKind.String => property.Value.GetString() ?? "", JsonValueKind.Number => property.Value.GetRawText(), JsonValueKind.True or JsonValueKind.False => property.Value.GetBoolean().ToString().ToLowerInvariant(), _ => throw new ArgumentException("Parametro deve ser escalar: " + property.Name) }; result.Add(property.Name, value); }
  return result;
 }
 private static string Required(Dictionary<string, string> values, string name) => values.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException("Parametro obrigatorio: " + name);
 private static string Identifier(Dictionary<string, string> values, string name) { var value = Required(values, name); if (!IdentifierPattern().IsMatch(value)) throw new ArgumentException("Identificador invalido: " + name); return value; }
 [GeneratedRegex("^[A-Za-z0-9._-]+$")] private static partial Regex IdentifierPattern();
}
