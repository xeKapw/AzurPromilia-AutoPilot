using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public enum LandingSupport { Full, Inset, OverBox, NoFloor, Ledge, Gap, Canopy }

public sealed record ChestVisit(string Id, DateTimeOffset At, string Status, string Reason, bool Mimic, int? Yuni,
    int Essence, LootItem[]? Materials = null);
public sealed record ChestLeg(Route Route, double Origin, double End, bool Connected, string? ApproachFrom = null);
public sealed record ChestStop(ChestCheckpointSpec Spec, ChestLeg Leg, ChestLeg Rescue, int Segment,
    bool Cave, WalkApproachSpec? Walk, WorldPoint? Exit = null, bool ReverseEntry = false)
{
    public WorldPoint At => Spec.ChestPosition.ToWorld2D();
    public string Id => Spec.ChestId;
}

public sealed partial class ChestTour
{
    private readonly AtlasInfo atlas;
    private readonly NavMeshPack mesh;
    private readonly DailyChestsFactory.Plan plan;
    private readonly Dictionary<WorldPoint, double> heights = [];
    private readonly Waypoint[] starts;
    private readonly string file;
    private readonly DateOnly day = GameDay.Today;
    private readonly HashSet<string> taken;
    private static readonly Lock Journal = new();
    public ChestVisit[] History { get; private set; }
    public bool Current => day == GameDay.Today;

    public RouteRoutine? Routine { get; }
    public int Limit(string key, int legacy) => Routine?.Get(key, legacy) ?? legacy;

    public ChestTour(AtlasInfo atlas, NavMeshPack? mesh, DailyChestsFactory.Plan plan, string directory, RouteRoutine? routine = null)
    {
        Routine = routine;
        this.atlas = atlas;
        this.mesh = mesh ?? throw new DataError("atlas.required");
        this.plan = plan;
        file = Path.Combine(directory, atlas.Id, $"{day:yyyyMMdd}.json");
        lock (Journal) History = Read();
        taken = History.Where(x => x.Status == "taken").Select(x => x.Id).ToHashSet();
        foreach (var tp in plan.Config.Teleports)
            if (tp.ElevationMeters is { } z && double.IsFinite(z))
                heights[ChestCoordinateTransform.MapUnitsToWorld(atlas, tp.EffectiveLandingMapUnitX, tp.EffectiveLandingMapUnitY)] = z;
        starts = plan.Segments.Where(s => s.WalkApproach == null && s.TouchdownResetsByWaypointIndex == null)
            .Select(s => s.Route.Points[0]).Where(w => w.Teleport.HasValue).DistinctBy(w => w.Teleport).ToArray();
    }

    private ChestVisit[] Read() => File.Exists(file) ? JsonFile.Read<ChestVisit[]>(file) : [];

    public void Record(ChestStop stop, ChestOutcome outcome, LootItem[]? materials = null)
    {
        outcome.Validate();
        bool empty = outcome.Status == ChestOutcomeStatus.Empty;
        bool seen = outcome.Detected || outcome.MimicTriggered;
        var choice = Routine?.Decide("journal", outcome.Detected ? "detected" : "",
            outcome.MimicTriggered ? "battle" : "", empty ? "empty" : "");
        // Only validated reward evidence may remove an item from subsequent runs.
        string status = outcome.IsCollected ? "taken" : choice switch
        {
            "review" => "review",
            "empty" when empty && !seen => "empty",
            "unconfirmed" when seen => "unopened",
            _ => seen ? "unopened" : empty ? "empty" : "review"
        };
        var visit = new ChestVisit(stop.Id, DateTimeOffset.UtcNow, status,
            outcome.Reason, outcome.MimicTriggered, outcome.Reward?.YuniAmount, outcome.Reward?.EssenceCount ?? 0, materials);
        lock (Journal)
        {
            var next = Read().Append(visit).ToArray();
            JsonFile.Save(file, next);
            History = next;
            if (outcome.IsCollected) taken.Add(stop.Id);
        }
    }

    public double? Ground(ChestStop stop, WorldPoint at) => Ground(stop.Spec.ChestPosition.Z, at);

