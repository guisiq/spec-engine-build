using System.Text.Json;
namespace SpecEngine;

public sealed class InvariantVerifierMiddleware(LoopMiddlewareDefinition definition, string[]? hashIgnore) : ILoopMiddleware
{
 public string Name => "invariant-verifier";
 public Task OnAfterNodeAsync(LoopContext c, CancellationToken ct)
 {
  if (c.Node.Type != GraphNodeType.Agent || c.AgentResult is not { } result) return Task.CompletedTask;
  try { Validate(c.Workspace, c.Spec, result, c.Manifest.HandoffHeadings, c.Role?.OutputSchemaId, c.Manifest, c.Graph, c.Manifest.Execution?.Mode == ExecutionMode.Graph && (c.Role?.Id is "Architect" or "Analyst")); }
  catch (InvalidDataException ex)
  {
   var finding = new Finding("middleware-invariant-" + Identity.Text(ex.Message)[..12], c.Spec.Criteria[0].Id, ex.Message, c.Node.Id);
   c.AgentResult = result with { Verdict = Verdict.Repair, Findings = result.Findings.Append(finding).ToArray() };
   c.Store.Event(c.RunId, "InvariantRejected", new { node = c.Node.Id, finding.Id, finding.CriterionId, finding.Description }, c.Spec.Id);
  }
  return Task.CompletedTask;
 }
 public void Validate(string workspace, SpecDefinition spec, AgentResult result, string[]? headings = null, string? outputSchemaId = "agent-result-v3", Manifest? manifest = null, GraphDefinition? graph = null, bool allowPartialPass = false)
 {
  var valid = spec.Criteria.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
  if (result.CoveredCriteria.Any(id => !valid.Contains(id)) || result.CoveredCriteria.Distinct(StringComparer.Ordinal).Count() != result.CoveredCriteria.Length)
   throw new InvalidDataException("coveredCriteria contem criterios desconhecidos ou duplicados.");
  if (result.Findings.Any(f => !valid.Contains(f.CriterionId))) throw new InvalidDataException("Finding referencia criterionId inexistente.");
  if (System.Text.Encoding.UTF8.GetByteCount(result.Handoff) > definition.HandoffMaxBytes) throw new InvalidDataException("Handoff excede o limite configurado.");
  var schemaId = outputSchemaId ?? "agent-result-v3";
  if (schemaId != "agent-result-v3")
  {
   OutputSchemaRegistry.Validate(schemaId, result.Handoff, workspace, manifest, graph, spec);
  }
  else
  {
   if (result.Verdict == Verdict.Pass && !allowPartialPass && spec.Criteria.Any(c => !result.CoveredCriteria.Contains(c.Id))) throw new InvalidDataException("Pass exige cobertura de todos os criterios.");
   Engine.ValidateHandoff(result.Handoff, headings);
  }
  foreach (var source in (result.Memories ?? []).SelectMany(m => m.Sources)) ValidateSource(workspace, source);
  foreach (var finding in result.Findings) ValidateEvidence(workspace, finding.Evidence);
 }
 void ValidateEvidence(string workspace, string evidence)
 {
  var marker = 0;
  while ((marker = evidence.IndexOf("runs/", marker, StringComparison.Ordinal)) >= 0)
  {
   var start = evidence.LastIndexOfAny([' ', '\t', '\n', '\r', '(', '"', '\''], marker) + 1;
   var end = evidence.IndexOfAny([' ', '\t', '\n', '\r', ',', ';', ')', '"', '\''], marker);
   var citation = end < 0 ? evidence[start..] : evidence[start..end]; var pieces = citation.Split('#', StringSplitOptions.RemoveEmptyEntries);
   if (pieces.Length < 3 || !pieces[1].StartsWith("sha256=", StringComparison.Ordinal) || !pieces[2].StartsWith('/'))
    throw new InvalidDataException("Evidencia em runs/ exige caminho#sha256=<hex>#/json-pointer.");
   var full = Paths.Inside(workspace, pieces[0]);
   if (!File.Exists(full)) throw new InvalidDataException("Evidencia inexistente: " + pieces[0]);
   if (!Identity.FileHash(full).Equals(pieces[1][7..], StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("SHA-256 da evidencia nao corresponde: " + pieces[0]);
   try { using var document = JsonDocument.Parse(File.ReadAllText(full)); ResolvePointer(document.RootElement, pieces[2]); }
   catch (KeyNotFoundException ex) { throw new InvalidDataException(ex.Message); }
   marker += Math.Max(1, citation.Length);
  }
 }
 void ValidateSource(string workspace, SourceRef source)
 {
  if (IsHashIgnored(source.Path)) return;
  var full = Paths.Inside(workspace, source.Path);
  if (!File.Exists(full) || !Identity.FileHash(full).Equals(source.Hash, StringComparison.OrdinalIgnoreCase))
   throw new InvalidDataException("Fonte citada inexistente ou com SHA-256 divergente: " + source.Path);
 }
 bool IsHashIgnored(string path)
 {
  if (hashIgnore is null || hashIgnore.Length == 0) return false;
  var normalized = path.Replace('\\', '/');
  var fileName = Path.GetFileName(normalized);
  var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
  return hashIgnore.Any(pattern =>
   System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, normalized) ||
   System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, fileName) ||
   segments.Any(segment => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, segment)));
 }
 static JsonElement ResolvePointer(JsonElement element, string pointer)
 {
  foreach (var raw in pointer.Split('/').Skip(1))
  {
   var token = raw.Replace("~1", "/").Replace("~0", "~");
   if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(token, out var property)) element = property;
   else if (element.ValueKind == JsonValueKind.Array && int.TryParse(token, out var index) && index >= 0 && index < element.GetArrayLength()) element = element[index];
   else throw new KeyNotFoundException("JSON Pointer inexistente: " + pointer);
  }
  return element;
 }
}

