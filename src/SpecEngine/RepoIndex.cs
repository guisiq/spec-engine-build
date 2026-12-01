using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SpecEngine;

public enum FileRole { Contract, Code, Doc, Data, Evidence }

/// <summary>Hashes de conteúdo vindos do git: blob do índice para arquivos limpos e hash-object só para alterados/não rastreados. Fora de um repositório, SHA-256.</summary>
public sealed class ContentHashes
{
    private readonly string workspace;
    private readonly Dictionary<string, string>? blobs;
    private ContentHashes(string workspace, Dictionary<string, string>? blobs) { this.workspace = workspace; this.blobs = blobs; }
    public string Source => blobs is null ? "sha256" : "git";
    public string Of(string relative) => blobs?.GetValueOrDefault(relative) ?? Identity.FileHash(Path.Combine(workspace, relative));

    public static ContentHashes For(string workspace, string relative)
    {
        var spec = relative is "" or "." ? "." : relative;
        var staged = Git.Run(workspace, null, "ls-files", "-s", "-z", "--", spec);
        if (staged is null) return new(workspace, null);
        var map = new Dictionary<string, string>(RepoPaths.Comparer);
        foreach (var entry in staged.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t'); if (tab < 0) continue;
            var meta = entry[..tab].Split(' '); if (meta.Length >= 2) map[entry[(tab + 1)..]] = meta[1];
        }
        var dirty = (Git.Run(workspace, null, "ls-files", "-z", "-m", "-o", "--exclude-standard", "--", spec) ?? "")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(RepoPaths.Comparer).ToArray();
        foreach (var path in dirty) map.Remove(path);
        var existing = dirty.Where(path => File.Exists(Path.Combine(workspace, path))).ToArray();
        if (existing.Length > 0 && Git.Run(workspace, string.Join('\n', existing) + "\n", "hash-object", "--stdin-paths") is { } hashed)
        {
            var lines = hashed.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == existing.Length) for (var i = 0; i < lines.Length; i++) map[existing[i]] = lines[i].Trim();
        }
        return new(workspace, map);
    }
}

public static class Git
{
    /// <summary>Executa git e devolve stdout; null quando git falta ou o diretório não pertence a um repositório.</summary>
    public static string? Run(string directory, string? stdin, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = stdin is not null, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var arg in (string[])["--no-pager", "--literal-pathspecs", "-c", "core.quotepath=false", .. args]) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)!;
            if (stdin is not null) { process.StandardInput.Write(stdin); process.StandardInput.Close(); }
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(30000)) { process.Kill(true); return null; }
            Task.WaitAll(output, error);
            return process.ExitCode == 0 ? output.Result : null;
        }
        catch (Win32Exception) { return null; }
    }
}

public static class RepoPaths
{
    public static readonly StringComparer Comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    public static string Norm(string relative) { var p = relative.Replace('\\', '/'); while (p.StartsWith("./", StringComparison.Ordinal)) p = p[2..]; return p.TrimEnd('/') is "" ? "." : p.TrimEnd('/'); }
    public static string Relative(string workspace, string full) => Norm(Path.GetRelativePath(workspace, full));
    public static Regex Glob(string pattern)
    {
        var p = Norm(pattern); var sb = new StringBuilder("^");
        for (var i = 0; i < p.Length; i++)
        {
            if (p.AsSpan(i).StartsWith("**/")) { sb.Append("(?:.*/)?"); i += 2; }
            else if (p.AsSpan(i).StartsWith("**")) { sb.Append(".*"); i++; }
            else if (p[i] == '*') sb.Append("[^/]*");
            else if (p[i] == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(p[i].ToString()));
        }
        return new(sb.Append('$').ToString(), OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.CultureInvariant);
    }
}

