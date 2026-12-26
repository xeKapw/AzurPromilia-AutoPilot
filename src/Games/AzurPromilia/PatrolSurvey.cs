using Apap.Core;

namespace Apap.Games.AzurPromilia;

// Coordinates are in the atlas XY system. Only distances from the HUD use the configured minimap scale.
internal sealed record PatrolMark(string Track, string Kind, double Dx, double Dy, double Score, bool InWorld, bool Verified)
{
    public double Radius => double.Hypot(Dx, Dy);
    public const double ClipRadius = 64;
    public bool Direct => Radius < ClipRadius;
    public double Bearing => Geometry.Bearing(default, new(Dx, Dy));
    public int? Range { get; set; }
}

internal sealed record PatrolSample(long CapturedMs, DateTimeOffset Time, WorldPoint Position, double Confidence,
    int Segment, string? Image, PatrolMark[] Marks, bool Reviewing = false,
    int? WorldEggs = null, int? WorldSpecials = null, string[]? Approved = null)
{
    // Old archives contain only eligible observations. Switch samples are retained
    // for diagnostics without contributing a track, world vote or absence vote.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DuringSwitch { get; init; }
    public int Eggs => Marks.Count(m => m.Kind == "discovery.egg");
    public int Specials => Marks.Length - Eggs;
    public int ProjectedEggs { get; internal set; }
    public int ExplainedEggs { get; internal set; }
}

internal sealed record PatrolFix(string Kind, WorldPoint Position, int Quality, string Detail, DiscoveryProof Proof,
    DateTimeOffset Time, string? Site = null);

// One attempt, map and game day. The live tracker supplies identities, never fitted coordinates.
// The final fit uses every eligible frame, including observations preceding a stationary review.
internal sealed class PatrolSurvey(AtlasInfo atlas, double scale, KiboSite[] sites)
{
    private readonly List<PatrolSample> _samples = [];
    private readonly Dictionary<string, Track> _tracks = [];
    public IReadOnlyList<PatrolSample> Samples => _samples;

    private readonly record struct View(PatrolSample Frame, PatrolMark Mark)
    {
        public WorldPoint Origin => Frame.Position;
        public double X => Mark.Dx / Mark.Radius;
        public double Y => Mark.Dy / Mark.Radius;
        public WorldPoint At(double distance) => new(Origin.X + X * distance, Origin.Y + Y * distance);
        public double Along(WorldPoint p) => (p.X - Origin.X) * X + (p.Y - Origin.Y) * Y;
        public double Offset(WorldPoint p) => Math.Abs((p.X - Origin.X) * Y - (p.Y - Origin.Y) * X);
    }

    private sealed class Track(string id, string kind)
    {
        public readonly string Id = id, Kind = kind;
        public readonly List<View> Views = [];
        public readonly HashSet<string> Peers = [], Aliases = [];
        public bool Passed;
        public int Preview;
        public Fit? Fit;
    }

    private sealed record Fit(WorldPoint Position, string Method, View[] Support, string? Site = null);

    public static string Candidate(string kind) => kind == "discovery.egg"
        ? KiboResources.SuspectEgg : KiboResources.SuspectSpecial;

    public IReadOnlyList<PatrolFix> Add(PatrolSample sample)
    {
        if (!atlas.Contains(sample.Position) || _samples.Count > 0 && sample.CapturedMs <= _samples[^1].CapturedMs) return [];
        _samples.Add(sample);
        if (sample.DuringSwitch) return [];
        if (sample.Marks.Length == 0 && sample.Approved is not { Length: > 0 }) return [];
        var hints = new List<PatrolFix>();
        foreach (var id in sample.Approved ?? [])
            if (_tracks.TryGetValue(id, out var approved)) approved.Passed = true;
        foreach (var mark in sample.Marks)
        {
            if (mark.Radius is < 1 or > 74 || !double.IsFinite(mark.Radius)) continue;
            if (!_tracks.TryGetValue(mark.Track, out var t)) _tracks[mark.Track] = t = new(mark.Track, mark.Kind);
            foreach (var other in sample.Marks)
                if (other.Kind == mark.Kind && other.Track != mark.Track) t.Peers.Add(other.Track);
            t.Passed |= mark.Verified;
            var view = new View(sample, mark);
            t.Views.Add(view);
            // At most one provisional bearing and one near fix. Neither is a final discovery.
            int rank = mark.Direct ? 2 : 1;
            if (t.Preview >= rank || !mark.Direct && !mark.InWorld && t.Views.Count < 2) continue;
            t.Preview = rank;
            hints.Add(Preview(t, view, rank, "discovery.patrolPreview"));
        }
        return hints;
    }

