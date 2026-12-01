using GitHub.Copilot;
using GitHub.Copilot.Rpc;
using SpecEngine;
namespace SpecEngine.Cli;
public sealed partial class CopilotRunner
{
 private static async Task<AgentUsage> UsageAsync(CopilotSession session,CancellationToken ct)
 { try { using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(30));var metrics=await session.Rpc.Usage.GetMetricsAsync(timeout.Token);if(metrics.TotalNanoAiu is not{}nano||!double.IsFinite(nano)||nano<0||nano>(double)decimal.MaxValue)return new(null,"sdk.session.usage.getMetrics","O SDK não informou um total válido de nano-AI units.");return new((decimal)nano/1_000_000_000m,"sdk.session.usage.getMetrics"); } catch(Exception ex)when(ex is not OperationCanceledException||!ct.IsCancellationRequested){return new(null,"sdk.session.usage.getMetrics","Métricas indisponíveis: "+Redaction.Apply(ex.Message));} }
 public static Dictionary<string,McpServerConfig>? McpServers(Manifest manifest)
 { if(manifest.McpServers is not{Count:>0}servers)return null;return servers.ToDictionary(kv=>kv.Key,kv=>kv.Value.Type=="stdio"?(McpServerConfig)new McpStdioServerConfig{Command=kv.Value.Command!,Args=[..kv.Value.Args??[]],Env=McpPolicy.ExpandAll(kv.Value.Env),Tools=[..kv.Value.Tools],Timeout=kv.Value.TimeoutMs}:new McpHttpServerConfig{Url=kv.Value.Url!,Headers=McpPolicy.ExpandAll(kv.Value.Headers),Tools=[..kv.Value.Tools],Timeout=kv.Value.TimeoutMs}); }
 public static IEnumerable<string> McpToolNames(Manifest manifest)=>(manifest.McpServers??[]).SelectMany(kv=>kv.Value.Tools.Select(t=>kv.Key+"/"+t));
 private static bool McpAllowed(Manifest manifest,string? server,string? tool)=>server is not null&&tool is not null&&manifest.McpServers?.GetValueOrDefault(server)is{}s&&s.Tools.Any(t=>t==tool||server+"-"+t==tool||server+"/"+t==tool);
 private static bool IsPublicUrl(string value)=>Uri.TryCreate(value,UriKind.Absolute,out var uri)&&uri.Scheme=="https"&&!uri.IsLoopback&&uri.Host.Contains('.')&&!System.Net.IPAddress.TryParse(uri.Host,out _);

 public static (string ModelId, GitHub.Copilot.ProviderConfig? Provider) ResolveModel(Manifest manifest, string model)
 {
     if (manifest.ExternalModels is not { } models || !models.TryGetValue(model, out var external))
         return (model, null);

     string Expand(string value) => McpPolicy.Expand(value)
         ?? throw new InvalidDataException($"Variável de ambiente ausente para o modelo externo '{model}'.");

     return (external.ModelId, new GitHub.Copilot.ProviderConfig
     {
         Type = external.Provider.Trim().ToLowerInvariant() switch
         {
             "nvidia" or "ollama" or "openai-compatible" => "openai",
             var type => type
         },
         BaseUrl = external.Endpoint,
         ApiKey = external.ApiKey is { } key ? Expand(key) : null,
         Headers = external.Headers?.ToDictionary(header => header.Key, header => Expand(header.Value)),
         WireApi = external.WireApi
     });
 }
 private static async Task<string> VerifyExternalModelAsync(CopilotSession session, string requested, CancellationToken ct)
 {
     var current = await session.Rpc.Model.GetCurrentAsync(ct);
     if (!string.Equals(current.ModelId, requested, StringComparison.Ordinal))
         throw new InvalidDataException($"O Copilot não selecionou o modelo externo '{requested}'.");
     return requested;
 }
}
