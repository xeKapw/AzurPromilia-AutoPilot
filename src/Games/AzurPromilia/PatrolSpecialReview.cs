using Apap.Core;

namespace Apap.Games.AzurPromilia;

// One map and game day. Retain only samples with positive evidence. An empty
// frame may mean the scan expired, the player was too high or the HUD was hidden.
internal sealed class PatrolSpecialReview(AtlasInfo atlas)
{
    private const string Special = "discovery.special";
    private const double ObserveMeters = 60, RoamMeters = 12;
    private readonly List<Sight> _sights = [];
    private readonly record struct Sight(string Source, double Scale, PatrolSample Frame);
    private sealed record Target(long Id, string Source, WorldPoint Point, int Quality, DiscoveryProof Proof, bool Hint = false)
    {
        public bool Ray => Proof.Estimate is { } span && span.Start != span.End;
        public bool Owns(string track) => Proof.Track == track || Proof.Aliases?.Contains(track) == true;
        public bool Separate(Target other) => Source == other.Source &&
            (Proof.Peers?.Any(other.Owns) == true || other.Proof.Peers?.Any(Owns) == true);
    }

    public void Add(string source, double scale, IEnumerable<PatrolSample> frames)
    {
        foreach (var frame in frames)
            if (!frame.DuringSwitch && frame.Marks.Any(m => m.Kind == Special)) _sights.Add(new(source, scale, frame));
    }

    // A clipped icon supplies a bearing, never a distance to the midpoint of the ray.
    private bool Supports(Sight sight, PatrolMark mark, WorldPoint p, double meters)
    {
        var origin = sight.Frame.Position;
        double r = mark.Radius;
        if (r is not (>= 1 and <= 74)) return false;
        double x = p.X - origin.X, y = p.Y - origin.Y;
        double slack = meters * atlas.UnitsPerMeter;
        if (mark.Direct) return double.Hypot(x - mark.Dx * sight.Scale, y - mark.Dy * sight.Scale) <= slack;
        double along = (x * mark.Dx + y * mark.Dy) / r;
        return along >= PatrolMark.ClipRadius * sight.Scale - slack &&
            Math.Abs(x * mark.Dy - y * mark.Dx) / r <= slack &&
            atlas.DistanceMeters(origin, p) <= (mark.Range is int range
                ? PatrolEstimate.RangeLimit(range) : PatrolEstimate.MaxRangeMeters);
    }

    // Require distinct views of one attributable icon, not just the absence of
    // a second detection. An unrelated icon on the other side need not block it.
    private bool Single(Target a, List<Target> group)
    {
        var b = group[0];
        int votes = 0, contact = 0;
        var images = new HashSet<string>();
        bool moved = false, sawA = false, sawB = false;
        WorldPoint first = default;
        foreach (var sight in _sights)
        {
            var frame = sight.Frame;
            if (atlas.DistanceMeters(frame.Position, a.Point) > ObserveMeters ||
                atlas.DistanceMeters(frame.Position, b.Point) > ObserveMeters) continue;
            PatrolMark? single = null;
            foreach (var mark in frame.Marks)
            {
                if (mark.Kind != Special || !Supports(sight, mark, a.Point, 6) && !Supports(sight, mark, b.Point, 6)) continue;
                if (single != null) return false;
                single = mark;
            }
            if (single is not ({ Score: >= .68 } or { Verified: true, InWorld: true }) || !(frame.Confidence >= .55) ||
                frame.WorldSpecials > frame.Specials) continue;
            bool ownA = !a.Ray && a.Source == sight.Source && a.Owns(single.Track);
            bool ownB = group.Any(t => !t.Ray && !t.Hint && t.Source == sight.Source && t.Owns(single.Track));
            if (!ownA && !ownB) continue;
            if (frame.Image is { Length: > 0 } image && !images.Add(image)) continue;
            sawA |= ownA && single.Direct;
            sawB |= ownB && single.Direct;
            if (ownB && single.Direct && Supports(sight, single, a.Point, 3)) contact++;
            if (votes++ == 0) first = frame.Position;
            else moved |= atlas.DistanceMeters(first, frame.Position) >= 2;
        }
        // A distant triangulation must agree with measured positions, even if
        // an earlier direct view has since become an alias of a moving track.
        if (votes < 3 || !moved || !sawB) return false;
        if (a.Quality >= 200) return sawA;
        return a.Ray || contact >= 3 ||
            group.Any(p => !p.Ray && !p.Hint && atlas.DistanceMeters(a.Point, p.Point) <= 6);
    }

