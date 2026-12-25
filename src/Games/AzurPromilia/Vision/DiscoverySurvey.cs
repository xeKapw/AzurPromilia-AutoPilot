using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public readonly record struct IconLocation(string Kind, WorldPoint Position, int Quality, string Detail,
    DiscoveryProof? Proof = null);
public readonly record struct TrackedIcon(IconHit Hit, string Track, bool Verified);
public enum ReviewEvent { None, Started, Passed, Rejected }

/// <summary>North-up HUD. Interior markers are metric. Markers at the rim only provide bearings.</summary>
public sealed class DiscoverySurvey(AtlasInfo atlas, double miniMetersPerPixel, bool reviewSpecial = false)
{
    private readonly record struct Sample(long At, WorldPoint Origin, WorldPoint Apparent, bool Pinned,
        double X, double Y, bool World, string? Image, int? Range = null);

    internal void AttachRange(string key, long at, int meters)
    {
        var track = _tracks.Find(t => t.Key == key);
        if (track == null) return;
        int i = track.Samples.FindIndex(s => s.At == at && s.World && s.Pinned);
        if (i >= 0) track.Samples[i] = track.Samples[i] with { Range = meters };
    }

    private sealed class Track(string kind)
    {
        public readonly string Kind = kind;
        public readonly string Key = Guid.NewGuid().ToString("N");
        public readonly List<Sample> Samples = [];
        public readonly HashSet<string> Peers = [];
        public int Published, PeerCount;
        public bool Verified;
        public long RetryAt;
        public WorldPoint? Fix;
        public IconLocation? Estimate;
        public Sample? First;
        public Sample? Last;
        public DiscoveryProof Proof() => new(Key, [.. Peers], First?.At ?? Samples[0].At,
            Last?.At ?? Samples[^1].At, First?.Apparent, Last?.Apparent,
            First?.Image ?? Samples[0].Image, (First ?? Samples[0]).Origin);
    }

    private readonly List<Track> _tracks = [];
    private readonly HashSet<Track> _checking = [];
    private readonly Dictionary<string, WorldPoint> _views = [];
    public string[] Approved { get; private set; } = [];
    public long? ApprovedAfter { get; private set; }
    public bool ReusedView { get; private set; }
    private long _last = long.MinValue;
    private long? _started;
    private WorldPoint? _stationary;
    private bool _moved;
    public bool Reviewing => _started.HasValue;
    public ReviewEvent Review { get; private set; }
    public TrackedIcon[] Seen { get; private set; } = [];
    internal WorldPoint? FixFor(string track) => _tracks.Find(t => t.Key == track)?.Fix;

    public void Reset(bool keepConfirmed = false)
    {
        if (!keepConfirmed) { _tracks.Clear(); _views.Clear(); }
        else _tracks.RemoveAll(t => !t.Verified || !t.Fix.HasValue);
        _last = long.MinValue;
        CancelReview();
        Seen = [];
    }

    public void CancelReview()
    {
        _checking.Clear();
        _started = null;
        _stationary = null;
        _moved = false;
        Review = ReviewEvent.None;
    }

    private Sample? ReadSample(long at, WorldPoint origin, IconHit hit, string? image)
    {
        double radius = double.Hypot(hit.Dx, hit.Dy);
        if (!double.IsFinite(radius) || radius < 1 || radius > 74 || !double.IsFinite(hit.Score)) return null;
        return new(at, origin, new(origin.X + hit.Dx * miniMetersPerPixel, origin.Y + hit.Dy * miniMetersPerPixel),
            radius >= 64, hit.Dx / radius, hit.Dy / radius, hit.InWorld, image);
    }

