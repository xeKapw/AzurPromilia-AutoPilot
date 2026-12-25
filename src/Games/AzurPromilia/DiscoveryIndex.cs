using Apap.Core;
using System.Globalization;

namespace Apap.Games.AzurPromilia;

public enum OverlaySource { Both, Patrol, Shiny }

public sealed record DiscoverySnapshot(IReadOnlyList<Discovery> Rows,
    IReadOnlyDictionary<long, DiscoveryMeasurement> Measurements)
{
    public static DateTime ScanDay(DateTimeOffset time) => GameDay.Of(time).ToDateTime(TimeOnly.MinValue);

    public static long ScanStartMs(DateTimeOffset time) => GameDay.Start(GameDay.Of(time)).ToUnixTimeMilliseconds();

    public bool Unlocated(Discovery item) => Measurements.GetValueOrDefault(item.Id)?.Proof?.Unlocated == true ||
        item.Detail.StartsWith("encounter|", StringComparison.Ordinal) &&
        item.Detail.EndsWith("|unknown", StringComparison.Ordinal);

    public Discovery[] OverlayPins(AtlasInfo atlas, bool eggs, bool special, DateTime scanDay,
        OverlaySource source = OverlaySource.Both, bool includeCaught = false) => Rows.Where(d =>
        d.MapId == atlas.Id && (string.IsNullOrEmpty(d.Review) || includeCaught && d.Review == "caught") && atlas.Contains(d.Position) &&
        (d.Source == "manual" || ScanDay(d.Time) == scanDay) &&
        (d.Kind != "discovery.special" || source == OverlaySource.Both ||
            d.Source.StartsWith("farm_shiny:", StringComparison.Ordinal) == (source == OverlaySource.Shiny)) &&
        (eggs && d.Kind == "discovery.egg" || special && d.Kind == "discovery.special") &&
        !Unlocated(d)).ToArray();

    // These pins are for drawing only. They must not enter the capture or navigation target list.
    public IEnumerable<OverlayPin> PatrolPreviews(AtlasInfo atlas, DateTime day, long run)
    {
        var source = KiboResources.Origin(run);
        foreach (var item in Rows)
            if (item.Source == source && item.MapId == atlas.Id && KiboResources.PreviewKind(item) is { } kind &&
                ScanDay(item.Time) == day && atlas.Contains(item.Position) && !Unlocated(item))
                yield return new(item.Position, kind);
    }

    internal HashSet<long> FirstSightings { get; init; } = [];
    public bool IsFirstSighting(long id) => FirstSightings.Contains(id);
}

public sealed partial class KiboResources
{
    internal const string SuspectSpecial = "discovery.suspectSpecial", SuspectEgg = "discovery.suspectEgg";

    private static string? ConfirmedKind(string kind) => kind switch
    {
        SuspectSpecial => "discovery.special",
        SuspectEgg => "discovery.egg",
        _ => null
    };

    internal static string? PreviewKind(Discovery item) =>
        string.IsNullOrEmpty(item.Review) && item.Detail.StartsWith("discovery.patrolPreview|", StringComparison.Ordinal)
            ? ConfirmedKind(item.Kind) : null;

    private readonly Lock _gate = new();
    private long _revision = -1;
    private DiscoverySnapshot? _snapshot;
    private RunJournal? _source;

    public DiscoverySnapshot Snapshot(RunJournal journal, Func<string, KiboMap>? catalog = null)
    {
        lock (_gate)
        {
            long revision = journal.DiscoveryRevision;
            if (_snapshot != null && journal == _source && _revision == revision) return _snapshot;
            _snapshot = Group(journal.ReadDiscoveries().ToArray(), catalog);
            _source = journal;
            _revision = revision;
            return _snapshot;
        }
    }

    internal static bool FarmSource(Discovery item) => item.Plugin == "farm" && RunId(item).HasValue;
    internal static bool Encounter(Discovery item) => FarmSource(item) && item.Detail.StartsWith("encounter|", StringComparison.Ordinal);
    internal const string ScanPrefix = "explore:";
    public static string Origin(long run, bool exploring = false) =>
        (exploring ? ScanPrefix : "patrol:") + run.ToString(CultureInfo.InvariantCulture);