    private double? Ground(double z, WorldPoint at) => Ground(z, at, out _);

    // Missing coverage is different from a known drop to another floor.
    private double? Ground(double z, WorldPoint at, out bool missing)
    {
        missing = false;
        if (!atlas.Contains(at)) return null;
        var layers = mesh.WalkHeights(atlas, at);
        if (layers.Length > 0)
        {
            double closest = layers.MinBy(h => Math.Abs(h - z));
            return Math.Abs(closest - z) <= 1.8 ? closest : null;
        }
        if (mesh.TryGroundHeight(atlas, at, out float ground)) return Math.Abs(z - ground) <= 1.8 ? ground : null;
        missing = mesh.TryWorldToCell(atlas, at, out _, out _);
        return null;
    }

    public bool ClearLaunch(WorldPoint at, double z) => !FlightPlanner.CoveredLaunch(atlas, mesh, at, z);

    public bool CanProbeBelow(ChestStop stop, ChestLeg leg, WorldPoint at)
    {
        double z = stop.Spec.ChestPosition.Z;
        if (!LandingSurface(stop, at)) return false;
        if (ClearLaunch(at, z)) return true;
        // A roof blocks ascent. Only probe below it after a low lateral entry,
        // with a single walkable level matching the independently sampled ground.
        var points = leg.Route.Points;
        return points.Length >= 2 && points[^1].HoldTarget == null &&
            points[^2].HoldTarget?.Z is double entry && Math.Abs(entry - z) <= 2.5 &&
            ClearLaunch(points[^2].Position, z) && atlas.DistanceMeters(at, points[^1].Position) <= 1 &&
            mesh.WalkHeights(atlas, at) is [var floor] && mesh.TryGroundHeight(atlas, at, out float ground) &&
            Math.Abs(floor - ground) <= .6 && Math.Abs(ground - z) <= 1;
    }

    public bool LandingSurface(ChestStop stop, WorldPoint at) => LandingSurface(stop.Spec, at);

    // A flying mount can turn over a gap. This test never authorizes a
    // descent, a dismount or a ground step.
    public bool AirTurnClear(ChestStop stop, WorldPoint at)
    {
        double z = stop.Spec.ChestPosition.Z;
        return !stop.Cave && stop.Walk == null && mesh.TryWorldToCell(atlas, at, out _, out _) &&
            ClearLaunch(at, z) && (!mesh.TryObstacleHeight(atlas, at, out float top) || top <= z + 1.25) &&
            (!mesh.TryGroundHeight(atlas, at, out float ground) || ground <= z + 1.25) &&
            !mesh.WalkHeights(atlas, at).Any(h => h > z + 1.25);
    }

    public (double Planned, double Extra, LandingSupport Support) PlanDescent(ChestStop stop, ChestLeg leg,
        WorldPoint at, double estimatedZ)
    {
        var support = DropSupport(stop, at);
        double z = stop.Spec.ChestPosition.Z;
        int depth = Limit("probeDepthCm", 150);
        // A mounted probe is not a landing. Limit travel over a gap relative
        // to the chest anchor, never to the lower terrain below a platform.
        bool open = Routine?.DirectDescent == true && depth > 200 && !stop.Cave && stop.Walk == null &&
            Override(stop.Spec)?.UnderCanopy != true && ClearLaunch(at, z);
        int cap = support switch
        {
            LandingSupport.Full when open => 350,
            LandingSupport.Inset when open => 250,
            LandingSupport.Ledge or LandingSupport.Gap when open => 200,
            LandingSupport.NoFloor when open && AirTurnClear(stop, at) => 100,
            LandingSupport.Full when CanProbeBelow(stop, leg, at) => 200,
            LandingSupport.Inset when ClearLaunch(at, z) => 100,
            LandingSupport.Canopy => 100,
            LandingSupport.Full or LandingSupport.Inset when Override(stop.Spec)?.UnderCanopy == true &&
                HoverSurface(stop, at) => 100,
            LandingSupport.Ledge when Limit("landingMarginCm", 75) < 75 &&
                stop.Spec.AllowWalkDismount != false && Ground(stop, at) is double floor && Math.Abs(floor - z) <= .6 &&
                AirTurnClear(stop, at) && HoverSurface(stop, at) => 60,
            _ => 0
        };
        if (cap == 0) return (0, 0, support);
        double goal = PickupZ(stop, at);
        var (planned, extra) = ChestRequest.MountedDescent(atlas.DistanceMeters(at, stop.At),
            estimatedZ - goal, depth, cap);
        return (planned, extra, support);
    }