/// <summary>Classifica arquivos pela função no fluxo: contratos da spec, evidências (logs/resultados), código, documentação e dados.</summary>
public sealed class FileClassifier
{
    private readonly HashSet<string> contracts;
    private readonly Regex[] evidence;
    public FileClassifier(Manifest manifest, SpecDefinition? spec)
    {
        var settings = ContextSettings.For(manifest);
        Contracts = (spec?.Inputs ?? []).Concat(settings.Contracts ?? []).Concat(manifest.AuthorityFiles).Select(RepoPaths.Norm).Distinct(RepoPaths.Comparer).ToArray();
        contracts = Contracts.ToHashSet(RepoPaths.Comparer);
        evidence = ContextSettings.DefaultEvidence.Concat(settings.Evidence ?? []).Select(RepoPaths.Glob).ToArray();
    }
    /// <summary>Entradas da spec, contratos extras do manifesto e arquivos de autoridade, nessa ordem.</summary>
    public string[] Contracts { get; }
    public FileRole Of(string relative)
    {
        var path = RepoPaths.Norm(relative);
        if (contracts.Contains(path)) return FileRole.Contract;
        if (evidence.Any(r => r.IsMatch(path))) return FileRole.Evidence;
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".cs" or ".csx" or ".py" or ".ps1" or ".psm1" or ".sh" or ".js" or ".ts" or ".fs" => FileRole.Code,
            ".md" or ".rst" => FileRole.Doc,
            _ => FileRole.Data
        };
    }
}

/// <summary>Esqueleto de arquivo (estilo Agentless/repo map): assinaturas e primeira frase do XML summary em C#, títulos em Markdown, chaves em JSON.</summary>
public static partial class FileOutline
{
    public const string Version = "outline-v1";

    public static string[] For(Store store, string full, string hash)
    {
        var extension = Path.GetExtension(full).ToLowerInvariant().TrimStart('.');
        var cache = Path.Combine(store.Root, "index", Version, hash.Length > 2 ? hash[..2] : "00", hash + "." + (extension.Length == 0 ? "none" : extension) + ".json");
        if (File.Exists(cache)) try { return Json.Decode<string[]>(File.ReadAllText(cache)); } catch (JsonException) { }
        var outline = Extract(full);
        Store.Atomic(cache, Json.Encode(outline));
        return outline;
    }

    public static string[] Extract(string full)
    {
        if (new FileInfo(full).Length > 1_000_000) return [];
        try
        {
            return Path.GetExtension(full).ToLowerInvariant() switch
            {
                ".cs" or ".csx" => CSharp(File.ReadAllText(full)),
                ".md" => Markdown(File.ReadAllLines(full)),
                ".json" => JsonKeys(File.ReadAllText(full)),
                ".py" => Matching(File.ReadAllLines(full), PythonDeclaration()),
                ".ps1" or ".psm1" => Matching(File.ReadAllLines(full), PowerShellFunction()),
                _ => []
            };
        }
        catch (Exception ex) when (ex is IOException or JsonException or DecoderFallbackException) { return []; }
    }

