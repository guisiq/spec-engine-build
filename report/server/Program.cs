using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReportServer;

var normalized = new List<string>();
for (var index = 0; index < args.Length; index++)
{
 if (args[index] == "--enable-control") { var value = "true"; if (index + 1 < args.Length && bool.TryParse(args[index + 1], out var parsed)) { value = parsed ? "true" : "false"; index++; } normalized.Add("--enable-control=" + value); }
 else normalized.Add(args[index]);
}
var builder = WebApplication.CreateBuilder(normalized.ToArray());
var workspace = Path.GetFullPath(builder.Configuration["workspace"] ?? throw new ArgumentException("Informe --workspace com a pasta que contem .spec-engine."));
if (!Directory.Exists(Path.Combine(workspace, ".spec-engine"))) throw new ArgumentException("A pasta informada nao contem .spec-engine.");
var sessionsOption = builder.Configuration["sessions"];
var sessions = sessionsOption == "none" ? null : Path.GetFullPath(sessionsOption ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "session-state"));
if (sessionsOption is not null && sessionsOption != "none" && !Directory.Exists(sessions)) throw new ArgumentException("A pasta --sessions nao existe. Use --sessions none para desabilitar.");
if (sessionsOption is null && !Directory.Exists(sessions)) sessions = null;
var port = int.Parse(builder.Configuration["port"] ?? "5087"); if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
var controlEnabled = string.Equals(builder.Configuration["enable-control"], "true", StringComparison.OrdinalIgnoreCase);
var cli = builder.Configuration["cli"]; var manifest = builder.Configuration["manifest"]; ControlRunner? controls = null;
if (controlEnabled)
{
 if (string.IsNullOrWhiteSpace(cli) || string.IsNullOrWhiteSpace(manifest)) throw new ArgumentException("--enable-control exige --cli <SpecEngine.Cli.dll> e --manifest <manifest.json>.");
 cli = Path.GetFullPath(cli); manifest = Path.GetFullPath(manifest);
 if (!File.Exists(cli) || !string.Equals(Path.GetExtension(cli), ".dll", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("--cli deve apontar para SpecEngine.Cli.dll existente.");
 if (!File.Exists(manifest)) throw new ArgumentException("--manifest nao existe."); controls = new(workspace, cli, manifest);
}
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port)); builder.Services.AddProblemDetails(); builder.Services.AddResponseCompression(); builder.Services.AddSingleton<IReportFiles>(new ReportFiles(workspace, sessions));
var app = builder.Build(); var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)); app.UseExceptionHandler(); app.UseStatusCodePages(); app.UseResponseCompression();
app.Use(async (context, next) =>
{
 context.Response.Headers.CacheControl = "no-store"; context.Response.Headers["X-Content-Type-Options"] = "nosniff"; context.Response.Headers["Referrer-Policy"] = "no-referrer";
 if (context.Request.Host.Host != "127.0.0.1" || context.Request.Host.Port != context.Connection.LocalPort || context.Request.Headers["Sec-Fetch-Site"] == "cross-site") { context.Response.StatusCode = 403; return; }
 if (context.Request.Path.StartsWithSegments("/api") && context.Request.Headers["X-Report-Token"] != token) { context.Response.StatusCode = 403; return; }
 if (context.Request.Path.StartsWithSegments("/api/control") && HttpMethods.IsPost(context.Request.Method) && (!controlEnabled || context.Request.Headers["X-Control-Confirm"] != "true")) { context.Response.StatusCode = 403; return; }
 await next(context);
});
app.MapGet("/", async (CancellationToken cancellationToken) =>
{
 var html = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "report", "index.html"), cancellationToken); var config = JsonSerializer.Serialize(new { token, workspace, sessions, controlEnabled });
 return TypedResults.Content(html.Replace("<!-- REPORT_SERVER_CONFIG -->", $"<script>window.SPEC_REPORT_SERVER={config};</script><script src=\"control-panel.js\"></script>", StringComparison.Ordinal), "text/html; charset=utf-8");
}).WithSummary("Painel local de execucao");
app.MapGet("/report-data.js", () => TypedResults.PhysicalFile(Path.Combine(AppContext.BaseDirectory, "report", "report-data.js"), "text/javascript"));
app.MapGet("/control-panel.js", () => TypedResults.PhysicalFile(Path.Combine(AppContext.BaseDirectory, "report", "control-panel.js"), "text/javascript"));
app.MapGet("/api/snapshot", async (IReportFiles files, CancellationToken cancellationToken) => TypedResults.Ok(await files.ReadAsync(cancellationToken))).WithSummary("Arquivos atuais de telemetria, somente leitura");
app.MapGet("/api/events", async (HttpContext context, IReportFiles files, CancellationToken cancellationToken) =>
{
 context.Response.ContentType = "text/event-stream"; context.Response.Headers.CacheControl = "no-cache"; context.Response.Headers["X-Accel-Buffering"] = "no"; string? previous = null;
 while (!cancellationToken.IsCancellationRequested)
 {
  var snapshot = await files.ReadAsync(cancellationToken); var payload = JsonSerializer.Serialize(new { snapshot.Workspace, snapshot.Sessions }); var frame = payload != previous ? $"event: snapshot\nid: {snapshot.ReadAt.ToUnixTimeMilliseconds()}\ndata: {payload}\n\n" : ": heartbeat\n\n"; previous = payload;
  await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(frame), cancellationToken); await context.Response.Body.FlushAsync(cancellationToken); await Task.Delay(750, cancellationToken);
 }
}).WithSummary("Streaming SSE de mudancas incrementais");
foreach (var action in new[] { "run", "stop", "approve-loop", "split", "reconcile-writes", "authority-amendment", "harness-rollback" })
 app.MapPost("/api/control/" + action, async (HttpContext context, CancellationToken cancellationToken) =>
 {
  if (controls is null) return Results.StatusCode(403); JsonElement body;
  try { body = await context.Request.ReadFromJsonAsync<JsonElement>(cancellationToken); } catch (JsonException error) { return Results.BadRequest(new { error = error.Message }); }
  try { return Results.Ok(await controls.ExecuteAsync(action, body, cancellationToken)); } catch (ArgumentException error) { return Results.BadRequest(new { error = error.Message }); }
 }).WithSummary("Comando de controle allowlisted: " + action);
app.MapGet("/openapi/v1.json", () => TypedResults.Json(new
{
 openapi = "3.0.3", info = new { title = "SpecEngine local report", version = "2" }, paths = new Dictionary<string, object>
 {
  ["/api/snapshot"] = Operation("Read current report telemetry", "get"), ["/api/events"] = Operation("SSE telemetry snapshots", "get"),
  ["/api/control/run"] = Operation("Allowlisted run control", "post"), ["/api/control/stop"] = Operation("Stop tracked PID", "post"), ["/api/control/approve-loop"] = Operation("Approve loop", "post"), ["/api/control/split"] = Operation("Approve or discard split", "post"), ["/api/control/reconcile-writes"] = Operation("Reconcile writes", "post"), ["/api/control/authority-amendment"] = Operation("Resolve authority amendment", "post"), ["/api/control/harness-rollback"] = Operation("Rollback harness", "post")
 }
}));
static object Operation(string summary, string method) => new Dictionary<string, object> { [method] = new { summary, responses = new Dictionary<string, object> { ["200"] = new { description = "Result" }, ["400"] = new { description = "Invalid request" }, ["403"] = new { description = "Missing token, control disabled or confirmation absent" } } } };
await app.RunAsync();