public sealed class CooperativeDeadlineMiddleware : ILoopMiddleware
{
 readonly int heartbeatTimeoutSeconds;
 public CooperativeDeadlineMiddleware() : this(new("cooperative-deadline")) { }
 public CooperativeDeadlineMiddleware(LoopMiddlewareDefinition definition) => heartbeatTimeoutSeconds = definition.HeartbeatTimeoutSeconds;
 public string Name => "cooperative-deadline";
 public Task OnAfterNodeAsync(LoopContext c, CancellationToken ct)
 {
  var paused = c.GateResults?.Where(r => r.ExitCode == 3).ToArray();
  if (paused is { Length: > 0 })
  {
   c.Outcome = LoopOutcome.PausedByDeadline;
   var monitor = new GateHeartbeatMonitor();
   var states = paused.Select(r => new { r.Id, state = monitor.Inspect(c.Workspace, r, DateTimeOffset.UtcNow, heartbeatTimeoutSeconds) }).ToArray();
   c.Store.Event(c.RunId, "GateHeartbeatChecked", new { node = c.Node.Id, timeoutSeconds = heartbeatTimeoutSeconds, states }, c.Spec.Id);
  }
  return Task.CompletedTask;
 }
 public LoopOutcome Interpret(CommandResult[] results) => results.Any(r => r.ExitCode == 3) ? LoopOutcome.PausedByDeadline : LoopOutcome.Active;
}
public sealed class GateHeartbeatMonitor
{
 public GateHeartbeatState Inspect(string workspace, CommandResult result, DateTimeOffset now, int timeoutSeconds)
 {
  if (result.ExitCode != 3) return result.TimedOut ? GateHeartbeatState.Stalled : GateHeartbeatState.Finished;
  var progress = Path.Combine(workspace, "progress.json");
  if (File.Exists(progress) && now - File.GetLastWriteTimeUtc(progress) <= TimeSpan.FromSeconds(timeoutSeconds)) return GateHeartbeatState.Active;
  var matches = System.Text.RegularExpressions.Regex.Matches(result.Output, @"\[PROGRESSO\]\s*(?<n>\d+)\s*/\s*(?<m>\d+)");
  if (matches.Count != 0)
  {
   var last = matches[matches.Count - 1];
   if (int.TryParse(last.Groups["n"].Value, out var n) && int.TryParse(last.Groups["m"].Value, out var m) && m > 0 && n >= 0 && n <= m) return GateHeartbeatState.Active;
  }
  return GateHeartbeatState.Stalled;
 }
}
public enum GateHeartbeatState { Active, Finished, Stalled }