    public void AttachRange(string track, long at, int meters)
    {
        if (_tracks.TryGetValue(track, out var t))
            for (int i = t.Views.Count - 1; i >= 0 && t.Views[i].Frame.CapturedMs >= at; i--)
            {
                var v = t.Views[i];
                if (v.Frame.CapturedMs == at && v.Mark.InWorld && !v.Mark.Direct) v.Mark.Range = meters;
            }
    }

    private WorldPoint Point(View v) => v.At(v.Mark.Radius * scale);

    private DiscoveryProof Proof(Track t, View source)
    {
        var first = t.Views[0];
        var last = t.Views[^1];
        return new(t.Id, [.. t.Peers], first.Frame.CapturedMs, last.Frame.CapturedMs,
            first.Mark.Direct ? Point(first) : null, last.Mark.Direct ? Point(last) : null,
            source.Frame.Image, source.Origin) { Aliases = t.Aliases.Count == 0 ? null : [.. t.Aliases] };
    }

    private PatrolFix Preview(Track t, View v, int rank, string key)
    {
        var span = v.Mark.Direct ? new DiscoverySpan(Point(v), Point(v)) :
            PatrolEstimate.Bearing(atlas, v.Origin, v.X, v.Y, scale, v.Mark.Range, PatrolMark.ClipRadius);
        bool outside = !atlas.Contains(span.Start);
        var p = outside ? v.Origin : Geometry.Lerp(span.Start, span.End, .5);
        return new(Candidate(t.Kind), p, rank, $"{key}|{t.Views.Count}|{t.Views.Count(x => x.Mark.InWorld)}",
            Proof(t, v) with { Estimate = span, Unlocated = outside }, v.Frame.Time);
    }

    // The rim is clipped. A 3D range is an upper bound, never the length of a horizontal vector.
    private bool Supports(View v, WorldPoint p)
    {
        if (v.Mark.Direct) return Point(v).DistanceTo(p) <= (v.Mark.Kind == "discovery.egg" ? 2.5 : 4);
        double along = v.Along(p);
        return along >= PatrolMark.ClipRadius * scale && along <= PatrolEstimate.MaxRangeMeters * atlas.UnitsPerMeter &&
            v.Offset(p) <= Math.Max(1.8, along * .035);
    }

    // A glow on a clipped marker supplies only a direction. A single ray can support
    // a review hint at one known egg site, never a measured or confirmed coordinate.
    internal WorldPoint? ReviewEggSite(WorldPoint origin, double dx, double dy)
    {
        double radius = double.Hypot(dx, dy);
        if (!double.IsFinite(radius) || radius is < PatrolMark.ClipRadius or > 74 || !atlas.Contains(origin)) return null;
        WorldPoint? candidate = null;
        foreach (var site in sites)
        {
            if (site.Kind is not ("egg" or "special")) continue;
            var p = new WorldPoint(site.X, site.Y);
            double x = p.X - origin.X, y = p.Y - origin.Y;
            double along = (x * dx + y * dy) / radius;
            if (!atlas.Contains(p) || along < PatrolMark.ClipRadius * scale ||
                along > PatrolEstimate.MaxRangeMeters * atlas.UnitsPerMeter) continue;
            // The centre of a clipped icon is quantized to a pixel. Require a tight match
            // (~one degree), and reject a second egg in the wider tracking corridor.
            double offset = Math.Abs(x * dy - y * dx) / radius;
            if (offset > Math.Max(1.8, along * .035)) continue;
            if (site.Kind == "special")
            {
                if (offset <= Math.Max(1.5, along * .02)) return null;
                continue;
            }
            if (candidate != null || offset > Math.Max(1.5, along * .02)) return null;
            candidate = p;
        }
        return candidate;
    }

    // Project stationary eggs back into each observation of this attempt. A nearby
    // egg is a possible explanation, never proof that it was visible in that frame.
    internal Dictionary<string, string> ProjectEggs(IReadOnlyList<PatrolFix> fixes, PatrolSample frame) =>
        ProjectMarks(fixes, frame, "discovery.egg");