    internal static long? RunId(Discovery d)
    {
        int prefix = d.Source.StartsWith(ScanPrefix, StringComparison.Ordinal) ? ScanPrefix.Length :
            d.Source.StartsWith("patrol:", StringComparison.Ordinal) ? "patrol:".Length : 0;
        return prefix > 0 && long.TryParse(d.Source.AsSpan(prefix), NumberStyles.None, CultureInfo.InvariantCulture, out long run) && run > 0
            ? run : null;
    }

    public static DiscoveryContext? Lookup(RunJournal journal, DiscoverySnapshot snapshot, long id, string mapId)
    {
        var item = snapshot.Rows.FirstOrDefault(d => d.Id == id && d.MapId == mapId);
        if (item == null) return null;
        return RunId(item) is { } run ? journal.LookupDiscovery(item, run) : new(item, null, "", null);
    }

    // Attach candidates to the strongest location, never to the last attached point. In
    // particular A--B--C cannot make A and C identical by transitive radius expansion.
    private static bool Compatible(DiscoveryMeasurement item, List<DiscoveryMeasurement> group,
        Func<DiscoveryMeasurement, string?> site, HashSet<long> unresolved)
    {
        var anchor = group[0];
        if (item.Proof?.EggRemainder == true && anchor.Item.Kind == "discovery.egg" &&
            item.Item.Source == anchor.Item.Source) return false;
        double meters = item.Item.Position.DistanceTo(anchor.Item.Position);
        bool suspect = ConfirmedKind(item.Item.Kind) != null;
        if (meters > 8 && !unresolved.Contains(item.Item.Id) && !(suspect && unresolved.Contains(anchor.Item.Id))) return false;
        if (item.Proof?.Unlocated == true || anchor.Proof?.Unlocated == true) return false;
        foreach (var prior in group)
        {
            if (item.Proof is not { } a || prior.Proof is not { } b) continue;
            if (a.Peers?.Contains(b.Track) == true || b.Peers?.Contains(a.Track) == true ||
                a.Aliases?.Any(id => b.Peers?.Contains(id) == true) == true ||
                b.Aliases?.Any(id => a.Peers?.Contains(id) == true) == true) return false;
        }
        if (unresolved.Contains(item.Item.Id) || unresolved.Contains(anchor.Item.Id))
        {
            // Adjacent replay frames of a stationary rim marker can share a hint. Do not
            // infer identity from two intersecting bearings or a common midpoint.
            if (suspect && item.Item.Source == anchor.Item.Source &&
                item.Proof is { Estimate: { } one } x && anchor.Proof is { } y &&
                // Compare the distance between observation intervals. A replay frame in the
                // middle of a 22-second track is concurrent, even if both endpoints are far away.
                Math.Max(x.FirstMs, y.FirstMs) - Math.Min(x.LastMs, y.LastMs) <= 8000)
            {
                if (unresolved.Contains(item.Item.Id) && unresolved.Contains(anchor.Item.Id))
                    return y.Estimate is { } two && one.Start.DistanceTo(two.Start) <= 4 && one.End.DistanceTo(two.End) <= 4;
                return unresolved.Contains(item.Item.Id)
                    ? Geometry.Distance(anchor.Item.Position, one.Start, one.End) <= 3
                    : y.Estimate is { } ray && Geometry.Distance(item.Item.Position, ray.Start, ray.End) <= 3;
            }
            // Midpoints are display hints. Their proximity alone cannot identify a target.
            return item.Proof is { Estimate: { } span } preview && anchor.Proof is { Estimate: null } measured &&
                item.Item.Source == anchor.Item.Source &&
                measured.FirstMs - preview.LastMs is >= 0 and <= 8000 &&
                Geometry.Distance(anchor.Item.Position, span.Start, span.End) <= 3;
        }
        if (meters <= 4) return true;
        if (item.Item.Kind != "discovery.special" || item.Quality < 201 || anchor.Quality < 201) return false;
        // A better fix from another lap may replace the anchor. Keep the original lap's
        // handoff evidence, but never grow the eight-metre radius around the best fix.
        if (group.Any(prior => prior.Item.Position.DistanceTo(anchor.Item.Position) <= 4 && Handoff(item, prior))) return true;
        return meters <= 6 && item.Item.Source != anchor.Item.Source &&
            item.Proof != null && anchor.Proof != null &&
            site(item) is { } id && site(anchor) == id;
    }

