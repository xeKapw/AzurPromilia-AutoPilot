using System.Globalization;
using System.Text.Json;
using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class KiboResources
{
    private sealed record ObservationFile(long RunId, string Id, DateOnly GameDay,
        double MiniMetersPerPixel, PatrolSample[] Samples);

    // Run after the last selected patrol, while the queue still owns the journal.
    // Only already recorded tracks are eligible. A cached file can never recreate
    // a cleared discovery, supply a world vote, or bring in another batch.
    public async Task ReviewPatrolAsync(RunJournal journal, RecentLog log, string root, long batch,
        Func<string, KiboMap> catalog, Func<string, AtlasInfo> atlas, string models, string visual,
        CancellationToken cancel)
    {
        try
        {
            await journal.FlushAsync(cancel).ConfigureAwait(false);
            var runs = journal.BatchMaps(batch, RoutePurpose.Patrol);
            if (runs.Count == 0) return;
            log.Add("discovery.mapReviewStart", $"batch={batch} runs={runs.Count}");
            var rows = journal.ReadDiscoveries(batch).Where(r => r.Proof != null &&
                RunId(r.Item) is long id && runs.GetValueOrDefault(id) == r.Item.MapId &&
                r.Item.Source == Origin(id) && ScanKinds.Contains(r.Item.Kind)).ToArray();
            var directory = Path.Combine(root, "minimap-review");
            if (!Directory.Exists(directory) || !Regular(root) || !Regular(directory))
            {
                log.Add("discovery.mapReviewMissing");
                return;
            }
            using var detector = DiscoveryVision.Open(models, visual);
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
            var links = new Dictionary<long, long>();
            var refinements = new List<DiscoveryMeasurement>();
            int maps = 0, scans = 0, images = 0, skipped = 0;
            foreach (var dayPath in Directory.EnumerateDirectories(directory, "*", options))
            {
                cancel.ThrowIfCancellationRequested();
                if (!DateOnly.TryParseExact(Path.GetFileName(dayPath), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var day)) continue;
                var folders = new List<(long Id, string Map, string Folder)>();
                foreach (var folder in Directory.EnumerateDirectories(dayPath, "*", options))
                {
                    if (Path.GetFileName(folder).Split('-') is [var number, var suffix] &&
                        long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long id) &&
                        runs.TryGetValue(id, out var map) && Guid.TryParseExact(suffix, "N", out _) &&
                        GameLibrary.Supported(map) && !DiscoveryArchive.InUse(folder)) folders.Add((id, map, folder));
                }
                foreach (var group in folders.GroupBy(f => f.Map))
                {
                    var map = atlas(group.Key);
                    var sites = catalog(group.Key).Sites;
                    var rays = new Dictionary<double, List<PatrolSurvey.MapRay>>();
                    var specials = new PatrolSpecialReview(map);
                    var daily = rows.Where(r => r.Item.MapId == group.Key && GameDay.Of(r.Item.Time) == day).ToArray();
                    var known = daily.Where(r => ConfirmedKind(r.Item.Kind) == null && r.Item.Review != "falsePositive" &&
                        r.Proof is { Unlocated: false } p && (p.Estimate == null || p.Estimate.Start == p.Estimate.End)).ToArray();
                    var hints = daily.Where(r => ConfirmedKind(r.Item.Kind) != null && r.Item.Review == null &&
                        !r.Item.Detail.StartsWith("discovery.patrolPreview|", StringComparison.Ordinal)).ToLookup(r => r.Item.Source);
                    maps++;
                    foreach (var (id, _, folder) in group)
                    {
                        cancel.ThrowIfCancellationRequested();
                        try
                        {
                            string file = Path.Combine(folder, "observations.json");
                            if (!Allowed(root, file) || new FileInfo(file).Length > 96 * 1024 * 1024)
                            { skipped++; continue; }
                            using var input = File.OpenRead(file);
                            var data = await JsonSerializer.DeserializeAsync<ObservationFile>(input, JsonSerializerOptions.Web, cancel)
                                .ConfigureAwait(false);
                            if (data == null || data.Id != map.Id || data.RunId != id || data.GameDay != day ||
                                data.MiniMetersPerPixel is not (> 0 and < 10) || data.Samples is not { Length: > 0 } ||
                                data.Samples.Any(s => s == null || GameDay.Of(s.Time) != day || !map.Contains(s.Position) ||
                                    s.Marks == null || s.Marks.Any(m => m == null || string.IsNullOrEmpty(m.Track))))
                            { skipped++; continue; }
                            // Filter before JPG replay so a switch frame cannot be reintroduced by a second detection.
                            var frames = data.Samples.Where(s => !s.DuringSwitch).ToDictionary(s => s.CapturedMs);
                            if (frames.Count == 0) continue;
                            var survey = new PatrolSurvey(map, data.MiniMetersPerPixel, sites);
                            if (detector != null)
                            {
                                try { images += DiscoveryArchive.ReplayMap(folder, id, map.Id, detector, survey, frames, cancel); }
                                catch (Exception e) when (Missing(e) || e is InvalidDataException or OpenCvSharp.OpenCVException)
                                { skipped++; }
                            }
                            scans += frames.Count;
                            if (!rays.TryGetValue(data.MiniMetersPerPixel, out var bearings))
                                rays[data.MiniMetersPerPixel] = bearings = [];
                            survey.MatchMap(frames.Values, hints[Origin(id)], known, links, cancel, bearings);
                            specials.Add(Origin(id), data.MiniMetersPerPixel, frames.Values);
                        }
                        catch (Exception e) when (Missing(e) || e is InvalidDataException or OpenCvSharp.OpenCVException)
                        { skipped++; }
                    }
                    specials.MatchMap(daily, links, cancel);
                    foreach (var (scale, bearings) in rays)
                        refinements.AddRange(new PatrolSurvey(map, scale, sites).CrossEggs(bearings, links));
                }
            }
            cancel.ThrowIfCancellationRequested();
            await journal.MatchDiscoveriesAsync(links, refinements, cancel).ConfigureAwait(false);
            log.Add("discovery.mapReviewed", $"batch={batch} maps={maps} samples={scans} jpg={images} fixed={refinements.Count} matched={links.Count} skipped={skipped}");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Do not repeat completed flights for an unavailable image or cache.
            log.Add("discovery.mapReviewFailed", e.GetType().Name);
        }
    }
}