    public IReadOnlyList<IconLocation> Add(long capturedMs, WorldPoint origin, IReadOnlyList<IconHit> hits,
        string? image = null, bool trackingOnly = false)
    {
        Review = ReviewEvent.None;
        Seen = [];
        Approved = [];
        ApprovedAfter = null;
        ReusedView = false;
        if (capturedMs <= _last || !atlas.Contains(origin)) return [];
        if (image != null)
        {
            if (_views.TryGetValue(image, out var actual) && actual.DistanceTo(origin) > 4)
            {
                ReusedView = true;
                CancelReview();
                return [];
            }
            if (_views.Count < 8192) _views.TryAdd(image, origin);
        }
        if (Reviewing && capturedMs - _last > 1100) CancelReview();
        _last = capturedMs;
        // Confirmed metric anchors last for this patrol and local day. A bearing alone
        // expires quickly so it cannot silence a later target in the same direction.
        _tracks.RemoveAll(t => !_checking.Contains(t) && !(t.Verified && t.Fix.HasValue) &&
            capturedMs - t.Samples[^1].At > (t.Verified ? 8000 : t.RetryAt > capturedMs ? 12000 : 2500));
        var samples = new List<(IconHit Hit, Sample Sample)>();
        foreach (var hit in hits)
            if (ReadSample(capturedMs, origin, hit, image) is { } sample) samples.Add((hit, sample));
        // Resolve the closest pairs first, independent of score order. A peer that was visible
        // at the same time remains distinct even if later position estimates converge.
        bool singleSpecial = samples.Count(s => s.Hit.Kind == DiscoveryVision.Special) == 1;
        var pairs = from t in _tracks from i in Enumerable.Range(0, samples.Count)
                    where t.Kind == samples[i].Hit.Kind
                    let cost = Distance(t, samples[i].Sample, singleSpecial)
                    where double.IsFinite(cost)
                    orderby cost
                    select (t, i);
        var bound = new Track?[samples.Count];
        var used = new HashSet<Track>();
        foreach (var (t, i) in pairs)
            if (bound[i] == null && used.Add(t)) bound[i] = t;
        var active = new List<(Track Track, IconHit Hit)>();
        for (int i = 0; i < samples.Count; i++)
        {
            var (hit, sample) = samples[i];
            var t = bound[i];
            if (t == null)
            {
                t = new(hit.Kind);
                _tracks.Add(t);
            }
            if (t.Verified && t.Fix.HasValue && capturedMs - t.Samples[^1].At > 2500)
                t.Samples.Clear();
            t.Samples.Add(sample);
            if (t.Samples.Count > 48) t.Samples.RemoveAt(0);
            if (!sample.Pinned && sample.World)
            {
                t.First ??= sample;
                t.Last = sample;
            }
            active.Add((t, hit));
        }
        foreach (var (t, _) in active)
            foreach (var (peer, _) in active)
                if (peer != t && peer.Kind == t.Kind) t.Peers.Add(peer.Key);

        var candidates = active.Select(a => a.Track).ToHashSet();
        if (reviewSpecial)
        {
            foreach (var (t, hit) in active)
                if (t.Kind == DiscoveryVision.Special && !t.Verified && t.RetryAt <= capturedMs &&
                    (hit.InWorld || hit.Score >= .65)) _checking.Add(t);
            if (_checking.Count != 0) Examine(capturedMs, origin, candidates);
        }
        Seen = active.Select(a => new TrackedIcon(a.Hit, a.Track.Key, a.Track.Verified)).ToArray();
        if (trackingOnly)
        {
            // Patrol only shares frame association and the three-second stop. A verified
            // near observation follows the creature between frames, never a clipped marker.
            foreach (var (t, _) in active)
                if (t.Verified && !t.Samples[^1].Pinned) t.Fix = t.Samples[^1].Apparent;
            return [];
        }
        List<IconLocation> results = [];
        foreach (var t in candidates)
        {
            if (reviewSpecial && t.Kind == DiscoveryVision.Special && !t.Verified) continue;
            var location = Locate(t);
            if (location == null || !atlas.Contains(location.Value.Position))
            {
                // A passed patrol review confirms existence even if the player never
                // approaches the rim marker. Never feed the preview back into tracking.
                if (!t.Verified || t.Fix.HasValue) continue;
                t.Estimate ??= Estimate(t);
                location = t.Estimate;
            }
            var result = location.Value;
            if (result.Quality <= t.Published && t.PeerCount == t.Peers.Count) continue;
            // Keep matching against the published observation, not a weaker reacquisition.
            if (result.Proof?.Estimate == null && (result.Quality > t.Published || !t.Fix.HasValue)) t.Fix = result.Position;
            t.Published = Math.Max(t.Published, result.Quality);
            t.PeerCount = t.Peers.Count;
            results.Add(result with { Proof = result.Proof is { } preview
                ? preview with { Peers = [.. t.Peers] } : t.Proof() });
        }
        return results;
    }