    // Each attempt keeps its own time line. Reproject other routes' fixes into
    // its original frames, including any extra icons recovered from those JPGs.
    internal sealed record MapRay(DiscoveryMeasurement Hint, PatrolSample Frame, PatrolMark Mark, WorldPoint Site);

    internal void MatchMap(IEnumerable<PatrolSample> frames, IEnumerable<DiscoveryMeasurement> hints,
        DiscoveryMeasurement[] known, Dictionary<long, long> links, CancellationToken cancel, List<MapRay>? rays = null)
    {
        var candidates = hints.Where(h => h.Proof is { Unlocated: false }).ToArray();
        if (candidates.Length == 0) return;
        var source = candidates[0].Item.Source;
        var anchors = new List<PatrolFix>();
        var origins = new Dictionary<string, Discovery>();
        foreach (var row in known.OrderByDescending(r => r.Item.Source == source))
        {
            var proof = row.Proof!;
            var point = row.Item.Position;
            // A second view of the same fixed egg cannot provide another slot.
            // Keep co-visible neighbours separate, even at a very small distance.
            if (row.Item.Kind == "discovery.egg" && row.Item.Source != source &&
                anchors.Any(a => a.Kind == row.Item.Kind && origins[a.Proof.Track].Source != row.Item.Source &&
                    a.Position.DistanceTo(point) <= 3 && proof.Peers.Length == 0 && a.Proof.Peers.Length == 0)) continue;
            if (!origins.TryAdd(proof.Track, row.Item)) continue;
            anchors.Add(new(row.Item.Kind, point, row.Quality, row.Item.Detail, proof, row.Item.Time));
        }
        var evidence = new Dictionary<string, List<(View View, string? Match)>>();
        foreach (var frame in frames)
        {
            cancel.ThrowIfCancellationRequested();
            if (frame.DuringSwitch) continue;
            foreach (var kind in frame.Marks.Select(m => m.Kind).Distinct())
            {
                var matches = ProjectMarks(anchors, frame, kind);
                foreach (var mark in frame.Marks.Where(m => m.Kind == kind))
                {
                    if (!evidence.TryGetValue(mark.Track, out var list)) evidence[mark.Track] = list = [];
                    list.Add((new(frame, mark), matches.GetValueOrDefault(mark.Track)));
                }
            }
        }
        foreach (var hint in candidates)
        {
            var proof = hint.Proof!;
            var votes = (proof.Aliases ?? []).Append(proof.Track).SelectMany(track => evidence.GetValueOrDefault(track) ?? [])
                .Where(v => v.View.Frame.CapturedMs >= proof.FirstMs && v.View.Frame.CapturedMs <= proof.LastMs).ToArray();
            if (votes.Length == 0 || votes.Min(v => v.View.Frame.CapturedMs) != proof.FirstMs ||
                votes.Max(v => v.View.Frame.CapturedMs) != proof.LastMs) continue;
            if (rays != null && hint.Item.Kind == KiboResources.SuspectEgg && proof.Peers.Length == 0 &&
                !proof.Track.StartsWith("review-", StringComparison.Ordinal) &&
                votes.All(v => v.Match == null && v.View.Frame.Eggs == 1 && !v.View.Mark.Direct &&
                    v.View.Mark.Kind == "discovery.egg" && v.View.Mark.Score >= .75))
            {
                var first = votes[0].View;
                if (ReviewEggSite(first.Origin, first.Mark.Dx, first.Mark.Dy) is { } site &&
                    votes.All(v => Supports(v.View, site)) && !anchors.Any(a => a.Kind == "discovery.egg" &&
                        a.Position.DistanceTo(site) < 4))
                    foreach (var (view, _) in votes) rays.Add(new(hint, view.Frame, view.Mark, site));
            }
            if (votes[0].Match is not { } id || votes.Any(v => v.Match != id)) continue;
            var anchor = origins[id];
            if (anchor.Source == source || anchor.MapId != hint.Item.MapId || GameDay.Of(anchor.Time) != GameDay.Of(hint.Item.Time) ||
                proof.Peers.Contains(id) || hint.Item.Kind != Candidate(anchor.Kind) ||
                proof.Estimate is { } span && span.Start == span.End && span.Start.DistanceTo(anchor.Position) > 3) continue;
            links[hint.Item.Id] = anchor.Id;
        }
    }

