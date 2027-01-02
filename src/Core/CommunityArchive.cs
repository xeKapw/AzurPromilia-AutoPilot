using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Apap.Core;

// This format has no filesystem extraction and never enters the legacy PackFiles shelf.
public sealed record CommunityArchive(PackManifest Manifest, JsonElement Program, string Digest, string ManifestDigest)
{
    public const int Limit = 512 * 1024;
    internal static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false, MaxDepth = 16 };
    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static byte[] Read(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > Limit) throw new DataError("community.archive");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static CommunityArchive Parse(byte[] bytes, string game, Version host, string locale, bool published)
    {
        var archive = ParsePackage(bytes, published);
        var spec = archive.Manifest;
        if (game != spec.Game || spec.Locale != locale || new Version(spec.MinHost) > host)
            throw new DataError("pack.compatibility");
        return archive;
    }

    // Authors can submit for another client version or locale without installing the package.
    public static CommunityArchive ParseSubmission(byte[] bytes) => ParsePackage(bytes, true);

    private static CommunityArchive ParsePackage(byte[] bytes, bool published)
    {
        try
        {
            if (bytes.Length > Limit) throw new DataError("community.archive");
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            if (zip.Entries.Count != 2) throw new DataError("community.archive");
            byte[] Member(string name)
            {
                var entry = zip.GetEntry(name);
                if (entry == null || entry.Length > Limit / 2) throw new DataError("community.archive");
                using var input = entry.Open();
                byte[] data = new byte[entry.Length];
                input.ReadExactly(data);
                if (input.ReadByte() != -1) throw new DataError("community.archive");
                return data;
            }

            var manifest = Member("manifest.json");
            var body = Member("plugin.json");
            var raw = JsonElement.Parse(manifest, Strict);
            Exact(raw, "id", "title", "author", "description", "type", "version", "minHost", "game", "mapId", "locale", "files");
            Exact(raw.GetProperty("files"), "plugin.json");
            var spec = raw.Deserialize<PackManifest>(JsonFile.Options)!;
            if (spec.Files["plugin.json"] != Hash(body)) throw new DataError("community.digest");
            if (!ValidId(spec.Id) || !ValidVersion(spec.Version) || !ValidVersion(spec.MinHost) ||
                spec.Type != "plugin" || spec.MapId != "" || !Label(spec.Title) || !Label(spec.Author) ||
                !Label(spec.Description, 500)) throw new DataError("community.schema");
            if (published && (spec.MinHost == "0.0.0" || spec.Id.StartsWith("example.", StringComparison.Ordinal)))
                throw new DataError("community.localOnly");
            return new(spec, JsonElement.Parse(body, Strict), Hash(bytes), Hash(manifest));
        }
        catch (JsonException e) { throw new DataError("community.schema", e); }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        { throw new DataError("community.archive", e); }
    }

    public static bool ValidId(string? id) => id is { Length: <= 80 } && PackFiles.ValidName(id) &&
        Regex.IsMatch(id, @"^(?!apap\.|builtin\.)[a-z][a-z0-9-]{0,30}(\.[a-z][a-z0-9-]{0,30}){1,3}\z");

    public static bool ValidVersion(string? version) => version is { Length: <= 17 } &&
        Regex.IsMatch(version, @"^(0|[1-9][0-9]{0,4})(\.(0|[1-9][0-9]{0,4})){2}\z");

    public static bool Label(string? value, int limit = 80) => !string.IsNullOrWhiteSpace(value) &&
        value.EnumerateRunes().Count() <= limit && !value.Any(c => char.IsControl(c) ||
            c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');

    public static void Exact(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object || value.GetPropertyCount() != fields.Length ||
            fields.Any(f => !value.TryGetProperty(f, out _))) throw new DataError("community.schema");
    }
}
