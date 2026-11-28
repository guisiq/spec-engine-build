using SpecEngine;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner
{
 private async Task<string> RunScriptAsync(AgentRequest request,ToolBroker tools,string source,string profile,string ticket,string purpose,string property,string capabilities,CancellationToken ct)
 {
  if(manifest.SandboxImage is null)throw new InvalidOperationException("Scripts exigem sandboxImage configurada por digest.");if(!Enum.TryParse<ScriptProfile>(profile,true,out var parsed))throw new InvalidDataException("Perfil inválido.");
  var effects=capabilities.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(c=>Enum.TryParse<ToolEffect>(c,true,out var effect)?effect:throw new InvalidDataException("Capacidade inválida: "+c)).Distinct().ToArray();var declaration=new ScriptDeclaration(request.Spec.Id,ticket,purpose,property,parsed,effects);declaration.Validate(request.Spec,request.Role);
  var dir=Path.Combine(manifest.Workspace,".spec-engine","scripts",request.Spec.Id,request.ExecutionId,Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);var path=Path.Combine(dir,"Program.cs");await File.WriteAllTextAsync(path,source,ct);var result=await new ScriptHost().RunAsync(new(path,declaration,manifest.SandboxImage),tools,dir,ct);return Json.Encode(result with{Output=result.Output.Length>8000?result.Output[..8000]+"\n[saída completa em receipt/log do host]":result.Output});
 }
}