    public double PickupZ(ChestStop stop, WorldPoint at)
    {
        double z = stop.Spec.ChestPosition.Z;
        return Routine?.DirectDescent == true && !stop.Cave && stop.Walk == null ? z :
            Math.Max(z, Ground(stop, at) ?? z) + Limit("hoverCm", 15) / 100d;
    }

    public WorldPoint? NearbyDescent(ChestRequest request, ChestStop stop, ChestLeg leg, WorldPoint from)
    {
        if (stop.Cave || stop.Walk != null || stop.Spec.AllowWalkDismount == false ||
            atlas.DistanceMeters(stop.At, from) is < .95 or > 2.4) return null;
        return request.NearbyLanding(stop.At, from, atlas.UnitsPerMeter, candidate =>
            atlas.DistanceMeters(from, candidate) <= 1 &&
            Geometry.Distance(stop.At, from, candidate) >= .85 * atlas.UnitsPerMeter &&
            PlanDescent(stop, leg, candidate, stop.Spec.ChestPosition.Z + 2).Extra > 0, localOnly: true);
    }

    // A small disk alone cannot authorize dismount. Covered approaches
    // also need an approved footprint and an explicit surveyed entrance.
    public bool HoverSurface(ChestStop stop, WorldPoint at)
    {
        if (Ground(stop, at) is not double center) return false;
        for (int i = 0; i < 8; i++)
        {
            var sample = Geometry.Offset(at, 45 * i, .35 * atlas.UnitsPerMeter);
            if (!mesh.WalkHeights(atlas, sample).Any(h => Math.Abs(h - center) <= .6)) return false;
        }
        return mesh.WalkHeights(atlas, at).Any(h => Math.Abs(h - center) <= .1);
    }

    private bool LandingSurface(ChestCheckpointSpec cp, WorldPoint at) =>
        Support(cp, at, 75) == LandingSupport.Full;

    public LandingSupport DropSupport(ChestStop stop, WorldPoint at) =>
        Support(stop.Spec, at, Limit("landingMarginCm", Routine == null ? 50 : 75));

    // Planning, blind descent and walking keep the full footprint. On surveyed low
    // entries a roof-only neighbour may be checked against the independent land grid.
    private LandingSupport Support(ChestCheckpointSpec cp, WorldPoint at, int marginCm)
    {
        double z = cp.ChestPosition.Z;
        if (atlas.DistanceMeters(at, cp.ChestPosition.ToWorld2D()) < .85) return LandingSupport.OverBox;
        if (Ground(z, at) is not { } center) return LandingSupport.NoFloor;
        bool gap = false, roof = false;
        double tolerance = marginCm < 75 ? Limit("canopyGapCm", 0) / 100d : 0;
        bool UnderRoof(WorldPoint sample) => tolerance > 0 && cp.AllowWalkDismount != false &&
            Override(cp)?.UnderCanopy == true && mesh.HasLandBelowRoof(atlas, sample, center, tolerance);
        for (int i = 0; i < 4; i++)
        {
            var edge = Geometry.Offset(at, i * 90, .75 * atlas.UnitsPerMeter);
            if (Ground(z, edge, out bool missing) is { } floor && Math.Abs(floor - center) <= 1.25) continue;
            if (!missing)
            {
                if (!UnderRoof(edge) || !mesh.IsWalkable(atlas, at) ||
                    !mesh.WalkHeights(atlas, at).Any(h => Math.Abs(h - center) <= .1))
                    return LandingSupport.Ledge;
                roof = true;
            }
            if (gap || marginCm >= 75) return roof ? LandingSupport.Ledge : LandingSupport.Gap;
            gap = true;
        }
        if (!gap) return LandingSupport.Full;
        for (int i = 0; i < 8; i++)
        {
            var inner = Geometry.Offset(at, i * 45, marginCm * atlas.UnitsPerMeter / 100);
            if (roof && !mesh.IsWalkable(atlas, inner)) return LandingSupport.Ledge;
            if (Ground(z, inner) is { } floor && Math.Abs(floor - center) <= 1.25) continue;
            if (!roof) return LandingSupport.Gap;
            if (!UnderRoof(inner)) return LandingSupport.Ledge;
        }
        return roof ? LandingSupport.Canopy : LandingSupport.Inset;
    }

