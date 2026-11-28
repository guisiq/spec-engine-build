using System.Collections.Concurrent;
namespace SpecEngine;

public sealed class GitWorktreeLease : IAsyncDisposable
{
    internal string Repository { get; init; } = "";
    public string Path { get; internal init; } = "";
    public string BranchId { get; internal init; } = "";
    public string Commit { get; internal set; } = "";
    public bool Integrated { get; internal set; }
    private int disposed;
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        var gate = GitWorktreeIsolation.GateFor(Repository); await gate.WaitAsync();
        try { var result = await Processes.RunAsync(new CommandSpec("remove", "git", ["worktree", "remove", "--force", Path]), Repository, CancellationToken.None); if (result.ExitCode != 0 && Directory.Exists(Path)) throw new InvalidOperationException("Falha ao remover git worktree: " + result.Output.Trim()); var prune = await Processes.RunAsync(new CommandSpec("prune", "git", ["worktree", "prune"]), Repository, CancellationToken.None); if (prune.ExitCode != 0) throw new InvalidOperationException("Falha ao limpar git worktrees: " + prune.Output.Trim()); var parent = Directory.GetParent(Path)?.FullName; if (parent is not null && Directory.Exists(parent)) Directory.Delete(parent, true); }
        finally { gate.Release(); }
    }
}

public sealed class GitWorktreeIsolation
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);
    internal static SemaphoreSlim GateFor(string repository) => Gates.GetOrAdd(Path.GetFullPath(repository), _ => new SemaphoreSlim(1, 1));
    public async Task<GitWorktreeLease> CreateAsync(string repository, string branchId, CancellationToken ct)
    {
        repository = Path.GetFullPath(repository); Paths.Id(branchId); var path = Path.Combine(Path.GetTempPath(), "spec-engine-worktrees", Guid.NewGuid().ToString("N"), branchId); var parent = Path.GetDirectoryName(path)!; Directory.CreateDirectory(parent); var gate = GateFor(repository); await gate.WaitAsync(ct);
        try { var add = await Git(repository, "add", ct, "worktree", "add", "--quiet", "--detach", path, "HEAD"); if (add.ExitCode != 0) { Directory.Delete(parent, true); throw new InvalidOperationException("Falha ao criar git worktree: " + add.Output.Trim()); } return new GitWorktreeLease { Repository = repository, Path = path, BranchId = branchId }; } finally { gate.Release(); }
    }
    public async Task SnapshotAsync(GitWorktreeLease lease, CancellationToken ct)
    {
        var gate = GateFor(lease.Repository); await gate.WaitAsync(ct);
        try { await SnapshotUnlockedAsync(lease, ct); } finally { gate.Release(); }
    }
    private static async Task SnapshotUnlockedAsync(GitWorktreeLease lease, CancellationToken ct)
    {
        var status = await Git(lease.Path, "status", ct, "status", "--porcelain", "--", ".", ":(exclude).spec-engine"); if (status.ExitCode != 0) throw new InvalidOperationException("Falha ao inspecionar git worktree: " + status.Output.Trim()); if (status.Output.Trim().Length == 0) return; var add = await Git(lease.Path, "stage", ct, "add", "-A"); if (add.ExitCode != 0) throw new InvalidOperationException("Falha ao preparar git worktree: " + add.Output.Trim()); var unstage = await Git(lease.Path, "unstage", ct, "rm", "-r", "--cached", "--ignore-unmatch", "--", ".spec-engine"); if (unstage.ExitCode != 0) throw new InvalidOperationException("Falha ao preparar git worktree: " + unstage.Output.Trim()); var diff = await Git(lease.Path, "diff", ct, "diff", "--cached", "--quiet"); if (diff.ExitCode == 0) return; var commit = await Git(lease.Path, "commit", ct, "-c", "user.name=SpecEngine", "-c", "user.email=spec-engine@localhost", "commit", "--quiet", "-m", "SpecEngine branch " + lease.BranchId); if (commit.ExitCode != 0) throw new InvalidOperationException("Falha ao registrar git worktree: " + commit.Output.Trim()); var head = await Git(lease.Path, "head", ct, "rev-parse", "HEAD"); lease.Commit = head.ExitCode == 0 ? head.Output.Trim() : throw new InvalidOperationException("Falha ao identificar commit do worktree.");
    }
    public async Task IntegrateAsync(GitWorktreeLease lease, CancellationToken ct) => await IntegrateAllAsync([lease], ct);
    public async Task IntegrateAllAsync(IEnumerable<GitWorktreeLease> source, CancellationToken ct)
    {
        var leases = source.OrderBy(x => x.BranchId, StringComparer.Ordinal).ToArray(); if (leases.Length == 0 || leases.All(x => x.Integrated)) return; var repository = leases[0].Repository; if (leases.Any(x => !string.Equals(x.Repository, repository, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))) throw new InvalidDataException("Worktrees de repositorios diferentes nao podem ser integrados juntos."); var gate = GateFor(repository); await gate.WaitAsync(ct); string? initialHead = null;
        try { foreach (var lease in leases.Where(x => !x.Integrated)) if (lease.Commit.Length == 0) await SnapshotUnlockedAsync(lease, ct); var clean = await Git(repository, "clean", ct, "status", "--porcelain", "--untracked-files=no"); if (clean.ExitCode != 0 || clean.Output.Trim().Length != 0) throw new InvalidOperationException("Integracao GitWorktree exige branch principal limpa."); var head = await Git(repository, "head", ct, "rev-parse", "HEAD"); if (head.ExitCode != 0) throw new InvalidOperationException("Falha ao identificar HEAD inicial."); initialHead = head.Output.Trim(); foreach (var lease in leases.Where(x => !x.Integrated && x.Commit.Length > 0)) { var cherry = await Git(repository, "merge", ct, "cherry-pick", lease.Commit); if (cherry.ExitCode != 0) throw new InvalidOperationException("Conflito ao integrar git worktree: " + cherry.Output.Trim()); lease.Integrated = true; } foreach (var lease in leases) lease.Integrated = true; } catch { if (initialHead is not null) await RollbackAsync(repository, initialHead); foreach (var lease in leases) lease.Integrated = false; throw; } finally { gate.Release(); }
    }
    private static async Task RollbackAsync(string repository, string head) { await Git(repository, "abort", CancellationToken.None, "cherry-pick", "--abort"); var reset = await Git(repository, "rollback", CancellationToken.None, "reset", "--hard", head); if (reset.ExitCode != 0) throw new InvalidOperationException("Falha ao reverter branch principal apos conflito: " + reset.Output.Trim()); }
    private static Task<CommandResult> Git(string directory, string id, CancellationToken ct, params string[] args) => Processes.RunAsync(new CommandSpec(id, "git", args), directory, ct);
}
