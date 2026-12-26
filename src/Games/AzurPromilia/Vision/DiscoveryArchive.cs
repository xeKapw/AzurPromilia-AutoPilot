using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

/// <summary>Original-size minimap crops for one patrol. A crop never carries a world vote by itself.</summary>
public sealed class DiscoveryArchive(AtlasInfo atlas, double miniMetersPerPixel, double sampleMeters,
    long runId, RunJournal journal, RecentLog log, bool exploring = false)
{
    internal PatrolSurvey? Patrol { get; init; }
    private const int MaxFrames = 512;
    private const long MaxBytes = 96 * 1024 * 1024;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> OpenFolders =
        new(StringComparer.OrdinalIgnoreCase);
    internal static bool InUse(string folder) => OpenFolders.ContainsKey(folder);
    private readonly List<Snapshot> _entries = [];
    private readonly Dictionary<string, long> _verified = [];
    private readonly Dictionary<string, DiscoveryProof> _proofs = [];
    private readonly HashSet<string> _photographed = [];
    private long _bytes;
    private long _last;
    private WorldPoint? _previous;
    private double _traveled;
    // The worker owns all files and the list of successfully persisted entries.
    private readonly Channel<(Mat Crop, Snapshot Shot)> _queue = Channel.CreateBounded<(Mat, Snapshot)>(
        new BoundedChannelOptions(12) { SingleWriter = true, SingleReader = true });
    private Task? _writer;
    private int _queued, _dropped;
    private volatile bool _limited;
    public string? Folder { get; private set; }
    public int Count => _entries.Count;
    public int Rechecked { get; private set; }

    private sealed record Snapshot(string File, string MapId, long Run, long CapturedMs,
        DateTimeOffset Time, WorldPoint Position, double MiniMetersPerPixel, string Reason, string Sha256,
        TrackedIcon[] Hits, string[] Approved, long? ApprovedAfter);

    public void Discontinuity()
    {
        _previous = null;
        _traveled = 0;
    }

    private bool Due(long at, WorldPoint here)
    {
        if (_previous is not { } prev)
        {
            _previous = here;
            return true;
        }
        double step = prev.DistanceTo(here);
        if (at - _last > 3500 || step > 7 + Math.Max(0, at - _last) * .030)
        {
            _traveled = 0;
            _previous = here;
            return true;
        }
        if (step >= 1.25)
        {
            _traveled += step;
            _previous = here;
        }
        return _traveled >= sampleMeters;
    }

    private static bool IsFailure(Exception ex) => ex is OpenCVException or IOException or
        UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException;

    public void Capture(Frame frame, PixelRect region, WorldPoint here, DiscoverySurvey survey,
        IReadOnlyList<IconLocation> fixes, DateTimeOffset now)
    {
        foreach (var fix in fixes)
            if (fix.Proof is { } proof) _proofs[proof.Track] = proof;
        // During manual exploration only a published, multi-frame dual fix can qualify a
        // special for later refinement. Patrol retains the post-brake review requirement.
        string[] approved = exploring
            ? fixes.Where(f => f.Kind == DiscoveryVision.Special && f.Proof != null && !_verified.ContainsKey(f.Proof.Track))
                .Select(f => f.Proof!.Track).ToArray()
            : survey.Approved;
        foreach (string id in approved) _verified[id] = survey.ApprovedAfter ?? frame.CapturedMs;
        if (_limited || sampleMeters <= 0 || !atlas.Contains(here) || survey.ReusedView ||
            frame.CapturedMs <= _last && _previous.HasValue) return;
        bool due = Due(frame.CapturedMs, here);
        _last = frame.CapturedMs;
        bool review = survey.Reviewing || survey.Review != ReviewEvent.None;
        // Patrol keeps the first minimap sighting even when no world icon was available.
        // A first sighting must not reset the independent distance sampler.
        bool initial = Patrol != null && survey.Seen.Any(s => !_photographed.Contains(s.Track));
        bool confirmation = initial || survey.Seen.Any(s => s.Hit.InWorld && !_photographed.Contains(s.Track) &&
            _proofs.ContainsKey(s.Track) && (exploring || s.Hit.Kind == DiscoveryVision.Egg || s.Verified));
        if (!due && !review && !confirmation) return;
        try
        {
            if (_queued >= MaxFrames) { Limit(_queued); return; }
            using var pixels = frame.View();
            using var crop = pixels.Crop(region);
            Folder ??= Path.Combine(Path.GetDirectoryName(journal.DirectoryPath)!, "minimap-review",
                GameDay.Of(now).ToString("O"), $"{runId}-{Guid.NewGuid():N}");
            string name = $"{_queued + 1:D4}-{frame.Sequence}.jpg";
            var shot = new Snapshot(name, atlas.Id, runId, frame.CapturedMs, now, here, miniMetersPerPixel,
                review ? survey.Review == ReviewEvent.None ? "review" : survey.Review.ToString() :
                    due ? "distance" : initial ? "minimap" : "confirmation", "", survey.Seen, approved, survey.ApprovedAfter);
            _writer ??= Task.Run(WriteAsync);
            // Copy only the ROI. The original frame may return to its pool on the next tick.
            var owned = crop.Clone();
            if (!_queue.Writer.TryWrite((owned, shot)))
            {
                owned.Dispose();
                if (due) _previous = null;
                _dropped++;
                return; // Leave the odometer due so the next observation can retry.
            }
            _queued++;
            foreach (var icon in shot.Hits)
                if (Patrol != null || icon.Hit.InWorld) _photographed.Add(icon.Track);
            if (due) _traveled = Math.Max(0, _traveled - sampleMeters);
        }
        catch (Exception ex) when (IsFailure(ex)) { Failed(ex); }
    }

    // A battle alert has its own evidence budget. It never enters the triangulation survey.
    public Task EncounterAsync(Frame frame, PixelRect region, IconHit hit, WorldPoint? position, int goal)
    {
        var now = DateTimeOffset.Now;
        string track = Guid.NewGuid().ToString("N");
        if (position is { } p && !atlas.Contains(p)) position = null;
        var proof = new DiscoveryProof(track, [], frame.CapturedMs, frame.CapturedMs, null, null,
            Origin: position, Unlocated: !position.HasValue);
        // Unlocated evidence remains list-only. The legacy coordinates are NOT a measured fix.
        string detail = $"encounter|{goal}|{(position.HasValue ? "pose" : "unknown")}";
        try
        {
            using var pixels = frame.View();
            using var crop = pixels.Crop(region);
            Folder = Path.Combine(Path.GetDirectoryName(journal.DirectoryPath)!, "minimap-review",
                GameDay.Of(now).ToString("O"), $"{runId}-{track}");
            var shot = new Snapshot($"0001-{frame.Sequence}.png", atlas.Id, runId, frame.CapturedMs,
                now, position ?? default, miniMetersPerPixel, position.HasValue ? "encounter" : "unlocated",
                "", [new(hit, track, false)], [], null);
            var owned = crop.Clone();
            if (!_queue.Writer.TryWrite((owned, shot))) owned.Dispose();
        }
        catch (Exception ex) when (IsFailure(ex)) { Failed(ex); }
        _queue.Writer.TryComplete();
        return Task.Run(async () =>
        {
            try { await WriteAsync().ConfigureAwait(false); }
            finally
            {
                journal.RecordDiscovery(KiboResources.Origin(runId), hit.Kind, position ?? default,
                    atlas.Id, detail, 0, proof, now);
            }
        });
    }

    private static byte[] Encode(Mat crop, string name)
    {
        // Battle alerts have a separate, permanent PNG evidence path.
        if (name.EndsWith(".png", StringComparison.Ordinal))
            return crop.ToBytes(".png", [new ImageEncodingParam(ImwriteFlags.PngCompression, 4)]);
        using var color = new Mat();
        Cv2.CvtColor(crop, color, ColorConversionCodes.BGRA2BGR);
        // Avoid chroma subsampling on small purple/gold glyphs (OpenCV JPEG 4:4:4).
        const ImwriteFlags sampling = (ImwriteFlags)7;
        return color.ToBytes(".jpg", [new ImageEncodingParam(ImwriteFlags.JpegQuality, 95),
            new ImageEncodingParam(sampling, 0x111111)]);
    }

    private async Task WriteAsync()
    {
        bool finished = false;
        await foreach (var (crop, shot) in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            using (crop)
            {
                if (finished) continue;
                try
                {
                    var bytes = Encode(crop, shot.File);
                    if (_bytes + bytes.LongLength > MaxBytes) { Limit(Count); finished = true; continue; }
                    if (Count == 0)
                    {
                        if (shot.File.EndsWith(".jpg", StringComparison.Ordinal)) OpenFolders.TryAdd(Folder!, 0);
                        Directory.CreateDirectory(Folder!);
                    }
                    var item = shot with { Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
                    using (var file = new FileStream(Path.Combine(Folder!, shot.File), FileMode.CreateNew, FileAccess.Write))
                        file.Write(bytes);
                    File.AppendAllText(Path.Combine(Folder!, "frames.jsonl"),
                        JsonSerializer.Serialize(item, JsonSerializerOptions.Web) + "\n");
                    _entries.Add(item);
                    _bytes += bytes.Length;
                }
                catch (Exception ex) when (IsFailure(ex)) { Failed(ex); finished = true; }
            }
        }
    }

    private void Failed(Exception ex)
    {
        _limited = true;
        log.Add("discovery.archiveFailed", ex.GetType().Name);
    }

    private void Limit(int count)
    {
        _limited = true;
        log.Add("discovery.archiveLimit", count.ToString());
    }

    private static Frame? Restore(string folder, Snapshot shot)
    {
        var file = new FileInfo(Path.Combine(folder, shot.File));
        if (!file.Exists || file.Length > MaxBytes) return null;
        var bytes = File.ReadAllBytes(file.FullName);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != shot.Sha256) return null;
        using var decoded = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (decoded.Empty()) return null;
        using var source = new Mat();
        Cv2.CvtColor(decoded, source, ColorConversionCodes.BGR2BGRA);
        if (!source.GetArray(out Vec4b[] pixels)) return null;
        var bgra = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
        return new Frame(0, shot.CapturedMs, shot.CapturedMs, source.Width, source.Height, 4 * source.Width,
            bgra, new PixelRect(0, 0, source.Width, source.Height), CaptureMode.Auto, pooled: false);
    }

    private static bool SameIcon(IconHit a, IconHit b) =>
        a.Kind == b.Kind && double.Hypot(a.Dx - b.Dx, a.Dy - b.Dy) <= 2;

    // The map pass only considers frames admitted by the patrol sampler. A
    // second read adds JPEG-only icons to the same frame's allocation, never
    // new world votes or samples from before the teleport refresh.
    internal static int ReplayMap(string folder, long run, string map, DiscoveryVision vision, PatrolSurvey survey,
        Dictionary<long, PatrolSample> samples, CancellationToken cancel)
    {
        string manifest = Path.Combine(folder, "frames.jsonl");
        if (!File.Exists(manifest)) return 0;
        if (!KiboResources.Allowed(folder, manifest) || new FileInfo(manifest).Length > 16 * 1024 * 1024)
            throw new InvalidDataException();
        int read = 0;
        foreach (var line in File.ReadLines(manifest).Take(MaxFrames))
        {
            cancel.ThrowIfCancellationRequested();
            var shot = JsonSerializer.Deserialize<Snapshot>(line, JsonSerializerOptions.Web);
            if (shot == null || shot.Run != run || shot.MapId != map || shot.Hits == null ||
                !samples.TryGetValue(shot.CapturedMs, out var sample) || shot.Position != sample.Position ||
                string.IsNullOrWhiteSpace(shot.File) || Path.GetFileName(shot.File) != shot.File ||
                shot.File.Contains(':') || Path.GetExtension(shot.File) != ".jpg" ||
                !KiboResources.Allowed(folder, Path.Combine(folder, shot.File))) continue;
            using var frame = Restore(folder, shot);
            if (frame == null) continue;
            var pulses = new List<IconHit>();
            var icons = vision.ReviewMini(frame, pulses);
            var extra = ReviewMisses(icons, pulses, shot.Hits, shot.Position, survey);
            if (extra.Length != 0)
                samples[shot.CapturedMs] = sample with { Marks = [.. sample.Marks, .. extra.Select((e, i) =>
                    new PatrolMark($"review-{shot.Sha256}-{i}", e.Icon.Kind, e.Icon.Dx, e.Icon.Dy, e.Icon.Score, false, false))] };
            read++;
        }
        return read;
    }

    private static IconHit? Corroborate(TrackedIcon source, IconHit[] replayed, long capturedMs,
        Dictionary<string, long> verified)
    {
        if (!source.Hit.InWorld || source.Hit.Kind == DiscoveryVision.Special &&
            (!verified.TryGetValue(source.Track, out long eligible) || capturedMs < eligible))
            return null;
        var matches = replayed.Where(h => SameIcon(h, source.Hit)).ToArray();
        return matches.Length == 1 ? matches[0] with { InWorld = true } : null;
    }

    public sealed record Audit(string File, string MapId, WorldPoint Position, bool Valid,
        int Live, int Detected, int Matched);
    private sealed record ReviewCandidate(string File, DateTimeOffset Time, WorldPoint Observer, IconHit Icon,
        IconLocation? Suspect);

    /// <summary>Read-only inspection of a single archive. Metadata can never add a discovery to a journal.</summary>
    public static IEnumerable<Audit> Inspect(string folder, DiscoveryVision vision)
    {
        string path = Path.Combine(folder, "frames.jsonl");
        if (new FileInfo(path).Length > 16 * 1024 * 1024) throw new InvalidDataException("Manifest too large");
        var entries = File.ReadLines(path).Take(MaxFrames).Select(line =>
            JsonSerializer.Deserialize<Snapshot>(line, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Invalid manifest")).ToArray();
        if (entries.Length == 0 || entries.Any(x => string.IsNullOrEmpty(x.File) ||
            Path.GetFileName(x.File) != x.File || x.File.Contains(':') ||
            Path.GetExtension(x.File).ToLowerInvariant() is not (".png" or ".jpg") ||
            x.MapId != entries[0].MapId || x.Run != entries[0].Run || x.Hits == null || x.Approved == null))
            throw new InvalidDataException("Invalid archive");
        var approved = new Dictionary<string, long>();
        foreach (var shot in entries)
            foreach (string id in shot.Approved) approved[id] = shot.ApprovedAfter ?? shot.CapturedMs;
        foreach (var entry in entries)
        {
            using var frame = Restore(folder, entry);
            var detections = frame == null ? [] : vision.Observe(frame, frame.Content, miniOnly: true);
            int matched = entry.Hits.Count(h => Corroborate(h, detections, entry.CapturedMs, approved) != null);
            yield return new(entry.File, entry.MapId, entry.Position, frame != null, entry.Hits.Length,
                detections.Length, matched);
        }
    }

    // Called once after the scanner hands off this day's model and evidence.
    public async Task CompleteAsync(DiscoveryVision vision)
    {
        if (!_queue.Writer.TryComplete()) return;
        try
        {
            if (_writer != null) await _writer.ConfigureAwait(false);
            IReadOnlyList<PatrolFix> located = Patrol == null ? [] : await ResolveAsync(Patrol).ConfigureAwait(false);
            if (_writer != null) await ReviewAsync(vision, located).ConfigureAwait(false);
        }
        finally { if (Folder != null) OpenFolders.TryRemove(Folder, out _); }
    }

    // Geometry never depends on the JPEG writer, its distance interval, or the evidence budget.
    private async Task<IReadOnlyList<PatrolFix>> ResolveAsync(PatrolSurvey patrol)
    {
        var results = patrol.Solve();
        int confirmed = 0;
        foreach (var fix in results)
        {
            bool egg = fix.Kind is DiscoveryVision.Egg or KiboResources.SuspectEgg;
            string prior = egg ? KiboResources.SuspectEgg : KiboResources.SuspectSpecial;
            if (fix.Kind != prior) confirmed++;
            journal.RecordDiscovery(KiboResources.Origin(runId), fix.Kind, fix.Position, atlas.Id,
                fix.Detail, fix.Quality, fix.Proof, fix.Time, prior);
        }
        if (results.Count > 0)
        {
            try { await journal.FlushAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { log.Add("discovery.reviewPending"); }
        }
        int excluded = patrol.Samples.Count(s => s.DuringSwitch);
        if (excluded > 0) log.Add("discovery.switchSamples", $"{excluded}/{patrol.Samples.Count}");
        log.Add("discovery.patrolSolved", $"{patrol.Samples.Count - excluded}/{confirmed}/{results.Count - confirmed}");
        if (patrol.Samples.Count == 0) return results;
        try
        {
            var gameDay = GameDay.Of(patrol.Samples[0].Time);
            if (Count == 0)
            {
                Folder ??= Path.Combine(Path.GetDirectoryName(journal.DirectoryPath)!, "minimap-review",
                    gameDay.ToString("O"), $"{runId}-{Guid.NewGuid():N}");
                OpenFolders.TryAdd(Folder, 0);
                Directory.CreateDirectory(Folder);
            }
            using var file = new FileStream(Path.Combine(Folder!, "observations.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, new { runId, atlas.Id, gameDay,
                miniMetersPerPixel, patrol.Samples, results }, JsonSerializerOptions.Web);
        }
        catch (Exception ex) when (IsFailure(ex)) { log.Add("discovery.archiveFailed", ex.GetType().Name); }
        return results;
    }

    // Keep weak pulses out of the normal detection array. They cannot validate a live hit
    // or add a world vote, and a same-frame match already owns its part of the minimap.
    internal static (IconHit Icon, WorldPoint? Site)[] ReviewMisses(IconHit[] icons, List<IconHit> pulses,
        TrackedIcon[] live, WorldPoint origin, PatrolSurvey? patrol)
    {
        var missed = icons.Where(icon => !live.Any(h => SameIcon(icon, h.Hit)))
            .Select(icon => (Icon: icon, Site: (WorldPoint?)null)).ToList();
        if (patrol != null)
            foreach (var pulse in pulses)
            {
                if (live.Any(h => double.Hypot(h.Hit.Dx - pulse.Dx, h.Hit.Dy - pulse.Dy) <= 12)) continue;
                if (patrol.ReviewEggSite(origin, pulse.Dx, pulse.Dy) is not { } site ||
                    missed.Any(m => m.Site == site)) continue;
                missed.Add((pulse, site));
            }
        return [.. missed];
    }

    private async Task ReviewAsync(DiscoveryVision vision, IReadOnlyList<PatrolFix> located)
    {
        if (_dropped > 0) log.Add("discovery.archiveBusy", _dropped.ToString());
        if (Folder == null || Count == 0) return;
        log.Add("discovery.archiveStart", Count.ToString());
        var groups = new Dictionary<(DateTime, string), List<(long At, WorldPoint Origin, IconHit Hit)>>();
        var results = new List<IconLocation>();
        var frames = new List<Audit>(Count);
        var reviewOnly = new List<ReviewCandidate>();
        var survey = new DiscoverySurvey(atlas, miniMetersPerPixel);
        int rejected = 0;
        foreach (var shot in _entries)
        {
            int matched = 0;
            try
            {
                using var frame = Restore(Folder, shot);
                if (frame == null) throw new InvalidDataException("Invalid archive image");
                var pulses = new List<IconHit>();
                var icons = Patrol == null ? vision.Observe(frame, frame.Content, miniOnly: true)
                    : vision.ReviewMini(frame, pulses);
                Rechecked++;
                // Save newly visible icons for manual inspection, even if there was no
                // live detection. A JPG cannot supply the missing world-marker vote.
                var missed = ReviewMisses(icons, pulses, shot.Hits, shot.Position, Patrol)
                    .Select((m, i) => (m.Icon, m.Site, Track: $"review-{shot.Sha256}-{i}")).ToArray();
                Dictionary<string, string>? matchedEggs = null;
                if (missed.Any(m => m.Icon.Kind == DiscoveryVision.Egg) && Patrol is { } patrol &&
                    patrol.Samples.FirstOrDefault(s => s.CapturedMs == shot.CapturedMs) is { } sample)
                {
                    var extra = missed.Where(m => m.Icon.Kind == DiscoveryVision.Egg)
                        .Select(m => new PatrolMark(m.Track, m.Icon.Kind, m.Icon.Dx, m.Icon.Dy, m.Icon.Score, false, false));
                    // One allocation across live and replayed marks, leaving the raw sample intact.
                    matchedEggs = patrol.ProjectEggs(located, sample with { Marks = [.. sample.Marks, .. extra] });
                }
                foreach (var (icon, site, track) in missed)
                {
                    var peers = shot.Hits.Where(h => h.Hit.Kind == icon.Kind).Select(h => h.Track)
                        .Concat(missed.Where(m => m.Icon.Kind == icon.Kind && m.Track != track).Select(m => m.Track));
                    var suspect = survey.Suspect(shot.CapturedMs, shot.Position, icon, shot.Sha256, track, [.. peers]);
                    if (site is { } point && suspect is { Proof: { } proof } hint)
                        suspect = hint with { Position = point, Detail = "discovery.reviewGlow|1|0",
                            Proof = proof with { Estimate = new(point, point), Unlocated = false } };
                    if (icon.Kind == DiscoveryVision.Egg && suspect is { Proof: { } evidence } egg && matchedEggs != null)
                    {
                        bool covered = matchedEggs.TryGetValue(track, out var owner) &&
                            (site == null || located.Any(f => f.Proof.Track == owner && f.Position.DistanceTo(site.Value) <= 3));
                        suspect = covered ? null : egg with { Proof = evidence with { EggRemainder = true } };
                    }
                    reviewOnly.Add(new(shot.File, shot.Time, shot.Position, icon, suspect));
                }
                foreach (var live in shot.Hits)
                {
                    if (Corroborate(live, icons, shot.CapturedMs, _verified) is not { } match) continue;
                    matched++;
                    if (Patrol != null) continue; // Sparse JPEG replay must not overwrite the full trajectory fit.
                    var key = (DiscoverySnapshot.ScanDay(shot.Time), live.Track);
                    if (!groups.TryGetValue(key, out var points)) groups[key] = points = [];
                    points.Add((shot.CapturedMs, shot.Position, match));
                }
                frames.Add(new(shot.File, shot.MapId, shot.Position, true, shot.Hits.Length,
                    icons.Length + missed.Count(m => m.Site != null), matched));
            }
            catch (Exception ex) when (IsFailure(ex) || ex is InvalidDataException)
            {
                rejected++;
                frames.Add(new(shot.File, shot.MapId, shot.Position, false, shot.Hits.Length, 0, 0));
            }
        }
        foreach (var ((day, track), points) in groups)
        {
            if (survey.Refine(track, points) is not { } fix) continue;
            // Keep the original track, its co-visible peers and the original game day.
            // A replay cannot turn a previously unverified suspicion into a new sighting.
            if (!_proofs.TryGetValue(track, out var proof)) continue;
            proof = proof with { Estimate = null, Unlocated = false };
            var capture = _entries.Last(s => DiscoverySnapshot.ScanDay(s.Time) == day && s.CapturedMs == points[^1].At);
            journal.RecordDiscovery(KiboResources.Origin(runId, exploring), fix.Kind, fix.Position, atlas.Id, fix.Detail, fix.Quality, proof, capture.Time);
            results.Add(fix with { Proof = proof });
        }
        int suspectHits = 0;
        foreach (var candidate in reviewOnly)
        {
            if (candidate.Suspect is not { } hit) continue;
            journal.RecordDiscovery(KiboResources.Origin(runId, exploring), hit.Kind, hit.Position, atlas.Id,
                hit.Detail, hit.Quality, hit.Proof, candidate.Time);
            suspectHits++;
        }
        if (results.Count != 0 || suspectHits != 0)
        {
            try { await journal.FlushAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (TimeoutException) { log.Add("discovery.reviewPending"); }
        }
        try
        {
            using var file = new FileStream(Path.Combine(Folder, "review.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, new { runId, atlas.Id, sampleMeters, Count, Rechecked, rejected,
                dropped = _dropped, matched = frames.Sum(f => f.Matched), frames, reviewOnly, suspectHits, results }, JsonSerializerOptions.Web);
            log.Add("discovery.archive", $"{Rechecked}/{Count}");
            if (suspectHits > 0) log.Add("discovery.reviewOnly", suspectHits.ToString());
        }
        catch (Exception ex) when (IsFailure(ex)) { log.Add("discovery.archiveFailed", ex.GetType().Name); }
    }
}
