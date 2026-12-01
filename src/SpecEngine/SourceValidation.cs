using System.Security.Cryptography;

namespace SpecEngine;

internal sealed record SourceValidation(string[]? HashIgnore = null, string[]? AppendOnlySources = null, Manifest? Manifest = null)
{
    public string? Check(string workspace, SourceRef source) => Check(workspace, source, out _);

    public string? Check(string workspace, SourceRef source, out string? readableFile)
    {
        readableFile = null;
        if (string.IsNullOrWhiteSpace(source.Path)) return "Fonte sem caminho.";
        string full;
        try { full = Manifest is null ? Paths.Inside(workspace, source.Path) : Paths.Resolve(Manifest with { Workspace = workspace }, source.Path); }
        catch (UnauthorizedAccessException) { return "Fonte fora do contrato: " + source.Path; }
        catch (ArgumentException) { return "Caminho de fonte inválido: " + source.Path; }
        if (!File.Exists(full)) return "Fonte inexistente: " + source.Path;
        readableFile = full;
        var path = RepoPaths.Norm(source.Path);
        var segments = path.Split('/');
        if (HashIgnore?.Any(pattern => Matches(pattern, path) || segments.Any(s => Matches(pattern, s))) == true) return null;

        using var stream = File.OpenRead(full);
        var current = Convert.ToHexString(SHA256.HashData(stream));
        if (current.Equals(source.Hash, StringComparison.OrdinalIgnoreCase)) return null;
        if (AppendOnlySources?.Contains(path, StringComparer.Ordinal) == true && source.Hash is { Length: 64 } && source.Hash.All(Uri.IsHexDigit))
        {
            stream.Position = 0;
            if (MatchesLinePrefix(stream, Convert.FromHexString(source.Hash))) return null;
        }
        return $"SHA-256 divergente: {source.Path}; citado={source.Hash}; atual={current}.";
    }

    private static bool Matches(string pattern, string path) =>
        System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, path);

    // Hash dos bytes originais (incluindo BOM/CRLF), apenas em fronteiras de registros completos.
    private static bool MatchesLinePrefix(Stream stream, byte[] expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        Span<byte> digest = stackalloc byte[32];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            var chunk = buffer[..read];
            int newline;
            while ((newline = chunk.IndexOf((byte)'\n')) >= 0)
            {
                hash.AppendData(chunk[..(newline + 1)]);
                hash.GetCurrentHash(digest);
                if (digest.SequenceEqual(expected)) return true;
                chunk = chunk[(newline + 1)..];
            }
            hash.AppendData(chunk);
        }
        return false;
    }
}
