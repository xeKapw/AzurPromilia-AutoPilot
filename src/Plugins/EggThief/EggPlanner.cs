using System.Text.Json;
using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.EggThief;

public sealed record EggLeg(Route Route, double OriginZ, double Seconds, bool Narrow, bool SideEntry,
    WorldPoint? WalkFrom = null, bool LevelFinish = false);
public sealed record EggStop(Nest Nest, EggLeg Direct, EggLeg? Connection, EggLeg? Alternate = null)
{
    public EggLeg Preferred => Connection ?? Direct;
}

public static class EggPlanner
{
    private sealed record Approach(double[][] Via, double? Roof, Dictionary<string, double> Legs, bool Level = false,
        double[]? LandingOffsetPx = null, bool WalkIn = false, double? HoverMeters = null, bool LevelFinish = false);
    private static readonly Dictionary<string, Approach> Baked = Read();

    private static Dictionary<string, Approach> Read()
    {
        using var stream = typeof(EggPlanner).Assembly.GetManifestResourceStream("approaches.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, Approach>>(stream, JsonSerializerOptions.Web)!;
    }

    // Optimize elapsed time, retaining a fully independent teleport route for every stop.
    public static EggStop[] Plan(GameAssets assets, Nest[] requested, WorldPoint? origin = null) =>
        Prepare(assets, requested)(origin);

    // Per-run ranker. A first-frame position only changes the virtual start row.
    public static Func<WorldPoint?, EggStop[]> Prepare(GameAssets assets, Nest[] requested)
    {
        if (requested.Length == 0) return _ => [];
        var atlas = assets.Atlas;
        if (assets.NavMesh == null) throw new DataError("atlas.required");
        var starts = assets.Teleports.Concat(assets.BossStarts)
            .Where(t => t is { Teleportable: true, Landing: not null, LandingAltitude: not null }).ToArray();
        WorldPoint Project(WorldPoint p) => new(p.X * atlas.MetersPerPixel, p.Y * atlas.MetersPerPixel);
        var choices = new List<(Nest Nest, EggLeg[] Legs)>();
        foreach (var nest in requested.DistinctBy(n => n.Id))
        {
            var data = Baked.GetValueOrDefault(nest.Id);
            var options = starts.Where(t => data?.Legs.ContainsKey(t.Id) == true).ToArray();
            if (options.Length == 0)
                options = [.. starts.OrderBy(t => atlas.DistanceMeters(Project(t.Landing!.Value), nest.At)).Take(4)];
            // A high platform directly above the landing can prevent the initial vertical lift.
            var open = options.Where(t => !FlightPlanner.CoveredLaunch(atlas, assets.NavMesh,
                Project(t.Landing!.Value), t.LandingAltitude!.Value)).ToArray();
            if (open.Length > 0) options = open;
            EggLeg From(KiboSite t) => Leg(assets, nest, Project(t.Landing!.Value), t.LandingAltitude!.Value,
                t.Id, Project(new(t.X, t.Y)), t.Kind == "boss" ? t.Label : null);
            var legs = options.Select(From).OrderBy(l => l.Seconds).ToArray();
            if (legs.Length == 0) throw new DataError("egg.noStart");
            choices.Add((nest, legs));
        }

        // Build each surveyed flight only once, independent of the player's location.
        int count = choices.Count;
        var links = new EggStop[count + 1, count];
        var costs = new double[count + 1, count];
        void Connect(int i, WorldPoint? from)
        {
            Nest? previous = i < count ? choices[i].Nest : null;
            for (int j = 0; j < count; j++)
            {
                if (i == j) continue;
                var (nest, legs) = choices[j];
                double Cost(EggLeg leg) => leg.Seconds + EggOrder.TransferCost(atlas, from, leg.Route.Points[0].Teleport, nest.At);
                // When transfers are nearly tied, prefer the shorter descent to the nest.
                var quickest = legs.Min(Cost);
                var direct = legs.Where(l => Cost(l) <= quickest + 1.5)
                    .MinBy(l => l.Route.Points[0].HoldTarget!.Z)!;
                var alternate = legs.FirstOrDefault(l => l != direct && l.Route.Points[0].BossName == null);
                EggLeg? connection = null;
                if (previous != null && choices[i].Legs[0] is { SideEntry: false, Narrow: false } &&
                    !direct.SideEntry && Baked.GetValueOrDefault(nest.Id)?.Legs.ContainsKey(previous.Id) == true)
                {
                    var leg = Leg(assets, nest, previous.At, previous.Z, previous.Id, null, null);
                    if (leg.Seconds < direct.Seconds) connection = leg;
                }
                links[i, j] = new(nest, direct, connection, alternate);
                costs[i, j] = Cost(links[i, j].Preferred);
            }
        }
        for (int i = 0; i < count; i++) Connect(i, choices[i].Nest.At);
        var baseline = choices.Select(c => c.Legs[0].Seconds).ToArray();
        return origin =>
        {
            Connect(count, origin);
            return EggOrder.Order(costs, baseline, origin != null).Select(edge => links[edge.From, edge.To]).ToArray();
        };
    }

    private static EggLeg Leg(GameAssets assets, Nest nest, WorldPoint start, double originZ, string startId,
        WorldPoint? pin, string? boss)
    {
        var atlas = assets.Atlas;
        var mesh = assets.NavMesh!;
        var data = Baked.GetValueOrDefault(nest.Id);
        var via = data?.Via ?? [];
        bool side = via.Length != 0;
        WorldPoint At(double[] p) => new(p[0] * atlas.MetersPerPixel, p[1] * atlas.MetersPerPixel);
        var release = FineApproach.ReleasePoint(atlas, nest.At, data?.LandingOffsetPx);
        var exterior = side ? At(via[0]) : release;
        bool narrow = mesh.TryGroundHeight(atlas, nest.At, out float floor) && Math.Abs(floor - nest.Z) > 1.8;
        // A roost on a branch or a small rooftop may have no walkable support on one or more sides.
        int support = 0;
        for (int i = 0; i < 8; i++)
        {
            double angle = i * Math.PI / 4, r = 1.55 * atlas.UnitsPerMeter;
            var near = new WorldPoint(nest.At.X + r * Math.Cos(angle), nest.At.Y + r * Math.Sin(angle));
            if (mesh.WalkHeights(atlas, near).Any(z => Math.Abs(z - nest.Z) < 1.75)) support++;
        }
        narrow |= support < 7;
        double height = Math.Max(originZ + FlightSpeed.GroundRise, nest.Z + 9);
        height = Math.Max(height, data?.Legs.GetValueOrDefault(startId) ?? height);
        if (side) height = Math.Max(height, via[0][2]);
        // Only the outdoor leg may cross over a roof. Keep the surveyed low passage intact.
        if (data?.Level == true) height = via[0][2];
        else
        {
            int count = Math.Max(1, (int)Math.Ceiling(atlas.DistanceMeters(start, exterior)));
            for (int i = 0; i <= count; i++)
            {
                var sample = Geometry.Lerp(start, exterior, (double)i / count);
                if (mesh.TryObstacleHeight(atlas, sample, out float top)) height = Math.Max(height, top + 6);
                if (mesh.TryGroundHeight(atlas, sample, out float ground)) height = Math.Max(height, ground + 7);
            }
        }
        WorldPoint? bend = null;
        // Preserve all surveyed roof approaches, including the height change at the outer lip.
        if (!side)
            (height, bend) = FlightPlanner.LevelCruise(atlas, mesh, start, release,
                Math.Max(originZ, nest.Z) + 12, height, data?.Legs.ContainsKey(startId) == true);
        var points = new List<Waypoint>();
        double z = originZ + FlightSpeed.GroundRise, seconds = pin == null ? 4 : 17;
        void Add(WorldPoint p, double target, bool launch = false)
        {
            if (!launch) seconds += atlas.DistanceMeters(points[^1].Position, p) / 12;
            seconds += Math.Abs(FlightSpeed.ReferenceSeconds(target - z)) + .6;
            points.Add(new(p.X, p.Y, launch ? WaypointKind.Takeoff : WaypointKind.Stop,
                Radius: launch ? 8 : side ? 1.8 : 2.7, Travel: launch ? Travel.Ground : Travel.Air,
                Teleport: launch ? pin : null, BossName: launch ? boss : null,
                AltitudeSeconds: FlightSpeed.ReferenceSeconds(target - z))
                { HoldTarget = new(.2, Z: target) });
            z = target;
        }
        Add(start, height, true);
        if (bend is { } pass)
        {
            seconds += atlas.DistanceMeters(start, pass) / 12 + .6;
            points.Add(new(pass.X, pass.Y, WaypointKind.Pass, Radius: 2, Travel: Travel.Air));
        }
        // Fix XY outside the roof before descending. The two-waypoint ravine is already
        // entered at its surveyed level and has no exterior drop.
        if (side && data?.Level != true) Add(exterior, height);
        foreach (var p in via) Add(At(p), p[2]);
        bool levelFinish = side && data?.LevelFinish == true;
        if (levelFinish)
        {
            // Complete the entire drop at the outer lip. Even a zero-second XYZ target
            // can trigger a residual correction under the cap, so omit it on the last leg.
            seconds += atlas.DistanceMeters(points[^1].Position, release) / 12 + .6;
            points.Add(new(release.X, release.Y, WaypointKind.Stop, Radius: 1.8, Travel: Travel.Air));
        }
        else
        {
            double hover = nest.Z + (data?.HoverMeters ?? (narrow ? 4 : 5));
            if (data?.Roof is double roof) hover = Math.Min(hover, roof - 3);
            // The duplicate XY requests a precise stationary fix before the vertical hold.
            Add(release, z);
            Add(release, hover);
        }
        var route = new Route(nest.Id, nest.Name, atlas.Id, atlas.Version, 1, [.. points],
            Flight: true, SpatialVersion: 1) { FlightReference = FlightSpeed.ReferencePanel };
        return new(route.Checked(atlas), originZ, seconds, narrow, side,
            data?.WalkIn == true ? FineApproach.LandingPoint(atlas, nest.At, data.LandingOffsetPx) : null,
            levelFinish);
    }
}
