using Apap.Core;
using System.Runtime.CompilerServices;

namespace Apap.Games.AzurPromilia;

public sealed record KiboSpecies(string Id, string Name, int? Number, double? Probability, string Time,
    string? Portrait = null);
public sealed record KiboSite(string Id, string Kind, string Category, string Label, double X, double Y,
    int Capacity, bool Teleportable, double? Altitude, KiboSpecies[] Species,
    WorldPoint? Landing = null, double? LandingAltitude = null);
public sealed record KiboMap(string MapId, string Version, KiboSite[] Sites);

internal static class PatrolEstimate
{
    public const double MaxRangeMeters = 175;
    public static double RangeLimit(int meters) => meters + Math.Max(3, meters * .05);

    // A 3D distance is only an upper bound on the planar distance. Keep the feasible
    // segment so a later measurement can replace the preview without inheriting its error.
    public static DiscoverySpan Bearing(AtlasInfo atlas, WorldPoint origin, double x, double y,
        double scale, int? range, double minimumRadius = 58)
    {
        double near = minimumRadius * scale, far = MaxRangeMeters;
        if (range is { } meters && meters >= near)
            far = Math.Min(far, RangeLimit(meters));
        double Edge(double pos, double axis, double limit) => axis == 0 ? double.PositiveInfinity :
            ((axis > 0 ? limit - .001 : 0) - pos) / axis;
        far = Math.Min(far, Math.Min(Edge(origin.X, x, atlas.Width * atlas.MetersPerPixel),
            Edge(origin.Y, y, atlas.Height * atlas.MetersPerPixel)));
        WorldPoint At(double d) => new(origin.X + x * d, origin.Y + y * d);
        return new(At(near), At(Math.Max(near, far)));
    }

    public static bool Corroborates(DiscoveryProof a, DiscoveryProof b, WorldPoint site)
    {
        if (a.Track == b.Track || a.Peers?.Contains(b.Track) == true || b.Peers?.Contains(a.Track) == true ||
            a.Estimate is not { } ray || b.Estimate is not { } other ||
            ray.Start == ray.End || other.Start == other.End ||
            Math.Max(a.FirstMs, b.FirstMs) - Math.Min(a.LastMs, b.LastMs) is not (>= 0 and <= 20000) ||
            Geometry.Distance(site, other.Start, other.End) > 3) return false;
        // Two almost parallel rim sightings cannot resolve a competing habitat farther along the ray.
        double angle = Math.Abs(Geometry.Turn(Geometry.Bearing(ray.Start, ray.End), Geometry.Bearing(other.Start, other.End)));
        return angle is >= 20 and <= 160;
    }
}

public sealed record KiboAnchor(string Id, string Label, double X, double Y, double Distance);
public sealed record KiboAssociation(string? Association, KiboAnchor? Habitat = null)
{
    public static readonly KiboAssociation None = new(null, null);
}

// The database keeps a compact note in its existing text column. Send typed counts to the UI.
public sealed record DiscoveryCounts(string Key, int Mini, int World, bool Reviewed)
{
    internal static DiscoveryCounts? Read(Discovery item)
    {
        if (KiboResources.RunId(item) == null) return null;
        var parts = item.Detail.Split('|');
        if (parts is not [("discovery.near" or "discovery.bearings" or "discovery.estimate" or "discovery.reviewCandidate" or
            "discovery.patrolPreview" or "discovery.patrolUncertain" or "discovery.patrolSite" or "discovery.moving" or "discovery.reviewGlow"), _, _, ..] ||
            parts.Length > 4 || parts.Length == 4 && parts[3] != "review" ||
            !int.TryParse(parts[1], out int mini) || !int.TryParse(parts[2], out int world)) return null;
        return new(parts[0], mini, world, parts.Length == 4);
    }
}

// The reported position is always the original measurement. Snapping is a reversible display choice.
public sealed record MappedDiscovery(long Id, DateTimeOffset Time, string Kind, WorldPoint Position,
    string MapId, string Source, string Detail, KiboAnchor? Habitat, string? Association, DiscoveryCounts? Counts, string? Review,
    bool Farm = false, bool Encounter = false, bool Unlocated = false, bool EggThief = false,
    string? EggNestId = null, DateTimeOffset? EggTakenAt = null)
{
    public string? PreviewKind { get; init; }

    public static MappedDiscovery From(Discovery item, DiscoverySnapshot snapshot, KiboAssociation match) =>
        new(item.Id, item.Time, item.Kind, item.Position, item.MapId, item.Source,
            item.Detail, match.Habitat, match.Association, DiscoveryCounts.Read(item), item.Review,
            KiboResources.FarmSource(item), KiboResources.Encounter(item), snapshot.Unlocated(item))
            { PreviewKind = KiboResources.PreviewKind(item) };
}

