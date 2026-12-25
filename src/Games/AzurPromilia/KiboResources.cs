using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Apap.Core;

namespace Apap.Games.AzurPromilia;

public sealed record KiboEvidence(string Url, DateTimeOffset Time, string Reason, double X, double Y, bool World);
public sealed record KiboInfo(KiboSite[] Sites, KiboEvidence[] Evidence, string RouteName, string Source,
    long? RunId, int Observations, KiboAnchor? Habitat = null, string? Association = null);

/// <summary>Only local catalog coordinates and explicitly matched archive entries are exposed to WebView.</summary>
public sealed partial class KiboResources
{
    public static IReadOnlyList<string> ScanKinds { get; } =
        [Vision.DiscoveryVision.Special, Vision.DiscoveryVision.Egg, SuspectSpecial, SuspectEgg];

    private const string Host = "https://atlas.next.invalid/kibo/";
    private const int MaxPicture = 4 * 1024 * 1024;
    private readonly Dictionary<string, (AtlasInfo Atlas, DateTime Modified, KiboMap Data)> _maps = [];
    private readonly Dictionary<string, byte[]> _evidence = [];
    private readonly Queue<string> _order = [];
    private int _retainedBytes;

    private sealed record Document(string MapId, string Version, int SourceWidth, int SourceHeight, KiboSite[] Sites);
    private sealed record Mark(string Kind, bool InWorld);
    private sealed record Observed(Mark Hit, string Track);
    private sealed record Shot(string File, string MapId, long Run, DateTimeOffset Time,
        WorldPoint Position, string Reason, string Sha256, Observed[] Hits, string[]? Approved, long? ApprovedAfter);

    private static bool Missing(Exception ex) => ex is IOException or UnauthorizedAccessException or
        JsonException or ArgumentException or NotSupportedException;

    private static bool Regular(string path) =>
        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    internal static bool Allowed(string root, string file)
    {
        if (!File.Exists(file)) return false;
        string full = Path.GetFullPath(file);
        string home = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!full.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
        for (string? check = full; check != null && !check.Equals(home, StringComparison.OrdinalIgnoreCase);
             check = Path.GetDirectoryName(check))
            if (!Regular(check)) return false;
        return true;
    }

    private static string? Portrait(string root, string id, string? bundledRoot = null)
    {
        if (id is not { Length: 6 } || !id.All(char.IsAsciiDigit)) return null;
        string local = Path.Combine(root, "kibo", "v1", "portraits", id + ".png");
        if (Allowed(root, local)) return local;
        if (!string.IsNullOrEmpty(bundledRoot))
        {
            string bundled = Path.Combine(bundledRoot, "kibo", "v1", "portraits", id + ".png");
            if (Allowed(bundledRoot, bundled)) return bundled;
        }
        return null;
    }

