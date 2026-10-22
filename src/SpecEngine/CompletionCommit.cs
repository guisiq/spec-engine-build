namespace SpecEngine;

public sealed record OwnedWrite(string Path, string Repository, string BaseHead, string? BaseHash, string Hash,
    bool InitiallyClean, string ExecutionId, string? BeforeHash = null);
public sealed record CommitReceipt(string Repository, string Commit, string[] Paths, DateTimeOffset At);

/// <summary>Commits only broker-owned writes after review and final gates; never stages unrelated files. When a write lands in a submodule, the resulting gitlink is propagated up to each superproject so the parent repository records the change too.</summary>
public static class CompletionCommit
{
    public const string WritesFile = "owned-writes.json";
    public const string ReceiptsFile = "commits.json";

    public static async Task RecordWriteAsync(Manifest m, SpecDefinition spec, Store store, string path, string content,
        string executionId, CancellationToken ct)
    {
        var full = Paths.Inside(m.Workspace, path);
        path = Path.GetRelativePath(m.Workspace, full);
        var writes = store.Read<OwnedWrite[]>(spec.Id, WritesFile) ?? [];
        writes = await ReconcileAsync(m, spec, store, writes, executionId, ct);
        var previous = writes.SingleOrDefault(w => SamePath(w.Path, path));
        var before = File.Exists(full) ? Identity.FileHash(full) : null;
        if (previous is not null && previous.Hash != before && previous.BeforeHash != before)
            throw new InvalidOperationException("Arquivo alterado fora da execução registrada; escrita automática recusada: " + path);
        if (previous is null)
        {
            var repo = await RepositoryAsync(full, ct);
            var relative = Path.GetRelativePath(repo, full);
            var status = await GitAsync(repo, ["status", "--porcelain=v1", "--untracked-files=all", "--", relative], ct);
            var tracked = await GitResultAsync(repo, ["ls-files", "--error-unmatch", "--", relative], ct);
            if (tracked.TimedOut || tracked.ExitCode is not (0 or 1))
                throw new InvalidOperationException("Falha ao verificar arquivo versionado: " + path + ": " + Redaction.Apply(tracked.Output));
            previous = new(path, repo, await GitAsync(repo, ["rev-parse", "HEAD"], ct), before, "",
                before is null || (tracked.ExitCode == 0 && status.Length == 0), executionId);
        }
        var owned = previous with { Hash = Identity.Text(content), ExecutionId = executionId, BeforeHash = before };
        store.Write(spec.Id, WritesFile, writes.Where(w => !SamePath(w.Path, path)).Append(owned).ToArray());
    }

