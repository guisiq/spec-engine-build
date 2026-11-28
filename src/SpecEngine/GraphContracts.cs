using System.Text.Json.Serialization;
namespace SpecEngine;
public enum RoleCapability { Read, Write, Verify, Propose, Meta }
public sealed record RoleDefinition(string Id, RoleCapability[] Capabilities, string[] AllowedTools, string OutputSchemaId, string Model, ModelStep[]? Escalation = null, decimal? MaxAiCredits = null, bool Experimental = false, string? PromptTemplateRef = null);
public sealed record RoleSetDefinition(string Id, RoleDefinition[] Roles, string? Extends = null);
public enum GraphNodeType { Agent, Gate, Decision, Subgraph, FanOut, FanIn }
public sealed record GraphNode(string Id, GraphNodeType Type, string? Role = null, string[]? VerifyIds = null, string? Subgraph = null, int? MaxVisits = null, string? RoleId = null, string? TargetGraph = null, Dictionary<string, string>? InputBindings = null, decimal? BudgetShare = null, int? MaxCalls = null, Dictionary<string, string>? OutputBindings = null, string[]? Branches = null, FanInMode JoinMode = FanInMode.All, int? Quorum = null, string? Compose = null)
{
    [JsonIgnore] public string EffectiveRole => Role ?? RoleId ?? string.Empty;
    [JsonIgnore] public string? EffectiveSubgraph => TargetGraph ?? Subgraph;
}
public sealed record GraphDefinition(string Id, string RoleSet, string EntryNode, string[] TerminalNodes, GraphNode[] Nodes, GraphEdge[] Edges, int? MaxVisits = null, decimal? CreditBudget = null, LoopMiddlewareDefinition[]? Middleware = null, string[]? HashIgnore = null, int? MaxDepth = null, ParallelismDefinition? Parallelism = null, string? WorkloadProfile = null, string? TaskFamily = null);
public sealed record GraphEdge(string From, string To, int Priority = 0, EdgeGuard? Guard = null);
public sealed record EdgeGuard(Verdict? Verdict = null, bool? GateOk = null, int? ExitCode = null, int? NodeVisits = null, decimal? RemainingCredits = null, int? OpenFindings = null);
public sealed record GraphTransition(string From, string To, int Priority);
public sealed record BranchExecutionResult(string BranchId, GraphExecutionResult Result, GitWorktreeLease? Worktree = null);
public sealed record GraphNodeResult(string NodeId, GraphNodeType Type, Verdict? Verdict = null, bool? GateOk = null, int? ExitCode = null, CommandResult[]? Commands = null, LoopOutcome Outcome = LoopOutcome.Active, GraphExecutionResult? SubgraphResult = null, BranchExecutionResult[]? BranchResults = null, string? SelectedBranch = null);
public sealed record GraphExecutionResult(string GraphId, string TerminalNode, string[] VisitedNodes, GraphTransition[] Transitions, GraphNodeResult[] NodeResults, decimal RemainingCredits = decimal.MaxValue, Dictionary<string, string>? State = null);
