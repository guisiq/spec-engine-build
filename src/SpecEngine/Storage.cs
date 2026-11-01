using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SpecEngine;

public static class Paths
{
    public static bool IsWritable(Manifest manifest, SpecDefinition spec, string fullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return manifest.WritableRoots.Concat(spec.WritableRoots ?? []).Concat(SpecProfilePolicy.AuthorityWrites(manifest, spec.Id)).Any(relative =>
        {
            var root = Inside(manifest.Workspace, relative).TrimEnd(Path.DirectorySeparatorChar);
            return fullPath.Equals(root, comparison)
                || fullPath.StartsWith(root + Path.DirectorySeparatorChar, comparison);
        });
    }

    public static string Inside(string root, string relative)
    {
        root = Path.GetFullPath(root);
        if (Path.IsPathRooted(relative) || relative.Split('/', '\\').Any(x => x is ".." or ".git" or ".spec-engine"))
            throw new UnauthorizedAccessException("Caminho fora do contrato.");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar);
        if (full.TrimEnd(Path.DirectorySeparatorChar).Equals(trimmedRoot, comparison)) return full;
        if (!full.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, comparison))
            throw new UnauthorizedAccessException("Caminho fora da raiz.");
        for (var p = full; p != root && p is not null; p = Path.GetDirectoryName(p))
            if ((File.Exists(p) || Directory.Exists(p)) && File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Links não são permitidos.");
        return full;
    }
    public static string Id(string value) => Regex.IsMatch(value, "^[a-zA-Z0-9][a-zA-Z0-9_-]{0,100}$")
        ? value : throw new InvalidDataException("Identificador inválido.");
}

public static class Identity
{
    public static string Text(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string FileHash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    public static string Workspace(string root, IReadOnlyCollection<string>? exclude = null) => Of(Snapshot(root, exclude));
    public static string Of(IReadOnlyDictionary<string, string> snapshot) =>
        Text(string.Join('\n', snapshot.Select(e => e.Key + ":" + e.Value).Order(StringComparer.Ordinal)));
    public static string[] Changed(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after) =>
        before.Keys.Union(after.Keys).Where(k => !before.TryGetValue(k, out var a) || !after.TryGetValue(k, out var b) || a != b)
            .Order(StringComparer.Ordinal).ToArray();
    /// <param name="exclude">Workspace-relative paths (with '/') whose subtrees are not part of the content identity, e.g. run logs.</param>
    public static SortedDictionary<string, string> Snapshot(string root, IReadOnlyCollection<string>? exclude = null)
    {
        var entries = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var skip = (exclude ?? []).Select(e => e.Replace('\\', '/').Trim('/')).Where(e => e.Length > 0).ToHashSet(StringComparer.Ordinal);
        Walk(root);
        return entries;
        void Walk(string dir)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(dir).Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(path);
                if (name is ".git" or ".spec-engine" or "bin" or "obj" or "TestResults") continue;
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (skip.Contains(relative)) continue;
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Link no snapshot: " + path);
                if (Directory.Exists(path)) Walk(path);
                else entries[relative] = FileHash(path);
            }
        }
    }
}

public sealed class Store
{
    public string Root { get; }
    private readonly object gate = new();
    public Store(string workspace)
    {
        Root = Path.Combine(Path.GetFullPath(workspace), ".spec-engine");
        if (Directory.Exists(Root) && File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("Estado não pode ser link.");
        Directory.CreateDirectory(Root);
    }
    public FileStream Lock() => new(Path.Combine(Root, "engine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    public string SpecDir(string id) { var p = Path.Combine(Root, "specs", Paths.Id(id)); Directory.CreateDirectory(p); return p; }
    public T? Read<T>(string spec, string name) => File.Exists(Path.Combine(SpecDir(spec), name))
        ? Json.Decode<T>(File.ReadAllText(Path.Combine(SpecDir(spec), name))) : default;
    public void Write<T>(string spec, string name, T value) => Atomic(Path.Combine(SpecDir(spec), name), Json.Encode(value));
    public static void Atomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        { var bytes = Encoding.UTF8.GetBytes(text); stream.Write(bytes); stream.Flush(true); }
        File.Move(temp, path, true);
    }
    private static readonly System.Text.Json.JsonSerializerOptions Compact = new(Json.Options) { WriteIndented = false };
    public void Event(string execution, string kind, object data, string? spec = null)
    {
        var entry = new JournalEntry(execution, kind, DateTimeOffset.UtcNow, System.Text.Json.JsonSerializer.SerializeToElement(data, Json.Options), spec);
        AppendLine(Path.Combine(Root, "journal.jsonl"), System.Text.Json.JsonSerializer.Serialize(entry, Compact));
    }
    public void Append<T>(string spec, string name, T value) =>
        AppendLine(Path.Combine(SpecDir(spec), name), System.Text.Json.JsonSerializer.Serialize(value, Compact));
    private void AppendLine(string path, string line)
    {
        lock (gate)
        {
            using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            // A crash mid-append leaves an incomplete tail record; drop it so the next record is not glued onto it.
            var end = stream.Length;
            while (end > 0) { stream.Position = end - 1; if (stream.ReadByte() == '\n') break; end--; }
            if (end != stream.Length) stream.SetLength(end);
            stream.Position = end;
            stream.Write(Encoding.UTF8.GetBytes(line + "\n")); stream.Flush(true);
        }
    }
    /// <summary>Reads a JSONL file. A torn final line (crash during append) is ignored; corruption elsewhere is an error.</summary>
    public static T[] ReadLines<T>(string path)
    {
        if (!File.Exists(path)) return [];
        var lines = File.ReadAllText(path).Split('\n');
        var result = new List<T>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            try { result.Add(Json.Decode<T>(lines[i])); }
            catch (System.Text.Json.JsonException) when (i == lines.Length - 1) { }
        }
        return result.ToArray();
    }
    public JournalEntry[] Journal() => ReadLines<JournalEntry>(Path.Combine(Root, "journal.jsonl"));
    public T[] Lines<T>(string spec, string name) => ReadLines<T>(Path.Combine(SpecDir(spec), name));
    /// <summary>Tool intents of this spec without a recorded outcome. Effects are re-observed, never replayed.</summary>
    public UnconfirmedOperation[] Unconfirmed(string spec, string workspace)
    {
        var journal = Journal().Where(e => e.SpecId == spec).ToArray();
        var closed = journal.Where(e => e.Kind is "ToolCompleted" or "ToolFailed")
            .Select(e => e.Data.GetProperty("callId").GetString()).ToHashSet();
        return journal.Where(e => e.Kind == "ToolIntent" && !closed.Contains(e.Data.GetProperty("callId").GetString())).Select(e =>
        {
            var target = e.Data.TryGetProperty("target", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() : null;
            string? hash = null;
            if (target is not null)
                try { var p = Paths.Inside(workspace, target); hash = File.Exists(p) ? Identity.FileHash(p) : "absent"; }
                catch (UnauthorizedAccessException) { hash = "outside-contract"; }
            return new UnconfirmedOperation(e.ExecutionId, e.Data.GetProperty("callId").GetString()!, e.Data.GetProperty("name").GetString()!, target, hash, e.At);
        }).ToArray();
    }
    public void Artifact(string spec, string execution, string name, string text)
    {
        var dir = Path.Combine(SpecDir(spec), "runs", Paths.Id(execution)); Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Paths.Id(name) + ".json");
        using var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        writer.Write(text);
    }
}
