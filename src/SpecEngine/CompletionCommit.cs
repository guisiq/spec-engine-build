namespace SpecEngine;

public sealed record OwnedWrite(string Path, string Repository, string BaseHead, string? BaseHash, string Hash,
    bool InitiallyClean, string ExecutionId, string? BeforeHash = null);
public sealed record CommitReceipt(string Repository, string Commit, string[] Paths, DateTimeOffset At);

public static class CompletionCommit
{
    public const string WritesFile = "owned-writes.json";
    public const string ReceiptsFile = "commits.json";

    public static async Task RecordWriteAsync(Manifest m, SpecDefinition spec, Store store, string path, string content,
        string executionId, CancellationToken ct)
    {
        var full = Paths.Resolve(m, path);
        path = IsExternal(m, path) ? RepoPaths.Norm(path) : Path.GetRelativePath(m.Workspace, full);
        var writes = store.Read<OwnedWrite[]>(spec.Id, WritesFile) ?? [];
        writes = await ReconcileAsync(m, spec, store, writes, executionId, ct);
        var previous = writes.SingleOrDefault(w => SamePath(w.Path, path));
        var before = File.Exists(full) ? Identity.FileHash(full) : null;
        if (previous is not null && previous.Hash != before && previous.BeforeHash != before
            && !ExternalEdits.Accept(m, store, "write-base", path, previous.Hash, before, spec.Id))
            throw new InvalidOperationException("Arquivo alterado fora da execução registrada; escrita automática recusada: " + path);
        if (previous is null)
        {
            var repo = await RepositoryAsync(full, ct);
            var relative = Path.GetRelativePath(repo, full);
            var status = await GitAsync(repo, ["status", "--porcelain=v1", "--untracked-files=all", "--", relative], ct);
            var tracked = await GitResultAsync(repo, ["ls-files", "--error-unmatch", "--", relative], ct);
            if (tracked.TimedOut || tracked.ExitCode is not (0 or 1))
                throw new InvalidOperationException("Falha ao verificar arquivo versionado: " + path + ": " + Redaction.Apply(tracked.Output));
            var head = await GitAsync(repo, ["rev-parse", "HEAD"], ct);
            if (IsExternal(m, path)) await CheckExternalGitlinksAsync(repo, head, ct);
            previous = new(path, repo, head, before, "",
                before is null || (tracked.ExitCode == 0 && status.Length == 0), executionId);
        }
        var owned = previous with { Hash = Identity.Text(content), ExecutionId = executionId, BeforeHash = before };
        store.Write(spec.Id, WritesFile, writes.Where(w => !SamePath(w.Path, path)).Append(owned).ToArray());
    }

    public static async Task<OwnedWrite[]> ReconcileWritesAsync(Manifest m, SpecDefinition spec, Store store, string executionId, CancellationToken ct)
    {
        var writes = store.Read<OwnedWrite[]>(spec.Id, WritesFile) ?? [];
        return await ReconcileAsync(m, spec, store, writes, executionId, ct);
    }