    private double Origin(Waypoint w)
    {
        foreach (var (at, z) in heights)
            if (at.DistanceTo(w.Position) < 1) return z;
        return mesh.TryGroundHeight(atlas, w.Position, out float ground) ? ground :
            throw new DataError("dailyChests.invalidSpec");
    }

    private double Cost(WorldPoint from, double z, ChestCheckpointSpec cp) =>
        atlas.DistanceMeters(from, cp.ChestPosition.ToWorld2D()) + Math.Abs(z - cp.ChestPosition.Z) * Limit("heightWeight", 85) / 100;

    // A selected subset is a fresh tour. Never cut through omitted checkpoints or join disconnected pins.
    public ChestStop[] Build(string[]? selected = null, int limit = 50)
    {
        var wanted = selected?.ToHashSet();
        var pool = plan.Segments.SelectMany(s => s.CheckpointsByWaypointIndex.OrderBy(k => k.Key)
            .Select(k => (s, cp: k.Value))).Where(x => !taken.Contains(x.cp.ChestId) &&
                (wanted == null || wanted.Contains(x.cp.ChestId))).ToList();
        if (selected != null && (selected.Length == 0 || selected.Length > limit ||
            pool.Count != selected.Length || wanted!.Count != selected.Length)) throw new DataError("community.expired");
        var priority = Routine?.Priority ?? [];
        var stops = new List<ChestStop>();
        var pads = starts.Select(w => (w, z: Origin(w))).ToArray();
        int segment = 0;
        ChestStop? prior = null;
        while (pool.Count > 0 && stops.Count < limit)
        {
            int pinned = Array.FindIndex(priority, id => pool.Any(x => x.cp.ChestId == id));
            var current = pinned >= 0 ? pool.First(x => x.cp.ChestId == priority[pinned]) :
                prior == null || Routine?.Decide("order") == "catalog" ? pool[0] : pool.MinBy(x =>
                x.s.WalkApproach != null || x.s.TouchdownResetsByWaypointIndex != null ? double.MaxValue :
                Cost(prior.At, prior.Spec.ChestPosition.Z, x.cp));
            pool.Remove(current);
            var (s, cp) = current;
            var spawn = s.Route.Points[0];
            bool cave = s.TouchdownResetsByWaypointIndex != null;
            ChestLeg leg, rescue;
            WorldPoint? exit = null;
            bool reverse = false;
            if (s.WalkApproach != null)
                leg = rescue = new(s.Route, cp.ChestPosition.Z, cp.ChestPosition.Z, false);
            else if (cave)
            {
                rescue = Passage(s, cp, null);
                leg = prior is { Cave: true } && prior.Spec.WaypointIndex < cp.WaypointIndex ? Passage(s, cp, prior) : rescue;
            }
            else
            {
                var ov = Override(cp);
                var allowed = pads.Where(p => !(ov?.AvoidTeleports ?? []).Contains(PadName(p.w))).ToArray();
                var preferred = allowed.FirstOrDefault(p => ov?.PreferredTeleport != null && PadName(p.w) == ov.PreferredTeleport).w;
                var pad = preferred ?? (allowed.Length == 0 ? spawn : allowed.MinBy(p => Cost(p.w.Position, p.z, cp) +
                    (FlightPlanner.CoveredLaunch(atlas, mesh, p.w.Position, p.z) ? 85 : 0)).w);
                rescue = Flight(cp, pad.Position, Origin(pad), pad, null);
                exit = Opening(cp, cp.ChestPosition.ToWorld2D(), ov);
                // If no independent exit was found, only an actual successful arrival
                // can validate the vertical column and the final lateral leg in reverse.
                if (exit == null && cp.ExitPolicy == ChestExitPolicy.InPlaceTakeoff &&
                    FlightPlanner.CoveredLaunch(atlas, mesh, cp.ChestPosition.ToWorld2D(), cp.ChestPosition.Z) &&
                    ov?.UnderCanopy != true)
                {
                    reverse = true;
                    exit = rescue.Route.Points.Last(w => w.HoldTarget != null).Position;
                }
                bool link = ov?.LevelDepartureMapXY == null && prior is { Cave: false, Walk: null } &&
                    prior.Spec.ExitPolicy != ChestExitPolicy.SegmentEndTeleport &&
                    (prior.Exit != null || !FlightPlanner.CoveredLaunch(atlas, mesh, prior.At, prior.Spec.ChestPosition.Z)) &&
                    ShouldLink(prior, cp, pad);
                leg = link ? Flight(cp, prior!.At, prior.Spec.ChestPosition.Z, null, prior.Exit, prior.Id) : rescue;
            }
            if (!leg.Connected) segment++;
            prior = new(cp, leg, rescue, segment, cave, s.WalkApproach, exit, reverse);
            stops.Add(prior);
        }
        return stops.ToArray();
    }