public sealed partial class KiboResources
{
    // A new atlas calibration creates a new catalog object. A journal write creates a
    // new snapshot. Scrolling through a history page requires neither a new scan nor a new join.
    private readonly ConditionalWeakTable<KiboMap, HabitatIndex> _indexes = new();

    public KiboAssociation Association(KiboMap catalog, DiscoverySnapshot snapshot, Discovery item)
    {
        if (catalog.MapId != item.MapId || ConfirmedKind(item.Kind) != null || !snapshot.Measurements.ContainsKey(item.Id))
            return KiboAssociation.None;
        return _indexes.GetValue(catalog, static map => new HabitatIndex(map)).Find(snapshot, item.Id);
    }

    public ResultPage<MappedDiscovery> MapPage(DiscoverySnapshot snapshot, int page, int size,
        Func<string, KiboMap> catalog)
    {
        var rows = snapshot.Rows;
        size = Math.Clamp(size, 1, 100);
        long offset = (Math.Max(1, page) - 1L) * size;
        if (offset >= rows.Count) return new(rows.Count, []);
        var maps = new Dictionary<string, KiboMap>();
        var items = new List<MappedDiscovery>(size);
        for (int i = (int)offset; i < rows.Count && items.Count < size; i++)
        {
            var item = rows[i];
            var match = KiboAssociation.None;
            if (snapshot.Measurements.ContainsKey(item.Id))
            {
                if (!maps.TryGetValue(item.MapId, out var map)) maps[item.MapId] = map = catalog(item.MapId);
                match = Association(map, snapshot, item);
            }
            items.Add(MappedDiscovery.From(item, snapshot, match));
        }
        return new(rows.Count, items);
    }

    private sealed class HabitatIndex
    {
        private const double Separation = 6;
        private const double Cell = MaxMarkerShift + Separation;
        private readonly string _map;
        private readonly Dictionary<(int X, int Y), List<KiboSite>> _grid = [];
        private readonly List<WorldPoint> _bosses = [];
        private readonly Lock _lock = new();
        private DiscoverySnapshot? _snapshot;
        private Dictionary<long, KiboAssociation> _decisions = [];

        private static (int X, int Y) CellAt(double x, double y) =>
            ((int)Math.Floor(x / Cell), (int)Math.Floor(y / Cell));

        public HabitatIndex(KiboMap map)
        {
            _map = map.MapId;
            foreach (var site in map.Sites)
            {
                if (site.Kind == "boss") { _bosses.Add(new(site.X, site.Y)); continue; }
                if (site.Kind != "special") continue;
                var key = CellAt(site.X, site.Y);
                if (!_grid.TryGetValue(key, out var points)) _grid[key] = points = [];
                points.Add(site);
            }
        }

