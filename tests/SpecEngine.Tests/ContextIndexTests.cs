using System.Diagnostics;
using System.Text.Json;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public class ContextIndexTests
{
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
        var m = f.Manifest with { Execution = new ExecutionSettings(ExecutionMode.Graph, Context: new ContextSettings(Evidence: ["runs/**"])) };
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
