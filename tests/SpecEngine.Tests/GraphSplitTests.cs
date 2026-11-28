using SpecEngine;
using Xunit;

namespace SpecEngine.Tests;

public sealed class GraphSplitTests
{
    private const string Parent = "001", First = "001a-core", Second = "001b-integration";
    private static SplitProposal Proposal(string parent = Parent) => new(parent, "Separate calibration from integration.", ["3 independent gate failures"],
        [new(First, "Calibration", "Measure", ["core"], [], ["calibrate"], ["measured"]),
         new(Second, "Integration", "Verify", ["integration"], [], ["integrate"], ["verified"])]);

    private static string Setup(Fixture f, bool automatic = true)
    {
        var graph = new GraphDefinition("normal", "roles", "work", ["done"],
            [new("work", GraphNodeType.Agent, Role: "Implementer"), new("gate", GraphNodeType.Gate, VerifyIds: ["check"]),
             new("analysis", GraphNodeType.Agent, Role: "Analyst"), new("done", GraphNodeType.Decision)],
            [new("work", "gate"), new("gate", "analysis"), new("analysis", "done")]);
        var spec = f.Manifest.Specs.Single();
        var m = f.Manifest with
        {
            Workspace = ".", Specs = [spec with { Id = "000" }, spec with { Dependencies = ["000"], WritableRoots = ["results"] }, spec with { Id = "002", Dependencies = [Parent] }],
            Graphs = [graph, graph with { Id = "special" }], Middleware = [new("invariant-verifier")],
            RoleSets = [new("roles", [new("Implementer", [RoleCapability.Write], ["files.write"], "agent-result-v3", "test"),
                                       new("Analyst", [RoleCapability.Read], ["files.read"], "agent-result-v3", "test")])],
            Execution = new(ExecutionMode.Graph, graph.Id, automatic),
            SpecProfiles = new() { ["experiment"] = new([Parent], Graph: "special") },
            Objectives = [new("objective", "Test the hypothesis", "special", [Parent])],
        };
        var path = Path.Combine(f.Root, "manifest.json");
        Store.Atomic(path, Json.Encode(m));
        return path;
    }