    // A point from the catalog alone is insufficient. Require real parallax
    // across attempts, a unique nest and agreement from every retained ray.
    internal IEnumerable<DiscoveryMeasurement> CrossEggs(IEnumerable<MapRay> rays, Dictionary<long, long> links)
    {
        foreach (var group in rays.GroupBy(r => (r.Hint.Item.MapId, GameDay.Of(r.Frame.Time), r.Site)))
        {
            if (group.Select(r => r.Hint.Item.Source).Distinct().Take(2).Count() < 2) continue;
            var all = group.Select(r => new View(r.Frame, r.Mark)).ToArray();
            var unique = Independent(all);
            if (Intersect(unique) is not { } point || point.DistanceTo(group.Key.Site) > 3 ||
                !all.All(v => Supports(v, point)) || !RangeConsistent(all, point)) continue;
            var seed = group.First().Hint;
            foreach (var row in group)
                if (row.Hint.Item.Id != seed.Item.Id) links[row.Hint.Item.Id] = seed.Item.Id;
            yield return new(seed.Item with { Kind = "discovery.egg", Position = point,
                Detail = $"discovery.bearings|{all.Length}|{all.Count(v => v.Mark.InWorld)}" },
                100 + Math.Clamp(unique.Length / 2, 2, 8),
                seed.Proof! with { Estimate = null, EggRemainder = false });
        }
    }

    private Dictionary<string, string> ProjectMarks(IReadOnlyList<PatrolFix> fixes, PatrolSample frame, string kind)
    {
        var day = GameDay.Of(frame.Time);
        var known = fixes.Where(f => f.Kind == kind && !f.Proof.Unlocated &&
            (f.Proof.Estimate is not { } span || span.Start == span.End) &&
            GameDay.Of(f.Time) == day &&
            atlas.DistanceMeters(frame.Position, f.Position) <= PatrolEstimate.MaxRangeMeters &&
            (!_tracks.TryGetValue(f.Proof.Track, out var owner) ||
             owner.Views.Any(v => v.Frame.Segment == frame.Segment))).ToList();
        if (kind == "discovery.egg") frame.ProjectedEggs = known.Count;
        var matched = new Dictionary<string, string>();
        var marks = frame.Marks.Where(m => m.Kind == kind && m.Radius is >= 1 and <= 74).ToArray();
        // Reserve the original track and all its fragments before considering other icons.
        foreach (var mark in marks)
        {
            var own = known.Find(f => f.Proof.Track == mark.Track || f.Proof.Aliases?.Contains(mark.Track) == true);
            if (own == null) continue;
            matched[mark.Track] = own.Proof.Track;
            known.Remove(own);
        }
        // Accept only forced pairs. Two equally plausible bearings cannot consume
        // the same slot, nor can an occupied slot be spent again by JPEG review.
        while (known.Count > 0 && matched.Count < marks.Length)
        {
            var choices = new List<(PatrolMark Mark, PatrolFix Egg)>();
            foreach (var mark in marks)
            {
                if (matched.ContainsKey(mark.Track)) continue;
                var options = known.Where(f => Explains(new(frame, mark), f)).Take(2).ToArray();
                if (options is [var only]) choices.Add((mark, only));
            }
            var pairs = choices.GroupBy(c => c.Egg.Proof.Track).Where(g => g.Count() == 1).Select(g => g.First()).ToArray();
            if (pairs.Length == 0) break;
            foreach (var (mark, egg) in pairs)
            {
                matched[mark.Track] = egg.Proof.Track;
                known.Remove(egg);
            }
        }
        if (kind == "discovery.egg") frame.ExplainedEggs = matched.Count;
        return matched;
    }

    private bool Explains(View v, PatrolFix egg)
    {
        // A creature can roam. A distant bearing alone cannot establish its
        // identity across routes, even with only one known target in range.
        if (v.Mark.Kind == "discovery.special")
            return v.Mark.Direct && Point(v).DistanceTo(egg.Position) <= 3 && !egg.Proof.Peers.Contains(v.Mark.Track);
        if (egg.Proof.Peers.Contains(v.Mark.Track) ||
            _tracks.TryGetValue(v.Mark.Track, out var track) &&
            (track.Peers.Contains(egg.Proof.Track) || track.Peers.Overlaps(egg.Proof.Aliases ?? []) ||
             track.Fit?.Site != null && egg.Site != null && track.Fit.Site != egg.Site)) return false;
        if (v.Mark.Direct) return Supports(v, egg.Position);
        double along = v.Along(egg.Position);
        if (along < PatrolMark.ClipRadius * scale ||
            v.Mark.Range is int r && atlas.DistanceMeters(v.Origin, egg.Position) > PatrolEstimate.RangeLimit(r)) return false;
        // Allow a small rim-centre error, bounded even on very distant bearings.
        return v.Offset(egg.Position) <= Math.Clamp(.06 * along, 2.5, 5);
    }

