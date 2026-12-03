using System.Text.Json;
namespace SpecEngine;

public sealed class InvariantVerifierMiddleware(LoopMiddlewareDefinition definition, string[]? hashIgnore) : ILoopMiddleware
{
 public string Name => "invariant-verifier";
 public Task OnAfterNodeAsync(LoopContext c, CancellationToken ct)
 {
  if (c.Node.Type != GraphNodeType.Agent || c.AgentResult is not { } result) return Task.CompletedTask;
  c.AuthorCorrections = Findings(c, result, c.CheckMemories(result.Memories, hashIgnore));
  if (c.AuthorCorrections.Length > 0)
  {
   c.AgentResult = result with { Verdict = Verdict.Repair, Findings = [.. result.Findings, .. c.AuthorCorrections] };
   foreach (var finding in c.AuthorCorrections)
    c.Store.Event(c.RunId, "InvariantRejected", new { node = c.Node.Id, finding.Id, finding.CriterionId, finding.Description }, c.Spec.Id);
  }
  return Task.CompletedTask;
 }
 /// <summary>Mesmas invariantes do pós-nó, avaliadas no engine_submit para o autor corrigir na própria sessão, sem gastar outra chamada do nó.</summary>
 public string[] Precheck(LoopContext c, AgentResult result) => [.. Findings(c, result, c.EvaluateMemories(result.Memories, hashIgnore)).Select(f => f.Description)];
 Finding[] Findings(LoopContext c, AgentResult result, CheckedMemory[] memories)
 {
  // Os títulos obrigatórios formam o contrato do handoff de quem escreve; papéis somente leitura (revisor) não o substituem.
  var headings = c.Role is { } role && !role.Capabilities.Contains(RoleCapability.Write) ? null : c.Manifest.HandoffHeadings;
  var findings = Findings(c.Workspace, c.Spec, result, headings, c.Role?.OutputSchemaId, c.Manifest, c.Graph, c.Role?.Id is "Architect" or "Analyst", memories).ToList();
  foreach (var error in LoopPlanner.SubmissionErrors(c))
  {
   var criterion = c.Spec.Criteria[0].Id;
   findings.Add(new("middleware-invariant-" + Identity.Text(criterion + "\n" + error)[..12], criterion, error, "engine_submit"));
  }
  return findings.DistinctBy(f => f.Id).ToArray();
 }
 public Finding[] Validate(string workspace, SpecDefinition spec, AgentResult result, string[]? headings = null, string? outputSchemaId = OutputSchemaRegistry.Default, Manifest? manifest = null, GraphDefinition? graph = null, bool allowPartialPass = false)
 {
  var catalog = File.Exists(Path.Combine(workspace, ".spec-engine", MemoryCatalog.FileName))
   ? new MemoryCatalog(new Store(workspace), workspace) : new MemoryCatalog(workspace);
  var memories = catalog.Check(spec.Id, "", "", result.Memories ?? [], workspace, new(hashIgnore, manifest?.AppendOnlySources, manifest), graph?.Id);
  return Findings(workspace, spec, result, headings, outputSchemaId, manifest, graph, allowPartialPass, memories);
 }
 Finding[] Findings(string workspace, SpecDefinition spec, AgentResult result, string[]? headings, string? outputSchemaId, Manifest? manifest, GraphDefinition? graph, bool allowPartialPass, CheckedMemory[] memories)
 {
  var findings = new List<Finding>();
  var schemaId = outputSchemaId ?? OutputSchemaRegistry.Default;
  foreach (var error in AgentSubmission.ResultErrors(spec, result, schemaId == OutputSchemaRegistry.Default && !allowPartialPass)) Add(error);
  foreach (var error in Engine.HandoffErrors(result.Handoff, schemaId == OutputSchemaRegistry.Default ? headings : null, definition.HandoffMaxBytes)) Add(error);
  if (schemaId != OutputSchemaRegistry.Default)
  {
   try { OutputSchemaRegistry.Validate(schemaId, result.Handoff, workspace, manifest, graph, spec); }
   catch (InvalidDataException ex) { Add(ex.Message); }
  }
  if (MemoryCatalog.BatchError(memories.Length) is { } limit) Add(limit);
  for (int i = 0; i < memories.Length; i++)
   foreach (var error in memories[i].Errors) Add($"memories[{i}]: {error}", memories[i].Record.ValidFor.FirstOrDefault(id => spec.Criteria.Any(c => c.Id == id)));
  foreach (var finding in result.Findings)
   foreach (var error in EvidenceErrors(workspace, finding.Evidence ?? "", manifest)) Add($"Finding {finding.Id}: {error}", finding.CriterionId);
  return findings.DistinctBy(f => f.Id).ToArray();

  void Add(string description, string? criterion = null)
  {
   var id = spec.Criteria.Any(c => c.Id == criterion) ? criterion! : spec.Criteria[0].Id;
   findings.Add(new("middleware-invariant-" + Identity.Text(id + "\n" + description)[..12], id, description, "engine_submit"));
  }
 }
 static IEnumerable<string> EvidenceErrors(string workspace, string evidence, Manifest? manifest)
 {
  var marker = 0;
  while ((marker = evidence.IndexOf("runs/", marker, StringComparison.Ordinal)) >= 0)
  {
   var start = evidence.LastIndexOfAny([' ', '\t', '\n', '\r', '(', ')', ',', ';', '"', '\''], marker) + 1;
   var end = evidence.IndexOfAny([' ', '\t', '\n', '\r', ',', ';', ')', '"', '\''], marker);
   var citation = end < 0 ? evidence[start..] : evidence[start..end]; var pieces = citation.Split('#', StringSplitOptions.RemoveEmptyEntries);
   marker = end < 0 ? evidence.Length : end;
   if (pieces.Length != 3 || !pieces[1].StartsWith("sha256=", StringComparison.Ordinal) || !pieces[2].StartsWith('/'))
   { yield return "Evidencia em runs/ exige caminho#sha256=<hex>#/json-pointer: " + citation; continue; }
   if (new SourceValidation(Manifest: manifest).Check(workspace, new(pieces[0], pieces[1][7..]), out var full) is { } problem) yield return problem;
   if (full is null) continue;
   string? error = null;
   try { using var document = JsonDocument.Parse(File.ReadAllText(full)); ResolvePointer(document.RootElement, pieces[2]); }
   catch (KeyNotFoundException ex) { error = ex.Message; }
   catch (JsonException) { error = "Evidência não contém um documento JSON válido."; }
   if (error is not null) yield return pieces[0] + ": " + error;
  }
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
  foreach (var target in definition.TargetPaths ?? c.Manifest.WritableRoots.Concat((c.Manifest.ExternalRoots ?? []).Where(r => r.Writable).Select(r => "@" + r.Name)))
  {
   var full = Paths.Resolve(c.Manifest, target); if (!Directory.Exists(full) && !File.Exists(full)) continue;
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
   engineWrites ??= ExternalEdits.EngineWrites(c.Store, c.Workspace, c.Manifest);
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