    private bool ShouldLink(ChestStop prior, ChestCheckpointSpec cp, Waypoint pad)
    {
        double cost = Cost(prior.At, prior.Spec.ChestPosition.Z, cp);
        bool near = cost <= Cost(pad.Position, Origin(pad), cp) + Limit("linkExtraM", 300);
        return Routine == null ? near : Routine.Decide("travel", near ? "near" : "",
            prior.Rescue.Route.Points[0].Teleport == pad.Teleport ? "sameArea" : "") == "link";
    }

    public ChestLeg Continue(ChestStop stop, WorldPoint from, double z, bool airborne, WorldPoint? exit = null)
    {
        // TimedFlight attributes GroundRise to the first departure even when already hovering.
        double origin = airborne ? z - FlightSpeed.GroundRise : z;
        if (!stop.Cave) return Flight(stop.Spec, from, origin, null, exit, stop.Leg.ApproachFrom);
        var leg = stop.Leg;
        var points = leg.Route.Points.ToArray();
        points[0] = Hold(from, origin + FlightSpeed.GroundRise, points[0].HoldTarget!.Z!.Value, true, null);
        return leg with { Origin = origin, Route = (leg.Route with { Points = points }).Checked(atlas) };
    }

    private static Waypoint Hold(WorldPoint at, double start, double end, bool launch, Waypoint? pad) =>
        new(at.X, at.Y, launch ? WaypointKind.Takeoff : WaypointKind.Stop,
            // Preserve the anchor's landing tolerance. Only local departures use the tighter radius.
            Radius: launch ? pad?.Radius ?? 8 : 1.6,
            Travel: launch ? Travel.Ground : Travel.Air, Teleport: pad?.Teleport, BossName: pad?.BossName, BossLocale: pad?.BossLocale,
            AltitudeSeconds: FlightSpeed.ReferenceSeconds(end - start)) { HoldTarget = new(.2, Z: end) };

    private ChestLeg Leg(ChestCheckpointSpec cp, List<Waypoint> points, double origin, double end) =>
        new(new Route(cp.ChestId, cp.ChestId, atlas.Id, atlas.Version, 1, [.. points],
            Flight: true, SpatialVersion: 1) { FlightReference = FlightSpeed.ReferencePanel }.Checked(atlas),
            origin, end, points[0].Teleport == null);

    private string? PadName(Waypoint w) => Pad(w)?.Name;
    private TeleportAnchorConfig? Pad(Waypoint w) => plan.Config.Teleports.FirstOrDefault(t =>
        ChestCoordinateTransform.MapUnitsToWorld(atlas, t.MapUnitX, t.MapUnitY).DistanceTo(w.Teleport!.Value) < 1);

