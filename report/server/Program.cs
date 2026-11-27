using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ReportServer;

var builder = WebApplication.CreateBuilder(args);
var workspace = Path.GetFullPath(builder.Configuration["workspace"]
    ?? throw new ArgumentException("Informe --workspace com a pasta que contem .spec-engine."));
if (!Directory.Exists(Path.Combine(workspace, ".spec-engine")))
    throw new ArgumentException("A pasta informada nao contem .spec-engine.");
var sessionsOption = builder.Configuration["sessions"];
var sessions = sessionsOption == "none" ? null : Path.GetFullPath(sessionsOption
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "session-state"));
if (sessionsOption is not null && sessionsOption != "none" && !Directory.Exists(sessions))
    throw new ArgumentException("A pasta --sessions nao existe. Use --sessions none para desabilitar.");
if (sessionsOption is null && !Directory.Exists(sessions)) sessions = null;
var port = int.Parse(builder.Configuration["port"] ?? "5087");
if (port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
builder.Services.AddProblemDetails();
builder.Services.AddResponseCompression();
builder.Services.AddSingleton<IReportFiles>(new ReportFiles(workspace, sessions));
var app = builder.Build();
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseResponseCompression();
app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    if (context.Request.Host.Host != "127.0.0.1"
        || context.Request.Host.Port != context.Connection.LocalPort
        || context.Request.Headers["Sec-Fetch-Site"] == "cross-site")
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (context.Request.Path.StartsWithSegments("/api")
        && context.Request.Headers["X-Report-Token"] != token)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next(context);
});
app.MapGet("/", async (CancellationToken cancellationToken) =>
{
    var html = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "report", "index.html"), cancellationToken);
    var config = JsonSerializer.Serialize(new { token, workspace, sessions });
    return TypedResults.Content(html.Replace("<!-- REPORT_SERVER_CONFIG -->",
        $"<script>window.SPEC_REPORT_SERVER={config};</script>", StringComparison.Ordinal), "text/html; charset=utf-8");
}).WithSummary("Painel local de execucao");
app.MapGet("/report-data.js", (CancellationToken cancellationToken) =>
    TypedResults.PhysicalFile(Path.Combine(AppContext.BaseDirectory, "report", "report-data.js"), "text/javascript"))
    .WithSummary("Leitor e transformacao dos dados do painel");
app.MapGet("/api/snapshot", async (IReportFiles files, CancellationToken cancellationToken) =>
    TypedResults.Ok(await files.ReadAsync(cancellationToken)))
    .WithSummary("Arquivos atuais de telemetria, somente leitura");
app.MapGet("/openapi/v1.json", (CancellationToken cancellationToken) => TypedResults.Json(new
{
    openapi = "3.0.3",
    info = new { title = "SpecEngine local report", version = "1" },
    paths = new Dictionary<string, object>
    {
        ["/api/snapshot"] = new { get = new { summary = "Read current report telemetry",
            responses = new Dictionary<string, object> { ["200"] = new { description = "Workspace and optional session file snapshots" },
                ["403"] = new { description = "Missing local report token" } },
            parameters = new[] { new { name = "X-Report-Token", @in = "header", required = true, schema = new { type = "string" } } } } }
    }
})).WithSummary("Contrato HTTP minimo");
await app.RunAsync();
