using System.Diagnostics;
using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public class ContextIndexTests
{
    [Fact]
    public async Task ExactGatePathCanBeCreatedWithoutGrantingSiblingFiles()
    {
        using var f = new Fixture();
        var m = f.Manifest with { WritableRoots = ["src", "orchestrator/gates/research-v2.cs"] };
        var broker = new ToolBroker(m, m.Specs[0], Role.Implementer, new Store(f.Root), "writer");
        await broker.CallAsync("files.write", """{"path":"orchestrator/gates/research-v2.cs","content":"gate"}""", default);
        Assert.Equal("gate", File.ReadAllText(Path.Combine(f.Root, "orchestrator", "gates", "research-v2.cs")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.CallAsync("files.write", """{"path":"orchestrator/gates/other.cs","content":"bad"}""", default));
    }

    [Fact]
    public async Task ExternalRootSupportsAuthorizedReadsAndWritesWithoutEscaping()
    {
        using var f = new Fixture();
        var workspace = Path.Combine(f.Root, "workspace");
        var external = Path.Combine(f.Root, "EvoCore");
        var readOnly = Path.Combine(f.Root, "reference");
        Directory.CreateDirectory(workspace); Directory.CreateDirectory(external); Directory.CreateDirectory(readOnly);
        File.WriteAllText(Path.Combine(external, "source.cs"), "class Original {}");
        File.WriteAllText(Path.Combine(external, "config.json"), "{}");
        var m = f.Manifest with { Workspace = workspace, ExternalRoots = [new("EvoCore", "../EvoCore", true), new("Reference", "../reference")] };
        Paths.ValidateExternalRoots(m);
        var writer = new ToolBroker(m, m.Specs[0], Role.Implementer, new Store(workspace), "writer");
        var reader = new ToolBroker(m, m.Specs[0], Role.Reviewer, new Store(workspace), "reader");

        var listing = JsonDocument.Parse(await reader.CallAsync("files.list", """{"path":"@EvoCore"}""", default)).RootElement;
        Assert.Contains("source.cs", listing.GetProperty("tree").GetString());
        var read = JsonDocument.Parse(await reader.CallAsync("files.read", """{"path":"@EvoCore/source.cs"}""", default)).RootElement;
        Assert.Equal("class Original {}", read.GetProperty("content").GetString());
        await writer.CallAsync("files.write", """{"path":"@EvoCore/new/nested.cs","content":"class New {}"}""", default);
        Assert.Equal("class New {}", File.ReadAllText(Path.Combine(external, "new", "nested.cs")));
        var diagnostic = JsonDocument.Parse(await writer.CallAsync("diagnostics.run", """{"kind":"syntax","path":"@EvoCore/config.json"}""", default)).RootElement;
        Assert.True(diagnostic.GetProperty("ok").GetBoolean());
        Assert.Equal("@EvoCore/config.json", diagnostic.GetProperty("target").GetString());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reader.CallAsync("files.write", """{"path":"@EvoCore/source.cs","content":"bad"}""", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.CallAsync("files.write", """{"path":"@Reference/x.cs","content":"bad"}""", default));
        foreach (var path in new[] { "@EvoCore/../outside", "@EvoCore/.git/config", "@Other/x", "../EvoCore/source.cs" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => writer.CallAsync("files.read", Json.Encode(new { path }), default));

        Paths.ValidateExternalRoots(m with { AutoCommit = true });
        Assert.Throws<InvalidDataException>(() => Paths.ValidateExternalRoots(m with { Parallelism = new(IsolationMode: IsolationMode.GitWorktree) }));
        Assert.Throws<InvalidDataException>(() => Paths.ValidateExternalRoots(m with { ExternalRoots = [new("EvoCore", "../EvoCore", true), new("Overlap", "../EvoCore/new")] }));
    }

    [Fact]
    public async Task ExternalRootRejectsLinksToOtherDirectories()
    {
        using var f = new Fixture();
        var workspace = Path.Combine(f.Root, "workspace");
        var external = Path.Combine(f.Root, "EvoCore");
        var outside = Path.Combine(f.Root, "outside");
        Directory.CreateDirectory(workspace); Directory.CreateDirectory(external); Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside");
        var link = Path.Combine(external, "link");
        if (OperatingSystem.IsWindows())
        {
            var result = await Processes.RunAsync(new("junction", "cmd.exe", ["/c", "mklink", "/J", link, outside], 30), f.Root, default);
            Assert.True(result.ExitCode == 0 && !result.TimedOut, result.Output);
        }
        else Directory.CreateSymbolicLink(link, outside);
        var m = f.Manifest with { Workspace = workspace, ExternalRoots = [new("EvoCore", "../EvoCore", true)] };
        var broker = new ToolBroker(m, m.Specs[0], Role.Implementer, new Store(workspace), "writer");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.CallAsync("files.read", """{"path":"@EvoCore/link/secret.txt"}""", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => broker.CallAsync("files.write", """{"path":"@EvoCore/link/new.txt","content":"bad"}""", default));
    }

    [Fact]
    public async Task ExternalWritesAndMemorySourcesAreTrackedByGraphCompletion()
    {
        using var f = new Fixture();
        var workspace = Path.Combine(f.Root, "workspace");
        var external = Path.Combine(f.Root, "EvoCore");
        Directory.CreateDirectory(workspace); Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(workspace, "authority.md"), "Contract");
        File.WriteAllText(Path.Combine(workspace, "spec.md"), "Criterion");
        var m = DefaultGraph.Apply(f.Manifest with { Workspace = workspace, ExternalRoots = [new("EvoCore", "../EvoCore", true)] });
        Engine.Validate(m);
        var runner = new FakeRunner(async (request, tools) =>
        {
            if (request.Role == Role.Implementer)
            {
                var response = JsonDocument.Parse(await tools.CallAsync("files.write", """{"path":"@EvoCore/result.cs","content":"class Result {}"}""", default)).RootElement;
                var hash = response.GetProperty("hash").GetString()!;
                return new AgentResult(Verdict.Pass, "ok", ["C1"], [], "done", [new(MemoryKind.Fact, "Resultado criado.", [new("@EvoCore/result.cs", hash)])]);
            }
            return new AgentResult(Verdict.Pass, "ok", ["C1"], [], "reviewed");
        });
        var result = await GraphSequence.RunAsync(m, m.Specs[0], new GraphExecutor(runner, new FakeVerifier()), default);
        Assert.Equal("done", result!.TerminalNode);
        Assert.True(GraphSequence.IsDone(m, m.Specs[0]));
        var store = new Store(workspace);
        Assert.Contains(new MemoryCatalog(store, m).Records, memory => memory.Status == MemoryStatus.Verified && memory.Sources[0].Path == "@EvoCore/result.cs");
        Assert.Contains("@EvoCore/result.cs", store.Read<GraphCompletion>("001", GraphSequence.CompletionFile)!.Outputs.Keys);
        var pack = ContextPack.Build(m, m.Specs[0], store, "next");
        Assert.Contains("@EvoCore", pack.Stable);
        Assert.Contains("@EvoCore/result.cs [written", pack.Dynamic);
        File.WriteAllText(Path.Combine(external, "result.cs"), "changed");
        Assert.Throws<InvalidOperationException>(() => GraphSequence.IsDone(m, m.Specs[0]));
    }

    private const string Calc = """
        namespace Demo;
        /// <summary>Calculadora do experimento. Detalhes irrelevantes.</summary>
        public sealed class Calc
        {
            /// <summary>Soma dois números. Segunda frase omitida.</summary>
            public static int Add(int a, int b) => a + b;
            private int hidden;
        }
        """;

    [Fact]
    public async Task FilesListReturnsTreeWithRolesAndXmlSummaryOutlines()
    {
        using var f = new Fixture(); var m = f.Manifest;
        File.WriteAllText(Path.Combine(f.Root, "src", "Calc.cs"), Calc);
        File.WriteAllText(Path.Combine(f.Root, "src", "run.log"), "linha secreta\nfim");
        var broker = new ToolBroker(m, m.Specs[0], Role.Reviewer, new Store(f.Root), "test");

        var listing = JsonDocument.Parse(await broker.CallAsync("files.list", "{\"path\":\".\"}", default)).RootElement;
        var tree = listing.GetProperty("tree").GetString()!;
        Assert.Contains("authority.md  [contract", tree);
        Assert.Contains("Calc.cs  [code", tree);
        Assert.Contains("public sealed class Calc // Calculadora do experimento.", tree);
        Assert.Contains("public static int Add(int a, int b) // Soma dois números.", tree);
        Assert.DoesNotContain("hidden", tree);
        Assert.DoesNotContain("Segunda frase", tree);
        Assert.Contains("run.log  [evidence", tree);
        Assert.DoesNotContain("linha secreta", tree);

        var file = JsonDocument.Parse(await broker.CallAsync("files.list", "{\"path\":\"src/Calc.cs\"}", default)).RootElement;
        Assert.Equal("Code", file.GetProperty("role").GetString());
        Assert.Contains(file.GetProperty("outline").EnumerateArray(), l => l.GetString()!.Contains("Add(int a, int b)"));
    }

    [Fact]
    public async Task FilesCommandDisplaysTreeAndOutlineWithRealLineBreaksAndRetainsJsonOption()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Root, "src", "Calc.cs"), Calc.Replace("Calculadora do experimento.", "Calculadora literal \\n preservada.", StringComparison.Ordinal));
        var manifest = Path.Combine(f.Root, "manifest.json");
        File.WriteAllText(manifest, Json.Encode(f.Manifest));

        var jsonTree = await Run("files", manifest, "src", "--json", "2");
        using var listing = JsonDocument.Parse(jsonTree);
        var textTree = await Run("files", manifest, "src", "2");
        Assert.Contains(listing.RootElement.GetProperty("tree").GetString()!, textTree);
        Assert.Contains("truncated:", textTree);
        Assert.Contains("\\n preservada", textTree);

        var file = Path.Combine("src", "Calc.cs");
        using var jsonFile = JsonDocument.Parse(await Run("files", manifest, file, "--json"));
        var textFile = await Run("files", manifest, file);
        Assert.Contains("outline:", textFile);
        foreach (var line in jsonFile.RootElement.GetProperty("outline").EnumerateArray())
            Assert.Contains(line.GetString()!, textFile);
        Assert.Contains("\\n preservada", textFile);

        static async Task<string> Run(params string[] args)
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SpecEngine.Cli.dll"));
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Não foi possível iniciar a CLI.");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, await error);
            return await output;
        }
    }

    [Fact]
    public async Task FilesReadDeduplicatesIdenticalContentUntilForcedOrChanged()
    {
        using var f = new Fixture(); var m = f.Manifest; var store = new Store(f.Root);
        var broker = new ToolBroker(m, m.Specs[0], Role.Implementer, store, "test");
        const string read = "{\"path\":\"spec.md\"}";

        Assert.Equal("Criterion", Content(await broker.CallAsync("files.read", read, default)));
        var repeated = JsonDocument.Parse(await broker.CallAsync("files.read", read, default)).RootElement;
        Assert.True(repeated.GetProperty("unchanged").GetBoolean()); Assert.False(repeated.TryGetProperty("content", out _));
        Assert.Equal("Criterion", Content(await broker.CallAsync("files.read", "{\"path\":\"spec.md\",\"force\":true}", default)));
        File.WriteAllText(Path.Combine(f.Root, "spec.md"), "Changed");
        Assert.Equal("Changed", Content(await broker.CallAsync("files.read", read, default)));

        await broker.CallAsync("files.write", "{\"path\":\"src/out.txt\",\"content\":\"written\"}", default);
        Assert.True(JsonDocument.Parse(await broker.CallAsync("files.read", "{\"path\":\"src/out.txt\"}", default)).RootElement.GetProperty("unchanged").GetBoolean());
        Assert.Equal(2, store.Journal().Count(e => e.Kind == "ReadDeduplicated"));
        Assert.Equal("Changed", Content(await new ToolBroker(m, m.Specs[0], Role.Implementer, store, "other").CallAsync("files.read", read, default)));

        static string Content(string json) => JsonDocument.Parse(json).RootElement.GetProperty("content").GetString()!;
    }

    [Fact]
    public void ContextPackEmbedsContractsAndHandsOffOnlyWrittenRereadAndEvidence()
    {
        using var f = new Fixture(); var store = new Store(f.Root);
        var m = f.Manifest with { Execution = new ExecutionSettings(Context: new ContextSettings(Evidence: ["runs/**"])) };
        Directory.CreateDirectory(Path.Combine(f.Root, "runs"));
        File.WriteAllText(Path.Combine(f.Root, "src", "Calc.cs"), Calc);
        File.WriteAllText(Path.Combine(f.Root, "src", "Once.cs"), "class Once {}");
        File.WriteAllText(Path.Combine(f.Root, "src", "Written.cs"), "class Written { public void Run() {} }");
        File.WriteAllText(Path.Combine(f.Root, "runs", "metrics.out"), "start\naccuracy=0.91 token=abcd1234\n");
        void Touch(string run, string tool, string path) => store.Event(run, "ToolIntent", new { name = tool, target = path }, "001");
        Touch("old", "files.read", "src/Calc.cs"); Touch("now", "files.read", "src/Calc.cs");
        Touch("now", "files.read", "src/Once.cs");
        Touch("now", "files.write", "src/Written.cs");
        Touch("now", "files.read", "runs/metrics.out");
        Touch("now", "files.read", "spec.md"); Touch("now", "files.read", "spec.md");

        var pack = ContextPack.Build(m, m.Specs[0], store, "now");

        Assert.Equal(["spec.md", "authority.md"], pack.FullContracts);
        Assert.Contains("=== spec.md (completo", pack.Stable); Assert.Contains("Criterion", pack.Stable);
        Assert.Contains("mapa do workspace", pack.Stable);
        Assert.Contains("src/Written.cs [written", pack.Dynamic);
        Assert.Contains("src/Calc.cs [reread", pack.Dynamic); Assert.Contains("Add(int a, int b)", pack.Dynamic);
        Assert.Contains("runs/metrics.out [evidence", pack.Dynamic); Assert.Contains("accuracy=0.91", pack.Dynamic);
        Assert.DoesNotContain("abcd1234", pack.Dynamic);
        Assert.DoesNotContain("Once.cs", pack.Dynamic);
        Assert.DoesNotContain("spec.md", pack.Dynamic);
        Assert.True(pack.Dynamic.IndexOf("Written.cs", StringComparison.Ordinal) < pack.Dynamic.IndexOf("Calc.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void ContentHashesComeFromGitIndexAndHashObjectForDirtyFiles()
    {
        using var f = new Fixture();
        if (Git.Run(f.Root, null, "init", "-q") is null) return;
        File.WriteAllText(Path.Combine(f.Root, "src", "clean.txt"), "clean");
        File.WriteAllText(Path.Combine(f.Root, "src", "dirty.txt"), "before");
        Git.Run(f.Root, null, "add", "src");
        File.WriteAllText(Path.Combine(f.Root, "src", "dirty.txt"), "after");
        File.WriteAllText(Path.Combine(f.Root, "src", "new.txt"), "new");

        var hashes = ContentHashes.For(f.Root, "src");

        Assert.Equal("git", hashes.Source);
        foreach (var file in new[] { "clean.txt", "dirty.txt", "new.txt" })
            Assert.Equal(Git.Run(f.Root, null, "hash-object", "src/" + file)!.Trim(), hashes.Of("src/" + file));
    }
}
