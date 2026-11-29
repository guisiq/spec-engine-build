using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpecEngine;

/// <summary>
/// Manifesto dividido em arquivos semânticos na pasta do principal: fragmentos usam o nome base do principal como prefixo
/// (<c>manifest.roles.json</c>) ou sufixo (<c>roles.manifest.json</c>) e são mesclados em ordem ordinal após o principal.
/// Objetos mesclam por chave (recursivo), listas concatenam (ids/nomes repetidos são erro) e valores escalares não podem se repetir.
/// </summary>
public static class ManifestSources
{
    private static readonly JsonSerializerOptions Write = new(Json.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string[] Files(string path)
    {
        var full = Path.GetFullPath(path); var directory = Path.GetDirectoryName(full)!;
        var stem = Path.GetFileNameWithoutExtension(full); var extension = Path.GetExtension(full);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fragments = Directory.EnumerateFiles(directory, "*" + extension)
            .Where(file => !string.Equals(file, full, comparison) && Path.GetExtension(file).Equals(extension, comparison))
            .Where(file => { var name = Path.GetFileNameWithoutExtension(file); return name.StartsWith(stem + ".", comparison) || name.EndsWith("." + stem, comparison); })
            .Where(file => !File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            .Order(StringComparer.Ordinal);
        return [full, .. fragments];
    }

    /// <summary>Manifesto bruto (antes de resolver workspace e imports) com todos os fragmentos mesclados.</summary>
    public static Manifest Read(string path)
    {
        var documents = Documents(path);
        if (documents.Count == 1) return Json.Decode<Manifest>(File.ReadAllText(documents[0].File));
        try { return Merge(documents).Deserialize<Manifest>(Json.Options) ?? throw new InvalidDataException("Manifesto vazio."); }
        catch (JsonException ex) { throw new InvalidDataException($"Manifesto inválido ({string.Join(", ", documents.Select(d => Path.GetFileName(d.File)))}): {ex.Message}", ex); }
    }

    /// <summary>Hash do conjunto de arquivos; com um só arquivo é o hash dele (compatível com checkpoints antigos).</summary>
    public static string Hash(string path)
    {
        var files = Files(path);
        return files.Length == 1 ? Identity.FileHash(files[0]) : Identity.Text(string.Join('\n', files.Select(f => Path.GetFileName(f) + ":" + Identity.FileHash(f))));
    }

    /// <summary>Grava as chaves alteradas de <paramref name="updated"/> nos arquivos que as definem; itens novos de listas ficam junto ao vizinho.</summary>
    public static void Save(string path, Manifest original, Manifest updated, JsonSerializerOptions options)
    {
        var documents = Documents(path);
        if (documents.Count == 1) { Store.Atomic(documents[0].File, JsonSerializer.Serialize(updated, options)); return; }
        var before = JsonSerializer.SerializeToNode(original, options)!.AsObject(); var after = JsonSerializer.SerializeToNode(updated, options)!.AsObject();
        var changed = new HashSet<Document>();
        foreach (var key in before.Select(p => p.Key).Union(after.Select(p => p.Key)).ToArray())
        {
            var value = after[key];
            if (JsonNode.DeepEquals(before[key], value)) continue;
            var owners = documents.Where(d => d.Node.ContainsKey(key)).ToList();
            if (value is null) { foreach (var owner in owners) { owner.Node.Remove(key); changed.Add(owner); } continue; }
            if (owners.Count <= 1) { var owner = owners.SingleOrDefault() ?? documents[0]; owner.Node[key] = value.DeepClone(); changed.Add(owner); continue; }
            if (value is JsonArray items) SplitArray(key, items, owners, changed);
            else if (value is JsonObject entries) SplitObject(key, entries, owners, changed);
            else throw new InvalidDataException($"Chave '{key}' do manifesto aparece em mais de um arquivo e não pode ser reescrita.");
        }
        foreach (var document in documents.Where(changed.Contains)) Store.Atomic(document.File, document.Node.ToJsonString(Write));
    }

    private sealed record Document(string File, JsonObject Node);

    private static List<Document> Documents(string path) => Files(path).Select(file =>
    {
        try { return new Document(file, JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? throw new InvalidDataException($"Arquivo do manifesto não é um objeto JSON: {Path.GetFileName(file)}.")); }
        catch (JsonException ex) { throw new InvalidDataException($"JSON inválido em {Path.GetFileName(file)}: {ex.Message}", ex); }
    }).ToList();

    private static JsonObject Merge(IEnumerable<Document> documents)
    {
        var merged = new JsonObject();
        foreach (var document in documents)
            foreach (var (key, value) in document.Node.ToArray())
                if (!key.StartsWith('$')) Into(merged, key, value?.DeepClone(), Path.GetFileName(document.File), key);
        return merged;
    }

    private static void Into(JsonObject target, string key, JsonNode? value, string file, string path)
    {
        if (!target.TryGetPropertyValue(key, out var existing)) { target[key] = value; return; }
        switch (existing, value)
        {
            case (JsonObject left, JsonObject right):
                foreach (var (name, child) in right.ToArray()) { right.Remove(name); Into(left, name, child, file, path + "." + name); }
                return;
            case (JsonArray left, JsonArray right):
                var ids = left.Select(Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
                foreach (var item in right.ToArray())
                {
                    right.Remove(item);
                    if (Id(item) is { } id && !ids.Add(id)) throw new InvalidDataException($"Colisão no manifesto: '{path}' repete o id '{id}' em {file}.");
                    left.Add(item);
                }
                return;
            default: throw new InvalidDataException($"Colisão no manifesto: '{path}' já foi definido antes de {file}.");
        }
    }

    private static string? Id(JsonNode? item) => item is JsonObject o && (o["id"] ?? o["name"]) is JsonValue v && v.TryGetValue<string>(out var id) ? id : null;
    private static string Identify(JsonNode? item) => Id(item) ?? item?.ToJsonString() ?? "null";

    private static void SplitArray(string key, JsonArray items, List<Document> owners, HashSet<Document> changed)
    {
        var ownerOf = new Dictionary<string, Document>(StringComparer.Ordinal);
        foreach (var owner in owners) if (owner.Node[key] is JsonArray existing) foreach (var item in existing) ownerOf.TryAdd(Identify(item), owner);
        var list = items.ToArray(); var assigned = new Document[list.Length];
        for (var i = 0; i < list.Length; i++) if (ownerOf.TryGetValue(Identify(list[i]), out var known)) assigned[i] = known;
        for (var i = 0; i < list.Length; i++)
            assigned[i] ??= assigned.Skip(i + 1).FirstOrDefault(a => a is not null) ?? assigned.Take(i).LastOrDefault(a => a is not null) ?? owners[^1];
        foreach (var owner in owners)
        {
            var slice = new JsonArray(list.Where((_, i) => assigned[i] == owner).Select(x => x?.DeepClone()).ToArray());
            if (JsonNode.DeepEquals(owner.Node[key], slice)) continue;
            owner.Node[key] = slice; changed.Add(owner);
        }
    }

    private static void SplitObject(string key, JsonObject entries, List<Document> owners, HashSet<Document> changed)
    {
        var slices = owners.ToDictionary(o => o, _ => new JsonObject());
        foreach (var (name, child) in entries)
        {
            var holders = owners.Where(o => o.Node[key] is JsonObject current && current.ContainsKey(name)).ToList();
            if (holders.Count > 1) throw new InvalidDataException($"Chave '{key}.{name}' do manifesto aparece em mais de um arquivo e não pode ser reescrita.");
            slices[holders.SingleOrDefault() ?? owners[^1]][name] = child?.DeepClone();
        }
        foreach (var (owner, slice) in slices)
        {
            if (JsonNode.DeepEquals(owner.Node[key], slice)) continue;
            owner.Node[key] = slice; changed.Add(owner);
        }
    }
}