    // Only fresh stationary frames after the brake count. A single source frame must
    // independently contain both markers. Neither pre-stop nor replay votes qualify.
    private void Examine(long now, WorldPoint origin, HashSet<Track> candidates)
    {
        if (_started == null)
        {
            _started = now;
            Review = ReviewEvent.Started;
            return;
        }
        long start = _started.Value;
        if (now - start < 400) return;
        _stationary ??= origin;
        if (_stationary.Value.DistanceTo(origin) > 3) _moved = true;
        if (now - start < 3000) return;
        bool passed = false;
        foreach (var t in _checking)
        {
            var proof = t.Samples.Where(s => s.At >= start + 400 && s.At <= start + 3000 && s.World).ToArray();
            if (!_moved && proof.Length >= 2 && proof[^1].At - proof[0].At >= 150)
            {
                t.Samples.RemoveAll(s => s.At < start + 400);
                t.First = t.Samples.Where(s => !s.Pinned && s.World).Cast<Sample?>().FirstOrDefault();
                t.Last = t.Samples.Where(s => !s.Pinned && s.World).Cast<Sample?>().LastOrDefault();
                t.Verified = true;
                passed = true;
                candidates.Add(t);
            }
            else t.RetryAt = now + 12000;
        }
        Approved = _checking.Where(t => t.Verified).Select(t => t.Key).ToArray();
        if (passed) ApprovedAfter = start + 400;
        CancelReview();
        Review = passed ? ReviewEvent.Passed : ReviewEvent.Rejected;
    }