    private bool RangeConsistent(IEnumerable<View> views, WorldPoint p)
    {
        int yes = 0, no = 0;
        foreach (var v in views)
            if (v.Mark.Range is int r)
            {
                if (atlas.DistanceMeters(v.Origin, p) <= PatrolEstimate.RangeLimit(r)) yes++;
                else no++;
            }
        return no < 2 || no <= yes;
    }

    // Repeated frames while braking can corroborate identity but add no parallax.
    private static View[] Independent(IEnumerable<View> views)
    {
        var unique = new List<View>();
        foreach (var v in views)
            if (!unique.Any(a => a.Origin.DistanceTo(v.Origin) < 2)) unique.Add(v);
        return [.. unique];
    }

    // An interior special follows the creature. Averages across an approach would put the
    // marker between the spawn and the animal. Use the newest coherent direct observation.
    private Fit Moving(Track t, View[] direct)
    {
        var last = direct[^1];
        if (direct.Length > 1)
        {
            var previous = direct[^2];
            double gap = (last.Frame.CapturedMs - previous.Frame.CapturedMs) * .001;
            if (gap < 3 && Point(last).DistanceTo(Point(previous)) > 3 + gap * 3 &&
                !last.Mark.InWorld && previous.Mark.InWorld) last = previous;
        }
        var p = Point(last);
        var support = t.Views.Where(v => v.Frame.CapturedMs <= last.Frame.CapturedMs &&
            (v.Mark.Direct || Supports(v, p))).ToArray();
        return new(p, "discovery.moving", support);
    }

    private Fit? Locate(Track track, bool usePeers = false)
    {
        var views = track.Views;
        var direct = views.Where(v => v.Mark.Direct && atlas.Contains(Point(v))).ToArray();
        if (direct.Length > 0)
        {
            if (track.Kind == "discovery.special") return Moving(track, direct);
            static double Median(IEnumerable<double> values)
            {
                var a = values.Order().ToArray();
                return (a[(a.Length - 1) / 2] + a[a.Length / 2]) * .5;
            }
            var centre = new WorldPoint(Median(direct.Select(v => Point(v).X)), Median(direct.Select(v => Point(v).Y)));
            var near = direct.Where(v => Supports(v, centre)).ToArray();
            if (near.Length * 2 <= direct.Length) return null;
            var p = new WorldPoint(near.Average(v => Point(v).X), near.Average(v => Point(v).Y));
            return new(p, "discovery.near", views.Where(v => Supports(v, p)).ToArray());
        }
        var rays = Independent(views.Where(v => !v.Mark.Direct));
        if (rays.Length == 0) return null;
        if (Intersect(rays) is { } fix && RangeConsistent(views, fix))
            return new(fix, "discovery.bearings", views.Where(v => Supports(v, fix)).ToArray());

        // Nearly parallel rays cannot supply depth. Retain only a unique compatible site.
        // Evaluate the whole candidate set, never the nearest site to a projected midpoint.
        string kind = track.Kind == "discovery.egg" ? "egg" : "special";
        // A simultaneously seen, independently measured icon already accounts for its site.
        var occupied = usePeers ? track.Peers.Select(id => _tracks.GetValueOrDefault(id)?.Fit)
            .Where(f => f != null && f.Site == null).Select(f => f!.Position).ToArray() : [];
        var candidates = sites.Where(s => s.Kind == kind && atlas.Contains(new(s.X, s.Y)))
            .Where(s => !occupied.Any(p => p.DistanceTo(new(s.X, s.Y)) < 2))
            .Where(s => rays.All(v => Supports(v, new(s.X, s.Y))) && RangeConsistent(views, new(s.X, s.Y)))
            .Take(2).ToArray();
        if (candidates is not [var site]) return null;
        WorldPoint location = new(site.X, site.Y);
        if (kind == "special" && sites.Any(b => b.Kind == "boss" && new WorldPoint(b.X, b.Y).DistanceTo(location) <= 6))
            return null;
        return new(location, "discovery.patrolSite", views.Where(v => Supports(v, location)).ToArray(), site.Id);
    }

