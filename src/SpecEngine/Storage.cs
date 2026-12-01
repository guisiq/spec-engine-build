using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace SpecEngine;
public static class Paths
{
    public static bool IsWritable(Manifest manifest, SpecDefinition spec, string fullPath) { var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; return manifest.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(manifest, spec.Id)).Select(relative => Inside(manifest.Workspace, relative)).Concat((manifest.ExternalRoots ?? []).Where(r => r.Writable).Select(r => ExternalDirectory(manifest, r))).Any(path => { var root = path.TrimEnd(Path.DirectorySeparatorChar); return fullPath.Equals(root, comparison) || fullPath.StartsWith(root + Path.DirectorySeparatorChar, comparison); }); }
    public static string Inside(string root, string relative) { root = Path.GetFullPath(root); if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(x => x is ".." or ".git" or ".spec-engine")) throw new UnauthorizedAccessException("Caminho fora do contrato."); var full = Path.GetFullPath(Path.Combine(root, relative)); var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal; var trimmed = root.TrimEnd(Path.DirectorySeparatorChar); if (full.TrimEnd(Path.DirectorySeparatorChar).Equals(trimmed, comparison)) return full; if (!full.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison)) throw new UnauthorizedAccessException("Caminho fora da raiz."); for (var p = full; p != root && p is not null; p = Path.GetDirectoryName(p)) if ((File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException("Links nao sao permitidos."); return full; }
    public static string ExternalDirectory(Manifest manifest, ExternalRoot root)
    {
        var full = Path.GetFullPath(root.Path, Path.GetFullPath(manifest.Workspace));
        var forbidden = new HashSet<string>(RepoPaths.Comparer) { ".git", ".spec-engine", "bin", "obj" };
        if (full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(forbidden.Contains))
            throw new UnauthorizedAccessException("Raiz externa oculta ou gerada nao permitida: " + root.Name);
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Raiz externa inexistente: " + root.Name);
        for (var p = full; p is not null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)) throw new UnauthorizedAccessException("Links nao sao permitidos na raiz externa: " + root.Name);
        return full;
    }
    public static string Resolve(Manifest manifest, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(p => p == "..")) throw new UnauthorizedAccessException("Caminho fora do contrato.");
        var parts = relative.Replace('\\', '/').Split('/');
        if (manifest.ExternalRoots is { Length: > 0 } && parts.Length > 0 && parts[0].StartsWith('@'))
        {
            var root = (manifest.ExternalRoots ?? []).SingleOrDefault(r => ("@" + r.Name).Equals(parts[0], OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                ?? throw new UnauthorizedAccessException("Raiz externa nao autorizada: " + parts[0]);
            return Inside(ExternalDirectory(manifest, root), string.Join('/', parts.Skip(1)));
        }
        return Inside(manifest.Workspace, relative);
    }
    public static void ValidateExternalRoots(Manifest manifest)
    {
        var names = new HashSet<string>(RepoPaths.Comparer);
        var directories = new List<string>();
        foreach (var root in manifest.ExternalRoots ?? [])
        {
            if (string.IsNullOrWhiteSpace(root.Name) || Id(root.Name) != root.Name || string.IsNullOrWhiteSpace(root.Path) || !names.Add(root.Name))
                throw new InvalidDataException("Raiz externa invalida ou duplicada.");
            var alias = "@" + root.Name;
            if (File.Exists(Path.Combine(manifest.Workspace, alias)) || Directory.Exists(Path.Combine(manifest.Workspace, alias)))
                throw new InvalidDataException("Alias de raiz externa conflita com o workspace: " + alias);
            var full = ExternalDirectory(manifest, root);
            var workspace = Path.GetFullPath(manifest.Workspace).TrimEnd(Path.DirectorySeparatorChar);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.Equals(workspace, comparison) || full.StartsWith(workspace + Path.DirectorySeparatorChar, comparison) || workspace.StartsWith(full.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, comparison))
                throw new InvalidDataException("Raiz externa nao pode sobrepor o workspace.");
            var trimmed = full.TrimEnd(Path.DirectorySeparatorChar);
            if (directories.Any(other => other.Equals(trimmed, comparison) || other.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison) || trimmed.StartsWith(other + Path.DirectorySeparatorChar, comparison)))
                throw new InvalidDataException("Raizes externas nao podem se sobrepor.");
            directories.Add(trimmed);
        }
        if (manifest.ExternalRoots is { Length: > 0 } && (manifest.Parallelism?.IsolationMode == IsolationMode.GitWorktree || (manifest.Graphs ?? []).Any(g => g.Parallelism?.IsolationMode == IsolationMode.GitWorktree)))
            throw new InvalidDataException("Raizes externas nao suportam isolamento GitWorktree.");
    }
    public static string Id(string value) => Regex.IsMatch(value, "^[a-zA-Z0-9][a-zA-Z0-9_-]{0,100}$") ? value : throw new InvalidDataException("Identificador invalido.");
}
public static class Identity
{
    public static string Text(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string FileHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    public static string Workspace(string root, IReadOnlyCollection<string>? exclude = null) => Of(Snapshot(root, exclude));
    public static string Of(IReadOnlyDictionary<string, string> snapshot) => Text(string.Join('\n', snapshot.Select(e => e.Key + ":" + e.Value).Order(StringComparer.Ordinal)));
    public static string[] Changed(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after) => before.Keys.Union(after.Keys).Where(k => !before.TryGetValue(k, out var a) || !after.TryGetValue(k, out var b) || a != b).Order(StringComparer.Ordinal).ToArray();
    public static SortedDictionary<string, string> Snapshot(string root, IReadOnlyCollection<string>? exclude = null) { var entries = new SortedDictionary<string, string>(StringComparer.Ordinal); var skip = (exclude ?? []).Select(e => e.Replace('\\', '/').Trim('/')).Where(e => e.Length > 0).ToHashSet(StringComparer.Ordinal); Walk(root); return entries; void Walk(string dir) { foreach (var path in Directory.EnumerateFileSystemEntries(dir).Order(StringComparer.Ordinal)) { var name = Path.GetFileName(path); if (name is ".git" or ".spec-engine" or "bin" or "obj" or "TestResults") continue; var relative = Path.GetRelativePath(root, path).Replace('\\', '/'); if (skip.Contains(relative)) continue; if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Link no snapshot: " + path); if (Directory.Exists(path)) Walk(path); else entries[relative] = FileHash(path); } } }
    public static void AddExternalSnapshots(SortedDictionary<string, string> entries, Manifest manifest, IReadOnlyCollection<string>? exclude = null)
    {
        var skip = (exclude ?? []).Select(RepoPaths.Norm).ToHashSet(StringComparer.Ordinal);
        foreach (var root in (manifest.ExternalRoots ?? []).Where(r => r.Writable))
        {
            var prefix = "@" + root.Name;
            if (skip.Contains(prefix)) continue;
            var rootSkip = skip.Where(s => s.StartsWith(prefix + "/", StringComparison.Ordinal)).Select(s => s[(prefix.Length + 1)..]).ToArray();
            foreach (var entry in Snapshot(Paths.ExternalDirectory(manifest, root), rootSkip)) entries[prefix + "/" + entry.Key] = entry.Value;
        }
    }
}
public sealed class Store
{
    private static readonly ConcurrentDictionary<string, object> FileGates = new(StringComparer.OrdinalIgnoreCase);
    public string Root { get; }
    public Store(string workspace) { Root = Path.Combine(Path.GetFullPath(workspace), ".spec-engine"); if (Directory.Exists(Root) && File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Estado nao pode ser link."); Directory.CreateDirectory(Root); }
    public FileStream Lock() => Lock("engine");
    public FileStream Lock(string scope) { var parts = scope.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries); if (parts.Length == 0 || parts.Any(p => Paths.Id(p) != p)) throw new InvalidDataException("Escopo de lock invalido."); var directory = Path.Combine([Root, "locks", .. parts[..^1]]); var path = Path.Combine(directory, parts[^1] + ".lock"); Directory.CreateDirectory(directory); return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
    public string SpecDir(string id) { var path = Path.Combine(Root, "specs", Paths.Id(id)); Directory.CreateDirectory(path); return path; }
    public T? Read<T>(string spec, string name) { var path = Path.Combine(SpecDir(spec), name); lock (GateFor(path)) return File.Exists(path) ? Json.Decode<T>(File.ReadAllText(path)) : default; }
    public void Write<T>(string spec, string name, T value) => Atomic(Path.Combine(SpecDir(spec), name), Json.Encode(value));
    public static void Atomic(string path, string text, bool overwrite = true) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp"; try { using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { var bytes = Encoding.UTF8.GetBytes(text); stream.Write(bytes); stream.Flush(true); } lock (GateFor(path)) File.Move(temp, path, overwrite); } finally { if (File.Exists(temp)) File.Delete(temp); } }
    private static readonly System.Text.Json.JsonSerializerOptions Compact = new(Json.Options) { WriteIndented = false };
    public void Event(string execution, string kind, object data, string? spec = null) { var entry = new JournalEntry(execution, kind, DateTimeOffset.UtcNow, System.Text.Json.JsonSerializer.SerializeToElement(data, Json.Options), spec); AppendLine(Path.Combine(Root, "journal.jsonl"), System.Text.Json.JsonSerializer.Serialize(entry, Compact)); }
    public void Append<T>(string spec, string name, T value) => AppendLine(Path.Combine(SpecDir(spec), name), System.Text.Json.JsonSerializer.Serialize(value, Compact));
    private static void AppendLine(string path, string line) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); lock (GateFor(path)) { using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); var end = stream.Length; while (end > 0) { stream.Position = end - 1; if (stream.ReadByte() == '\n') break; end--; } if (end != stream.Length) stream.SetLength(end); stream.Position = end; var bytes = Encoding.UTF8.GetBytes(line + "\n"); stream.Write(bytes); stream.Flush(true); } }
    private static object GateFor(string path) => FileGates.GetOrAdd(Path.GetFullPath(path), _ => new object());
    public static T[] ReadLines<T>(string path) { if (!File.Exists(path)) return []; lock (GateFor(path)) { if (!File.Exists(path)) return []; var lines = File.ReadAllText(path).Split('\n'); var result = new List<T>(); for (var i = 0; i < lines.Length; i++) { if (lines[i].Length == 0) continue; try { result.Add(Json.Decode<T>(lines[i])); } catch (System.Text.Json.JsonException) when (i == lines.Length - 1) { } } return result.ToArray(); } }
    public JournalEntry[] Journal() => ReadLines<JournalEntry>(Path.Combine(Root, "journal.jsonl"));
    public T[] Lines<T>(string spec, string name) => ReadLines<T>(Path.Combine(SpecDir(spec), name));
    public UnconfirmedOperation[] Unconfirmed(string spec, string workspace, Manifest? manifest = null) { var journal = Journal().Where(e => e.SpecId == spec).ToArray(); var closed = journal.Where(e => e.Kind is "ToolCompleted" or "ToolFailed").Select(e => e.Data.GetProperty("callId").GetString()).ToHashSet(); return journal.Where(e => e.Kind == "ToolIntent" && !closed.Contains(e.Data.GetProperty("callId").GetString())).Select(e => { var target = e.Data.TryGetProperty("target", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null; string? hash = null; if (target is not null) try { var path = manifest is null ? Paths.Inside(workspace, target) : Paths.Resolve(manifest, target); hash = File.Exists(path) ? Identity.FileHash(path) : "absent"; } catch (UnauthorizedAccessException) { hash = "outside-contract"; } return new UnconfirmedOperation(e.ExecutionId, e.Data.GetProperty("callId").GetString()!, e.Data.GetProperty("name").GetString()!, target, hash, e.At); }).ToArray(); }
    public void Artifact(string spec, string execution, string name, string text) { var dir = Path.Combine(SpecDir(spec), "runs", Paths.Id(execution)); Directory.CreateDirectory(dir); var path = Path.Combine(dir, Paths.Id(name) + ".json"); lock (GateFor(path)) using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))) writer.Write(text); }
}