    private double Distance(Track track, Sample b, bool singleSpecial)
    {
        var a = track.Samples[^1];
        bool isolated = singleSpecial && track.Kind == DiscoveryVision.Special && track.Verified &&
            track.Peers.Count == 0 && track.Fix.HasValue;
        if (!b.Pinned && (track.Fix.HasValue || !a.Pinned))
        {
            var anchor = track.Fix ?? a.Apparent;
            double delta = anchor.DistanceTo(b.Apparent);
            if (delta <= (track.Verified ? 4.0 : 3.2)) return delta;
            if (isolated && b.World && track.First is { } initial && delta <= 8 &&
                initial.Apparent.DistanceTo(anchor) <= 8 && initial.Apparent.DistanceTo(b.Apparent) <= 4)
                return delta;
            // A lone roaming special can move while the player's arrow obscures it.
            // Look for a close approach or crossing, never bridge co-visible peers.
            if (isolated && delta <= 8 && !a.Pinned)
            {
                long gap = b.At - a.At;
                double dot = a.X * b.X + a.Y * b.Y;
                bool approach = a.World && gap <= 16000 && a.Origin.DistanceTo(b.Origin) >= 16 &&
                    (dot < -.85 || b.World && dot > .85) && b.Origin.DistanceTo(anchor) <= 18;
                bool continuing = gap <= 6000 && track.Last is { } seen && b.At - seen.At <= 16000 &&
                    a.Apparent.DistanceTo(b.Apparent) <= 4;
                if (approach || continuing) return delta;
            }
            if (track.Kind != DiscoveryVision.Special || track.Last is not { } last || !b.World ||
                b.At - last.At > 2500 || delta > 8) return double.PositiveInfinity;
            double motion = last.Apparent.DistanceTo(b.Apparent);
            return motion <= 2.0 + (b.At - last.At) * .0018 ? 3.2 + motion : double.PositiveInfinity;
        }
        // Near and clipped targets can share a bearing. When one is metric, it must have
        // been far enough from the observer in the clipped frame to reach the rim.
        if (!b.Pinned)
        {
            double dx = b.Apparent.X - a.Origin.X, dy = b.Apparent.Y - a.Origin.Y;
            double residual = Math.Abs(dx * a.Y - dy * a.X);
            return dx * a.X + dy * a.Y >= 58 * miniMetersPerPixel && residual <= 2.8
                ? residual : double.PositiveInfinity;
        }
        // Compare directions at the new observer position without treating the rim as a distance.
        var p = track.Fix ?? a.Apparent;
        double ux = p.X - b.Origin.X, uy = p.Y - b.Origin.Y;
        double cross = Math.Abs(ux * b.Y - uy * b.X);
        double minimum = !a.Pinned || track.Fix.HasValue ? 58 * miniMetersPerPixel : 0;
        double along = ux * b.X + uy * b.Y;
        double allowance = track.Fix.HasValue ? 2.8 : 2.8 + Math.Min(6, a.Origin.DistanceTo(b.Origin) * .65);
        if (isolated && track.Last is { } recent &&
            b.At - recent.At < 20000 && recent.Apparent.DistanceTo(p) <= 6.5)
        {
            // After passing the target it can reach the opposite rim before an
            // interior sample returns. Limit the bearing error as well as the drift.
            if (recent.X * b.X + recent.Y * b.Y < -.85 && along > minimum)
                allowance = Math.Max(allowance, Math.Min(6.5, along * .13));
        }
        if (cross > allowance && isolated && track.First is { } first &&
            b.At - first.At < 35000 && first.Apparent.DistanceTo(p) <= 6.5)
        {
            double x = first.Apparent.X - b.Origin.X, y = first.Apparent.Y - b.Origin.Y;
            double projection = x * b.X + y * b.Y;
            if (projection > minimum && projection <= 175 * miniMetersPerPixel &&
                Math.Abs(x * b.Y - y * b.X) < 1.5) return 6.5;
        }
        if (along <= minimum || along > 175 * miniMetersPerPixel || cross > allowance)
            return double.PositiveInfinity;
        return cross;
    }

    private IconLocation Estimate(Track track)
    {
        var votes = track.Samples.Where(s => s.World).ToArray();
        var direct = votes.Where(s => !s.Pinned).ToArray();
        var ranged = votes.Where(s => s.Range.HasValue).OrderBy(s => s.Range).ToArray();
        // Use the bearing and origin from the same frame as the median range.
        var preferred = direct.Length > 0 ? direct : ranged.Length > 0 ? ranged : votes;
        var sample = preferred[preferred.Length / 2];
        return Preview(sample, track.Proof(), track.Kind, 1, $"discovery.estimate|{track.Samples.Count}|{votes.Length}");
    }

    // A replay-only hit shares the same projection as a live preview, but cannot vote or seed a live track.
    internal IconLocation? Suspect(long at, WorldPoint origin, IconHit hit, string image, string track, string[] peers)
    {
        if (hit.InWorld || hit.Kind is not (DiscoveryVision.Special or DiscoveryVision.Egg) || !atlas.Contains(origin)) return null;
        var kind = hit.Kind == DiscoveryVision.Special ? KiboResources.SuspectSpecial : KiboResources.SuspectEgg;
        const string detail = "discovery.reviewCandidate|1|0";
        var proof = new DiscoveryProof(track, peers, at, at, null, null, image, origin);
        return ReadSample(at, origin, hit, image) is { } sample
            ? Preview(sample, proof, kind, 0, detail)
            : new(kind, origin, 0, detail, proof with { Unlocated = true });
    }