public sealed class CleanWorktreePreCommitMiddleware(LoopMiddlewareDefinition definition) : ILoopMiddleware
{
 public string Name => "clean-worktree";
 public async Task OnBeforeNodeAsync(LoopContext c, CancellationToken ct)
 {
  if (c.Node.Type != GraphNodeType.Agent || c.Role is not { Capabilities: var capabilities } || !capabilities.Contains(RoleCapability.Write)) return;
  HashSet<string>? engineWrites = null;
  foreach (var target in definition.TargetPaths ?? c.Manifest.WritableRoots)
  {
   var full = Paths.Inside(c.Workspace, target); if (!Directory.Exists(full) && !File.Exists(full)) continue;
   var directory = Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
   var inside = await Processes.RunAsync(new("git-inside-work-tree", "git", ["rev-parse", "--is-inside-work-tree"], 30), directory, ct);
   if (inside.TimedOut) throw new TimeoutException("Pre-checagem Git excedeu o prazo para " + target);
   if (inside.ExitCode != 0 || !inside.Output.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) continue;
   var repository = await Processes.RunAsync(new("git-repository", "git", ["rev-parse", "--show-toplevel"], 30), directory, ct);
   if (repository.ExitCode != 0 || repository.TimedOut) throw new InvalidOperationException("Pre-checagem Git falhou para " + target);
   var repo = Path.GetFullPath(repository.Output.Trim()); var relative = Path.GetRelativePath(repo, full);
   var result = await Processes.RunAsync(new("git-status", "git", ["-c", "core.quotepath=true", "status", "--porcelain=v1", "--untracked-files=all", "--", relative], 30), repo, ct);
   if (result.ExitCode != 0 || result.TimedOut) throw new InvalidOperationException("Pre-checagem Git falhou para " + target);
   if (result.Output.Trim().Length == 0) continue;
   engineWrites ??= ExternalEdits.EngineWrites(c.Store, c.Workspace);
   var external = ExternalEdits.DirtyPaths(repo, result.Output).Where(path => !engineWrites.Contains(path))
    .Select(path => Path.GetRelativePath(c.Workspace, path).Replace('\\', '/')).Distinct(StringComparer.Ordinal).ToArray();
   if (external.Length == 0) continue;
   if (!ExternalEdits.Tolerated(c.Manifest))
    throw new InvalidOperationException("Arvore suja antes do no de escrita: " + target + " (alteracoes externas: " + string.Join(", ", external.Take(5)) + (external.Length > 5 ? ", ..." : "") + ")");
   c.Store.Event(c.RunId, "ExternalEditDetected", new { source = Name, node = c.Node.Id, target, total = external.Length, files = external.Take(50).ToArray() }, c.Spec.Id);
  }
 }
 public async Task ReconcileAsync(Manifest manifest, SpecDefinition spec, Store store, string executionId, CancellationToken ct)
 {
  await CompletionCommit.ReconcileWritesAsync(manifest, spec, store, executionId, ct);
  if (!manifest.AutoCommit) return;
  await CompletionCommit.ApplyAsync(manifest, spec, store, executionId, ct);
 }
 public Task OnBeforeCommitAsync(LoopContext c, CancellationToken ct) => ReconcileAsync(c.Manifest, c.Spec, c.Store, c.RunId, ct);
}
