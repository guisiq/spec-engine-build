using System.Text;
using System.Text.Json;

namespace SpecEngine;

/// <summary>Separates engine-owned writes from external edits and applies <see cref="ExternalEditPolicy"/>.</summary>
public static class ExternalEdits
{
    public const string AcceptedFile = "accepted-external-edits.json";
    static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool Tolerated(Manifest manifest) => manifest.Execution?.ExternalEdits == ExternalEditPolicy.Warn;

    /// <summary>Under Warn, accepts the drift once per distinct value and journals it; under Block returns false.</summary>
    public static bool Accept(Manifest manifest, Store store, string kind, string key, string? previous, string? current, string? specId)
    {
        if (!Tolerated(manifest)) return false;
        var path = Path.Combine(store.Root, AcceptedFile);
        var accepted = File.Exists(path) ? Json.Decode<Dictionary<string, string?>>(File.ReadAllText(path)) ?? new() : new();
        var id = kind + ":" + key;
        if (accepted.TryGetValue(id, out var known) && known == current) return true;
        accepted[id] = current;
        Store.Atomic(path, Json.Encode(accepted));
        store.Event(Guid.NewGuid().ToString("N"), "ExternalEditAccepted", new { kind, key, previous, current, policy = nameof(ExternalEditPolicy.Warn) }, specId);
        return true;
    }

    /// <summary>Full paths whose current content is exactly the latest <c>files.write</c> recorded by the engine.</summary>
    public static HashSet<string> EngineWrites(Store store, string workspace, Manifest? manifest = null)
    {
        var latest = new Dictionary<string, string>(PathComparer);
        foreach (var entry in store.Journal())
        {
            if (entry.Kind != "ToolIntent" || entry.Data.ValueKind != JsonValueKind.Object) continue;
            if (!entry.Data.TryGetProperty("name", out var name) || name.GetString() != "files.write") continue;
            if (!entry.Data.TryGetProperty("target", out var target) || target.ValueKind != JsonValueKind.String) continue;
            if (!entry.Data.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object
                || !arguments.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String) continue;
            string full;
            try { full = manifest is null ? Paths.Inside(workspace, target.GetString()!) : Paths.Resolve(manifest, target.GetString()!); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException or ArgumentException) { continue; }
            latest[full] = Identity.Text(content.GetString()!);
        }
        return latest.Where(kv => File.Exists(kv.Key) && Identity.FileHash(kv.Key) == kv.Value).Select(kv => kv.Key).ToHashSet(PathComparer);
    }

    /// <summary>Parses <c>git status --porcelain=v1</c> (default core.quotepath) into full paths; ignores stderr noise.</summary>
    public static string[] DirtyPaths(string repository, string porcelain)
    {
        var result = new List<string>();
        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 4 || line[2] != ' ' || !IsStatus(line[0]) || !IsStatus(line[1])) continue;
            var rest = line[3..];
            var index = 0;
            var rename = line[0] is 'R' or 'C';
            var path = ReadPath(rest, ref index, rename);
            if (rename && string.CompareOrdinal(rest, index, " -> ", 0, 4) == 0) { index += 4; path = ReadPath(rest, ref index, false); }
            if (path.Length > 0) result.Add(Path.GetFullPath(Path.Combine(repository, path.Replace('/', Path.DirectorySeparatorChar))));
        }
        return result.ToArray();
    }

    static bool IsStatus(char c) => c is ' ' or 'M' or 'T' or 'A' or 'D' or 'R' or 'C' or 'U' or '?' or '!';

    static string ReadPath(string text, ref int index, bool stopAtArrow)
    {
        if (index >= text.Length || text[index] != '"')
        {
            var end = stopAtArrow ? text.IndexOf(" -> ", index, StringComparison.Ordinal) : -1;
            if (end < 0) end = text.Length;
            var plain = text[index..end];
            index = end;
            return plain;
        }
        var bytes = new List<byte>();
        index++;
        while (index < text.Length && text[index] != '"')
        {
            var c = text[index++];
            if (c != '\\' || index >= text.Length) { bytes.AddRange(Encoding.UTF8.GetBytes(c.ToString())); continue; }
            var escaped = text[index++];
            if (escaped is >= '0' and <= '7')
            {
                var value = escaped - '0';
                for (var digits = 1; digits < 3 && index < text.Length && text[index] is >= '0' and <= '7'; digits++) value = value * 8 + (text[index++] - '0');
                bytes.Add((byte)value);
            }
            else bytes.Add((byte)(escaped switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'a' => '\a', 'b' => '\b', 'f' => '\f', 'v' => '\v', _ => escaped }));
        }
        index++;
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
