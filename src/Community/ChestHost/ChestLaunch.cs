using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Community.ChestHost;

public sealed partial class ChestTour
{
    public WorldPoint? RecoveryPad(ChestStop stop, ChestLeg leg, WorldPoint from, double radius, bool stalled)
    {
        double z = stop.Spec.ChestPosition.Z;
        if (stop.Cave || stop.Walk != null || stop.Spec.AllowWalkDismount == false ||
            !atlas.Contains(from)) return null;
        bool covered = !ClearLaunch(from, z);
        if (covered && (Ground(stop, from) == null || !mesh.IsWalkable(atlas, from))) return null;
        double distance = atlas.DistanceMeters(from, stop.At);
        if (distance is >= .85 and <= 2.4 or > 6) return null;
        double side = Geometry.Bearing(stop.At, from);
        // Prefer another line after repeated contact. A simple slope displacement
        // needs only a return along the near side. Never turn through the lid.
        foreach (double r in new[] { Math.Clamp(radius, 1.35, 1.8), 1.7, 1.95 })
        foreach (int offset in stalled ? new[] { 30, -30, 45, -45, 60, -60, 15, -15, 0 } :
            new[] { 0, 15, -15, 30, -30, 45, -45, 60, -60 })
        {
            var p = Geometry.Offset(stop.At, side + offset, r * atlas.UnitsPerMeter);
            if (atlas.DistanceMeters(from, p) < .45 || !LandingSurface(stop, p) ||
                Geometry.Distance(stop.At, from, p) + 1e-6 < Math.Min(distance, .85) * atlas.UnitsPerMeter) continue;
            int count = (int)Math.Ceiling(atlas.DistanceMeters(from, p) / .4);
            if (covered)
            {
                if (atlas.DistanceMeters(from, p) <= 2 && mesh.SegmentWalkable(atlas, from, p, 1f) &&
                    PlanDescent(stop, leg, p, z + 2).Extra > 0 &&
                    Enumerable.Range(1, count).All(i => Ground(stop, Geometry.Lerp(from, p, (double)i / count))
                        is double h && Math.Abs(z - h) <= 1)) return p;
                continue;
            }
            if (Enumerable.Range(1, count).All(i => ClearLaunch(Geometry.Lerp(from, p, (double)i / count), z)))
                return p;
        }
        return null;
    }

    // Centre clearance alone misses a mount pressed against the side of a wall.
    // Score inner and outer rings separately so a cliff edge is never preferred
    // just because it has clear air overhead.
    public int LaunchRoom(ChestStop stop, WorldPoint at)
    {
        if (Ground(stop, at) is not double z || !mesh.IsWalkable(atlas, at) || !ClearLaunch(at, z)) return -1;
        int room = 0;
        for (int i = 0; i < 12; i++)
        {
            bool Open(double r)
            {
                var edge = Geometry.Offset(at, i * 30, r * atlas.UnitsPerMeter);
                return Ground(stop, edge) is double h && Math.Abs(h - z) <= 1 &&
                    mesh.IsWalkable(atlas, edge) && ClearLaunch(edge, h);
            }
            if (Open(.75)) room += Open(1.5) ? 3 : 2;
        }
        return room;
    }

    public bool CanStepOut(ChestStop stop, WorldPoint from, WorldPoint to)
    {
        if (Ground(stop, from) is not double floor || !mesh.IsWalkable(atlas, from) ||
            Geometry.Distance(stop.At, from, to) < .8 * atlas.UnitsPerMeter ||
            !mesh.SegmentWalkable(atlas, from, to, 1f)) return false;
        double gap = atlas.DistanceMeters(from, to);
        if (gap > 4) return false;
        int steps = Math.Max(1, (int)Math.Ceiling(gap / .4));
        for (int i = 1; i <= steps; i++)
        {
            var p = Geometry.Lerp(from, to, (double)i / steps);
            if (Ground(stop, p) is not double h || Math.Abs(floor - h) > 1 ||
                !mesh.IsWalkable(atlas, p)) return false;
        }
        return true;
    }

    public WorldPoint? NearbyLaunch(ChestStop stop, WorldPoint from, bool retry, WorldPoint? avoid = null)
    {
        if (stop.Cave || stop.Walk != null || !atlas.Contains(from) ||
            !mesh.IsWalkable(atlas, from) || Ground(stop, from) == null) return null;
        int initial = LaunchRoom(stop, from);
        if (!retry && (initial >= 30 || stop.Exit == null && initial >= 18)) return null;
        double bearing = Geometry.Bearing(from, stop.Exit ?? stop.Spec.ViewpointPosition);
        double best = double.NegativeInfinity;
        WorldPoint? next = null;
        for (int i = 0; i < 24; i++)
        for (double r = 1.25; r <= 3.75; r += .5)
        {
            double angle = bearing + 15 * i;
            var p = Geometry.Offset(from, angle, r * atlas.UnitsPerMeter);
            if (atlas.DistanceMeters(stop.At, p) is < 1.2 or > 7 ||
                avoid is { } last && Math.Abs(Geometry.Turn(Geometry.Bearing(from, last), angle)) < 55 ||
                !CanStepOut(stop, from, p)) continue;
            int room = LaunchRoom(stop, p);
            if (room < 12 || !retry && room < initial + 4 || retry && room < initial - 6) continue;
            double score = room - r * 1.6 - Math.Abs(Geometry.Turn(bearing, angle)) / 90;
            if (score <= best) continue;
            best = score;
            next = p;
        }
        return next;
    }

    public WorldPoint? DepartureExit(ChestStop stop, WorldPoint at, double z, bool airborne, bool moved)
    {
        if (stop.Exit == null || airborne && !moved) return stop.Exit;
        if ((stop.ReverseEntry || moved && Override(stop.Spec)?.ExitClearMapXY == null) &&
            ClearLaunch(at, z)) return null;
        return stop.Exit;
    }
}