    private IconLocation Preview(Sample sample, DiscoveryProof evidence, string kind, int quality, string detail)
    {
        var span = sample.Pinned
            ? PatrolEstimate.Bearing(atlas, sample.Origin, sample.X, sample.Y, miniMetersPerPixel, sample.Range)
            : new DiscoverySpan(sample.Apparent, sample.Apparent);
        bool outside = !atlas.Contains(span.Start);
        var point = outside ? sample.Origin : Geometry.Lerp(span.Start, span.End, .5);
        var proof = evidence with { Estimate = span, Unlocated = outside, Origin = sample.Origin, Image = sample.Image };
        return new(kind, point, quality, detail, proof);
    }

    private IconLocation? Locate(Track track)
    {
        var obs = track.Samples;
        if (obs.Count < 2 || obs[^1].At - obs[0].At < 150) return null;
        int dual = obs.Count(s => s.World);
        if (dual < 2 || obs.Last(s => s.World).At - obs.First(s => s.World).At < 150) return null;
        var direct = obs.Where(s => !s.Pinned && s.World).ToArray();
        WorldPoint pos;
        bool measured = direct.Length >= 2;
        if (measured)
        {
            var centre = new WorldPoint(Median(direct.Select(s => s.Apparent.X)), Median(direct.Select(s => s.Apparent.Y)));
            var clean = direct.Where(s => centre.DistanceTo(s.Apparent) < 2.0).ToArray();
            if (clean.Length < 2 || clean[^1].At - clean[0].At < 150) return null;
            pos = new(clean.Average(s => s.Apparent.X), clean.Average(s => s.Apparent.Y));
        }
        else
        {
            var rays = new List<Sample>();
            foreach (var s in obs)
                if (s.World && s.Pinned && !rays.Any(prev => prev.Origin.DistanceTo(s.Origin) < 2)) rays.Add(s);
            if (rays.Count < 5 || !Triangulate(rays, out pos)) return null;
            // A 3D marker distance can only bound planar distance. Keep the normal
            // five-view path when OCR is absent, ambiguous or an isolated outlier.
            int agree = 0, disagree = 0;
            var origins = new List<WorldPoint>();
            foreach (var sample in obs)
            {
                if (sample.Range is not { } range || origins.Any(o => o.DistanceTo(sample.Origin) < 2)) continue;
                origins.Add(sample.Origin);
                if (atlas.DistanceMeters(sample.Origin, pos) <= range + Math.Max(3, range * .05)) agree++;
                else disagree++;
            }
            if (disagree >= 2 && disagree > agree) return null;
        }
        int observations = measured ? direct.Length : obs.Count;
        int rank = (measured ? 200 : 100) + Math.Min(16, observations) / 2;
        string method = measured ? "discovery.near" : "discovery.bearings";
        return new(track.Kind, pos, rank, $"{method}|{obs.Count}|{dual}");
    }