    private WorldPoint? Intersect(View[] rays)
    {
        if (rays.Length < 3) return null;
        // Use well-separated pairs as seeds, then fit all inliers. Limit seeds for long holds.
        var seeds = rays.Length <= 16 ? rays : Enumerable.Range(0, 16).Select(i => rays[i * (rays.Length - 1) / 15]).ToArray();
        View[] best = [];
        double loss = double.PositiveInfinity;
        for (int i = 0; i < seeds.Length; i++)
        for (int j = i + 1; j < seeds.Length; j++)
        {
            var a = seeds[i];
            var b = seeds[j];
            double cross = a.X * b.Y - a.Y * b.X;
            if (Math.Abs(cross) < .25) continue;
            var p = a.At(((b.Origin.X - a.Origin.X) * b.Y - (b.Origin.Y - a.Origin.Y) * b.X) / cross);
            if (!atlas.Contains(p)) continue;
            var consensus = rays.Where(v => Supports(v, p)).ToArray();
            if (consensus.Length < 3 || consensus.Length < best.Length || consensus.Length * 3 < rays.Length * 2) continue;
            double error = consensus.Sum(v => Math.Pow(v.Offset(p), 2));
            if (consensus.Length == best.Length && error >= loss) continue;
            best = consensus;
            loss = error;
        }
        if (best.Length < 3) return null;
        double aa = 0, ab = 0, bb = 0, ax = 0, bx = 0;
        foreach (var v in best)
        {
            double a = -v.Y, b = v.X, d = a * v.Origin.X + b * v.Origin.Y;
            aa += a*a; ab += a*b; bb += b*b; ax += a*d; bx += b*d;
        }
        double det = aa * bb - ab * ab;
        if (det < .012 * best.Length * best.Length) return null;
        WorldPoint point = new((bb * ax - ab * bx) / det, (aa * bx - ab * ax) / det);
        return atlas.Contains(point) && best.All(v => Supports(v, point)) &&
            best.Average(v => Math.Pow(v.Offset(point), 2)) <= 2.25 ? point : null;
    }

    private static bool Separate(Track a, Track b) =>
        a.Kind != b.Kind || a.Peers.Contains(b.Id) || a.Peers.Overlaps(b.Aliases) ||
        b.Peers.Contains(a.Id) || b.Peers.Overlaps(a.Aliases);

    private static long Gap(Track a, Track b) =>
        Math.Max(a.Views[0].Frame.CapturedMs, b.Views[0].Frame.CapturedMs) -
        Math.Min(a.Views[^1].Frame.CapturedMs, b.Views[^1].Frame.CapturedMs);

    // The earlier measured point and a unique nearby habitat constrain identity only.
    // Resolve the merged track again so the final coordinate follows the last direct sighting.
    private bool Roaming(Track a, Track b)
    {
        if (a.Kind != "discovery.special" || a.Fit is not { Method: "discovery.moving" } near ||
            a.Views[0].Frame.Segment != b.Views[0].Frame.Segment || Gap(a, b) is not (>= 0 and <= 3500) ||
            !a.Passed || !b.Passed) return false;
        var next = b.Views[0];
        if (a.Views[^1].Frame.CapturedMs > next.Frame.CapturedMs) return false;
        var p = near.Position;
        if (b.Fit is { } other)
        {
            if (other.Method != "discovery.moving" || p.DistanceTo(other.Position) > 12 ||
                !next.Mark.Direct || next.Origin.DistanceTo(p) > 20 || Point(next).DistanceTo(p) > 7) return false;
        }
        else if (b.Views.Any(v => v.Mark.Direct || v.Along(p) < PatrolMark.ClipRadius * scale || v.Along(p) > 85 ||
            v.Offset(p) > 8 || v.Offset(p) > v.Along(p) * .16)) return false;
        var nearby = sites.Where(s => s.Kind == "special" && p.DistanceTo(new(s.X, s.Y)) < 16).Take(2).ToArray();
        return nearby is [var only] && p.DistanceTo(new(only.X, only.Y)) <= 2;
    }

