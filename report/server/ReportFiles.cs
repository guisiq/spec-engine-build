using System.Text;
using System.Text.RegularExpressions;
namespace ReportServer;
public sealed record ReportFileResponse(string Path, string Text, long LastModified);
public sealed record ReportSnapshotResponse(DateTimeOffset ReadAt, IReadOnlyList<ReportFileResponse> Workspace, IReadOnlyList<ReportFileResponse> Sessions);
public interface IReportFiles { Task<ReportSnapshotResponse> ReadAsync(CancellationToken cancellationToken); }
public sealed partial class ReportFiles(string workspace, string? sessions) : IReportFiles
{
 private readonly SemaphoreSlim _readLock = new(1, 1);
 private readonly Dictionary<string, (long Stamp, long Size, ReportFileResponse File)> _cache = new(StringComparer.OrdinalIgnoreCase);
 public async Task<ReportSnapshotResponse> ReadAsync(CancellationToken cancellationToken)
 {
  await _readLock.WaitAsync(cancellationToken);
  try
  {
   var project = new List<ReportFileResponse>(); var sessionFiles = new List<ReportFileResponse>(); var executions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
   foreach (var name in new[] { ".spec-engine/journal.jsonl", ".spec-engine/control-audit.jsonl", ".spec-engine/loop.json", ".spec-engine/owned-writes.json", ".spec-engine/authority-amendments.jsonl" }) await Add(workspace, name, project, cancellationToken);
   foreach (var name in new[] { "orchestrator/manifest.json", "manifest.json" }) await AddManifest(workspace, name, project, cancellationToken);
   foreach (var name in new[] { "archive.jsonl", "active.json", "rollbacks.jsonl" }) await Add(workspace, Path.Combine(".spec-engine", "harness-archive", name), project, cancellationToken);
   foreach (var snapshot in Files(Path.Combine(workspace, ".spec-engine", "harness-archive", "snapshots"), "*.json")) await Add(workspace, Path.GetRelativePath(workspace, snapshot), project, cancellationToken);
   foreach (var trace in RecursiveFiles(Path.Combine(workspace, ".spec-engine", "traces"))) if (trace.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || trace.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) await Add(workspace, Path.GetRelativePath(workspace, trace), project, cancellationToken);
   foreach (var spec in Directories(Path.Combine(workspace, ".spec-engine", "specs")))
   {
    var statePath = Path.GetRelativePath(workspace, Path.Combine(spec, "state.json")); project.Add(await Read(workspace, statePath, cancellationToken) ?? new(statePath.Replace('\\', '/'), "null", 0));
    foreach (var name in new[] { "credits.jsonl", "progress.jsonl", "split-proposal.json", "authority-amendments.jsonl", "pending-approvals.jsonl", "commits.json", "graph-completion.json", "graph-split.json" }) await Add(workspace, Path.GetRelativePath(workspace, Path.Combine(spec, name)), project, cancellationToken);
    foreach (var run in Directories(Path.Combine(spec, "runs"))) { executions.Add(Path.GetFileName(run)); foreach (var name in new[] { "envelope.json", "verification.json", "result.json" }) await Add(workspace, Path.GetRelativePath(workspace, Path.Combine(run, name)), project, cancellationToken); }
   }
   foreach (var research in Directories(Path.Combine(workspace, "research")))
   {
    await AddManifest(workspace, Path.GetRelativePath(workspace, Path.Combine(research, "orchestrator", "manifest.json")), project, cancellationToken);
    await AddRuns(Path.Combine(research, "runs"), project, cancellationToken);
   }
   await AddRuns(Path.Combine(workspace, "runs"), project, cancellationToken);
   foreach (var runtime in Directories(Path.Combine(workspace, ".spec-engine", "runtime"))) if (Path.GetFileName(runtime) != "probe-mcp") executions.Add(Path.GetFileName(runtime));
   if (sessions is not null) foreach (var session in Directories(sessions))
   {
    var yaml = await Read(sessions, Path.Combine(Path.GetFileName(session), "workspace.yaml"), cancellationToken); if (yaml is null) continue;
    var cwd = CwdPattern().Match(yaml.Text); if (!cwd.Success || !executions.Contains(cwd.Groups[1].Value.Trim())) continue;
    var events = await Read(sessions, Path.Combine(Path.GetFileName(session), "events.jsonl"), cancellationToken); if (events is null) continue;
    sessionFiles.Add(yaml); sessionFiles.Add(events);
   }
   return new(DateTimeOffset.UtcNow, project, sessionFiles);
  }
  finally { _readLock.Release(); }
 }
 private static IEnumerable<string> Directories(string path) => Directory.Exists(path) ? Directory.EnumerateDirectories(path).Where(directory => (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0) : [];
 private static IEnumerable<string> Files(string path, string pattern) => Directory.Exists(path) ? Directory.EnumerateFiles(path, pattern).Where(file => (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) : [];
 private static IEnumerable<string> RecursiveFiles(string path)
 {
  if (!Directory.Exists(path)) yield break; var pending = new Stack<string>(); pending.Push(path);
  while (pending.Count != 0) { var directory = pending.Pop(); foreach (var file in Files(directory, "*")) yield return file; foreach (var child in Directories(directory)) pending.Push(child); }
 }
 // runs/ de um projeto de pesquisa: eventos do gate, experimentos e os logs padronizados dos últimos gates (runs/gates/<gateRun>/).
 private async Task AddRuns(string runs, List<ReportFileResponse> output, CancellationToken cancellationToken)
 {
  if (!Directory.Exists(runs)) return;
  foreach (var name in new[] { "gate-events.jsonl", "registry.jsonl" }) await Add(workspace, Path.GetRelativePath(workspace, Path.Combine(runs, name)), output, cancellationToken);
  foreach (var experiment in Directories(runs).Where(directory => Path.GetFileName(directory) != "gates")) foreach (var run in Directories(experiment)) foreach (var name in new[] { "stdout.log", "progress.json", "result.json" }) await Add(workspace, Path.GetRelativePath(workspace, Path.Combine(run, name)), output, cancellationToken);
  foreach (var gate in Directories(Path.Combine(runs, "gates")).Order(StringComparer.Ordinal).TakeLast(15))
   foreach (var file in Files(gate, "*").Where(file => file.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))) await Add(workspace, Path.GetRelativePath(workspace, file), output, cancellationToken);
 }
 private async Task Add(string root, string relative, List<ReportFileResponse> output, CancellationToken cancellationToken) { var file = await Read(root, relative, cancellationToken); if (file is not null) output.Add(file); }
 // Manifesto e seus fragmentos semânticos (manifest.<x>.json / <x>.manifest.json); o relatório mescla com as regras de ManifestSources.
 private async Task AddManifest(string root, string relative, List<ReportFileResponse> output, CancellationToken cancellationToken)
 {
  var before = output.Count; await Add(root, relative, output, cancellationToken); if (output.Count == before) return;
  var folder = Path.GetDirectoryName(relative) ?? ""; var name = Path.GetFileName(relative); var stem = Path.GetFileNameWithoutExtension(name); var extension = Path.GetExtension(name);
  foreach (var file in Files(Path.Combine(root, folder), "*" + extension).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
  {
   var baseName = Path.GetFileNameWithoutExtension(file);
   if (file != name && (baseName.StartsWith(stem + ".", StringComparison.Ordinal) || baseName.EndsWith("." + stem, StringComparison.Ordinal))) await Add(root, Path.Combine(folder, file), output, cancellationToken);
  }
 }
 private async Task<ReportFileResponse?> Read(string root, string relative, CancellationToken cancellationToken)
 {
  var full = Path.GetFullPath(Path.Combine(root, relative)); var check = root;
  foreach (var part in Path.GetRelativePath(root, full).Split(Path.DirectorySeparatorChar)) { if (part == "..") throw new IOException("Caminho fora da raiz configurada."); check = Path.Combine(check, part); if (!Path.Exists(check)) return null; if ((File.GetAttributes(check) & FileAttributes.ReparsePoint) != 0) throw new IOException("Links de arquivos nao sao permitidos no relatorio."); }
  var info = new FileInfo(full); var stamp = info.LastWriteTimeUtc.Ticks; if (_cache.TryGetValue(full, out var cached) && cached.Stamp == stamp && cached.Size == info.Length) return cached.File;
  string text; if (info.Name == "result.json") text = "{}";
  else { await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan); var max = info.Name == "stdout.log" ? 6000 : info.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase) ? 400000 : long.MaxValue; var tail = stream.Length > max; if (tail) stream.Seek(-max, SeekOrigin.End); using var reader = new StreamReader(stream, Encoding.UTF8); text = await reader.ReadToEndAsync(cancellationToken); if (tail) text = "...\n" + text[(text.IndexOf('\n') + 1)..]; }
  var result = new ReportFileResponse(relative.Replace('\\', '/'), text, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds()); _cache[full] = (stamp, info.Length, result); return result;
 }
 [GeneratedRegex(@"^cwd:.*[\\/]\.spec-engine[\\/]runtime[\\/]([^\\/\r\n]+)", RegexOptions.Multiline | RegexOptions.IgnoreCase)] private static partial Regex CwdPattern();
}