    private static bool Handoff(DiscoveryMeasurement item, DiscoveryMeasurement anchor)
    {
        double meters = item.Item.Position.DistanceTo(anchor.Item.Position);
        // A moving special can drift beyond the ordinary radius. Require a continuous
        // handoff between two independent near-field observations in the same run.
        if (meters > 8 || item.Item.Source != anchor.Item.Source ||
            item.Quality < 200 || anchor.Quality < 200 ||
            item.Proof is not { } one || anchor.Proof is not { } two) return false;
        var (before, after) = one.FirstMs < two.FirstMs ? (one, two) : (two, one);
        if (after.FirstMs - before.LastMs is not (>= 0 and <= 3500) ||
            before.LastPoint is not { } p || after.FirstPoint is not { } q) return false;
        // Nearby tracks can move several metres while the player brakes for a second look.
        // Keep the stricter continuity requirement for more distant centres.
        return p.DistanceTo(q) <= (meters <= 6 ? 6 : 2.5);
    }

    private const double MaxMarkerShift = 14;

    // During a close approach the marker can jump away from the player. More frames
    // after that jump improve the rank but do not make the shifted fix a better anchor.
    private static bool Reacquired(DiscoveryMeasurement original, DiscoveryMeasurement later, HabitatIndex index)
    {
        if (original.Quality is < 201 or > 208 || later.Quality is < 201 or > 208 ||
            original.Proof is not { Peers.Length: 0, Origin: { } start, LastPoint: { } last } a ||
            later.Proof is not { Peers.Length: 0, Origin: { } end, FirstPoint: { } first } b ||
            b.FirstMs - a.LastMs is not (> 0 and <= 3500)) return false;
        var fix = original.Item.Position;
        double distance = end.DistanceTo(fix);
        return fix.DistanceTo(later.Item.Position) is > 6 and <= MaxMarkerShift &&
            last.DistanceTo(fix) <= 2 && last.DistanceTo(first) <= MaxMarkerShift &&
            start.DistanceTo(fix) >= 28 && distance <= 15 && end.DistanceTo(first) >= distance + 4 &&
            index.SameHabitat(original, later.Item.Position);
    }