    private bool CanJoin(Track anchor, Track other)
    {
        if (Separate(anchor, other)) return false;
        if (Roaming(anchor, other)) return true;
        if (anchor.Fit is not { } fit) return false;
        if (other.Fit is { } b && (fit.Position.DistanceTo(b.Position) > 4 ||
            fit.Site != null && b.Site != null && fit.Site != b.Site)) return false;
        if (other.Fit == null && other.Views.All(v => !v.Mark.Direct) &&
            (Gap(anchor, other) > 12000 || anchor.Views[0].Frame.Segment != other.Views[0].Frame.Segment)) return false;
        // A majority merge would erase the one frame that the egg count cannot explain.
        if (other.Kind == "discovery.egg" && other.Fit == null)
            return other.Views.All(v => Supports(v, fit.Position) &&
                (v.Mark.Range is not int r || atlas.DistanceMeters(v.Origin, fit.Position) <= PatrolEstimate.RangeLimit(r)));
        return other.Views.Count(v => Supports(v, fit.Position)) * 4 >= other.Views.Count * 3;
    }

    private static void Merge(Track target, Track fragment)
    {
        target.Passed |= fragment.Passed;
        target.Views.AddRange(fragment.Views);
        target.Views.Sort((a, b) => a.Frame.CapturedMs.CompareTo(b.Frame.CapturedMs));
        target.Peers.UnionWith(fragment.Peers);
        target.Aliases.Add(fragment.Id);
        target.Aliases.UnionWith(fragment.Aliases);
    }

    // Gaps in recognition can break one set of bearings into several short tracks.
    // Reconnect only when the complete local set admits a common, forward intersection.
    private void JoinRays(List<Track> tracks)
    {
        var loose = tracks.Where(t => t.Fit == null && t.Views.All(v => !v.Mark.Direct)).ToList();
        while (loose.Count > 0)
        {
            var a = loose[0];
            loose.RemoveAt(0);
            var nearby = loose.Where(b => !Separate(a, b) && Gap(a, b) <= 20000 &&
                a.Views[0].Frame.Segment == b.Views[0].Frame.Segment).ToList();
            if (nearby.Count == 0 || nearby.Any(b => nearby.Any(c => Separate(b, c)))) continue;
            var all = a.Views.Concat(nearby.SelectMany(t => t.Views)).ToArray();
            if (Intersect(Independent(all)) is not { } p || !all.All(v => Supports(v, p)) || !RangeConsistent(all, p)) continue;
            foreach (var b in nearby)
            {
                Merge(a, b);
                loose.Remove(b);
                tracks.Remove(b);
            }
            a.Fit = new(p, "discovery.bearings", all);
        }
    }