    private ChestWaypointOverride? Override(ChestCheckpointSpec cp) =>
        plan.Config.Overrides?.FirstOrDefault(o => o.ChestId == cp.ChestId);

    private WorldPoint Convert(double[] xy) => ChestCoordinateTransform.MapUnitsToWorld(atlas, xy[0], xy[1]);

    // A covered box needs a low, lateral approach. Prefer the surveyed exit,
    // otherwise search outward for a clear vertical column at the same level.
    private WorldPoint? Opening(ChestCheckpointSpec cp, WorldPoint box, ChestWaypointOverride? ov)
    {
        if (ov?.ExitClearMapXY is { Length: 2 } clear) return Convert(clear);
        double z = cp.ChestPosition.Z;
        if (!FlightPlanner.CoveredLaunch(atlas, mesh, box, z)) return null;
        // A hover path may cross a ledge. Reject rising terrain, not a drop below the flight.
        bool Clear(WorldPoint p)
        {
            if (!atlas.Contains(p) || FlightPlanner.CoveredLaunch(atlas, mesh, p, z)) return false;
            int n = Math.Max(1, (int)Math.Ceiling(atlas.DistanceMeters(box, p)));
            for (int j = 1; j <= n; j++)
            {
                var sample = Geometry.Lerp(box, p, (double)j / n);
                var layers = mesh.WalkHeights(atlas, sample);
                if (layers.Any(h => h > z + 1 && h < z + 4)) return false;
                if (!layers.Any(h => h <= z + 1) &&
                    (!mesh.TryGroundHeight(atlas, sample, out float g) || g > z + 1)) return false;
            }
            return true;
        }
        if (Clear(cp.ViewpointPosition)) return cp.ViewpointPosition;
        double heading = Geometry.Bearing(box, cp.ViewpointPosition);
        for (double r = 1.5; r <= 16; r += 1.5)
        for (int i = 0; i < 16; i++)
        {
            var p = Geometry.Offset(box, heading + (i % 2 == 0 ? -1 : 1) * ((i + 1) / 2) * 22.5, r * atlas.UnitsPerMeter);
            if (Clear(p)) return p;
        }
        return null;
    }