    private static GraphExecutor Executor(Func<AgentRequest, SplitProposal?> decide, bool failGate = false) =>
        new(new FakeRunner((r, _) => Task.FromResult(new AgentResult(Verdict.Pass, "ok", r.Spec.Criteria.Select(c => c.Id).ToArray(),
            [], "Handoff with evidence.", Split: decide(r), Usage: new(1, "test")))), new FakeVerifier(failGate));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplansAndVerifiesChildrenBeforeParent(bool interrupt)
    {
        using var f = new Fixture(); var path = Setup(f); var order = new List<string>();
        var store = new Store(f.Root); using var stop = new CancellationTokenSource();
        GraphExecutor Factory(Manifest m) => Executor(r =>
        {
            if (r.Role == Role.Implementer)
            {
                order.Add(r.Spec.Id);
                File.WriteAllText(Path.Combine(f.Root, "src", "shared.txt"), r.Spec.Id);
            }

            return r.Role == Role.Analyst && r.Spec.Id == Parent && !m.Specs.Any(s => s.Parent == Parent) ? Proposal() : null;
        });
        if (interrupt)
        {
            await GraphSequence.RunPlanAsync(path, "V1", "000", "000", Factory, default);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphSequence.RunPlanAsync(path, "V1", Parent, Parent, Factory,
                stop.Token, report: (s, _) => { if (s.Id == First) stop.Cancel(); }));
            var partial = Engine.Load(path);
            Assert.True(GraphSequence.IsDone(partial, partial.Specs.Single(s => s.Id == First)));
            Assert.False(GraphSequence.IsDone(partial, partial.Specs.Single(s => s.Id == Parent)));
            await GraphSequence.RunPlanAsync(path, "V1", Parent, Parent, Factory, default);
            Assert.DoesNotContain("002", order);
        }
        await GraphSequence.RunPlanAsync(path, "V1", null, null, Factory, default);
        Assert.Equal(["000", Parent, First, Second, Parent, "002"], order);
        var m = Engine.Load(path); Engine.Validate(m);
        var children = m.Specs.Where(s => s.Parent == Parent).ToArray();
        Assert.Equal([First, Second], children.Select(s => s.Id));
        Assert.Equal(["000"], children[0].Dependencies);
        Assert.Equal([First], children[1].Dependencies);
        Assert.Equal("C1", Assert.Single(m.Specs.Single(s => s.Id == Parent).Criteria).Id);
        Assert.All(children, s =>
        {
            Assert.Equal("special", GraphSequence.GraphFor(m, s.Id));
            Assert.Contains(s.Id, m.Objectives!.Single().Specs);
            Assert.Equal(["check"], Assert.Single(s.Criteria).VerifyIds);
            Assert.Equal(["results"], s.WritableRoots ?? []);
            Assert.True(File.Exists(Paths.Inside(f.Root, s.Inputs[^1])));
        });
        Assert.All(m.Specs, s => Assert.True(GraphSequence.IsDone(m, s)));
        Assert.Single(store.Journal(), e => e.Kind == "SplitApplied");
        Assert.Null(store.Read<RunState>(Parent, "state.json"));
        Assert.DoesNotContain("manifest.json", store.Read<GraphCompletion>(Parent, "graph-completion.json")!.Outputs.Keys);
    }

    [Fact]
    public async Task ResumesPartialPublicationAndNeverCompletesParentOnChildGateFailure()
    {
        using var f = new Fixture(); var path = Setup(f); var original = File.ReadAllText(path);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GraphSequence.RunPlanAsync(path, "V1", null, Parent,
            _ => Executor(r => r.Spec.Id == Parent && r.Role == Role.Analyst ? Proposal() : null), stop.Token,
            report: (_, result) => { if (result?.Split is not null) stop.Cancel(); }));

        // Recreate the durable state after the first child document but before manifest publication.
        Store.Atomic(path, original);
        File.Delete(Path.Combine(f.Root, Second, "spec.md"));
        var calls = new List<string>();
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => GraphSequence.RunPlanAsync(path, "V1", Parent, Parent,
            _ => Executor(r => { calls.Add(r.Spec.Id); return null; }, failGate: true), default));
        Assert.Contains("Gate obrigatório", failure.Message);
        Assert.NotEmpty(calls); Assert.All(calls, id => Assert.Equal(First, id));
        var m = Engine.Load(path); Engine.Validate(m);
        Assert.Equal(2, m.Specs.Count(s => s.Parent == Parent));
        Assert.False(GraphSequence.IsDone(m, m.Specs.Single(s => s.Id == Parent)));
        await GraphSequence.RunPlanAsync(path, "V1", Parent, Parent, _ => Executor(_ => null), default);
        Assert.True(GraphSequence.IsDone(m, m.Specs.Single(s => s.Id == Parent)));
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("wrong-role")]
    [InlineData("disabled")]
    [InlineData("collision")]
    [InlineData("objective")]
    public async Task RejectsUnsafeOrDisabledSplitWithoutPublishingChildren(string reason)
    {
        using var f = new Fixture(); var path = Setup(f, automatic: reason != "disabled"); var before = File.ReadAllText(path);
        var secondFile = Path.Combine(f.Root, Second, "spec.md");
        if (reason == "collision") Store.Atomic(secondFile, "existing");
        var executor = Executor(r => r.Spec.Id == Parent && r.Role == (reason == "wrong-role" ? Role.Implementer : Role.Analyst)
            ? reason == "invalid" ? Proposal() with { Metrics = [] } : Proposal() : null);
        async Task Run()
        {
            if (reason == "objective") await new ObjectiveScheduler(executor).ExecuteAsync(Engine.Load(path), "objective", default);
            else await GraphSequence.RunPlanAsync(path, "V1", null, null, _ => executor, default);
        }
        var failure = await Record.ExceptionAsync(Run);
        Assert.True(failure is InvalidDataException or InvalidOperationException, failure?.ToString());
        Assert.Equal(before, File.ReadAllText(path));
        Assert.False(File.Exists(Path.Combine(f.Root, First, "spec.md")));
        if (reason == "collision") Assert.Equal("existing", File.ReadAllText(secondFile));
        Assert.False(GraphSequence.IsDone(Engine.Load(path), Engine.Load(path).Specs.Single(s => s.Id == Parent)));
    }

    [Theory]
    [InlineData(First)]
    [InlineData(Parent)]
    public async Task RejectsRecursiveOrRepeatedSplit(string repeatAt)
    {
        using var f = new Fixture(); var path = Setup(f);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => GraphSequence.RunPlanAsync(path, "V1", null, null,
            m => Executor(r => r.Role != Role.Analyst ? null :
                !m.Specs.Any(s => s.Parent == Parent) && r.Spec.Id == Parent ? Proposal() :
                r.Spec.Id == repeatAt ? Proposal(repeatAt) with { Subspecs = [.. Proposal().Subspecs.Select(s => s with { Id = s.Id + "-new" })] } : null), default));
        Assert.Contains(repeatAt == Parent ? "já foi dividida" : "não podem ser divididas", error.Message);
        Assert.Equal(2, Engine.Load(path).Specs.Count(s => s.Parent == Parent));
    }
}
