using System.Buffers.Binary;
using System.Security.Cryptography;
using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia;

public sealed record AtlasProgress(string Phase, int Count = 0);

public static class AtlasDownload
{
    private const int Side = 8192, Tile = 256, Columns = Side / Tile;
    private const string Wiki = "https://wiki-dev-patch-oss.oss-cn-hangzhou.aliyuncs.com/res/ap/map";
    private const string Release = "https://github.com/xeKapw/AzurPromilia-AutoPilot/releases/download/obt";
    private static readonly HttpClient Tiles = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 1024 * 1024 };
    private static readonly HttpClient Whole = new() { Timeout = TimeSpan.FromMinutes(5), MaxResponseContentBufferSize = 256 * 1024 * 1024 };

    // Pixel digest for downloads; verified PNG digest avoids decoding a full atlas during cleanup.
    private static readonly (string Id, string Key, string Hash, string Png)[] Catalog =
    [
        ("felis", "fls", "19ac28a023b153c38a7d1bbd7f2f374835c78c43b7a3ae317a1cad06b4d510c3",
            "ea5449881cbcaeed984b33c8639d6c0a76d7515630e461275f6aac455583e9ef"),
        ("sprout-valley", "xysg", "d59f8017e541cdf24eb73762a218ab3b8e1f47b5d144f7793fe3d1f993d3ea50",
            "ab9df3d2cea05f9a2d3511e6e2f9af1b3307cdc0ba7e068315433e5ff0e95d4b")
    ];

    public static IEnumerable<string> TileFolders => Catalog.Select(map => $"cache/tiles/{map.Key}");

    internal static bool IsStandardPng(string id, string digest) =>
        Catalog.Any(map => map.Id == id && map.Png == digest);

    public static FileInfo[] CompletedTiles(string root, DirectoryInfo folder, DateTime cutoffUtc, CancellationToken cancel) =>
        CompletedTiles(root, folder, cutoffUtc, cancel, null);

    public static FileInfo[] CompletedTiles(string root, DirectoryInfo folder, DateTime cutoffUtc, CancellationToken cancel,
        Action? unverified)
    {
        var map = Catalog.Single(m => m.Key == folder.Name);
        var tiles = folder.EnumerateFiles("*.png").Where(f => int.TryParse(Path.GetFileNameWithoutExtension(f.Name), out int n)
            && n >= 0 && n < Columns * Columns && f.Name == $"{n}.png").ToArray();
        if (tiles.Length == 0 || tiles.Any(f => f.LastWriteTimeUtc >= cutoffUtc)) return [];
        try
        {
            string maps = Path.Combine(root, "maps"), directory = Path.Combine(maps, map.Id);
            string config = Path.Combine(directory, "active.json");
            if (Linked(maps) || Linked(directory) || Linked(config) || new FileInfo(config).Length > 65536) return [];
            var local = JsonFile.Read<GameLibrary.LocalAtlas>(config);
            if (local.Data is not { HasImage: true, Width: Side, Height: Side } || local.Data.Id != map.Id ||
                local.Image is not { Length: 68 } || !local.Image.EndsWith(".png", StringComparison.Ordinal) ||
                !local.Image[..64].All(char.IsAsciiHexDigit)) return [];
            var file = new FileInfo(Path.Combine(directory, local.Image));
            // A newer tile may belong to an interrupted re-download. Keep the whole group.
            if (Linked(file.FullName) || tiles.Any(f => f.LastWriteTimeUtc >= file.LastWriteTimeUtc) || file.Length > 256 * 1024 * 1024) return [];
            cancel.ThrowIfCancellationRequested();
            using var stream = file.OpenRead();
            var digest = Convert.ToHexStringLower(SHA256.HashDataAsync(stream, cancel).AsTask().GetAwaiter().GetResult());
            if (digest != local.Image[..64]) return [];
            if (digest == map.Png) return tiles;
            // Other PNG encoders can produce different files for the same pixels.
            using var image = Decode(File.ReadAllBytes(file.FullName), Side);
            return image != null && MatchesCatalog(image, map.Hash) ? tiles : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataError or System.Text.Json.JsonException or OpenCVException)
        {
            // A missing base map is normal for an unfinished download. Count a failed check once per directory.
            if (e is not (FileNotFoundException or DirectoryNotFoundException)) unverified?.Invoke();
            return [];
        }

    }

    private static bool Linked(string path) => File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);

    private static bool LinkedCache(string directory)
    {
        for (var dir = new DirectoryInfo(directory); dir != null; dir = dir.Parent)
            if (Linked(dir.FullName)) return true;
        return false;
    }

    public static async Task<byte[]> FetchAsync(string root, string id, string source, Action<AtlasProgress> report, CancellationToken cancel)
    {
        if (!GameLibrary.Supported(id) || source is not ("auto" or "github")) throw new DataError("atlas.invalid");
        var (_, key, hash, _) = Catalog.Single(m => m.Id == id);
        if (source == "auto")
        {
            var cache = Path.Combine(root, "cache", "tiles", key);
            try
            {
                Directory.CreateDirectory(cache);
                if (LinkedCache(cache)) throw new DataError("atlas.network");
                using var image = await Assemble(cache, key, report, cancel);
                return Verify(image, hash, report, cancel);
            }
            catch (DataError e) when (e.Key == "atlas.digest")
            {
                if (!LinkedCache(cache))
                    for (int i = 0; i < Columns * Columns; i++) File.Delete(Path.Combine(cache, $"{i}.png"));
            }
            catch (DataError e) when (e.Key == "atlas.network") { }
        }
        cancel.ThrowIfCancellationRequested();
        report(new("atlas.github"));
        var bytes = await Get(Whole, $"{Release}/{id.Replace('-', '_')}.png", cancel);
        using var full = Decode(bytes, Side) ?? throw new DataError("atlas.digest");
        return Verify(full, hash, report, cancel);
    }

    private static async Task<byte[]> Get(HttpClient client, string url, CancellationToken cancel)
    {
        try { return await client.GetByteArrayAsync(url, cancel); }
        catch (Exception e) when (!cancel.IsCancellationRequested && e is HttpRequestException or OperationCanceledException)
        {
            throw new DataError("atlas.network", e);
        }
    }

    private static Mat? Decode(byte[] data, int side)
    {
        if (data.Length < 24 || !data.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)) != side ||
            BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)) != side) return null;
        try
        {
            var image = Cv2.ImDecode(data, ImreadModes.Color);
            if (image.Width == side && image.Height == side) return image;
            image.Dispose();
        }
        catch (OpenCVException) { }
        return null;
    }

    private static async Task<Mat> ReadTile(string path, string url, CancellationToken cancel)
    {
        if (File.Exists(path) && Linked(path)) throw new DataError("atlas.network");
        if (File.Exists(path) && new FileInfo(path).Length <= Tiles.MaxResponseContentBufferSize &&
            Decode(await File.ReadAllBytesAsync(path, cancel), Tile) is { } cached) return cached;
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                var bytes = await Get(Tiles, url, cancel);
                var tile = Decode(bytes, Tile) ?? throw new DataError("atlas.network");
                try { await File.WriteAllBytesAsync(path, bytes, cancel); }
                catch { tile.Dispose(); throw; }
                return tile;
            }
            catch (DataError) when (attempt < 3) { await Task.Delay(350 << attempt, cancel); }
        }
    }

    private static async Task<Mat> Assemble(string cache, string key, Action<AtlasProgress> report, CancellationToken cancel)
    {
        int done = 0;
        report(new("atlas.tiles"));
        var image = new Mat(Side, Side, MatType.CV_8UC3);
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = cancel };
            await Parallel.ForEachAsync(Enumerable.Range(0, Columns * Columns), options, async (i, token) =>
            {
                int x = i % Columns, y = i / Columns;
                string url = $"{Wiki}/{key}/1.0/G/7/tile-{x - 16}_{y - 16}.png";
                using var tile = await ReadTile(Path.Combine(cache, $"{i}.png"), url, token);
                lock (image)
                {
                    using var region = new Mat(image, new Rect(x * Tile, y * Tile, Tile, Tile));
                    tile.CopyTo(region);
                    report(new("atlas.tiles", ++done));
                }
            });
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    private static bool MatchesCatalog(Mat image, string hash)
    {
        // The catalog hashes row-major RGB pixels, independent of PNG compression.
        Cv2.CvtColor(image, image, ColorConversionCodes.BGR2RGB);
        return Convert.ToHexStringLower(SHA256.HashData(image.AsSpan<byte>())) == hash;
    }

    private static byte[] Verify(Mat image, string hash, Action<AtlasProgress> report, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        report(new("atlas.verify"));
        if (!MatchesCatalog(image, hash)) throw new DataError("atlas.digest");
        cancel.ThrowIfCancellationRequested();
        Cv2.CvtColor(image, image, ColorConversionCodes.RGB2BGR);
        return image.ToBytes(".png");
    }
}
