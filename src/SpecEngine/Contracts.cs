using System.Text.Json;
using System.Text.Json.Serialization;
namespace SpecEngine;
public static class Json { public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new JsonStringEnumConverter() }, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow }; public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Options); public static T Decode<T>(string value) => JsonSerializer.Deserialize<T>(value, Options) ?? throw new InvalidDataException("JSON vazio."); }
public enum Phase { Pending, Implementing, Verifying, Reviewing, FinalVerification, Done, Blocked }
public enum Role { Implementer, Repairer, Reviewer, Architect, Analyst }
public enum Verdict { Pass, Repair, Blocked }
public sealed record Criterion(string Id, string Description, string[] VerifyIds);
public enum GateStage { Fast, Heavy }
public sealed record CommandSpec(string Id, string FileName, string[] Arguments, int TimeoutSeconds = 120, bool Required = true, GateStage Stage = GateStage.Fast);
public sealed record LoopMiddlewareDefinition(string Name, bool Enabled = true, decimal CreditFloor = 30, int MaxOutputChars = 32000, int HandoffMaxBytes = 16384, int HeartbeatTimeoutSeconds = 120, string[]? TargetPaths = null);
public sealed record SpecDefinition(string Id, string Scope, string[] Dependencies, string[] Inputs, Criterion[] Criteria, string? Parent = null, string[]? WritableRoots = null);
public sealed record ObjectiveDefinition(string Id, string Goal, string Graph, string[] Specs, decimal? CreditBudget = null, int? MaxWallSeconds = null, string? PostObjectiveGraph = null, int? MaxConsecutiveDiagnosticIterations = null, string? WorkloadProfile = null, string? TaskFamily = null, string? RunId = null);
public sealed record GraphModule(string[]? Imports, RoleSetDefinition[]? RoleSets, GraphDefinition[]? Graphs, LoopMiddlewareDefinition[]? Middleware);
public sealed record RoleSettings(Role Role, string Model, decimal? MaxAiCredits = null, bool Experimental = false, ModelStep[]? Escalation = null, string? RoleId = null, string? RoleInstructions = null)
{
    // Papel customizado (baseRole): id próprio do manifesto; o enum Role é só o comportamento herdado.
    public string Name => RoleId ?? Role.ToString();
}
public sealed record ModelStep(int AfterCalls, string Model, decimal? MaxAiCredits = null);
public sealed record ExternalPrerequisite(string SpecId, string StatusFile, string StateFile, string? Handoff = null);
public sealed partial record Manifest(string Workspace, string[] AuthorityFiles, SpecDefinition[] Specs, CommandSpec[] Verification, string[] WritableRoots, int MaxAttempts = 3, int ContextChars = 48000, int AgentTimeoutSeconds = 900, string Model = "", string CopilotPath = "copilot", string? SandboxImage = null, RoleSettings[]? Roles = null, decimal? CreditBudget = null, int AnalyzeEvery = 0, int MaxAnalystRuns = 5, string? RepairPromotionModel = null, int RepairPromotionAfter = 0, ExternalPrerequisite[]? ExternalPrerequisites = null, string[]? SnapshotExclude = null, int AddendumTimeoutSeconds = 600, int MaxToolCalls = 100, LocalDecisionSettings? LocalDecision = null, int AnalystTunedAfter = 3, bool AutoCommit = false, Dictionary<string, McpServerSettings>? McpServers = null, LoopSettings? Loop = null, string[]? HandoffHeadings = null, Dictionary<string, SpecProfile>? SpecProfiles = null, RoleSetDefinition[]? RoleSets = null, GraphDefinition[]? Graphs = null, LoopMiddlewareDefinition[]? Middleware = null, string[]? HashIgnore = null, string[]? Imports = null, ObjectiveDefinition[]? Objectives = null, int MaxSubgraphDepth = 8, int? MaxConsecutiveDiagnosticIterations = null, ParallelismDefinition? Parallelism = null);
public sealed partial record Manifest
{
    public JsonElement? MetaPolicy { get; init; }
    public ExecutionSettings? Execution { get; init; }
    /// <summary>Sobrescreve os templates de prompt dos agentes (ver <see cref="PromptTemplates.Slots"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Dictionary<string, PromptText>? Prompts { get; init; }
}
public enum ExecutionMode { Standard, Graph }
public enum ExternalEditPolicy { Block, Warn }
public sealed record ExecutionSettings(ExecutionMode Mode = ExecutionMode.Standard, string? DefaultGraph = null, bool AutoApproveSplits = false, ExternalEditPolicy ExternalEdits = ExternalEditPolicy.Block, decimal SubmitReserve = 0.2m, ContextSettings? Context = null);
/// <summary>Contexto inicial dos agentes: pacote de contratos + handoff entre etapas, deduplicação de leituras e classificação de arquivos.</summary>
public sealed record ContextSettings(bool Pack = true, bool DedupReads = true, int ContractChars = 32000, int HandoffChars = 8000, int HandoffRuns = 2, string[]? Contracts = null, string[]? Evidence = null)
{
    public static readonly string[] DefaultEvidence = ["**/*.log", "**/*.txt", "**/*.csv", "**/*.jsonl", "**/*.trx"];
    public static ContextSettings For(Manifest manifest) => manifest.Execution?.Context ?? new(Pack: false);
}
public sealed record SpecProfile(string[] Specs, RoleSettings[]? Roles = null, int? ContextChars = null, int? MaxToolCalls = null, string[]? AuthorityWrites = null, decimal? CreditBudget = null, string? Graph = null);
public sealed record McpServerSettings(string Type, string[] Tools, string? Command = null, string[]? Args = null, string? Url = null, Dictionary<string, string>? Env = null, Dictionary<string, string>? Headers = null, int? TimeoutMs = null);
public sealed record LoopSettings(string Scope, string IdPrefix, string ProposalFile, string SpecRoot, string AnalysisTemplate, string[] CommonInputs, string[] VerifyIds, string[] AnalysisAcceptance, int MaxIterations = 20, LoopDecision[]? ApprovalRequiredFor = null);
public enum LoopDecision { Deepen, ScaleUp, Pivot, RefuteBranch, Stop }
public sealed record LoopSpecProposal(string Slug, string Title, string Goal, string[] Scope, string[] OutOfScope, string[] Tasks, string[] Acceptance, string? Profile = null);
public sealed record LoopProposal(int Iteration, LoopDecision Decision, string Rationale, string[] Evidence, LoopSpecProposal[] Specs, string[]? CarryForward = null, string? AnalysisProfile = null);
public sealed record LoopState(int Iteration, string? AppliedProposalHash, string? PendingProposalHash, string[] SpecIds, string Message, DateTimeOffset At);
public sealed record LocalDecisionSettings(string Endpoint, string? Command = null, string[]? Arguments = null, long BudgetBytes = 2_000_000_000, int StartupSeconds = 120, ModelIdentity? Model = null);
public sealed record Finding(string Id, string CriterionId, string Description, string Evidence);
public sealed record SourceRef(string Path, string Hash);
public sealed record MemoryProposal(MemoryKind Kind, string Statement, SourceRef[] Sources, string? Supersedes = null, string? Condition = null, string? Action = null, string[]? ValidFor = null);
public sealed record ProgressNote(string StopReason, string NextAction, string[]? DiscardedHypotheses = null);
public sealed record VerifyAddendumRequest(string Name, string Reason, string Source);
public sealed record SubspecProposal(string Id, string Title, string Goal, string[] Scope, string[] OutOfScope, string[] Tasks, string[] Acceptance);
public sealed record SplitProposal(string Parent, string Rationale, string[] Metrics, SubspecProposal[] Subspecs, string[]? ParentKeeps = null);
public sealed record AgentUsage(decimal? AiCredits, string Source, string? Error = null);
public sealed record AgentResult(Verdict Verdict, string Summary, string[] CoveredCriteria, Finding[] Findings, string Handoff, MemoryProposal[]? Memories = null, ProgressNote? Progress = null, VerifyAddendumRequest[]? VerifyAddenda = null, SplitProposal? Split = null, AgentUsage? Usage = null);
public sealed record ExecutionBudget(int AgentTimeoutSeconds, int ToolCalls, int ContextChars);
public sealed record ExecutionEnvelope(string ExecutionId, Role Role, string SpecId, string Scope, int Attempt, string[] CriterionIds, string BaseContentHash, string ManifestHash, string PromptVersion, string PolicyVersion, string ResultSchemaVersion, string[] MemoryIds, string ContextHash, ExecutionBudget Budget, string[] Tools, DateTimeOffset At, string? Model = null, decimal? MaxAiCredits = null, string? Profile = null, int? AnalysisNumber = null);
public sealed record AgentRequest(string ExecutionId, Role Role, SpecDefinition Spec, string Context, string Workspace, ExecutionEnvelope? Envelope = null, RoleSettings? Settings = null);
public interface IAgentRunner { Task<AgentResult> RunAsync(AgentRequest request, ToolBroker tools, CancellationToken ct); }
public sealed record CommandResult(string Id, int ExitCode, bool TimedOut, string Output, long ElapsedMs);
public interface IVerifier { Task<CommandResult[]> VerifyAsync(Manifest manifest, CancellationToken ct); }
public sealed record Completion(string SpecId, string ContentHash, string ManifestHash, string HandoffHash, string ReviewExecutionId, DateTimeOffset At);
public sealed record RunState(string SpecId, Phase Phase, int Attempts, string? ContentHash, string? ReviewExecutionId, Finding[] Findings, string Message, DateTimeOffset At, int AnalystRuns = 0, int LastAnalyzedAttempt = 0, decimal CreditsSpent = 0, string? PendingSplit = null);
public sealed record CreditRecord(string ExecutionId, Role Role, string? Model, decimal? Measured, decimal Charged, string Source, string? Error, DateTimeOffset At);
public sealed record AddendumRecord(string Name, string Sha256, string Reason, Role RegisteredBy, string ExecutionId, DateTimeOffset At);
public sealed record JournalEntry(string ExecutionId, string Kind, DateTimeOffset At, JsonElement Data, string? SpecId = null);
public sealed record DiagnosticRecord(string Id, int ExitCode, bool TimedOut, long ElapsedMs, string ArtifactRef);
public sealed record ProgressRecord(string SpecId, int Attempt, string ExecutionId, Role Role, string BaseContentHash, string ResultContentHash, string[] ChangedFiles, DiagnosticRecord[] Diagnostics, string StopReason, string[] DiscardedHypotheses, string NextAction, DateTimeOffset At);
public sealed record UnconfirmedOperation(string ExecutionId, string CallId, string Tool, string? Target, string? CurrentHash, DateTimeOffset At);
public sealed record RecoveryReport(string SpecId, Phase InterruptedPhase, UnconfirmedOperation[] Operations, DateTimeOffset At);
public enum MemoryKind { Fact, Decision, Finding, Lesson } public enum MemoryStatus { Proposed, Verified, Superseded, Invalid } public enum Authority { Normative, Operational, CurrentSpec, Dependency, Evidence }
public sealed record MemoryRecord(string Id, MemoryKind Kind, string SpecId, string Statement, SourceRef[] Sources, Authority Authority, MemoryStatus Status, string[] ValidFor, string? Supersedes, string ProposedBy, string? StatusReason, string? Condition, string? Action, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public enum FindingStatus { Open, Resolved }
public sealed record LedgerEntry(string Key, string Source, string CriterionId, string Description, string[] AgentIds, string[] EvidenceRefs, FindingStatus Status, int Occurrences, string? ResolvedBy, DateTimeOffset FirstSeen, DateTimeOffset UpdatedAt);