    // Replay cannot invent a world match or approve a special. Samples must already be
    // attributed to one observed track and bound to their original, verified live capture.
    internal IconLocation? Refine(string trackId, IReadOnlyList<(long At, WorldPoint Origin, IconHit Hit)> observations)
    {
        if (observations.Count < 2) return null;
        var track = new Track(observations[0].Hit.Kind);
        foreach (var (at, origin, hit) in observations)
        {
            double radius = double.Hypot(hit.Dx, hit.Dy);
            if (!hit.InWorld || hit.Kind != track.Kind || radius is < 1 or > 74 ||
                !atlas.Contains(origin) || track.Samples.Count != 0 && at <= track.Samples[^1].At) continue;
            track.Samples.Add(new(at, origin, new(origin.X + hit.Dx * miniMetersPerPixel,
                origin.Y + hit.Dy * miniMetersPerPixel), radius >= 64, hit.Dx / radius, hit.Dy / radius, true, null));
        }
        if (Locate(track) is not { } result || !atlas.Contains(result.Position)) return null;
        return result with { Detail = result.Detail + "|review",
            Proof = track.Proof() with { Track = trackId } };
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[sorted.Length / 2] + sorted[(sorted.Length - 1) / 2]) / 2;
    }

    // Least squares intersection of half-lines, rejecting near-parallel rays and backward solutions.
    private bool Triangulate(List<Sample> obs, out WorldPoint pos)
    {
        pos = default;
        double aa = 0, ab = 0, bb = 0, ax = 0, bx = 0;
        foreach (var s in obs)
        {
            double a = -s.Y, b = s.X, d = a * s.Origin.X + b * s.Origin.Y;
            aa += a * a; ab += a * b; bb += b * b; ax += a * d; bx += b * d;
        }
        double det = aa * bb - ab * ab;
        if (det < .028 * obs.Count * obs.Count) return false;
        pos = new((bb * ax - ab * bx) / det, (aa * bx - ab * ax) / det);
        double error = 0;
        foreach (var s in obs)
        {
            double dx = pos.X - s.Origin.X, dy = pos.Y - s.Origin.Y;
            double dist = dx * s.X + dy * s.Y;
            double residual = Math.Abs(dx * s.Y - dy * s.X);
            if (dist > 175 * miniMetersPerPixel || dist < 58 * miniMetersPerPixel || residual > 3.0) return false;
            error += residual * residual;
        }
        return error / obs.Count < 1.5;
    }
}