    private ChestLeg Flight(ChestCheckpointSpec cp, WorldPoint start, double origin, Waypoint? pad, WorldPoint? exit,
        string? previous = null)
    {
        var box = cp.ChestPosition.ToWorld2D();
        double floor = cp.ChestPosition.Z;
        var ov = Override(cp);
        var opening = Opening(cp, box, ov);
        var anchor = pad == null ? null : Pad(pad);
        var source = anchor?.Name ?? previous;
        // Package bends are relative to the destination in scene metres. A rescue
        // has its own origin and must never inherit bends from the failed link.
        var approachRule = Routine is { DirectDescent: true } routine ? routine.ApproachFrom(source, cp.ChestId) : null;
        var bends = new List<WorldPoint>();
        if (approachRule != null && ov?.BeforeTransitMapXY is not { Length: > 0 } &&
            ov?.UnderCanopy != true && ov?.LevelDepartureMapXY == null)
        {
            foreach (var (east, north) in approachRule.Via)
                bends.Add(new(box.X + east * atlas.UnitsPerMeter, box.Y - north * atlas.UnitsPerMeter));
            var path = bends.Prepend(exit ?? start).Append(box).ToArray();
            double length = path.Zip(path.Skip(1), atlas.DistanceMeters).Sum();
            if (bends.Any(p => !atlas.Contains(p)) || length > atlas.DistanceMeters(path[0], box) + 180 ||
                approachRule.EntryM > 0 && (ov?.CapCruiseToViewpoint != true ||
                    atlas.DistanceMeters(bends[^1], box) is < 4 or > 24 || !ClearLaunch(bends[^1], floor)))
                bends.Clear();
        }
        if (bends.Count == 0) approachRule = null;
        if (approachRule is { EntryM: > 0 })
        {
            opening = bends[^1];
            bends.RemoveAt(bends.Count - 1);
        }
        var side = Geometry.Bearing(box, opening ??
            (FlightPlanner.CoveredLaunch(atlas, mesh, box, floor) ? cp.ViewpointPosition : start));
        var end = Geometry.Offset(box, side, 1.45 * atlas.UnitsPerMeter);
        for (int i = 0; i < 16; i++)
        {
            var p = Geometry.Offset(box, side + (i % 2 == 0 ? -1 : 1) * ((i + 1) / 2) * 22.5, 1.45 * atlas.UnitsPerMeter);
            if (opening != null) break;
            if (atlas.Contains(p) && mesh.WalkHeights(atlas, p).Any(z => Math.Abs(floor - z) <= 1.5) &&
                !FlightPlanner.CoveredLaunch(atlas, mesh, p, floor)) { end = p; break; }
        }
        // Prefer a supported approach on the inbound side before committing to the descent.
        // Keep surveyed canopy entrances and mounted-only paths intact.
        if (opening == null && ov?.UnderCanopy != true && cp.AllowWalkDismount != false && !LandingSurface(cp, end))
        {
            foreach (double radius in new[] { 1.45, 1.75, 2.05 })
            {
                var candidate = ChestRequest.FindLanding(box, end, radius * atlas.UnitsPerMeter, p => LandingSurface(cp, p) &&
                        !FlightPlanner.CoveredLaunch(atlas, mesh, p, floor));
                if (candidate is not { } preferred) continue;
                end = preferred;
                break;
            }
        }
        var outer = opening ?? (FlightPlanner.CoveredLaunch(atlas, mesh, end, floor) ? cp.ViewpointPosition : end);
        var via = (ov?.BeforeTransitMapXY ?? []).Select(Convert).ToList();
        var low = new List<WorldPoint>();
        if (ov?.UnderCanopy == true && via.Count > 0)
        {
            int drop = ov.DescendAtLastTransit ? via.Count - 1 : 0;
            outer = via[drop];
            low.AddRange(via.Skip(drop + 1));
            low.Add(cp.ViewpointPosition);
            via.RemoveRange(drop, via.Count - drop);
        }
        via.AddRange(bends);
        via.Add(outer);
        var level = anchor != null && anchor.Name == ov?.PreferredTeleport ? ov.LevelDepartureMapXY : null;
        var departure = (level ?? anchor?.DepartureClearMapXY ?? []).Select(Convert).ToList();
        if (exit is { } edge && atlas.DistanceMeters(start, edge) > 1.0) departure.Add(edge);
        var from = departure.LastOrDefault(start);
        double min = Math.Max(origin + FlightSpeed.GroundRise, floor + 9);
        double peak = min;
        foreach (var to in via)
        {
            int count = Math.Max(1, (int)Math.Ceiling(atlas.DistanceMeters(from, to)));
            for (int i = 0; i <= count; i++)
            {
                var sample = Geometry.Lerp(from, to, (double)i / count);
                if (mesh.TryObstacleHeight(atlas, sample, out float top)) peak = Math.Max(peak, top + 8);
                if (mesh.TryGroundHeight(atlas, sample, out float ground)) peak = Math.Max(peak, ground + 9);
            }
            from = to;
        }
        var (height, bend) = via.Count == 1 ? FlightPlanner.LevelCruise(atlas, mesh, departure.LastOrDefault(start), outer, min, peak, false)
            : (peak, (WorldPoint?)null);
        if (bend is { } pass) via.Insert(0, pass);
        if (level != null || ov?.CapCruiseToViewpoint == true)
            height = Math.Max(origin + FlightSpeed.GroundRise, floor + cp.ViewpointAltitudeAboveChestMeters + (level != null ? 0 : 9));
        if (approachRule != null) height += approachRule.ExtraM;
        from = departure.LastOrDefault(start);
        foreach (var to in via)
        {
            foreach (var zone in plan.Config.BossAvoidZones ?? [])
                if (Geometry.Distance(ChestCoordinateTransform.MapUnitsToWorld(atlas, zone.MapUnitX, zone.MapUnitY),
                    from, to) <= (zone.RadiusMeters ?? 45) * atlas.UnitsPerMeter)
                    height = Math.Max(height, zone.ElevationMeters + (zone.ClearanceAboveMeters ?? 50));
            from = to;
        }
        double launchZ = origin + FlightSpeed.GroundRise;
        double leaveZ = launchZ + (level != null ? 1 : anchor?.DepartureLiftMeters ?? 0);
        var points = new List<Waypoint> { Hold(start, launchZ, departure.Count == 0 ? height : leaveZ, true, pad) };
        for (int i = 0; i < departure.Count; i++)
            points.Add(Hold(departure[i], leaveZ, i + 1 == departure.Count ? height : leaveZ, false, null));
        foreach (var p in via.SkipLast(1))
            points.Add(approachRule != null ? Hold(p, height, height, false, null) :
                new(p.X, p.Y, WaypointKind.Pass, Radius: 2, Travel: Travel.Air));
        points.Add(Hold(outer, height, height, false, null));
        ChestLeg Finish(double z) => Leg(cp, points, origin, z) with { ApproachFrom = approachRule == null ? null : source };
        // Keep the surveyed horizontal entrance above obstacles. The last
        // stationary descent always follows a separate, braked XY stop.
        bool direct = Routine?.DirectDescent == true;
        if (direct && low.Count == 0 && atlas.DistanceMeters(outer, end) <= 1.5)
        {
            points.Add(Hold(outer, height, floor, false, null));
            return Finish(floor);
        }
        double approach = low.Count == 0 ? floor + Math.Max(2, approachRule?.EntryM ?? 0) :
            floor + cp.ViewpointAltitudeAboveChestMeters + (ov?.TransitLiftMeters ?? 0);
        points.Add(Hold(outer, height, approach, false, null));
        foreach (var p in low)
            points.Add(Hold(p, approach, approach, false, null));
        if (low.Count > 0 && approach != floor + 2 && (!direct || atlas.DistanceMeters(points[^1].Position, end) > 1.5))
        {
            points.Add(Hold(low[^1], approach, floor + 2, false, null));
            approach = floor + 2;
        }
        if (atlas.DistanceMeters(points[^1].Position, end) > 1.5)
            points.Add(new(end.X, end.Y, WaypointKind.Stop, Radius: 1.6, Travel: Travel.Air));
        if (direct)
        {
            points.Add(Hold(points[^1].Position, approach, floor, false, null));
            return Finish(floor);
        }
        return Finish(floor + 2);
    }