    private static string[] CSharp(string text)
    {
        var root = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse)).GetCompilationUnitRoot();
        var lines = new List<string>();
        var header = root.GetLeadingTrivia().FirstOrDefault(t => t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia));
        if (header != default) lines.Add("// " + Short(header.ToString().TrimStart('/', '*').Split('\n')[0].Trim('*', '/', ' ', '\r'), 160));
        var globals = root.Members.OfType<GlobalStatementSyntax>().ToArray();
        if (globals.Length > 0)
        {
            lines.Add($"top-level: {globals.Length} instruções");
            foreach (var local in globals.Select(g => g.Statement).OfType<LocalFunctionStatementSyntax>())
                lines.Add("  " + Clean(Mods(local.Modifiers) + local.ReturnType + " " + local.Identifier + local.TypeParameterList + local.ParameterList) + Doc(local.Parent ?? local));
        }
        foreach (var member in root.Members.Where(m => m is not GlobalStatementSyntax)) Member(member, 0, lines);
        return Cap(lines, 60);
    }

    private static void Member(MemberDeclarationSyntax member, int depth, List<string> lines)
    {
        var indent = new string(' ', depth * 2);
        switch (member)
        {
            case BaseNamespaceDeclarationSyntax ns:
                lines.Add(indent + "namespace " + ns.Name);
                foreach (var child in ns.Members) Member(child, depth, lines);
                return;
            case EnumDeclarationSyntax e:
                lines.Add(indent + Clean(Mods(e.Modifiers) + "enum " + e.Identifier + " { " + string.Join(", ", e.Members.Select(x => x.Identifier.Text).Take(12)) + (e.Members.Count > 12 ? ", …" : "") + " }") + Doc(e));
                return;
            case TypeDeclarationSyntax t:
                var keyword = t is RecordDeclarationSyntax r ? "record" + (r.ClassOrStructKeyword.IsKind(SyntaxKind.StructKeyword) ? " struct" : "") : t.Keyword.Text;
                lines.Add(indent + Clean(Mods(t.Modifiers) + keyword + " " + t.Identifier + t.TypeParameterList + t.ParameterList + (t.BaseList is { } b ? " : " + string.Join(", ", b.Types) : "")) + Doc(t));
                foreach (var child in t.Members) Member(child, depth + 1, lines);
                return;
            case DelegateDeclarationSyntax d:
                lines.Add(indent + Clean(Mods(d.Modifiers) + "delegate " + d.ReturnType + " " + d.Identifier + d.ParameterList) + Doc(d));
                return;
            case MethodDeclarationSyntax m:
                lines.Add(indent + Clean(Mods(m.Modifiers) + m.ReturnType + " " + m.Identifier + m.TypeParameterList + m.ParameterList) + Doc(m));
                return;
            case ConstructorDeclarationSyntax c:
                lines.Add(indent + Clean(Mods(c.Modifiers) + c.Identifier + c.ParameterList) + Doc(c));
                return;
            case PropertyDeclarationSyntax p:
                var accessors = p.AccessorList is { } list ? " { " + string.Join(" ", list.Accessors.Select(a => (a.Modifiers.Count > 0 ? a.Modifiers + " " : "") + a.Keyword.Text + ";")) + " }" : " { get; }";
                lines.Add(indent + Clean(Mods(p.Modifiers) + p.Type + " " + p.Identifier + accessors) + Doc(p));
                return;
            case FieldDeclarationSyntax f when f.Modifiers.Any(x => x.IsKind(SyntaxKind.ConstKeyword) || x.IsKind(SyntaxKind.PublicKeyword) || x.IsKind(SyntaxKind.InternalKeyword)):
                lines.Add(indent + Clean(Mods(f.Modifiers) + f.Declaration.Type + " " + string.Join(", ", f.Declaration.Variables.Select(v => v.Identifier.Text))) + Doc(f));
                return;
        }
    }

    private static string Mods(SyntaxTokenList modifiers) => modifiers.Count == 0 ? "" : string.Join(' ', modifiers.Select(m => m.Text)) + " ";
    private static string Clean(string text) => Short(Whitespace().Replace(text, " ").Trim(), 200);
    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    private static string Doc(SyntaxNode node)
    {
        var xml = node.GetLeadingTrivia().Select(t => t.GetStructure()).OfType<DocumentationCommentTriviaSyntax>().FirstOrDefault();
        var summary = xml?.Content.OfType<XmlElementSyntax>().FirstOrDefault(e => e.StartTag.Name.LocalName.Text == "summary");
        if (summary is null) return "";
        var text = SeeReference().Replace(string.Concat(summary.Content.Select(c => c.ToString())), "$1");
        text = Whitespace().Replace(Tags().Replace(text.Replace("///", " "), ""), " ").Trim();
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        if (end > 0) text = text[..(end + 1)];
        return text.Length == 0 ? "" : " // " + Short(text, 140);
    }

    private static string[] Markdown(string[] lines)
    {
        var result = new List<string>(); var fenced = false;
        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (!fenced && line.StartsWith('#')) result.Add(Short(line.Trim(), 160));
        }
        if (result.Count == 0 && lines.FirstOrDefault(l => l.Trim().Length > 0) is { } first) result.Add(Short(first.Trim(), 160));
        return Cap(result, 30);
    }

    private static string[] JsonKeys(string text)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = document.RootElement; var result = new List<string>();
        if (root.ValueKind == JsonValueKind.Object) foreach (var property in root.EnumerateObject()) result.Add(property.Name + ": " + Describe(property.Value));
        else result.Add(Describe(root));
        return Cap(result, 30);
        static string Describe(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => "{" + string.Join(", ", value.EnumerateObject().Select(p => p.Name).Take(8)) + (value.EnumerateObject().Count() > 8 ? ", …" : "") + "}",
            JsonValueKind.Array => $"[{value.GetArrayLength()}]" + (value.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String).Select(i => i.GetProperty("id").GetString()).Take(8).ToArray() is { Length: > 0 } ids ? " ids: " + string.Join(", ", ids) : ""),
            JsonValueKind.String => Short(value.GetString() ?? "", 80),
            _ => value.GetRawText()
        };
    }

    private static string[] Matching(string[] lines, Regex pattern) => Cap(lines.Where(l => pattern.IsMatch(l)).Select(l => Short(l.TrimEnd(), 200)).ToList(), 60);
    private static string[] Cap(List<string> lines, int max) => lines.Count <= max ? lines.ToArray() : [.. lines.Take(max - 1), $"… +{lines.Count - max + 1} linhas"];

    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
    [GeneratedRegex(@"<[^>]+>")] private static partial Regex Tags();
    [GeneratedRegex(@"<(?:see|seealso|paramref|typeparamref)\s+(?:cref|name|langword)=""([^""]*)""\s*/>")] private static partial Regex SeeReference();
    [GeneratedRegex(@"^\s*(?:async\s+)?(?:def|class)\s+\w+")] private static partial Regex PythonDeclaration();
    [GeneratedRegex(@"^\s*function\s+[\w-]+", RegexOptions.IgnoreCase)] private static partial Regex PowerShellFunction();
}