public sealed class PatrolScanner(AtlasInfo atlas, double miniMetersPerPixel, string? modelRoot,
    double sampleMeters = 40, bool exploring = false, ReadText? read = null, string? locale = null) : IDisposable
{
    private readonly WorldRange? _range = read != null && locale != null ? new(read, locale) : null;
    private readonly DiscoverySurvey _survey = new(atlas, miniMetersPerPixel, reviewSpecial: !exploring);
    private DiscoverySurvey? _farmSurvey;
    private DiscoveryVision? _vision;
    private long _frame = -1;
    private long _next;
    public bool Disabled { get; private set; }
    public long? ScannedFrame { get; private set; }
    private DiscoveryArchive? _archive;
    // Only Plugins/Patrol opts in. Exploration, farms and battle alerts keep their own behaviour.
    private KiboSite[]? _patrolSites;
    private int _segment;
    private bool _awaitingRefresh, _deferred;
    private long? _landingConfirmed;
    private byte[]? _landingHealth;

    internal void LandingConfirmed(long now)
    {
        if (_patrolSites == null) return;
        Reset();
        _landingConfirmed = now;
        _landingHealth = null;
        _awaitingRefresh = true;
        _deferred = false;
    }

    internal bool WaitForRefresh(PatrolRotation rotation, Frame frame, Scene scene, RunContext run, GameSession game)
    {
        if (!_awaitingRefresh) return false;
        if (_landingConfirmed is long at)
        {
            rotation.BeginTeleport(at);
            _landingConfirmed = null;
            run.Status(game.Settings.SwitchParty ? "nav.teleportDelay" : "nav.teleportManual");
        }
        if (scene.Page != "ap.world" || scene.Overlay != null || scene.InCombat || scene.MiniMap == null ||
            !game.IsCurrent(frame) || run.Live.PoseMs != frame.CapturedMs ||
            run.Live.PoseCapture != frame.CaptureId) return !_deferred;
        int active = PartyHealth.Active(frame);
        bool changed = PartyHealth.MaxHealthChanged(frame, ref _landingHealth);
        var state = rotation.RefreshArrival(run.NowMs, frame.CapturedMs, frame.Sequence, active,
            out var tap, game.Foreground, changed);
        if (tap is { } change)
        {
            rotation.SendFlight(run, change, active);
            run.Status("nav.teleportRefresh");
        }
        if (state == RefreshState.Ready)
        {
            if (!_deferred && game.Settings.SwitchParty) run.MarkPulse();
            _awaitingRefresh = false;
            _landingHealth = null;
            run.Log.Add("nav.teleportFresh", $"slot={active}");
            return false;
        }
        if (state == RefreshState.Deferred)
        {
            if (!_deferred) run.Log.Add("nav.teleportDeferred", $"slot={active}");
            _deferred = true;
        }
        return !_deferred;
    }

    internal void EnablePatrolSurvey(KiboMap? catalog) =>
        _patrolSites = catalog?.MapId == atlas.Id ? catalog.Sites : [];
    private DateTime _day;
    private Task _review = Task.CompletedTask;
    public IconHit[] LastHits { get; private set; } = [];

    public void Reset()
    {
        _farmSurvey?.Reset();
        _segment++;
        _survey.Reset(keepConfirmed: _patrolSites == null);
        _range?.Reset();
        ScannedFrame = null;
        _archive?.Discontinuity();
        _frame = -1;
        _next = 0;
        LastHits = [];
    }

    private DiscoveryVision? OpenVision(RunContext run)
    {
        if (Disabled) return null;
        _vision ??= DiscoveryVision.Open(modelRoot);
        if (_vision == null)
        {
            Disabled = true;
            run.Log.Add("discovery.disabled");
        }
        return _vision;
    }

    // FarmLine owns the single transactional find + hold. Never publish a patrol mark here.
    // A farm encounter may happen in combat; collect dual-channel fixes without a patrol brake.
    internal (IconHit? Candidate, WorldPoint? Fix, bool Reused) ScanFarm(Frame frame, Scene scene, WorldPoint? position, RunContext run)
    {
        if (Disabled || scene.MiniMap is not { } region || frame.Sequence != scene.FrameId ||
            frame.CapturedMs < _next) return default;
        try
        {
            if (OpenVision(run) is not { } vision) return default;
            var hits = vision.Observe(frame, region, specialOnly: true);
            // A stationary battle can outlast the last navigation fix. Preserve the
            // special icon vote without fabricating a location from an old sample.
            if (position is not { } here || !atlas.Contains(here))
                return hits.Length > 0 ? (hits.MaxBy(h => h.Score), null, false) : default;
            _farmSurvey ??= new(atlas, miniMetersPerPixel);
            _farmSurvey.Add(frame.CapturedMs, here, hits, vision.Fingerprint);
            if (_farmSurvey.ReusedView) return (null, null, true);
            if (_farmSurvey.Seen.Length == 0) return default;
            var best = _farmSurvey.Seen.MaxBy(t => t.Hit.Score);
            return (best.Hit, _farmSurvey.FixFor(best.Track), false);
        }
        catch (Exception ex) when (ex is OpenCvSharp.OpenCVException or ArgumentException or IOException)
        {
            run.Log.Add("discovery.failed", ex.GetType().Name);
            _farmSurvey?.Reset();
            _next = frame.CapturedMs + 1800;
            return default;
        }
    }

    public bool Scan(Frame frame, Scene scene, WorldPoint position, RunContext run, double? confidence = null)
    {
        if (Disabled || _awaitingRefresh || scene.Page != "ap.world" || scene.Overlay != null || scene.InCombat ||
            scene.MiniMap is not { } region || frame.Sequence != scene.FrameId ||
            (confidence ?? run.Live.Confidence) < .43 || !atlas.Contains(position))
        {
            _survey.CancelReview();
            return false;
        }
        if (_patrolSites != null && (run.Live.PoseMs != frame.CapturedMs || run.Live.PoseCapture != frame.CaptureId))
            return _survey.Reviewing;
        if (frame.Sequence == _frame || frame.CapturedMs < _next) return _survey.Reviewing;
        _frame = frame.Sequence;
        _next = frame.CapturedMs + (_patrolSites != null ? 200 : 220);
        try
        {
            var now = DateTimeOffset.Now;
            DateTime day = DiscoverySnapshot.ScanDay(now);
            if (_day != day)
            {
                _day = day;
                _range?.Reset();
                _survey.Reset();
                QueueArchiveReview();
            }
            if (OpenVision(run) is not { } vision) return false;
            _archive ??= new DiscoveryArchive(atlas, miniMetersPerPixel, sampleMeters, run.Id, run.Journal, run.Log, exploring)
            {
                Patrol = _patrolSites == null ? null : new(atlas, miniMetersPerPixel, _patrolSites)
            };
            // During the stationary check also look for a missing class. Never turn a world-only box into a ray.
            vision.InspectUnpaired = _patrolSites != null && _survey.Reviewing;
            vision.WorldBoxes = vision.InspectUnpaired ? [] : null;
            LastHits = vision.Observe(frame, region);
            _range?.Collect(_survey, frame, _archive.Patrol);
            var fixes = _survey.Add(frame.CapturedMs, position, LastHits, vision.Fingerprint,
                trackingOnly: _archive.Patrol != null);
            if (!_survey.ReusedView) _range?.Schedule(frame, _survey.Seen);
            if (!_survey.ReusedView) ScannedFrame = frame.Sequence;
            if (_survey.Review != ReviewEvent.None)
                run.Log.Add(_survey.Review switch {
                    ReviewEvent.Started => "discovery.review", ReviewEvent.Passed => "discovery.verified",
                    _ => "discovery.unverified" });
            if (_archive.Patrol is { } patrol)
            {
                if (_survey.ReusedView) return false;
                var marks = _survey.Seen.Select(s => new PatrolMark(s.Track, s.Hit.Kind, s.Hit.Dx, s.Hit.Dy,
                    s.Hit.Score, s.Hit.InWorld, s.Verified)).ToArray();
                var sample = new PatrolSample(frame.CapturedMs, now, position, run.Live.Confidence, _segment,
                    vision.Fingerprint, marks, vision.InspectUnpaired,
                    vision.WorldBoxes?.Count(b => b.Kind == DiscoveryVision.Egg),
                    vision.WorldBoxes?.Count(b => b.Kind == DiscoveryVision.Special), _survey.Approved);
                foreach (var hint in patrol.Add(sample))
                    run.Journal.RecordDiscovery(KiboResources.Origin(run.Id), hint.Kind, hint.Position, atlas.Id,
                        hint.Detail, hint.Quality, hint.Proof, now, hint.Kind);
            }
            else
                foreach (var fix in fixes)
                    run.Journal.RecordDiscovery(KiboResources.Origin(run.Id, exploring), fix.Kind, fix.Position, atlas.Id, fix.Detail, fix.Quality, fix.Proof, now);
            _archive.Capture(frame, region, position, _survey, fixes, now);
            return _survey.Reviewing;
        }
        catch (Exception ex) when (ex is OpenCvSharp.OpenCVException or ArgumentException or IOException)
        {
            run.Log.Add("discovery.failed", ex.GetType().Name);
            _survey.CancelReview();
            _next = frame.CapturedMs + 1800;
            return false;
        }
    }

    public void Encounter(Frame frame, PixelRect mini, IconHit hit, WorldPoint? position, RunContext run)
    {
        var archive = new DiscoveryArchive(atlas, miniMetersPerPixel, sampleMeters, run.Id, run.Journal, run.Log);
        _review = Task.WhenAll(_review, archive.EncounterAsync(frame, mini, hit, position, run.Live.GoalIndex));
    }

    private void QueueArchiveReview()
    {
        if (_vision is not { } model) return;
        var archive = _archive;
        _archive = null;
        _vision = null;
        var review = Task.Run(async () =>
        {
            using (model)
            {
                if (archive != null) await archive.CompleteAsync(model).ConfigureAwait(false);
            }
        });
        _review = Task.WhenAll(_review, review);
    }

    public void Dispose()
    {
        // The engine revokes input before disposing each route attempt, including every
        // repeated round. Drain this round's JPG review before the next scanner starts.
        QueueArchiveReview();
        _review.GetAwaiter().GetResult();
    }
}