    public static async Task<CommitReceipt[]> ApplyAsync(Manifest m, SpecDefinition spec, Store store, string executionId, CancellationToken ct)
    {
        var writes = store.Read<OwnedWrite[]>(spec.Id, WritesFile) ?? [];
        writes = await ReconcileAsync(m, spec, store, writes, executionId, ct);
        if (writes.Length == 0)
            store.Event(executionId, "CommitUnchanged", new { reason = "Nenhuma escrita registrada para commit; alterações preexistentes não são adotadas." }, spec.Id);
        var batches = new List<OwnedWrite[]>();
        foreach (var group in writes.GroupBy(w => w.Repository))
        {
            var changed = new List<OwnedWrite>();
            foreach (var write in group)
            {
                var full = Paths.Inside(m.Workspace, write.Path);
                if (!File.Exists(full) || Identity.FileHash(full) != write.Hash)
                    throw new InvalidOperationException("Conteúdo divergiu da escrita registrada; commit recusado: " + write.Path);
                if (!SamePath(await RepositoryAsync(full, ct), write.Repository))
                    throw new InvalidOperationException("Repositório do arquivo mudou: " + write.Path);
                if (!Paths.IsWritable(m, spec, full)
                    || m.AuthorityFiles.Concat(m.Specs.SelectMany(s => s.Inputs)).Any(p => SamePath(Paths.Inside(m.Workspace, p), full)))
                    throw new UnauthorizedAccessException("Commit fora das permissões da spec: " + write.Path);
                if (write.BaseHash == write.Hash) continue;
                if (!write.InitiallyClean)
                    throw new InvalidOperationException("Commit recusado: arquivo já continha alterações antes da primeira escrita da engine: " + write.Path);
                changed.Add(write);
            }
            if (changed.Count > 0) batches.Add(changed.OrderBy(w => w.Path, StringComparer.Ordinal).ToArray());
        }
        // Preflight all repositories before the first commit; failures never discard earlier work.
        foreach (var batch in batches) await CheckAsync(m, batch, spec.Id, ct);
        var receipts = (store.Read<CommitReceipt[]>(spec.Id, ReceiptsFile) ?? []).ToList();
        var committedRepos = new List<string>();
        foreach (var batch in batches)
        {
            var repo = batch[0].Repository;
            var paths = batch.Select(w => Path.GetRelativePath(repo, Paths.Inside(m.Workspace, w.Path))).ToArray();
            var marker = Marker(spec.Id, batch);
            store.Event(executionId, "CommitIntent", new { repository = repo, paths, marker }, spec.Id);
            try
            {
                var head = await CheckAsync(m, batch, spec.Id, ct);
                if (head == batch[0].BaseHead)
                {
                    var dirty = await GitAsync(repo, ["status", "--porcelain=v1", "--untracked-files=all", "--", .. paths], ct);
                    if (dirty.Length == 0)
                    {
                        store.Event(executionId, "CommitUnchanged", new { repository = repo, paths, reason = "Sem diferença Git após normalização; nenhum commit vazio criado." }, spec.Id);
                        continue;
                    }
                    // Intent-to-add allows --only to include new files without staging their contents.
                    await GitAsync(repo, ["add", "--intent-to-add", "--", .. paths], ct);
                    var hooks = Path.Combine(store.Root, "empty-commit-hooks");
                    Directory.CreateDirectory(hooks);
                    if (Directory.EnumerateFileSystemEntries(hooks).Any())
                        throw new InvalidOperationException("Diretório isolado de hooks não está vazio.");
                    await GitAsync(repo, ["-c", "core.hooksPath=" + hooks, "commit", "--only", "-m",
                        $"SpecEngine: {spec.Id}\n\n{marker}\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", "--", .. paths], ct);
                    head = await GitAsync(repo, ["rev-parse", "HEAD"], ct);
                }
                var receipt = new CommitReceipt(repo, head, batch.Select(w => w.Path).ToArray(), DateTimeOffset.UtcNow);
                if (receipts.All(r => r.Commit != head || !SamePath(r.Repository, repo))) receipts.Add(receipt);
                store.Write(spec.Id, ReceiptsFile, receipts.ToArray());
                store.Event(executionId, "CommitCompleted", receipt, spec.Id);
                if (head != batch[0].BaseHead) committedRepos.Add(repo);
            }
            catch (Exception ex)
            {
                store.Event(executionId, "CommitFailed", new { repository = repo, error = Redaction.Apply(ex.Message) }, spec.Id);
                throw;
            }
        }
        // Propagate submodule gitlinks only after every batch is committed, so a parent-repo batch
        // is never reconciled against a HEAD that gitlink propagation moved mid-flight. Deepest first.
        foreach (var r in committedRepos.Distinct().OrderByDescending(p => p.Length))
            await PropagateGitlinkAsync(store, r, spec.Id, executionId, ct);
        store.Write(spec.Id, WritesFile, Array.Empty<OwnedWrite>());
        return receipts.ToArray();
    }

    private static async Task<OwnedWrite[]> ReconcileAsync(Manifest m, SpecDefinition spec, Store store, OwnedWrite[] writes,
        string executionId, CancellationToken ct)
    {
        foreach (var group in writes.GroupBy(w => w.Repository).ToArray())
        {
            var head = await GitAsync(group.Key, ["rev-parse", "HEAD"], ct);
            if (group.All(w => w.BaseHead == head)) continue;
            var batch = group.Where(w => w.BaseHash != w.Hash).OrderBy(w => w.Path, StringComparer.Ordinal).ToArray();
            if (batch.Length == 0)
                throw new InvalidOperationException("HEAD mudou fora desta execução; reconciliação recusada em " + group.Key);
            head = await CheckAsync(m, batch, spec.Id, ct);
            var receipts = store.Read<CommitReceipt[]>(spec.Id, ReceiptsFile) ?? [];
            var receipt = new CommitReceipt(group.Key, head, batch.Select(w => w.Path).ToArray(), DateTimeOffset.UtcNow);
            if (receipts.All(r => r.Commit != head || !SamePath(r.Repository, group.Key)))
                store.Write(spec.Id, ReceiptsFile, receipts.Append(receipt).ToArray());
            store.Event(executionId, "CommitRecovered", receipt, spec.Id);
            writes = writes.Where(w => !SamePath(w.Repository, group.Key)).ToArray();
            store.Write(spec.Id, WritesFile, writes);
        }
        return writes;
    }

