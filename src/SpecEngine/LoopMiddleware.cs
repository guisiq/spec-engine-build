namespace SpecEngine;

public enum LoopOutcome { Active, InsufficientCredits, PausedByDeadline }
public sealed class LoopContext
{
 public required Manifest Manifest { get; init; }
 public required GraphDefinition Graph { get; init; }
 public required GraphNode Node { get; init; }
 public required SpecDefinition Spec { get; init; }
 public required Store Store { get; init; }
 public required string RunId { get; init; }
 public required string Workspace { get; init; }
 public required decimal RemainingCredits { get; set; }
 public RoleDefinition? Role { get; set; }
 public string Prompt { get; set; } = string.Empty;
 public AgentResult? AgentResult { get; set; }
 internal MemoryCatalog? Catalog { get; init; }
 private MemoryProposal[]? checkedProposals;
 private CheckedMemory[] checkedMemories = [];
 internal CheckedMemory[] CheckMemories(MemoryProposal[]? proposals, string[]? hashIgnore)
 {
  if (proposals is null || proposals.Length == 0) return [];
  if (!ReferenceEquals(proposals, checkedProposals))
  {
   checkedMemories = EvaluateMemories(proposals, hashIgnore);
   checkedProposals = proposals;
  }
  return checkedMemories;
 }
 internal CheckedMemory[] EvaluateMemories(MemoryProposal[]? proposals, string[]? hashIgnore) => proposals is null || proposals.Length == 0 ? []
  : (Catalog ?? new MemoryCatalog(Store, Manifest)).Check(Spec.Id, Role?.Id ?? Node.Id, RunId, proposals, Workspace, new(hashIgnore, Manifest.AppendOnlySources, Manifest), Graph.Id);
 public Finding[] AuthorCorrections { get; set; } = [];
 public CommandResult[]? GateResults { get; set; }
 public LoopOutcome Outcome { get; set; } = LoopOutcome.Active;
}
public interface ILoopMiddleware
{
 string Name { get; }
 Task OnBeforeNodeAsync(LoopContext c, CancellationToken ct) => Task.CompletedTask;
 Task<string> OnToolCallAsync(LoopContext c,string tool,string arguments,Func<Task<string>> next,CancellationToken ct)=>next();
 Task OnAfterNodeAsync(LoopContext c, CancellationToken ct)=>Task.CompletedTask;
 Task OnBeforeCommitAsync(LoopContext c, CancellationToken ct)=>Task.CompletedTask;
}
public sealed class LoopMiddlewarePipeline
{
 readonly ILoopMiddleware[] items;
 public LoopMiddlewarePipeline(IEnumerable<ILoopMiddleware> items)=>this.items=items.ToArray();
 /// <summary>Invariantes do grafo expostas ao engine_submit; null quando o grafo não as verifica e o envio usa o contrato padrão.</summary>
 internal Func<AgentResult, string[]>? ResultCheck(LoopContext c) => items.OfType<InvariantVerifierMiddleware>().FirstOrDefault() is { } verifier ? result => verifier.Precheck(c, result) : null;
 public static LoopMiddlewarePipeline From(Manifest manifest,GraphDefinition? graph=null)=>new(LoopMiddlewareRegistry.Build(manifest,graph));
 public async Task BeforeAsync(LoopContext c,CancellationToken ct){foreach(var m in items){await m.OnBeforeNodeAsync(c,ct);if(c.Outcome!=LoopOutcome.Active)break;}Journal(c,"MiddlewareBefore");}
 public async Task AfterAsync(LoopContext c,CancellationToken ct){foreach(var m in items.Reverse())await m.OnAfterNodeAsync(c,ct);Journal(c,"MiddlewareAfter");}
 public async Task BeforeCommitAsync(LoopContext c,CancellationToken ct){foreach(var m in items)await m.OnBeforeCommitAsync(c,ct);Journal(c,"MiddlewareBeforeCommit");}
 public async Task<string> ToolAsync(LoopContext c,string tool,string arguments,Func<Task<string>> next,CancellationToken ct)
 {
  Func<Task<string>> call=next;foreach(var middleware in items.Reverse()){var m=middleware;var inner=call;call=()=>m.OnToolCallAsync(c,tool,arguments,inner,ct);}var result=await call();Journal(c,"MiddlewareTool",tool);return result;
 }
 static void Journal(LoopContext c,string kind,string? tool=null)=>c.Store.Event(c.RunId,kind,new{node=c.Node.Id,outcome=c.Outcome,tool},c.Spec.Id);
}
public sealed class RoleToolAllowlistMiddleware:ILoopMiddleware
{
 public string Name=>"role-tool-allowlist";
 public Task<string> OnToolCallAsync(LoopContext c,string tool,string arguments,Func<Task<string>> next,CancellationToken ct)
 {
  var role=c.Role??throw new InvalidOperationException("Contexto de papel ausente.");
  if(!role.AllowedTools.Contains(tool,StringComparer.Ordinal))throw new UnauthorizedAccessException("Ferramenta fora da allowlist do papel/grafo: "+tool);
  if(tool=="files.write"&&!role.Capabilities.Contains(RoleCapability.Write))throw new UnauthorizedAccessException("Papel do grafo nao possui capacidade de escrita.");
  return next();
 }
}
public sealed class CreditFloorGuardMiddleware(LoopMiddlewareDefinition definition):ILoopMiddleware
{
 public string Name=>"credit-floor";
 public Task OnBeforeNodeAsync(LoopContext c,CancellationToken ct){if(c.Node.Type==GraphNodeType.Agent&&c.RemainingCredits<definition.CreditFloor)c.Outcome=LoopOutcome.InsufficientCredits;return Task.CompletedTask;}
 public decimal Check(decimal remaining)=>remaining<definition.CreditFloor?0:remaining;
}
public sealed class MinimalPromptAssemblerMiddleware:ILoopMiddleware
{
 public MinimalPromptAssemblerMiddleware(){}
 public MinimalPromptAssemblerMiddleware(LoopMiddlewareDefinition definition){_ = definition;}
 public string Name=>"minimal-prompt";
 public Task OnBeforeNodeAsync(LoopContext c,CancellationToken ct){if(c.Node.Type==GraphNodeType.Agent)c.Prompt=Assemble(c.Role!,c.Spec,c.RemainingCredits,c.Manifest.AgentTimeoutSeconds,c.Manifest.MaxToolCalls,c.Manifest.ContextChars);return Task.CompletedTask;}
 public static string Assemble(RoleDefinition role,SpecDefinition spec,decimal credits,int timeout,int calls,int chars)=>string.Join("\n\n","PAPEL\n"+role.Id,"SCHEMA DE SAÍDA\n"+role.OutputSchemaId,"CRITÉRIOS ABERTOS\n"+Json.Encode(spec.Criteria),"FERRAMENTAS PERMITIDAS\n"+Json.Encode(role.AllowedTools),"ORÇAMENTO\n"+Json.Encode(new{credits,timeoutSeconds=timeout,toolCalls=calls,contextChars=chars}));
}
public sealed class ToolOutputCompactionMiddleware(LoopMiddlewareDefinition definition):ILoopMiddleware
{
 public string Name=>"tool-compaction";
 public async Task<string> OnToolCallAsync(LoopContext c,string tool,string arguments,Func<Task<string>> next,CancellationToken ct)
 {
  var output=await next();if(output.Length<=definition.MaxOutputChars)return output;
  var directory=Path.Combine(c.Store.SpecDir(c.Spec.Id),"tool-output");Directory.CreateDirectory(directory);
  var safeTool=tool.Replace(Path.DirectorySeparatorChar,'-').Replace(Path.AltDirectorySeparatorChar,'-');
  var path=Path.Combine(directory,safeTool+"-"+Guid.NewGuid().ToString("N")+".txt");await File.WriteAllTextAsync(path,output,ct);
  var relative=Path.GetRelativePath(c.Workspace,path).Replace(Path.DirectorySeparatorChar,'/');var hash=Identity.FileHash(path);
  c.Store.Event(c.RunId,"ToolOutputCompacted",new{tool,originalChars=output.Length,artifact=relative,hash},c.Spec.Id);
  return Json.Encode(new{compacted=true,artifact=relative,hash,originalChars=output.Length,preview=output[..Math.Min(512,output.Length)]});
 }
 public Task<string> CompactAsync(string output,string workspace,Store store,SpecDefinition spec,string runId,CancellationToken ct)=>CompactAsync(output,workspace,store,spec,runId,"files.read",ct);
 public Task<string> CompactAsync(string output,string workspace,Store store,SpecDefinition spec,string runId,string tool,CancellationToken ct)
 {
  var graph=DefaultGraph.Definition("tool");var c=new LoopContext{Manifest=new(workspace,["unused"],[spec],[],[],Graphs:[graph]),Graph=graph,Node=new("tool",GraphNodeType.Decision),Spec=spec,Store=store,RunId=runId,Workspace=workspace,RemainingCredits=0};return OnToolCallAsync(c,tool,arguments:"{}",() => Task.FromResult(output),ct);
 }
}
