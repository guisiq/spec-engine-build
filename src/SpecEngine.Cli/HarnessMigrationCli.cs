using SpecEngine;

namespace SpecEngine.Cli;

public static class HarnessMigrationCli
{
 public static async Task<bool> TryRunAsync(string[] args, CancellationToken ct)
 {
  if (args.Length == 0 || args[0] is not ("graph-validate" or "run-objective" or "harness-archive" or "reconcile-writes")) return false;
  if (args.Length < 2) throw new ArgumentException("Manifesto obrigatorio.");
  var original = Engine.Load(args[1]); var manifest = LegacyManifestAdapter.Adapt(original); Engine.Validate(manifest);
  switch (args[0])
  {
   case "graph-validate":
    if (args.Length != 2) throw new ArgumentException("Uso: graph-validate <manifest.json>");
    Console.WriteLine(Json.Encode(new { ok = true, legacy = LegacyManifestAdapter.IsLegacy(original), roleSets = manifest.RoleSets?.Select(set => new { set.Id, roles = set.Roles.Select(role => role.Id) }), graphs = manifest.Graphs?.Select(Topology), objectives = manifest.Objectives, metaPolicy = manifest.MetaPolicy })); return true;
   case "run-objective":
    if (args.Length is not (3 or 4) || args.Length == 4 && args[3] != "--no-web") throw new ArgumentException("Uso: run-objective <manifest.json> <objective-id> [--no-web]");
    var objective = (manifest.Objectives ?? []).SingleOrDefault(item => item.Id == args[2]) ?? throw new InvalidDataException("Objetivo nao declarado: " + args[2] + ".");
    var executor = new GraphExecutor(new CopilotRunner(manifest, !args.Contains("--no-web")), new ProcessVerifier());
    var results = await new ObjectiveScheduler(executor, manifest.Parallelism).ExecuteAsync(manifest, objective.Id, ct); GraphExecutionResult? post = null;
    if (results.Values.All(Succeeded) && objective.PostObjectiveGraph is not null) post = await executor.ExecuteAsync(manifest, objective.PostObjectiveGraph, manifest.Specs.Single(spec => spec.Id == objective.Specs[0]), ct);
    Console.WriteLine(Json.Encode(new { objective = objective.Id, results, postObjective = post })); Environment.ExitCode = results.Values.All(Succeeded) && (post is null || Succeeded(post)) ? 0 : 1; return true;
   case "harness-archive":
    if (args.Length is < 2 or > 4) throw new ArgumentException("Uso: harness-archive <manifest.json> [list|frontier|rollback <hash>]");
    var archive = new HarnessArchive(manifest.Workspace); var command = args.Length == 2 ? "list" : args[2];
    object output = command switch { "list" => archive.List(), "frontier" => archive.Frontier(), "rollback" when args.Length == 4 => HarnessArchiveMigration.Rollback(archive, manifest.Workspace, args[3]), _ => throw new ArgumentException("Subcomando de harness-archive invalido.") };
    Console.WriteLine(Json.Encode(output)); return true;
   case "reconcile-writes":
    if (args.Length != 3) throw new ArgumentException("Uso: reconcile-writes <manifest.json> <spec-id>");
    var spec = manifest.Specs.SingleOrDefault(item => item.Id == args[2]) ?? throw new InvalidDataException("Spec nao declarada: " + args[2] + ".");
    var store = new Store(manifest.Workspace);
    using (store.Lock("spec/" + spec.Id))
    {
     var before = store.Read<OwnedWrite[]>(spec.Id, CompletionCommit.WritesFile) ?? [];
     var after = await CompletionCommit.ReconcileWritesAsync(manifest, spec, store, "reconcile-cli", ct);
     store.Event("reconcile-cli", "OwnedWritesReconciledByCli", new { spec = spec.Id, before = before.Length, remaining = after.Length }, spec.Id);
     if (after.Length != 0) throw new InvalidOperationException("Ainda existem escritas pendentes que nao puderam ser reconciliadas sem reexecutar a spec.");
     var completed = before.Length > 0 && TryComplete(manifest, spec, store);
     Console.WriteLine(Json.Encode(new { spec = spec.Id, reconciled = before, remaining = after, completed, phase = store.Read<RunState>(spec.Id, "state.json")?.Phase }));
    }
    return true;
   default: return false;
  }
 }
 private static bool Succeeded(GraphExecutionResult result) => result.NodeResults.LastOrDefault()?.Verdict is Verdict.Pass or null && result.NodeResults.Where(node => node.GateOk.HasValue).All(node => node.GateOk == true);
 private static bool TryComplete(Manifest manifest, SpecDefinition spec, Store store)
 {
  var state = store.Read<RunState>(spec.Id, "state.json"); if (state?.Phase != Phase.Blocked || state.ContentHash is null || state.ReviewExecutionId is null) return false;
  var exclusions = (manifest.SnapshotExclude ?? []).Concat(manifest.HashIgnore ?? []).ToArray(); if (Identity.Workspace(manifest.Workspace, exclusions) != state.ContentHash) throw new InvalidOperationException("Conteudo divergiu da identidade revisada; conclusao recusada.");
  var completedReview = store.Journal().FirstOrDefault(entry => entry.ExecutionId == state.ReviewExecutionId && entry.Kind == "AgentCompleted" && entry.SpecId == spec.Id); if (completedReview is null) return false;
  var reviewPath = Path.Combine(store.SpecDir(spec.Id), "runs", state.ReviewExecutionId, "result.json"); if (!File.Exists(reviewPath)) return false;
  var review = Json.Decode<AgentResult>(File.ReadAllText(reviewPath)); if (review.Verdict != Verdict.Pass || review.Findings.Length != 0 || spec.Criteria.Any(c => !review.CoveredCriteria.Contains(c.Id))) return false;
  var candidates = store.Journal().Where(entry => entry.SpecId == spec.Id && entry.Kind == "AgentCompleted" && (entry.Data.GetProperty("role").GetString() is "Implementer" or "Repairer") && entry.At <= completedReview.At).OrderByDescending(entry => entry.At);
  AgentResult? implementation = null;
  foreach (var candidate in candidates) { var path = Path.Combine(store.SpecDir(spec.Id), "runs", candidate.ExecutionId, "result.json"); if (!File.Exists(path)) continue; var result = Json.Decode<AgentResult>(File.ReadAllText(path)); if (result.Verdict == Verdict.Pass && result.Findings.Length == 0 && spec.Criteria.All(c => result.CoveredCriteria.Contains(c.Id))) { implementation = result; break; } }
  if (implementation is null) return false;
  Engine.ValidateHandoff(implementation.Handoff, manifest.HandoffHeadings);
  var handoff = Path.Combine(store.SpecDir(spec.Id), "handoff.md"); Store.Atomic(handoff, implementation.Handoff);
  var hash = Engine.ContractHash(manifest, spec); store.Write(spec.Id, "done.json", new Completion(spec.Id, state.ContentHash, hash, Identity.FileHash(handoff), state.ReviewExecutionId, DateTimeOffset.UtcNow));
  store.Event("reconcile-cli", "CompletionReconciled", new { spec = spec.Id, state.ContentHash, reviewExecutionId = state.ReviewExecutionId }, spec.Id);
  store.Write(spec.Id, "state.json", state with { Phase = Phase.Done, Findings = [], Message = "Conclusao reconciliada apos commit humano identico.", At = DateTimeOffset.UtcNow }); return true;
 }
 private static object Topology(GraphDefinition graph)
 {
  var incoming = graph.Edges.GroupBy(edge => edge.To).ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal); var queue = new Queue<string>(graph.Nodes.Where(node => !incoming.ContainsKey(node.Id)).Select(node => node.Id)); var ordered = new List<string>(); var degrees = graph.Nodes.ToDictionary(node => node.Id, node => incoming.GetValueOrDefault(node.Id), StringComparer.Ordinal);
  while (queue.Count > 0) { var node = queue.Dequeue(); ordered.Add(node); foreach (var edge in graph.Edges.Where(item => item.From == node)) { degrees[edge.To]--; if (degrees[edge.To] == 0) queue.Enqueue(edge.To); } }
  return new { graph.Id, graph.RoleSet, graph.EntryNode, graph.TerminalNodes, nodes = graph.Nodes.Length, edges = graph.Edges.Length, topological = ordered };
 }
}
public static class HarnessArchiveMigration
{
 public static HarnessSnapshot Rollback(HarnessArchive archive, string workspace, string hash)
 {
  var snapshot = archive.Read(hash) ?? throw new InvalidDataException("Snapshot de harness inexistente: " + hash + "."); var root = Path.Combine(Path.GetFullPath(workspace), ".spec-engine", "harness-archive"); Directory.CreateDirectory(root);
  var at = DateTimeOffset.UtcNow; Store.Atomic(Path.Combine(root, "active.json"), Json.Encode(new { harnessHash = snapshot.HarnessHash, at })); File.AppendAllText(Path.Combine(root, "rollbacks.jsonl"), Json.Encode(new { kind = "ManualRollback", harnessHash = snapshot.HarnessHash, at }) + Environment.NewLine); return snapshot;
 }
}