    private static async Task<string> CheckAsync(Manifest m, OwnedWrite[] batch, string spec, CancellationToken ct)
    {
        var repo = batch[0].Repository;
        var head = await GitAsync(repo, ["rev-parse", "HEAD"], ct);
        if (batch.Any(w => w.BaseHead != head))
        {
            // Reconcile a crash after git commit but before its receipt was persisted.
            var parent = await GitAsync(repo, ["rev-parse", "HEAD^"], ct);
            var message = await GitAsync(repo, ["log", "-1", "--format=%B"], ct);
            if (batch.Any(w => w.BaseHead != parent) || !message.Split('\n').Contains(Marker(spec, batch)))
                throw new InvalidOperationException("HEAD mudou fora desta execução; commit recusado em " + repo);
        }
        foreach (var write in batch)
        {
            var full = Paths.Inside(m.Workspace, write.Path);
            if (!File.Exists(full) || Identity.FileHash(full) != write.Hash)
                throw new InvalidOperationException("Conteúdo alterado após revisão: " + write.Path);
            var relative = Path.GetRelativePath(repo, full);
            var staged = await GitAsync(repo, ["diff", "--cached", "--name-only", "--", relative], ct);
            if (staged.Length > 0)
                throw new InvalidOperationException("Índice já contém alterações neste arquivo; commit recusado: " + write.Path);
        }
        return head;
    }

    /// <summary>After a submodule commit, records the updated gitlink in each enclosing superproject so the parent repository is not left with a dirty pointer.</summary>
    private static async Task PropagateGitlinkAsync(Store store, string repo, string spec, string executionId, CancellationToken ct)
    {
        var child = repo;
        while (true)
        {
            var super = await GitAsync(child, ["rev-parse", "--show-superproject-working-tree"], ct);
            if (string.IsNullOrEmpty(super)) return;
            super = Path.GetFullPath(super);
            var relative = Path.GetRelativePath(super, child).Replace('\\', '/');
            var status = await GitAsync(super, ["status", "--porcelain=v1", "--", relative], ct);
            if (status.Length == 0) { child = super; continue; }
            var staged = await GitAsync(super, ["diff", "--cached", "--name-only", "--", relative], ct);
            if (staged.Length > 0)
                throw new InvalidOperationException("Índice do superprojeto já contém o gitlink; commit recusado: " + relative);
            var hooks = Path.Combine(store.Root, "empty-commit-hooks");
            Directory.CreateDirectory(hooks);
            if (Directory.EnumerateFileSystemEntries(hooks).Any())
                throw new InvalidOperationException("Diretório isolado de hooks não está vazio.");
            await GitAsync(super, ["add", "--", relative], ct);
            await GitAsync(super, ["-c", "core.hooksPath=" + hooks, "commit", "--only", "-m",
                $"SpecEngine: {spec} (submódulo {relative})\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", "--", relative], ct);
            var head = await GitAsync(super, ["rev-parse", "HEAD"], ct);
            store.Event(executionId, "GitlinkCommitted", new { superproject = super, submodule = relative, commit = head }, spec);
            child = super;
        }
    }

    private static string Marker(string spec, OwnedWrite[] batch) =>
        "SpecEngine-Change: " + spec + "/" + Identity.Text(string.Join('\n', batch.Select(w => w.Path + ":" + w.Hash)));

    private static bool SamePath(string a, string b) => string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    private static async Task<string> RepositoryAsync(string path, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(path)!;
        while (!Directory.Exists(directory)) directory = Path.GetDirectoryName(directory) ?? throw new InvalidDataException("Diretório Git ausente.");
        return Path.GetFullPath(await GitAsync(directory, ["rev-parse", "--show-toplevel"], ct));
    }
    private static Task<CommandResult> GitResultAsync(string directory, string[] args, CancellationToken ct) =>
        Processes.RunAsync(new("git", "git", ["--no-pager", "--literal-pathspecs", "-c", "core.quotepath=false", .. args], 120), directory, ct);
    private static async Task<string> GitAsync(string directory, string[] args, CancellationToken ct)
    {
        var result = await GitResultAsync(directory, args, ct);
        if (result.ExitCode != 0 || result.TimedOut)
            throw new InvalidOperationException($"Git falhou ({result.ExitCode}, timeout={result.TimedOut}): {Redaction.Apply(result.Output)}");
        return result.Output.TrimEnd('\r', '\n');
    }
}