    public static async Task<CommitReceipt[]> ApplyAsync(Manifest m, SpecDefinition spec, Store store, string executionId, CancellationToken ct)
    {
        var writes = store.Read<OwnedWrite[]>(spec.Id, WritesFile) ?? [];
        writes = await ReconcileAsync(m, spec, store, writes, executionId, ct);
        if (writes.Length == 0)
            store.Event(executionId, "CommitUnchanged", new { reason = "Nenhuma escrita registrada para commit; alterações preexistentes não são adotadas." }, spec.Id);
        for (var i = 0; i < writes.Length; i++)
        {
            var write = writes[i];
            var full = Paths.Resolve(m, write.Path);
            if (!File.Exists(full))
                throw new InvalidOperationException("Conteúdo divergiu da escrita registrada; commit recusado: " + write.Path);
            var current = Identity.FileHash(full);
            if (current == write.Hash) continue;
            if (!ExternalEdits.Accept(m, store, "commit-output", write.Path, write.Hash, current, spec.Id))
                throw new InvalidOperationException("Conteúdo divergiu da escrita registrada; commit recusado: " + write.Path);
            writes[i] = write with { Hash = current };
        }
        var batches = new List<OwnedWrite[]>();
        foreach (var group in writes.GroupBy(w => w.Repository))
        {
            var changed = new List<OwnedWrite>();
            foreach (var write in group)
            {
                var full = Paths.Resolve(m, write.Path);
                if (!File.Exists(full) || Identity.FileHash(full) != write.Hash)
                    throw new InvalidOperationException("Conteúdo divergiu da escrita registrada; commit recusado: " + write.Path);
                if (!SamePath(await RepositoryAsync(full, ct), write.Repository))
                    throw new InvalidOperationException("Repositório do arquivo mudou: " + write.Path);
                if (!Paths.IsWritable(m, spec, full) || SpecProfilePolicy.IsProtected(m, spec, full))
                    throw new UnauthorizedAccessException("Commit fora das permissões da spec: " + write.Path);
                if (write.BaseHash == write.Hash) continue;
                // Sob Warn, alterações anteriores (ex.: feitas por scripts) entram no commit e ficam registradas no journal.
                if (!write.InitiallyClean && !ExternalEdits.Accept(m, store, "commit-preexisting", write.Path, write.BaseHash, write.Hash, spec.Id))
                    throw new InvalidOperationException("Commit recusado: arquivo já continha alterações antes da primeira escrita da engine: " + write.Path);
                changed.Add(write);
            }
            if (changed.Count > 0) batches.Add(changed.OrderBy(w => w.Path, StringComparer.Ordinal).ToArray());
        }
        foreach (var batch in batches)
        {
            await CheckAsync(m, batch, spec.Id, ct);
            if (batch.Any(w => IsExternal(m, w.Path)))
            {
                var head = await GitAsync(batch[0].Repository, ["rev-parse", "HEAD"], ct);
                if (batch.Any(w => w.BaseHead != head)) throw new InvalidOperationException("HEAD da raiz externa mudou desde a escrita; commit recusado.");
                await CheckExternalGitlinksAsync(batch[0].Repository, head, ct);
            }
        }
        store.Write(spec.Id, WritesFile, writes);
        var receipts = (store.Read<CommitReceipt[]>(spec.Id, ReceiptsFile) ?? []).ToList();
        var committedRepos = new List<(string Repository, string? ExternalBase, string? ExternalHead)>();
        foreach (var batch in batches)
        {
            var repo = batch[0].Repository;
            var paths = batch.Select(w => Path.GetRelativePath(repo, Paths.Resolve(m, w.Path))).ToArray();
            var marker = Marker(spec.Id, batch);
            store.Event(executionId, "CommitIntent", new { repository = repo, paths, marker }, spec.Id);
            try
            {
                await CheckAsync(m, batch, spec.Id, ct);
                var dirty = await GitAsync(repo, ["status", "--porcelain=v1", "--untracked-files=all", "--", .. paths], ct);
                if (dirty.Length == 0)
                {
                    store.Event(executionId, "CommitUnchanged", new { repository = repo, paths, reason = "Sem diferença Git após normalização; nenhum commit vazio criado." }, spec.Id);
                    continue;
                }
                await GitAsync(repo, ["add", "--intent-to-add", "--", .. paths], ct);
                var hooks = Path.Combine(store.Root, "empty-commit-hooks");
                Directory.CreateDirectory(hooks);
                if (Directory.EnumerateFileSystemEntries(hooks).Any())
                    throw new InvalidOperationException("Diretório isolado de hooks não está vazio.");
                await GitAsync(repo, ["-c", "core.hooksPath=" + hooks, "commit", "--only", "-m",
                    $"SpecEngine: {spec.Id}\n\n{marker}\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", "--", .. paths], ct);
                var head = await GitAsync(repo, ["rev-parse", "HEAD"], ct);
                var receipt = new CommitReceipt(repo, head, batch.Select(w => w.Path).ToArray(), DateTimeOffset.UtcNow);
                if (receipts.All(r => r.Commit != head || !SamePath(r.Repository, repo))) receipts.Add(receipt);
                store.Write(spec.Id, ReceiptsFile, receipts.ToArray());
                store.Event(executionId, "CommitCompleted", receipt, spec.Id);
                var external = batch.Any(w => IsExternal(m, w.Path));
                committedRepos.Add((repo, external ? batch[0].BaseHead : null, external ? head : null));
            }
            catch (Exception ex)
            {
                store.Event(executionId, "CommitFailed", new { repository = repo, error = Redaction.Apply(ex.Message) }, spec.Id);
                throw;
            }
        }
        foreach (var r in committedRepos.Distinct().OrderByDescending(p => p.Repository.Length))
            await PropagateGitlinkAsync(store, r.Repository, spec.Id, executionId, ct, r.ExternalBase, r.ExternalHead);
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
            if (batch.Length == 0) continue;
            var message = await GitAsync(group.Key, ["log", "-1", "--format=%B"], ct);
            if (!message.Split('\n').Contains(Marker(spec.Id, batch))) continue;
            if (batch.Any(w => IsExternal(m, w.Path)))
            {
                if (batch.Any(w => w.BaseHead != batch[0].BaseHead))
                    throw new InvalidOperationException("Bases divergentes na recuperação de raiz externa.");
                await PropagateGitlinkAsync(store, group.Key, spec.Id, executionId, ct, batch[0].BaseHead, head);
            }
            var receipts = store.Read<CommitReceipt[]>(spec.Id, ReceiptsFile) ?? [];
            var receipt = new CommitReceipt(group.Key, head, batch.Select(w => w.Path).ToArray(), DateTimeOffset.UtcNow);
            if (receipts.All(r => r.Commit != head || !SamePath(r.Repository, group.Key)))
                store.Write(spec.Id, ReceiptsFile, receipts.Append(receipt).ToArray());
            store.Event(executionId, "CommitRecovered", receipt, spec.Id);
            writes = writes.Where(w => !SamePath(w.Repository, group.Key)).ToArray();
        }
        var remaining = new List<OwnedWrite>();
        foreach (var write in writes)
        {
            var full = Paths.Resolve(m, write.Path);
            if (File.Exists(full) && Identity.FileHash(full) == write.Hash)
            {
                var head = write.InitiallyClean ? null : await GitAsync(write.Repository, ["rev-parse", "HEAD"], ct);
                if (write.InitiallyClean || head != write.BaseHead)
                {
                    var relative = Path.GetRelativePath(write.Repository, full);
                    var result = await GitResultAsync(write.Repository, ["status", "--porcelain=v1", "--untracked-files=all", "--", relative], ct);
                    if (result.ExitCode == 0 && !result.TimedOut && result.Output.Trim().Length == 0)
                    {
                        store.Event(executionId, "OwnedWriteReconciled", new { write.Path, reason = "Conteúdo idêntico já está limpo no Git." }, spec.Id);
                        continue;
                    }
                }
            }
            remaining.Add(write);
        }
        writes = remaining.ToArray();
        store.Write(spec.Id, WritesFile, writes);
        return writes;
    }

    private static async Task<string> CheckAsync(Manifest m, OwnedWrite[] batch, string spec, CancellationToken ct)
    {
        var repo = batch[0].Repository;
        var head = await GitAsync(repo, ["rev-parse", "HEAD"], ct);
        foreach (var write in batch)
        {
            var full = Paths.Resolve(m, write.Path);
            if (!File.Exists(full) || Identity.FileHash(full) != write.Hash)
                throw new InvalidOperationException("Conteúdo alterado após revisão: " + write.Path);
            if (IsExternal(m, write.Path) && write.BaseHead != head)
                throw new InvalidOperationException("HEAD da raiz externa mudou desde a escrita; commit recusado: " + write.Path);
            var relative = Path.GetRelativePath(repo, full);
            var staged = await GitAsync(repo, ["diff", "--cached", "--name-only", "--", relative], ct);
            if (staged.Length > 0)
                throw new InvalidOperationException("Índice já contém alterações neste arquivo; commit recusado: " + write.Path);
        }
        return head;
    }

    private static async Task CheckExternalGitlinksAsync(string repo, string head, CancellationToken ct)
    {
        var child = repo;
        while (true)
        {
            var super = await GitAsync(child, ["rev-parse", "--show-superproject-working-tree"], ct);
            if (string.IsNullOrEmpty(super)) return;
            super = Path.GetFullPath(super);
            var relative = Path.GetRelativePath(super, child).Replace('\\', '/');
            if (await GitlinkAsync(super, relative, ct) != head)
                throw new InvalidOperationException("Gitlink da raiz externa contém alterações preexistentes; commit recusado: " + relative);
            child = super;
            head = await GitAsync(super, ["rev-parse", "HEAD"], ct);
        }
    }

    private static async Task<string> GitlinkAsync(string repository, string relative, CancellationToken ct)
    {
        var tree = (await GitAsync(repository, ["ls-tree", "HEAD", "--", relative], ct)).Split('\t')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var index = (await GitAsync(repository, ["ls-files", "--stage", "--", relative], ct)).Split('\t')[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tree.Length != 3 || tree[0] != "160000" || tree[1] != "commit" || index.Length != 3 || index[0] != "160000" || index[2] != "0" || tree[2] != index[1])
            throw new InvalidOperationException("Gitlink ausente, em conflito ou alterado no índice; commit recusado: " + relative);
        return tree[2];
    }

    private static async Task PropagateGitlinkAsync(Store store, string repo, string spec, string executionId, CancellationToken ct, string? externalBase = null, string? externalHead = null)
    {
        var child = repo;
        while (true)
        {
            var super = await GitAsync(child, ["rev-parse", "--show-superproject-working-tree"], ct);
            if (string.IsNullOrEmpty(super)) return;
            super = Path.GetFullPath(super);
            var relative = Path.GetRelativePath(super, child).Replace('\\', '/');
            var parentHead = await GitAsync(super, ["rev-parse", "HEAD"], ct);
            if (externalBase is not null)
            {
                var childHead = await GitAsync(child, ["rev-parse", "HEAD"], ct);
                if (childHead != externalHead)
                    throw new InvalidOperationException("HEAD da raiz externa mudou durante o commit; propagação recusada: " + relative);
                var gitlink = await GitlinkAsync(super, relative, ct);
                if (gitlink != externalBase && gitlink != childHead)
                    throw new InvalidOperationException("Gitlink da raiz externa mudou durante o commit; propagação recusada: " + relative);
                if (gitlink == childHead)
                {
                    var subject = await GitAsync(super, ["log", "-1", "--format=%s"], ct);
                    externalBase = subject == $"SpecEngine: {spec} (submódulo {relative})"
                        ? await GitAsync(super, ["rev-parse", "HEAD^"], ct) : parentHead;
                    externalHead = parentHead;
                    child = super;
                    continue;
                }
            }
            var status = await GitAsync(super, ["status", "--porcelain=v1", "--", relative], ct);
            if (status.Length == 0) { if (externalBase is not null) { externalBase = parentHead; externalHead = parentHead; } child = super; continue; }
            var staged = await GitAsync(super, ["diff", "--cached", "--name-only", "--", relative], ct);
            if (staged.Length > 0)
                throw new InvalidOperationException("Índice do superprojeto já contém o gitlink; commit recusado: " + relative);
            if (externalBase is not null && await GitAsync(super, ["rev-parse", "HEAD"], ct) != parentHead)
                throw new InvalidOperationException("HEAD do superprojeto mudou durante o commit; propagação recusada: " + relative);
            var hooks = Path.Combine(store.Root, "empty-commit-hooks");
            Directory.CreateDirectory(hooks);
            if (Directory.EnumerateFileSystemEntries(hooks).Any())
                throw new InvalidOperationException("Diretório isolado de hooks não está vazio.");
            await GitAsync(super, ["add", "--", relative], ct);
            await GitAsync(super, ["-c", "core.hooksPath=" + hooks, "commit", "--only", "-m",
                $"SpecEngine: {spec} (submódulo {relative})\n\nCo-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>", "--", relative], ct);
            var head = await GitAsync(super, ["rev-parse", "HEAD"], ct);
            store.Event(executionId, "GitlinkCommitted", new { superproject = super, submodule = relative, commit = head }, spec);
            if (externalBase is not null) { externalBase = parentHead; externalHead = head; }
            child = super;
        }
    }

    private static bool IsExternal(Manifest manifest, string path) =>
        manifest.ExternalRoots is { Length: > 0 } && path.Replace('\\', '/').Split('/')[0].StartsWith('@');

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