    public IReadOnlyList<PatrolFix> Solve()
    {
        var tracks = _tracks.Values.ToList();
        foreach (var t in tracks) t.Fit = Locate(t);
        foreach (var t in tracks.Where(t => t.Peers.Count > 0 && (t.Fit == null || t.Fit.Site != null)))
            t.Fit = Locate(t, usePeers: true);
        JoinRays(tracks);
        var anchors = new List<Track>();
        foreach (var t in tracks.OrderByDescending(t => t.Fit?.Method is "discovery.near" or "discovery.moving")
                     .ThenByDescending(t => t.Fit?.Method == "discovery.bearings")
                     .ThenBy(t => t.Views[0].Frame.CapturedMs)
                     .ThenByDescending(t => t.Fit?.Support.Length ?? 0))
        {
            var matches = anchors.Where(a => CanJoin(a, t)).Take(2).ToArray();
            if (matches is [var only]) Merge(only, t);
            else anchors.Add(t);
        }
        var canonical = anchors.SelectMany(t => t.Aliases.Select(id => (id, t.Id))).ToDictionary(x => x.id, x => x.Id);
        foreach (var t in anchors)
        {
            if (t.Aliases.Count > 0) t.Fit = Locate(t, usePeers: true) ?? t.Fit;
            t.Peers.UnionWith(t.Peers.Where(canonical.ContainsKey).Select(id => canonical[id]).ToArray());
        }
        var fixes = new List<PatrolFix>();
        foreach (var t in anchors)
        {
            var fit = t.Fit;
            // One reference point cannot explain two icons visible in the same frame.
            if (fit?.Site is { } site && anchors.Any(other => other.Fit?.Site == site && t.Peers.Contains(other.Id)))
                fit = null;
            if (fit == null)
            {
                var hint = t.Views.MinBy(v => v.Mark.Range ?? int.MaxValue);
                var estimate = Preview(t, hint, 3, t.Passed ? "discovery.estimate" : "discovery.patrolUncertain");
                fixes.Add(t.Passed ? estimate with { Kind = t.Kind } : estimate);
                continue;
            }
            var votes = fit.Support;
            int world = votes.Count(v => v.Mark.InWorld);
            int direct = votes.Count(v => v.Mark.Direct);
            int places = Independent(votes).Length;
            bool special = t.Kind == "discovery.special";
            bool corroborated = t.Passed ||
                (!special && world >= 1) || (special && world >= 2 && places >= 2);
            bool geometry = places >= 3 && votes.Count(v => v.Mark.Score >= (special ? .68 : .75)) >= 3;
            // A stationary ray with one plausible habitat is a hint, not a distance measurement.
            bool located = fit.Site == null || places >= 2 && votes.Any(v => v.Origin.DistanceTo(votes[0].Origin) >= 6);
            bool confirmed = t.Passed || located && (corroborated || geometry);
            int rank = direct > 0 ? 200 + Math.Clamp(direct / 2, 1, 8) :
                fit.Site != null ? 50 : 100 + Math.Clamp(places / 2, 2, 8);
            var proof = Proof(t, votes[0]);
            if (fit.Method == "discovery.moving")
            {
                var start = votes.First(v => v.Mark.Direct);
                proof = proof with { FirstPoint = Point(start), LastPoint = fit.Position, Origin = start.Origin,
                    Image = start.Frame.Image, FirstMs = start.Frame.CapturedMs, LastMs = votes[^1].Frame.CapturedMs };
            }
            if (!confirmed || fit.Site != null)
                proof = proof with { Estimate = new(fit.Position, fit.Position) };
            fixes.Add(new(confirmed ? t.Kind : Candidate(t.Kind), fit.Position, confirmed ? rank : 4,
                $"{fit.Method}|{votes.Length}|{world}", proof, votes[^1].Frame.Time, fit.Site));
        }
        PatrolSpecialReview.Reconcile(atlas, scale, _samples, fixes);
        return ReconcileEggs(fixes);
    }

    private IReadOnlyList<PatrolFix> ReconcileEggs(List<PatrolFix> fixes)
    {
        var matches = new Dictionary<long, Dictionary<string, string>>();
        foreach (var frame in _samples)
        {
            if (frame.DuringSwitch) continue;
            var assigned = ProjectEggs(fixes, frame);
            if (assigned.Count > 0) matches[frame.CapturedMs] = assigned;
        }
        for (int i = fixes.Count - 1; i >= 0; i--)
        {
            var hint = fixes[i];
            if (hint.Kind != KiboResources.SuspectEgg) continue;
            var track = _tracks[hint.Proof.Track];
            string? Owner(View v) => matches.GetValueOrDefault(v.Frame.CapturedMs)?.GetValueOrDefault(v.Mark.Track);
            var remaining = track.Views.Where(v => Owner(v) == null).ToArray();
            if (remaining.Length == 0 && track.Views.Select(Owner).Distinct().Take(2).ToArray() is [var id])
            {
                int index = fixes.FindIndex(f => f.Proof.Track == id);
                var known = fixes[index];
                fixes[index] = known with { Proof = known.Proof with
                {
                    Aliases = [.. known.Proof.Aliases ?? [], track.Id, .. track.Aliases]
                } };
                fixes.RemoveAt(i);
                continue;
            }
            if (remaining.Length > 0 && remaining.Length < track.Views.Count)
            {
                // Even one unexplained frame survives with its own position and image.
                var residual = new Track(track.Id, track.Kind);
                residual.Views.AddRange(remaining);
                residual.Peers.UnionWith(track.Peers);
                residual.Aliases.UnionWith(track.Aliases);
                var best = remaining.OrderByDescending(v => v.Mark.Direct).ThenByDescending(v => v.Mark.Score).First();
                hint = Preview(residual, best, 3, "discovery.patrolUncertain");
            }
            fixes[i] = hint with { Proof = hint.Proof with { EggRemainder = true } };
        }
        return fixes;
    }
}