    public KiboMap Catalog(string root, AtlasInfo atlas, string? bundledRoot = null)
    {
        var empty = new KiboMap(atlas.Id, "", []);
        if (atlas.Id is not ("felis" or "sprout-valley") || !double.IsFinite(atlas.MetersPerPixel) ||
            atlas.MetersPerPixel <= 0) return empty;
        try
        {
            string file = Path.Combine(root, "kibo", "v1", atlas.Id + ".json");
            if (!Allowed(root, file))
            {
                if (string.IsNullOrEmpty(bundledRoot)) return empty;
                file = Path.Combine(bundledRoot, "kibo", "v1", atlas.Id + ".json");
                if (!Allowed(bundledRoot, file)) return empty;
            }
            if (new FileInfo(file).Length > 8 * 1024 * 1024) return empty;
            var modified = File.GetLastWriteTimeUtc(file);
            lock (_gate)
                if (_maps.TryGetValue(file, out var cached) && cached.Atlas == atlas && cached.Modified == modified)
                    return cached.Data;
            var data = JsonSerializer.Deserialize<Document>(File.ReadAllBytes(file), JsonSerializerOptions.Web);
            if (data == null || data.MapId != atlas.Id || data.Sites == null ||
                data.SourceWidth != atlas.Width || data.SourceHeight != atlas.Height) return empty;
            var portraits = new Dictionary<string, string?>();
            var sites = new List<KiboSite>();
            foreach (var site in data.Sites)
            {
                if (site == null || string.IsNullOrEmpty(site.Id) || string.IsNullOrEmpty(site.Label) ||
                    site.Kind is not ("boss" or "special" or "egg") || site.Species == null ||
                    site.X < 0 || site.Y < 0 || site.X >= atlas.Width || site.Y >= atlas.Height) continue;
                var species = new List<KiboSpecies>();
                foreach (var item in site.Species)
                {
                    if (item == null || string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Name)) continue;
                    if (!portraits.TryGetValue(item.Id, out var url))
                        portraits[item.Id] = url = Portrait(root, item.Id, bundledRoot) == null ? null :
                            Host + "portraits/" + item.Id + ".png";
                    species.Add(item with { Portrait = url, Time = item.Time ?? "",
                        Probability = item.Probability is >= 0 and <= 100 ? item.Probability : null });
                }
                sites.Add(site with { X = site.X * atlas.MetersPerPixel, Y = site.Y * atlas.MetersPerPixel,
                    Species = [.. species] });
            }
            var map = new KiboMap(atlas.Id, data.Version ?? "", [.. sites]);
            lock (_gate) _maps[file] = (atlas, modified, map);
            return map;
        }
        catch (Exception e) when (Missing(e)) { return empty; }
    }

    private static KiboSite[] Nearby(KiboMap catalog, Discovery d, string kind)
    {
        var near = catalog.Sites.Where(s => s.Kind == kind)
            .Select(s => (Site: s, Meters: d.Position.DistanceTo(new(s.X, s.Y))))
            .Where(x => x.Meters <= 31).OrderBy(x => x.Meters).Take(3).ToArray();
        return near.Where(x => x.Meters <= near[0].Meters + 6).Select(x => x.Site).ToArray();
    }

    public KiboInfo Detail(string root, KiboMap catalog, DiscoveryContext? context)
    {
        if (context == null || context.Item.MapId != catalog.MapId) return new([], [], "", "", null, 0);
        var item = context.Item;
        KiboSite[] references = Encounter(item) ? [] : item.Kind switch
        {
            "discovery.special" or SuspectSpecial => Nearby(catalog, item, "special"),
            "discovery.egg" or SuspectEgg => Nearby(catalog, item, "egg"),
            _ => []
        };
        // Keep habitat rates separate from egg data. They describe nearby spawns only.
        if (item.Kind is ("discovery.egg" or SuspectEgg) && !references.Any(site => site.Species.Length > 0))
            references = [.. references, .. Nearby(catalog, item, "special")];
        var evidence = new List<KiboEvidence>();
        if (context.RunId.HasValue && !string.IsNullOrEmpty(context.Track))
        {
            try
            {
                // Older clients used the local calendar date, which can be one day ahead.
                string day = GameDay.Of(item.Time).AddDays(1).ToString("O");
                string archive = Path.Combine(root, "minimap-review");
                if (Directory.Exists(archive) && Regular(root) && Regular(archive))
                {
                    // A run keeps the folder it opened on its first capture, even after midnight.
                    var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
                    var dates = Directory.EnumerateDirectories(archive, "????-??-??", options)
                        .Where(path => string.CompareOrdinal(Path.GetFileName(path), day) <= 0 &&
                            DateTime.TryParseExact(Path.GetFileName(path), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out _)).OrderDescending(StringComparer.Ordinal).Take(16);
                    string prefix = context.RunId.Value.ToString(CultureInfo.InvariantCulture) + "-";
                    foreach (var parent in dates)
                    {
                        foreach (var folder in Directory.EnumerateDirectories(parent, prefix + "*", options).Take(16))
                        {
                            string name = Path.GetFileName(folder);
                            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "N", out _)) continue;
                            ReadEvidence(root, folder, context, evidence);
                        }
                        if (evidence.Count > 0) break;
                    }
                }
            }
            catch (Exception e) when (Missing(e)) { /* Retain the discovery if an archive is unavailable. */ }
        }
        bool exploring = context.Item.Source.StartsWith(ScanPrefix, StringComparison.Ordinal);
        // A mark whose source names a farm batch comes from that task, not from a person.
        string source = item.Source.StartsWith("farm_shiny:", StringComparison.Ordinal) ? "kibo.farmSource"
            : FarmSource(item) ? "find.farm" : exploring ? "kibo.exploring" : context.RunId.HasValue ? "kibo.automatic" : "kibo.manualSource";
        bool moving = item.Detail.StartsWith("discovery.moving|", StringComparison.Ordinal);
        return new(references, evidence.OrderByDescending(x => moving &&
                x.Time.ToUnixTimeMilliseconds() == item.Time.ToUnixTimeMilliseconds()).ThenByDescending(x => x.World)
            .ThenByDescending(x => x.Reason is "kibo.passed" or "kibo.detected").ThenBy(x => x.Time).Take(12)
            .OrderBy(x => x.Time).ToArray(), exploring ? "" : context.RouteName, source, context.RunId, evidence.Count);
    }

    private void ReadEvidence(string root, string folder, DiscoveryContext context, List<KiboEvidence> evidence)
    {
        string list = Path.Combine(folder, "frames.jsonl");
        if (!Allowed(root, list) || new FileInfo(list).Length > 16 * 1024 * 1024) return;
        using var stream = new FileStream(list, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        for (int i = 0; i < 512 && reader.ReadLine() is { } line; i++)
        {
            try
            {
                var shot = JsonSerializer.Deserialize<Shot>(line, JsonSerializerOptions.Web);
                if (shot == null || shot.MapId != context.Item.MapId || shot.Run != context.RunId ||
                    GameDay.Of(shot.Time) != GameDay.Of(context.Item.Time) || shot.Hits == null ||
                    shot.Sha256 is not { Length: 64 } || !shot.Sha256.All(char.IsAsciiHexDigit) ||
                    string.IsNullOrEmpty(shot.File) || Path.GetExtension(shot.File) is not (".png" or ".jpg") ||
                    !shot.File[..^4].All(c => c == '-' || char.IsAsciiDigit(c))) continue;
                string expected = ConfirmedKind(context.Item.Kind) ?? context.Item.Kind;
                var hit = shot.Hits.FirstOrDefault(h => h?.Hit?.Kind == expected &&
                    (h.Track == context.Track || context.Aliases?.Contains(h.Track) == true));
                // A replay-only target was absent from the live hit list. Bind it to
                // the original shot by run, map, millisecond and verified content hash.
                bool replay = ConfirmedKind(context.Item.Kind) != null &&
                    context.Track?.StartsWith("review-", StringComparison.Ordinal) == true;
                if (replay ? shot.Time.ToUnixTimeMilliseconds() != context.Item.Time.ToUnixTimeMilliseconds() ||
                    context.Track?.StartsWith($"review-{shot.Sha256}-", StringComparison.Ordinal) != true : hit == null) continue;
                string path = Path.Combine(folder, shot.File);
                if (!Allowed(root, path) || ReadPicture(path) is not { } bytes ||
                    Convert.ToHexString(SHA256.HashData(bytes)) != shot.Sha256) continue;
                string key = shot.Sha256 + Path.GetExtension(shot.File);
                lock (_gate)
                {
                    if (_evidence.TryAdd(key, bytes))
                    {
                        _order.Enqueue(key);
                        _retainedBytes += bytes.Length;
                        while (_retainedBytes > 16 * 1024 * 1024 && _order.TryDequeue(out string? oldest))
                            if (_evidence.Remove(oldest, out var removed)) _retainedBytes -= removed.Length;
                    }
                }
                string why = replay ? "kibo.reviewOnly" : shot.Reason switch
                {
                    "encounter" => "find.encounterPose", "unlocated" => "find.encounterUnknown",
                    "Started" or "minimap" => "kibo.detected", "Passed" => "kibo.passed", "Rejected" => "kibo.rejected",
                    "review" => "kibo.review", "confirmation" => "kibo.confirmation", _ => "kibo.distance"
                };
                evidence.Add(new(Host + "evidence/" + key, shot.Time, why,
                    shot.Position.X, shot.Position.Y, !replay && hit!.Hit.InWorld));
            }
            catch (Exception e) when (Missing(e)) { /* Ignore a partial final line or unavailable individual crop. */ }
        }
    }

    // Retain the journal, indexes and older PNG evidence. Never recurse or follow links.
    public async Task ExpireReviewsAsync(string root, RecentLog log, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var today = GameDay.Today;
                bool finished = false;
                try { finished = ExpireReviews(root, today.ToDateTime(TimeOnly.MinValue), token); }
                catch (Exception ex) when (Missing(ex)) { log.Add("discovery.cleanupFailed", ex.GetType().Name); }
                var untilReset = GameDay.Start(today.AddDays(1)) - DateTimeOffset.UtcNow;
                if (untilReset <= TimeSpan.Zero) continue;
                await Task.Delay(finished || untilReset < TimeSpan.FromMinutes(1)
                    ? untilReset : TimeSpan.FromMinutes(1), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public sealed record ReviewFile(string Path, string Hash, long Bytes, DateTimeOffset Time);

    public static HashSet<ReviewFile> ReviewFiles(string root, DateTimeOffset cutoff, CancellationToken token,
        bool legacy = false)
    {
        var files = new HashSet<ReviewFile>();
        VisitReviews(root, cutoff.Date, token, file => files.Add(file), cutoff, legacy);
        return files;
    }

    // Re-read the manifest and verify the image again. Only delete exact preview matches.
    public (int Count, long Bytes) RemoveReviews(string root, DateTimeOffset cutoff, HashSet<ReviewFile> expected,
        CancellationToken token, bool legacy = false)
    {
        int count = 0;
        long bytes = 0;
        VisitReviews(root, cutoff.Date, token, file =>
        {
            if (file.Time >= cutoff || !expected.Contains(file)) return;
            if (!DeleteReview(root, file)) return;
            count++;
            bytes += file.Bytes;
        }, cutoff, legacy, expected);
        return (count, bytes);
    }

    private bool DeleteReview(string root, ReviewFile file)
    {
        // Manual cleanup and the daily sweep can reach the same verified file.
        lock (_gate)
        {
            if (!Regular(root) || !Allowed(root, file.Path) || Vision.DiscoveryArchive.InUse(Path.GetDirectoryName(file.Path)!))
                return false;
            File.Delete(file.Path);
            if (_evidence.Remove(file.Hash + Path.GetExtension(file.Path), out var old)) _retainedBytes -= old.Length;
            return true;
        }
    }

    internal bool ExpireReviews(string root, DateTime today, CancellationToken token) =>
        VisitReviews(root, today.AddDays(-1), token, file => DeleteReview(root, file));

    private sealed record ReviewSummary(long RunId, string Id, int Count, int? Rechecked, int? Rejected,
        JsonElement Results, JsonElement ReviewOnly);

    private static IEnumerable<Shot> ReviewShots(string root, string manifest, long run, DateTime date,
        bool legacy, CancellationToken token)
    {
        // Only the pre-replay PNG format binds evidence exclusively through live hits.
        // Validate the whole index before offering any sample, including duplicate names.
        ReviewSummary? summary = null;
        if (legacy)
        {
            string review = Path.Combine(Path.GetDirectoryName(manifest)!, "review.json");
            if (!Allowed(root, review) || new FileInfo(review).Length > 16 * 1024 * 1024) yield break;
            summary = JsonSerializer.Deserialize<ReviewSummary>(File.ReadAllBytes(review), JsonSerializerOptions.Web);
            if (summary == null || summary.RunId != run || !GameLibrary.Supported(summary.Id) ||
                summary.Count is < 1 or > 512 || summary.Rechecked != summary.Count || summary.Rejected != 0 ||
                summary.Results.ValueKind != JsonValueKind.Array || summary.ReviewOnly.ValueKind != JsonValueKind.Undefined) yield break;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var samples = new List<Shot>();
        foreach (string line in File.ReadLines(manifest).Take(513))
        {
            token.ThrowIfCancellationRequested();
            var shot = JsonSerializer.Deserialize<Shot>(line, JsonSerializerOptions.Web);
            if (shot == null || shot.Run != run || shot.Time == default ||
                shot.Time.Date < date && DiscoverySnapshot.ScanDay(shot.Time) < date ||
                shot.File is not { Length: >= 10 } name || name[4] != '-' ||
                !name.EndsWith(legacy ? ".png" : ".jpg", StringComparison.Ordinal) || !name[..4].All(char.IsAsciiDigit) ||
                !name[5..^4].All(char.IsAsciiDigit) || !seen.Add(name) || seen.Count > 512) yield break;
            if (summary == null) samples.Add(shot);
            else if (shot.MapId != summary.Id || seen.Count > summary.Count) yield break;
            else if (shot.Reason == "distance" && shot.Hits is [] && shot.Approved is [] && shot.ApprovedAfter == null)
                samples.Add(shot);
        }
        if (summary == null || summary.Count == seen.Count)
            foreach (var sample in samples) yield return sample;
    }

    // The route data and JPEGs have separate lifetimes on disk. A previously removed JPEG
    // must not keep the much larger observation file alive. Never delete an unverified path.
    private static void ExpireObservations(string root, string session, long run, DateTime date, DateTime lastDay)
    {
        string path = Path.Combine(session, "observations.json");
        if (!Allowed(root, path) || new FileInfo(path).Length > 96 * 1024 * 1024) return;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var document = JsonDocument.Parse(stream);
        var data = document.RootElement;
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("runId", out var id) || id.ValueKind != JsonValueKind.Number ||
            !id.TryGetInt64(out var saved) || saved != run ||
            !data.TryGetProperty("id", out var map) || map.ValueKind != JsonValueKind.String ||
            !GameLibrary.Supported(map.GetString()!) ||
            !data.TryGetProperty("samples", out var samples) || samples.ValueKind != JsonValueKind.Array ||
            samples.GetArrayLength() == 0 || !data.TryGetProperty("results", out var results) ||
            results.ValueKind != JsonValueKind.Array) return;
        foreach (var sample in samples.EnumerateArray())
        {
            if (sample.ValueKind != JsonValueKind.Object || !sample.TryGetProperty("time", out var time) ||
                time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var at) ||
                at == default || DiscoverySnapshot.ScanDay(at) > lastDay ||
                (DiscoverySnapshot.ScanDay(at) != date && at.Date != date)) return;
        }
        if (!Vision.DiscoveryArchive.InUse(session) && Allowed(root, path)) File.Delete(path);
    }

    private static bool VisitReviews(string root, DateTime lastDay, CancellationToken token, Action<ReviewFile> visit,
        DateTimeOffset? cutoff = null, bool legacy = false, HashSet<ReviewFile>? expected = null)
    {
        string parent = Path.Combine(root, "minimap-review");
        if (!Directory.Exists(parent) || !Regular(root) || !Regular(parent)) return true;
        bool complete = true;
        string extension = legacy ? ".png" : ".jpg";
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string day in Directory.EnumerateDirectories(parent, "*", options))
        {
            if (!DateTime.TryParseExact(Path.GetFileName(day), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) || date > lastDay.AddDays(1)) continue;
            foreach (string session in Directory.EnumerateDirectories(day, "*", options))
            {
                token.ThrowIfCancellationRequested();
                if (Path.GetFileName(session).Split('-') is not [var number, var suffix] ||
                    !long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long run) || run <= 0 ||
                    !Guid.TryParseExact(suffix, "N", out _)) continue;
                if (Vision.DiscoveryArchive.InUse(session))
                {
                    if (date <= lastDay) complete = false;
                    continue;
                }
                string manifest = Path.Combine(session, "frames.jsonl");
                try
                {
                    if (!legacy && cutoff == null)
                    {
                        try { ExpireObservations(root, session, run, date, lastDay); }
                        catch (JsonException) { /* Preserve an incomplete or foreign cache. */ }
                    }
                    if (!Directory.EnumerateFiles(session, "*" + extension, options).Any() || !Allowed(root, manifest) ||
                        new FileInfo(manifest).Length > 16 * 1024 * 1024) continue;
                    foreach (var shot in ReviewShots(root, manifest, run, date, legacy, token))
                    {
                        token.ThrowIfCancellationRequested();
                        // Manual previews use an absolute cutoff. Automatic expiry uses the reset
                        // boundary, even in folders written under the old local-calendar naming.
                        if (cutoff is { } before ? shot.Time >= before : DiscoverySnapshot.ScanDay(shot.Time) > lastDay) continue;
                        try
                        {
                            string file = Path.Combine(session, shot.File);
                            if (!Allowed(root, file)) continue;
                            if (expected != null && !expected.Contains(new(file, shot.Sha256, new FileInfo(file).Length, shot.Time))) continue;
                            if (ReadPicture(file) is not { } data || Convert.ToHexString(SHA256.HashData(data)) != shot.Sha256) continue;
                            visit(new(file, shot.Sha256, data.LongLength, shot.Time));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { complete = false; }
                    }
                }
                catch (JsonException) { /* Leave unverified archives untouched. */ }
                catch (IOException) { complete = false; }
                catch (UnauthorizedAccessException) { complete = false; }
            }
        }
        return complete;
    }

    private static ReadOnlySpan<byte> PngMagic => [137, 80, 78, 71, 13, 10, 26, 10];
    private static ReadOnlySpan<byte> JpegMagic => [255, 216, 255];
    private static byte[]? ReadPicture(string path)
    {
        if (new FileInfo(path).Length is < 8 or > MaxPicture) return null;
        byte[] bytes = File.ReadAllBytes(path);
        return bytes.AsSpan().StartsWith(path.EndsWith(".jpg", StringComparison.Ordinal) ? JpegMagic : PngMagic) ? bytes : null;
    }

    public byte[]? Image(string root, string path, string? bundledRoot = null)
    {
        if (path.Split('/') is not ["", "kibo", var kind, var key]) return null;
        if (kind == "evidence")
            lock (_gate) return _evidence.GetValueOrDefault(key);
        try { return kind == "portraits" && key.EndsWith(".png", StringComparison.Ordinal) &&
            Portrait(root, key[..^4], bundledRoot) is { } file ? ReadPicture(file) : null; }
        catch (Exception e) when (Missing(e)) { return null; }
    }
}