    // Input is ordered by measurement quality descending, then by stable record id.
    internal DiscoverySnapshot Group(IReadOnlyList<DiscoveryMeasurement> ranked,
        Func<string, KiboMap>? catalog = null)
    {
        var indexes = new Dictionary<string, HabitatIndex>();
        HabitatIndex? Index(string map)
        {
            if (catalog == null) return null;
            if (!indexes.TryGetValue(map, out var index))
                indexes[map] = index = _indexes.GetValue(catalog(map), static m => new HabitatIndex(m));
            return index;
        }
        string? Site(DiscoveryMeasurement obs) => Index(obs.Item.MapId)?.Match(obs).Habitat?.Id;
        // Superseded patrol previews remain recoverable. Scope aliases to one attempt and scan day.
        var superseded = ranked.Where(r => r.Proof?.Aliases is { Length: > 0 })
            .SelectMany(r => r.Proof!.Aliases!.Select(id =>
                (r.Item.Source, r.Item.MapId, DiscoverySnapshot.ScanDay(r.Item.Time), id))).ToHashSet();
        var estimates = ranked.Where(r => r.Proof is { Estimate: not null, Unlocated: false })
            .ToLookup(r => (DiscoverySnapshot.ScanDay(r.Item.Time), r.Item.MapId, r.Item.Source, r.Item.Kind), r => r.Proof!);
        var unresolved = new HashSet<long>();
        var days = new Dictionary<(DateTime, string, string, bool), List<List<DiscoveryMeasurement>>>();
        var visible = new List<Discovery>();
        var first = new HashSet<long>();
        var locations = new Dictionary<long, DiscoveryMeasurement>();
        var views = new Dictionary<(DateTime, string, string, bool), WorldPoint>();
        foreach (var reading in ranked)
        {
            var obs = reading;
            var d = obs.Item;
            if (Encounter(d) || RunId(d) == null ||
                d.Kind is not ("discovery.egg" or "discovery.special" or SuspectSpecial or SuspectEgg))
            {
                visible.Add(d);
                first.Add(d.Id);
                continue;
            }
            var day = DiscoverySnapshot.ScanDay(d.Time);
            if (d.Review == null && d.Detail.StartsWith("discovery.patrolPreview|", StringComparison.Ordinal) &&
                obs.Proof is { } provisional && superseded.Contains((d.Source, d.MapId, day, provisional.Track))) continue;
            if (obs.Proof is { Image: { Length: > 0 } image, Origin: { } origin })
            {
                var view = (day, d.MapId, image, FarmSource(d));
                if (views.TryGetValue(view, out var actual) && actual.DistanceTo(origin) > 4) continue;
                views.TryAdd(view, origin);
            }
            var key = (day, d.MapId, d.Kind, FarmSource(d));
            if (obs.Proof is { Estimate: { } span, Unlocated: false } preview)
            {
                if (span.Start != span.End && d.Kind is ("discovery.special" or SuspectSpecial) &&
                    !d.Detail.StartsWith("discovery.patrol", StringComparison.Ordinal) &&
                    Index(d.MapId)?.UniqueSite(preview, estimates[(day, d.MapId, d.Source, d.Kind)]) is { } site)
                    obs = obs with { Item = d with { Position = site } };
                else if (span.Start != span.End) unresolved.Add(d.Id);
            }
            if (!days.TryGetValue(key, out var groups)) days[key] = groups = [];
            var options = groups.Where(g => Compatible(obs, g, Site, unresolved)).Take(2).ToArray();
            // A clipped bearing compatible with two measured sites cannot identify either.
            // Retain the raw row without adding a third marker between the sites.
            if (options.Length > 1 && obs.Proof?.Estimate == null && obs.Quality < 200 &&
                options.All(g => g[0].Quality >= 200)) continue;
            if (options.Length == 1) options[0].Add(obs);
            else groups.Add([obs]);
        }
        // Resolve isolated shifts only after normal grouping so they can never bridge two sites.
        foreach (var ((_, map, kind, farm), groups) in days)
        {
            if (farm || kind != "discovery.special" || groups.Count < 2 || Index(map) is not { } index) continue;
            var byRun = groups.SelectMany(g => g.Select(m => (Group: g, Reading: m)))
                .ToLookup(pair => pair.Reading.Item.Source);
            foreach (var candidate in groups)
            {
                if (candidate is not [var later] || !later.Item.Source.StartsWith("patrol:", StringComparison.Ordinal)) continue;
                var prior = byRun[later.Item.Source]
                    .Where(pair => pair.Group.Count > 0 && pair.Group != candidate && Reacquired(pair.Reading, later, index))
                    .Select(pair => pair.Group).Distinct().Take(2).ToArray();
                if (prior is not [var original]) continue;
                original.Add(later);
                candidate.Clear();
            }
        }
        foreach (var ((day, map, kind, farm), groups) in days)
        foreach (var group in groups.Where(g => g.Count > 0))
        {
            // Confirmations win regardless of insertion order. Never attach a suspect's
            // review state, quality or evidence to an independently confirmed record.
            if (ConfirmedKind(kind) is { } confirmed)
            {
                if (days.TryGetValue((day, map, confirmed, farm), out var known) &&
                    known.Where(g => g.Count > 0 && group.All(m => Compatible(m, g, Site, unresolved)))
                        .Take(2).Count() == 1) continue;
            }
            else first.Add(group.Min(m => m.Item.Id));
            // Preserve the review target (including an explicit undo) when a better fix arrives.
            var chosen = group.FirstOrDefault(m => m.Item.Review != null) ??
                (ConfirmedKind(kind) == null ? null : group.FirstOrDefault(m => !unresolved.Contains(m.Item.Id))) ?? group[0];
            visible.Add(chosen.Item);
            if (kind != "discovery.egg") locations[chosen.Item.Id] = chosen;
        }
        var rows = visible.OrderByDescending(x => x.Time).ThenByDescending(x => x.Id).ToArray();
        return new(Array.AsReadOnly(rows), locations.AsReadOnly()) { FirstSightings = first };
    }
}