/// <summary>Mapa do repositório para files.list: árvore com papel e tamanho, mais esqueletos dentro de um orçamento de caracteres.</summary>
public static class RepoMap
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "bin", "obj", "node_modules", "TestResults" };
    private const int MaxEntries = 400;
    public static readonly JsonSerializerOptions TextJson = new(Json.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record Entry(int Depth, string Name, string Relative, string Full, bool Directory, long Bytes, FileRole Role, int Children, bool Expanded);

    public static string List(Manifest manifest, SpecDefinition spec, Store store, string relative, int depth, bool outline, int maxChars)
    {
        var full = Paths.Resolve(manifest, relative);
        var first = relative.Replace('\\', '/').Split('/')[0];
        var external = (manifest.ExternalRoots ?? []).SingleOrDefault(r => ("@" + r.Name).Equals(first, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        var physicalRoot = external is null ? manifest.Workspace : Paths.ExternalDirectory(manifest, external);
        string Display(string path)
        {
            var local = RepoPaths.Relative(physicalRoot, path);
            return external is null ? local : "@" + external.Name + (local == "." ? "" : "/" + local);
        }
        var root = Display(full);
        var classifier = new FileClassifier(manifest, spec);
        if (File.Exists(full))
        {
            var role = classifier.Of(root); var hashes = ContentHashes.For(physicalRoot, RepoPaths.Relative(physicalRoot, full));
            return JsonSerializer.Serialize(new { path = root, role, bytes = new FileInfo(full).Length, index = hashes.Source, outline = role == FileRole.Evidence ? [] : FileOutline.For(store, full, hashes.Of(RepoPaths.Relative(physicalRoot, full))) }, TextJson);
        }
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("Diretório inexistente: " + root);
        depth = Math.Clamp(depth, 1, 6); maxChars = Math.Clamp(maxChars, 2000, 32000);
        var entries = new List<Entry>(); var truncated = false; Walk(full, 0);
        var outlines = new Dictionary<string, string[]>(RepoPaths.Comparer); var omitted = 0; var source = "none";
        var tree = Render();
        if (outline && tree.Length < maxChars)
        {
            var hashes = ContentHashes.For(physicalRoot, RepoPaths.Relative(physicalRoot, full)); source = hashes.Source; var remaining = maxChars - tree.Length;
            foreach (var file in entries.Where(e => !e.Directory && e.Role != FileRole.Evidence).OrderBy(e => e.Role switch { FileRole.Code => 0, FileRole.Contract => 1, FileRole.Doc => 2, _ => 3 }).ThenBy(e => e.Depth).ThenBy(e => e.Relative, StringComparer.Ordinal))
            {
                var lines = FileOutline.For(store, file.Full, hashes.Of(RepoPaths.Relative(physicalRoot, file.Full))); if (lines.Length == 0) continue;
                var cost = lines.Sum(l => l.Length + file.Depth * 2 + 5);
                if (cost <= remaining) { outlines[file.Relative] = lines; remaining -= cost; } else omitted++;
            }
            tree = Render();
        }
        if (tree.Length > maxChars) { tree = tree[..maxChars]; truncated = true; }
        return JsonSerializer.Serialize(new { path = root, depth, index = source, outlined = outlines.Count, omittedOutlines = omitted, truncated, hint = truncated || omitted > 0 ? "Use path mais específico, depth menor ou files_list de um arquivo para ver o esqueleto completo." : null, tree }, TextJson);

        void Walk(string directory, int level)
        {
            var children = Children(directory);
            foreach (var child in children)
            {
                if (entries.Count >= MaxEntries) { truncated = true; return; }
                var isDirectory = Directory.Exists(child); var relativeChild = Display(child);
                var expand = isDirectory && level + 1 < depth;
                entries.Add(new(level, Path.GetFileName(child), relativeChild, child, isDirectory, isDirectory ? 0 : new FileInfo(child).Length, isDirectory ? FileRole.Data : classifier.Of(relativeChild), isDirectory && !expand ? Children(child).Length : 0, expand));
                if (expand) Walk(child, level + 1);
            }
        }
        static string[] Children(string directory) => System.IO.Directory.EnumerateFileSystemEntries(directory)
            .Where(p => { var name = Path.GetFileName(p); return !name.StartsWith('.') && !Skipped.Contains(name) && !File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint); })
            .OrderBy(p => System.IO.Directory.Exists(p) ? 0 : 1).ThenBy(p => p, StringComparer.Ordinal).ToArray();
        string Render()
        {
            var sb = new StringBuilder(root == "." ? "./\n" : root + "/\n");
            foreach (var e in entries)
            {
                var indent = new string(' ', (e.Depth + 1) * 2);
                if (e.Directory) sb.Append(indent).Append(e.Name).Append('/').Append(e.Expanded ? "" : $" ({e.Children})").Append('\n');
                else
                {
                    sb.Append(indent).Append(e.Name).Append("  [").Append(e.Role.ToString().ToLowerInvariant()).Append(", ").Append(Size(e.Bytes)).Append("]\n");
                    if (outlines.TryGetValue(e.Relative, out var lines)) foreach (var line in lines) sb.Append(indent).Append("    ").Append(line).Append('\n');
                }
            }
            return sb.ToString();
        }
    }

    public static string Size(long bytes) => bytes < 1024 ? bytes + " B" : bytes < 1024 * 1024 ? (bytes / 1024d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " KB" : (bytes / 1024d / 1024d).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB";
}
