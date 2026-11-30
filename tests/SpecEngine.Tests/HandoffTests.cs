using System.Text.Json.Nodes;
using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public class HandoffTests
{
    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[\"## API pública\"]")]
    public void ManifestLoadsOptionalHeadings(string property)
    {
        using var f = new Fixture();
        var json = JsonNode.Parse(Json.Encode(f.Manifest))!.AsObject();
        json.Remove("handoffHeadings");
        if (property.Length > 0) json["handoffHeadings"] = JsonNode.Parse(property);
        File.WriteAllText(Path.Combine(f.Root, "manifest.json"), json.ToJsonString());
        var manifest = Engine.Load(Path.Combine(f.Root, "manifest.json"));
        Engine.Validate(manifest);
        Engine.ValidateHandoff("## API pública\nDescrição.", manifest.HandoffHeadings);
        string[]? expected = property.Contains("API pública") ? ["## API pública"] : property == "[]" ? [] : null;
        Assert.Equal(expected, manifest.HandoffHeadings);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ConfiguredHeadingsAreLiteralAndIndependentOfLanguage(string newline)
    {
        string[] headings = ["## API pública", "## Tests and gates"];
        Engine.ValidateHandoff(string.Join(newline, headings), headings);
        var error = Assert.Throws<InvalidDataException>(() =>
            Engine.ValidateHandoff("## API pública\n## Testes e gates", headings));
        Assert.Contains("## Tests and gates", error.Message);
        Assert.DoesNotContain("## API pública", error.Message);
        Assert.DoesNotContain("16 KiB", error.Message);
        Assert.Throws<InvalidDataException>(() =>
            Engine.ValidateHandoff("## API pública\n## tests and gates", headings));
    }

    [Fact]
    public void FreeStructureStillEnforcesExactUtf8ByteLimit()
    {
        var atLimit = new string('á', 8192);
        Engine.ValidateHandoff(atLimit);
        Engine.ValidateHandoff(atLimit, []);
        var error = Assert.Throws<InvalidDataException>(() => Engine.ValidateHandoff(atLimit + "x"));
        Assert.Contains("16385 bytes", error.Message);
        Assert.DoesNotContain("títulos", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" ## API")]
    [InlineData("## API ")]
    [InlineData("## API\n## Outro")]
    [InlineData("## API\r## Outro")]
    [InlineData(null)]
    public void ManifestRejectsInvalidHeadings(string? heading)
    {
        using var f = new Fixture();
        var manifest = Json.Decode<Manifest>(Json.Encode(f.Manifest).Replace(
            "\"handoffHeadings\": null", "\"handoffHeadings\": [" + Json.Encode(heading) + "]"));
        Assert.Contains("handoffHeadings", Assert.Throws<InvalidDataException>(() => Engine.Validate(manifest)).Message);
    }

    [Fact]
    public void ManifestRejectsDuplicateHeadingsAndHashesTheContract()
    {
        using var f = new Fixture();
        Assert.Throws<InvalidDataException>(() =>
            Engine.Validate(f.Manifest with { HandoffHeadings = ["## API", "## API"] }));
        Assert.NotEqual(Engine.ContractHash(f.Manifest, f.Manifest.Specs[0]),
            Engine.ContractHash(f.Manifest with { HandoffHeadings = ["## API"] }, f.Manifest.Specs[0]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletionUsesManifestContractAndImplementerHandoff(bool configured)
    {
        using var f = new Fixture();
        var manifest = DefaultGraph.Apply(f.Manifest with { HandoffHeadings = configured ? ["## API pública"] : null }); Engine.Validate(manifest);
        var handoff = configured ? "## API pública\nImplementado." : "Implementado sem seções fixas.";
        var runner = new FakeRunner((r, _) =>
        {
            Assert.Contains(configured ? "não traduza nem altere os títulos" : "Estrutura livre", r.Context);
            Assert.DoesNotContain("Contracts implemented", r.Context);
            return Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [],
                r.Role == Role.Reviewer ? "O revisor não substitui o handoff." : handoff));
        });
        var result = await GraphSequence.RunAsync(manifest, manifest.Specs[0], new GraphExecutor(runner, new FakeVerifier()), default);
        Assert.Equal("done", result!.TerminalNode);
        Assert.Equal(handoff, new Store(f.Root).Read<GraphCompletion>("001", GraphSequence.CompletionFile)!.Handoff);
    }

    [Fact]
    public async Task CompletionRejectsMissingConfiguredHeadingEvenWhenReviewerSuppliesIt()
    {
        using var f = new Fixture();
        var manifest = DefaultGraph.Apply(f.Manifest with { HandoffHeadings = ["## API pública"] }); Engine.Validate(manifest);
        var runner = new FakeRunner((r, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok", ["C1"], [],
            r.Role == Role.Reviewer ? "## API pública\nRevisado." : "Sem o título exigido.")));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => GraphSequence.RunAsync(manifest, manifest.Specs[0], new GraphExecutor(runner, new FakeVerifier()), default));
        Assert.Contains("maxVisits", error.Message);
        Assert.Contains(new Store(f.Root).Journal(), e => e.Kind == "InvariantRejected" && e.Data.GetProperty("description").GetString()!.Contains("## API pública"));
        Assert.False(GraphSequence.IsDone(manifest, manifest.Specs[0]));
    }
}