    // A confirmed outer-ring track can also have been counted as an independent
    // discovery. Require consistent bearings to a single measured track, even
    // when the marker shifted from its spawn to the moving creature.
    private bool Follows(Target ray, Target target)
    {
        int count = 0;
        var images = new HashSet<string>();
        WorldPoint start = default;
        bool moved = false, atFirst = target.Proof.FirstPoint.HasValue, atLast = true;
        foreach (var sight in _sights)
        {
            if (sight.Source != ray.Source) continue;
            var frame = sight.Frame;
            foreach (var mark in frame.Marks)
            {
                if (mark.Kind != Special || !ray.Owns(mark.Track)) continue;
                if (mark.Direct) return false;
                if (!(mark.Score >= .68 && frame.Confidence >= .55)) continue;
                atFirst &= target.Proof.FirstPoint is { } p && Supports(sight, mark, p, 5);
                atLast &= Supports(sight, mark, target.Point, 5);
                if (!atFirst && !atLast) return false;
                if (frame.Image is { Length: > 0 } image && !images.Add(image)) continue;
                if (count++ == 0) start = frame.Position;
                else moved |= atlas.DistanceMeters(start, frame.Position) >= 2;
            }
        }
        return count >= 3 && moved;
    }

    private Dictionary<long, long> Match(IEnumerable<Target> targets, CancellationToken cancel)
    {
        var groups = new List<List<Target>>();
        var links = new Dictionary<long, long>();
        var ranked = targets.OrderBy(t => t.Hint).ThenBy(t => t.Ray).ThenByDescending(t => t.Quality).ThenBy(t => t.Id);
        foreach (var t in ranked)
        {
            cancel.ThrowIfCancellationRequested();
            bool Fits(List<Target> group)
            {
                if (group.Any(t.Separate)) return false;
                // A second triangulated site makes a bearing ambiguous even
                // though only a near-field measurement can absorb that bearing.
                if (t.Ray) return group.Any(p => p.Quality >= 100 && Follows(t, p));
                if (group[0].Quality < 200) return false;
                // A near hint already explained by a secondary fix must not
                // reappear when that fix becomes hidden after map review.
                if (t.Hint) return group.Skip(1).Any(p => !p.Hint && !p.Ray &&
                    atlas.DistanceMeters(t.Point, p.Point) <= 3);
                return group.All(p => atlas.DistanceMeters(t.Point, p.Point) <= RoamMeters);
            }
            var choices = groups.Where(Fits).Take(2).ToArray();
            if (choices is [var only] && only[0].Quality >= 200 && Single(t, only))
            {
                links[t.Id] = only[0].Id;
                only.Add(t);
            }
            else if (!t.Ray && !t.Hint) groups.Add([t]);
        }
        return links;
    }

    public static void Reconcile(AtlasInfo atlas, double scale, List<PatrolSample> samples, List<PatrolFix> fixes)
    {
        if (fixes.Count(f => f.Kind == Special) < 2) return;
        var review = new PatrolSpecialReview(atlas);
        review.Add("", scale, samples);
        var links = review.Match(fixes.Select((f, i) => (f, i))
            .Where(x => x.f.Kind == Special && !x.f.Proof.Unlocated)
            .Select(x => new Target(x.i, "", x.f.Position, x.f.Quality, x.f.Proof)), default);
        foreach (var (from, to) in links)
        {
            var fragment = fixes[(int)from].Proof;
            var fix = fixes[(int)to];
            fixes[(int)to] = fix with { Proof = fix.Proof with
            {
                Aliases = [.. fix.Proof.Aliases ?? [], fragment.Track, .. fragment.Aliases ?? []],
                Peers = [.. fix.Proof.Peers.Union(fragment.Peers)]
            } };
        }
        foreach (var index in links.Keys.OrderDescending()) fixes.RemoveAt((int)index);
    }

    public void MatchMap(DiscoveryMeasurement[] rows, Dictionary<long, long> links, CancellationToken cancel)
    {
        var tracks = _sights.SelectMany(s => s.Frame.Marks.Where(m => m.Kind == Special)
            .Select(m => (s.Source, m.Track))).ToHashSet();
        var candidates = rows.Where(r => r.Item.Review == null &&
            r.Proof is { Unlocated: false } && tracks.Contains((r.Item.Source, r.Proof.Track)) && (r.Item.Kind == Special ||
                r.Item.Kind == KiboResources.SuspectSpecial && r.Proof.FirstPoint != null &&
                r.Item.Detail.StartsWith("discovery.moving|", StringComparison.Ordinal)))
            .Select(r => new Target(r.Item.Id, r.Item.Source, r.Item.Position, r.Quality, r.Proof!, r.Item.Kind != Special)).ToArray();
        var matches = Match(candidates, cancel);
        if (matches.Count == 0) return;
        // Retire the same provisional aliases as the route pass. The journal
        // retains the original rows and restores them if the anchor is rejected.
        var aliases = candidates.Where(t => matches.ContainsKey(t.Id))
            .SelectMany(t => (t.Proof.Aliases ?? []).Select(id => (t.Source, Track: id, Anchor: matches[t.Id])))
            .ToLookup(a => (a.Source, a.Track), a => a.Anchor);
        foreach (var row in rows)
            if (KiboResources.PreviewKind(row.Item) == Special && row.Proof is { } proof &&
                aliases[(row.Item.Source, proof.Track)].Distinct().Take(2).ToArray() is [var anchor])
                links[row.Item.Id] = anchor;
        foreach (var (id, prior) in links.ToArray())
            if (matches.TryGetValue(prior, out long anchor)) links[id] = anchor;
        foreach (var (id, anchor) in matches) links[id] = anchor;
    }
}
