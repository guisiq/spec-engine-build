using System.Text.Json;
using System.Text.Json.Nodes;
namespace SpecEngine;
public static partial class AgentToolContracts
{
 private sealed record Definition(ToolDescriptor Descriptor,string ExternalName,JsonObject Schema);
 private static readonly Definition[] Definitions=BuildDefinitions();
 internal static ToolDescriptor[] BrokerDescriptors()=>Definitions.Select(d=>d.Descriptor).ToArray();
 public static string ExternalName(string internalName)=>Contract(internalName).ExternalName;
 public static bool TryInternalName(string externalName,out string internalName)
 {
  var matches=Definitions.Where(d=>d.ExternalName==externalName).Select(d=>d.Descriptor.Name).ToArray();if(matches.Length!=1){internalName=string.Empty;return false;}internalName=matches[0];return true;
 }
 public static JsonElement SchemaFor(string internalName)=>JsonSerializer.SerializeToElement(Contract(internalName).Schema,Json.Options);
 public static async Task<string> CallStructuredAsync(this ToolBroker broker,string name,JsonElement args,CancellationToken ct,ScriptDeclaration? script=null)
 {
  var d=broker.Descriptor(name);Validate(args,Contract(d.Name).Schema,"arguments");return await broker.CallAsync(name,args.GetRawText(),ct,script);
 }
 public static object DescribeStructured(this ToolBroker broker)=>new{tools=broker.Catalog.Select(d=>new{name=d.Name,externalName=ExternalName(d.Name),d.Args,argumentsSchema=Contract(d.Name).Schema,effect=d.Effect.ToString().ToLowerInvariant(),d.Description,d.Version})};
 public static object DescribeStructuredTool(this ToolBroker broker,string name){var d=broker.Descriptor(name);return new{name=d.Name,externalName=ExternalName(d.Name),d.Args,argumentsSchema=Contract(d.Name).Schema,effect=d.Effect.ToString().ToLowerInvariant(),d.Description,d.Version};}
 public static void Validate(JsonElement value,JsonObject schema,string path)
 {
  var type=schema["type"]!.GetValue<string>();var valid=type switch{"object"=>value.ValueKind==JsonValueKind.Object,"array"=>value.ValueKind==JsonValueKind.Array,"string"=>value.ValueKind==JsonValueKind.String,"integer"=>value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out _),"boolean"=>value.ValueKind is JsonValueKind.True or JsonValueKind.False,_=>false};if(!valid)throw new InvalidDataException(path+" deve ser do tipo "+type+".");
  if(schema["enum"] is JsonArray en&&en.All(x=>x?.ToString()!=value.ToString()))throw new InvalidDataException(path+" fora do conjunto permitido.");
  if(type=="string"&&value.GetString()!.Length<(schema["minLength"]?.GetValue<int>()??0))throw new InvalidDataException(path+" não pode ser vazio.");
  if(type=="integer"){var n=value.GetInt64();if(n<(schema["minimum"]?.GetValue<int>()??int.MinValue))throw new InvalidDataException(path+" abaixo do mínimo.");if(n>(schema["maximum"]?.GetValue<int>()??int.MaxValue))throw new InvalidDataException(path+" acima do máximo.");}
  if(type=="array"){var a=value.EnumerateArray().ToArray();if(a.Length<(schema["minItems"]?.GetValue<int>()??0)||a.Length>(schema["maxItems"]?.GetValue<int>()??int.MaxValue))throw new InvalidDataException(path+" tem quantidade inválida.");for(var i=0;i<a.Length;i++)Validate(a[i],schema["items"]!.AsObject(),path+"["+i+"]");}
  if(type=="object"){var props=schema["properties"]!.AsObject();foreach(var r in schema["required"]?.AsArray()??[])if(!value.TryGetProperty(r!.GetValue<string>(),out _))throw new InvalidDataException(path+" exige o campo '"+r+"'.");foreach(var p in value.EnumerateObject()){if(!props.TryGetPropertyValue(p.Name,out var child))throw new InvalidDataException(path+" não aceita o campo '"+Redaction.Apply(p.Name)+"'.");Validate(p.Value,child!.AsObject(),path+"."+p.Name);}}
 }
 private static Definition Contract(string internalName)=>Definitions.SingleOrDefault(d=>d.Descriptor.Name==internalName)??throw new InvalidDataException("Ferramenta sem contrato: "+internalName);
 private static Definition[] BuildDefinitions()
 {
  var schemas=BuildSchemas();
  (string Name,string External,string Args,ToolEffect Effect,string Description)[] metadata=
  [
   ("files.list","files_list","{path?: relative directory or file (empty or omitted = workspace root), depth?: 1..6 (default 2), outline?: bool (default true), maxChars?: 2000..32000}",ToolEffect.Read,"Mapa do workspace: arvore com papel [contract|code|doc|data|evidence] e tamanho de cada arquivo, mais esqueleto (assinaturas + primeira frase do XML summary em C#, titulos em Markdown, chaves em JSON) dentro do orcamento. Em um arquivo, retorna o esqueleto dele. Use antes de files_read para escolher o que ler."),
   ("files.read","files_read","{path: relative file, offset?: character offset, limit?: max 32000, force?: bool}",ToolEffect.Read,"Le trecho de arquivo com hash do conteudo. Trecho identico ja entregue nesta sessao volta como unchanged=true sem conteudo; force=true reenvia."),
   ("files.write","files_write","{path: relative file, content: string}",ToolEffect.Write,"Substitui o arquivo inteiro (atomico) em raiz autorizada; apenas implementer/repairer. Leia antes e envie o conteudo completo final; nunca grave conteudo de teste ou placeholder para sondar permissao."),
   ("memory.search","memory_search","{query: string, limit?: 1..16}",ToolEffect.Read,"Busca memorias verificadas da spec atual e entradas da spec."),
   ("tools.search","tools_search","{query: string}",ToolEffect.Read,"Descobre ferramentas por nome/descricao."),
   ("tools.describe","tools_describe","{name: string}",ToolEffect.Read,"Retorna contrato de uma ferramenta."),
   ("traces.list","traces_list","{objectiveId?: string, runId?: string, skip?: int, limit?: 1..100}",ToolEffect.Read,"Lista arquivos de tracos brutos com paginacao e metadados redigidos."),
   ("traces.read","traces_read","{objectiveId: string, runId: string, path: string, offset?: int, limit?: 1..32000}",ToolEffect.Read,"Le seletivamente um traco bruto, sem escapar do diretorio da execucao."),
   ("traces.search","traces_search","{query: string, objectiveId?: string, runId?: string, skip?: int, limit?: 1..100}",ToolEffect.Read,"Pesquisa texto em tracos com paginacao e redacao obrigatoria."),
   ("harness.list","harness_list","{objectiveId?: string, workloadProfile?: string, taskFamily?: string}",ToolEffect.Read,"Lista snapshots append-only do arquivo de harnesses."),
   ("harness.read","harness_read","{harnessHash: string}",ToolEffect.Read,"Le um snapshot do arquivo pelo hash."),
   ("harness.frontier","harness_frontier","{objectiveId?: string, workloadProfile?: string, taskFamily?: string}",ToolEffect.Read,"Calcula a fronteira de Pareto deterministica do arquivo."),
   ("harness.compare","harness_compare","{candidateHash: string, activeHash: string}",ToolEffect.Read,"Compara candidato, perfil ativo e evidencias comparaveis."),
   ("verify.last","verify_last","{maxChars?: 1000..32000}",ToolEffect.Read,"Saida (redigida) da ultima execucao dos gates de verificacao desta spec: id, exitCode, linhas de erro e cauda da saida. Use para reparar falhas de build/teste."),
   ("scripts.run","scripts_run","{purpose: string, language?: python|csharp (default python), source?: inline code, path?: relative .py/.cs file, args?: string[], timeoutSeconds?: 5..900 (default 120), maxChars?: 1000..32000}",ToolEffect.Compute,"Executa um script Python ou C# (file-based) no host com o workspace como diretorio atual: analises estatisticas e contas sobre runs/ (Analyst), diagnosticos rapidos e scripts auxiliares (Implementer/Repairer/Reviewer: reproduzir erro, inspecionar dados, conferir conta). Informe source OU path. Grave arquivos so em $SCRIPT_OUT; fonte, saida integral e recibo ficam em outputDir. Nao use para rodar experimentos longos nem o gate."),
   ("diagnostics.run","diagnostics_run","{kind: build|syntax|deps, path?: relative .slnx/.sln/.csproj/.cs/.py/.json/.ps1 file or directory (default workspace root), timeoutSeconds?: 10..900 (default 300), maxChars?: 1000..32000}",ToolEffect.Compute,"Diagnostico com comando fixo escolhido pela engine: build (dotnet build do projeto/solucao ou compilacao dos .py), syntax (sintaxe de .py/.json/.ps1; .cs via build do projeto mais proximo) e deps (dotnet list package --include-transitive ou pip check). Retorna ok, exitCode, linhas de erro e saida; saida integral em outputDir. Nao roda testes nem o gate."),
   ("orchestrator.describe","orchestrator_describe","{}",ToolEffect.Read,"Regras efetivas da engine: limites de tentativas/analises, permissoes, fontes protegidas, gates e escalonamento."),
   ("runs.history","runs_history","{skip?: 0.., limit?: 1..20}",ToolEffect.Read,"Metadados paginados da spec atual: invocacoes, progresso, creditos, ferramentas e erros recorrentes. Nao contem transcripts."),
   ("runs.inspect","runs_inspect","{executionId: string}",ToolEffect.Read,"Inspeciona uma execucao da spec atual: envelope, resultado, progresso, alvos e falhas de ferramentas. Sem acesso a outras specs."),
   ("decision.decide","decision_decide","{state: string, question: string, options: string[]}",ToolEffect.Compute,"Decisao local tipada; pergunta e opcoes em portugues do Brasil; pode abster-se; nunca autoriza gates, permissoes ou conclusao."),
   ("decision.batch","decision_batch","{state: string, questions: [{name: id, kind: Binary|Choice|Ordinal, question: string, options: string[]}] (1..16), contextRefs?: string[], policyVersion?: string}",ToolEffect.Compute,"Varias perguntas nomeadas (redigidas em portugues do Brasil) sobre um estado compartilhado; orcamento e abstencao independentes por pergunta; ordinal lista opcoes da menor para a maior; nunca autoriza gates, permissoes ou conclusao.")
  ];
  var definitions=metadata.Select(m=>new Definition(new(m.Name,m.Args,m.Effect,m.Description),m.External,schemas.TryGetValue(m.Name,out var schema)?schema:throw new InvalidOperationException("Ferramenta sem schema: "+m.Name))).ToArray();
  if(definitions.Select(d=>d.Descriptor.Name).Distinct(StringComparer.Ordinal).Count()!=definitions.Length||definitions.Select(d=>d.ExternalName).Distinct(StringComparer.Ordinal).Count()!=definitions.Length||definitions.Any(d=>d.ExternalName is "engine_call" or "engine_catalog"||!d.ExternalName.All(ch=>char.IsLetterOrDigit(ch)||ch=='_'))||schemas.Keys.Except(definitions.Select(d=>d.Descriptor.Name),StringComparer.Ordinal).Any())throw new InvalidOperationException("Contratos de ferramentas inválidos.");
  return definitions;
 }
 private static IReadOnlyDictionary<string,JsonObject> BuildSchemas(){var r=new Dictionary<string,JsonObject>(StringComparer.Ordinal);AddPrimarySchemas(r);AddSecondarySchemas(r);return r;}
}