        public KiboAssociation Find(DiscoverySnapshot batch, long id)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(batch, _snapshot))
                {
                    _decisions = Resolve(batch);
                    _snapshot = batch;
                }
                return _decisions.GetValueOrDefault(id, KiboAssociation.None);
            }
        }

        private Dictionary<long, KiboAssociation> Resolve(DiscoverySnapshot batch)
        {
            var decisions = new Dictionary<long, KiboAssociation>();
            var claims = new Dictionary<(DateTime Day, string SiteId, bool Farm), List<long>>();
            foreach (var (id, reading) in batch.Measurements)
            {
                var item = reading.Item;
                if (item.MapId != _map || ConfirmedKind(item.Kind) != null) continue;
                var match = Match(reading);
                decisions[id] = match;
                if (match.Habitat is not { } site) continue;
                var key = (DiscoverySnapshot.ScanDay(item.Time), site.Id, FarmSource(item));
                if (!claims.TryGetValue(key, out var ids)) claims[key] = ids = [];
                ids.Add(id);
            }
            // Deduplication already ran in the journal. Two surviving records are independent,
            // even on different pages. Never displace either onto the other's runner-up.
            foreach (var ids in claims.Values)
                if (ids.Count > 1)
                    foreach (long id in ids) decisions[id] = new("occupied");
            return decisions;
        }

        public KiboAssociation Match(DiscoveryMeasurement reading)
        {
            if (reading.Proof?.Estimate != null) return KiboAssociation.None;
            var p = reading.Item.Position;
            if (_grid.Count == 0) return new("unavailable");
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) return new("unverified");
            bool near = reading.Quality is >= 201 and <= 208;
            bool intersected = reading.Quality is >= 102 and <= 108;
            if (!near && !intersected) return new("unverified");

            if (reading.Item.Detail.StartsWith("discovery.moving|", StringComparison.Ordinal) &&
                reading.Proof is { FirstPoint: { } entry } && entry.DistanceTo(p) <= 14)
            {
                var (spawn, distance, alternative) = Nearest(entry);
                if (spawn != null && distance <= 2 && alternative >= 16 &&
                    !BossCompetes(entry, new(spawn.X, spawn.Y), distance))
                    return new("matched", new(spawn.Id, spawn.Label, spawn.X, spawn.Y,
                        p.DistanceTo(new(spawn.X, spawn.Y))));
            }
            var (best, first, next) = Nearest(p);
            double radius = near ? 6 : 4;
            if (best == null || first > (near ? 8 : 4)) return new("far");
            var location = new WorldPoint(best.X, best.Y);
            if (BossCompetes(p, location, first)) return new("boss");
            bool extended = near && first > radius;
            // Only a sustained direct track may widen the tolerance for a roaming creature.
            // Rank 204 starts at eight direct dual-marker measurements.
            if (extended && !(reading.Quality >= 204 &&
                reading.Proof is { FirstPoint: { } a, LastPoint: { } b } &&
                a.DistanceTo(b) <= 2 && a.DistanceTo(location) <= 8 && b.DistanceTo(location) <= 8))
                return new("far");
            double separation = extended ? Separation : 4.2;
            if (next - first < separation) return new("ambiguous");
            return new("matched", new(best.Id, best.Label, best.X, best.Y, first));
        }

        public WorldPoint? UniqueSite(DiscoveryProof preview, IEnumerable<DiscoveryProof> sameRun)
        {
            var span = preview.Estimate!;
            var candidates = new List<WorldPoint>();
            foreach (var sites in _grid.Values)
            foreach (var site in sites)
            {
                var point = new WorldPoint(site.X, site.Y);
                if (Geometry.Distance(point, span.Start, span.End) > 4) continue;
                if (BossCompetes(point, point, 0)) return null;
                candidates.Add(point);
            }
            if (candidates.Count > 1)
                candidates.RemoveAll(p => !sameRun.Any(other => PatrolEstimate.Corroborates(preview, other, p)));
            return candidates is [var unique] ? unique : null;
        }

        // Only corroborate an already matched anchor. This wider search never places a pin.
        public bool SameHabitat(DiscoveryMeasurement original, WorldPoint shifted)
        {
            if (Match(original).Habitat is not { Distance: <= 2 } anchor) return false;
            var (best, first, next) = Nearest(shifted);
            return best?.Id == anchor.Id && first <= MaxMarkerShift && next - first >= Separation &&
                !BossCompetes(shifted, new(anchor.X, anchor.Y), first);
        }

        private (KiboSite? Site, double First, double Next) Nearest(WorldPoint p)
        {
            // Search beyond the acceptance radius to include competing sites (14 + 6 m).
            var (x, y) = CellAt(p.X, p.Y);
            KiboSite? best = null;
            double first = double.PositiveInfinity, next = double.PositiveInfinity;
            for (int j = y - 1; j <= y + 1; j++)
            for (int i = x - 1; i <= x + 1; i++)
            {
                if (!_grid.TryGetValue((i, j), out var sites)) continue;
                foreach (var site in sites)
                {
                    double distance = p.DistanceTo(new(site.X, site.Y));
                    if (distance < first) { next = first; first = distance; best = site; }
                    else if (distance < next) next = distance;
                }
            }
            return (best, first, next);
        }

        private bool BossCompetes(WorldPoint p, WorldPoint site, double distance)
        {
            foreach (var boss in _bosses)
            {
                if (boss.DistanceTo(site) <= 3 || boss.DistanceTo(p) <= Math.Min(6, distance + 2)) return true;
                // A reward marker can sit about 34 normalized HUD pixels north of the boss.
                // Only a close competing marker counts, not the intervening terrain.
                var reward = new WorldPoint(boss.X, boss.Y - 20);
                if (reward.DistanceTo(p) <= Math.Min(2.5, distance + 1.25)) return true;
            }
            return false;
        }
    }
}