    private ChestLeg Passage(PlannedChestSegment s, ChestCheckpointSpec cp, ChestStop? previous)
    {
        var reset = s.TouchdownResetsByWaypointIndex!.First();
        var start = s.Route.Points[0];
        double origin = previous?.Spec.ChestPosition.Z ?? Origin(start);
        double z = previous == null ? Math.Max(origin + FlightSpeed.GroundRise, reset.Value.PostResetAltitudeMeters + 10)
            : previous.Leg.End;
        var points = new List<Waypoint> { Hold(previous?.At ?? start.Position, origin + FlightSpeed.GroundRise, z,
            true, previous == null ? start : null) };
        for (int i = (previous?.Spec.WaypointIndex ?? 0) + 1; i <= cp.WaypointIndex; i++)
        {
            var w = s.Route.Points[i];
            if (s.CheckpointsByWaypointIndex.TryGetValue(i, out var target))
            {
                double next = target.ChestPosition.Z + target.ViewpointAltitudeAboveChestMeters;
                points.Add(Hold(w.Position, z, next, false, null));
                z = next;
            }
            else if (i == reset.Key)
            {
                points.Add(Hold(w.Position, z, reset.Value.PostResetAltitudeMeters, false, null));
                z = reset.Value.PostResetAltitudeMeters;
            }
            else points.Add(new(w.X, w.Y, WaypointKind.Pass, Radius: 2, Travel: Travel.Air));
        }
        return Leg(cp, points, origin, z);
    }
}
