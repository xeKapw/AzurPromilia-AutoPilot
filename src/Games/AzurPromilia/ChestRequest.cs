using System.Text.Json;
using Apap.Core;

namespace Apap.Games.AzurPromilia;

// Only read from a checked CommunityProgram, never from the renderer's confirmation.
public sealed record ChestRequest(string MapId, int Limit, int DistanceCm, int FanDeg)
{
    public static ChestRequest Read(JsonElement node) => new(node.GetProperty("mapId").GetString()!,
        node.GetProperty("limit").GetInt32(), node.GetProperty("distanceCm").GetInt32(),
        node.GetProperty("fanDeg").GetInt32());

    // A small dead band avoids repeatedly changing direction on noisy minimap fixes.
    public int ApproachMs(double distance, bool flying, double speed)
    {
        double error = distance - DistanceCm / 100.0;
        if (!double.IsFinite(error) || !double.IsFinite(speed) || speed <= 0 || Math.Abs(error) <= .36) return 0;
        int ms = (int)Math.Round(1000 * Math.Min(20, Math.Abs(error)) / speed);
        return Math.Sign(error) * Math.Clamp(ms, 50, flying ? 650 : 210);
    }

    // Stop moving once the box is within reach. A closer centre can put us on its lid.
    public int FinePulse(double distance, bool flying, double speed, int stalls, double reach = 2.15, int percent = 72)
    {
        if (distance >= .95 && distance <= reach) return 0;
        int ms = ApproachMs(distance, flying, speed);
        if (ms == 0) return 0;
        int cap = flying ? (distance > 4 ? 240 : 135) : 175;
        return Math.Sign(ms) * Math.Clamp((int)Math.Round(Math.Abs(ms) * (stalls > 0 ? Math.Min(percent, 52) : percent) / 100d), 45, cap);
    }

    public static bool AcceptFix(double score, double jump, double distance) =>
        double.IsFinite(score + jump + distance) && score >= .4 && jump <= 15 &&
        (jump <= 3 && distance <= 6 || score >= .46);

    // Leave room for braking error before descending. A smaller inner radius
    // after the drop avoids chasing minor contact drift back and forth.
    public static bool ClearOfLid(double distance, bool beforeDrop) =>
        double.IsFinite(distance) && distance >= (beforeDrop ? 1.1 : .95);

    // A corrected three-fix window that already clears the lid need not
    // chase the extra braking margin. Over the lid, stop short and refine again.
    public static double? DropTarget(double distance, double nearest, int corrections, double? z, double goal)
    {
        if (!double.IsFinite(distance + nearest + goal) || distance is < 0 or > 2.4) return null;
        if (ClearOfLid(nearest, false) && ClearOfLid(distance, corrections == 0)) return goal;
        return corrections >= 2 && z > goal + 6 ? goal + 4.5 : null;
    }

    // The first short hold can turn the mount without producing much travel.
    // Use measured outward progress to lengthen a subsequent tap, never an inward one.
    public static int OffsetPulse(double distance, double goal, double speed, bool high,
        double? previous, int previousMs)
    {
        int ms = (int)Math.Round(1000 * Math.Abs(distance - goal) / speed);
        if (previous < goal && distance < goal && distance - previous < .15)
            ms = Math.Max(ms, previousMs + 45);
        return Math.Clamp(ms, 55, high ? 210 : 120);
    }

    public static int OffsetAxis(WorldPoint chest, WorldPoint pad, WorldPoint here, double distance,
        double camera, double goal, int side = 0)
    {
        double radial = Geometry.Bearing(chest, distance < .25 ? pad : here);
        return ApproachWindow.Eighth(camera, radial + (distance > goal ? 180 : 0)) + Math.Sign(side);
    }

    public static (double Z, string Source, bool Verify) DepartureHeight(double estimate, double chest,
        double? floor, bool collected, bool probed, bool liftGap)
    {
        if (collected) return (chest, "chest", false);
        if (probed && floor.HasValue && !liftGap) return (floor.Value, "floor", false);
        return (estimate, "estimate", liftGap || probed && !floor.HasValue);
    }

    public static double? FacingError(double bearing, double? previous, double? heading) =>
        previous is double a && heading is double b && double.IsFinite(bearing + a + b) &&
        Math.Abs(Geometry.Turn(a, b)) <= 12 ? Math.Abs(Geometry.Turn(b, bearing)) : null;

    // Only forward flight supplies an independent check of the key axes. A
    // stationary arrow alone is never a camera measurement.
    public static bool InboundAgrees(double view, double course, double arrow) =>
        Math.Abs(Geometry.Turn(view, course)) < 21 && Math.Abs(Geometry.Turn(arrow, course)) < 22 &&
        Math.Abs(Geometry.Turn(view, arrow)) < 22;

    // Crossing the rear axis flips the sign of the shortest turn. If the arrow
    // is already rotating onto that side, don't undo the tap with its inverse.
    public static bool CrossedRear(double before, double after, double oldBearing, double bearing)
    {
        double prior = Geometry.Turn(before, oldBearing);
        double next = Geometry.Turn(after, bearing);
        double delta = Geometry.Turn(before, after);
        return Math.Abs(prior) >= 135 && Math.Abs(next) >= 135 && prior * next < 0 &&
            Math.Abs(delta) is >= 8 and <= 50 && delta * next > 0;
    }

    // On a slope the supported approach can sit above the chest's anchor.
    public static bool WithinTurnHeight(double z, double chest, double? sameLayerFloor) =>
        z >= chest - 2 && z <= Math.Max(chest, sameLayerFloor ?? chest) + 2;

    // A close third-person view has parallax. Only let a matching box break a tie
    // between adjacent keyboard sectors. All clearance checks use the map position.
    public static double? BoxOffset(double camera, double bearing, double x, double fov)
    {
        if (!double.IsFinite(camera + bearing + x + fov) || x is < 0 or > 1) return null;
        double offset = Geometry.Turn(bearing, camera + (x - .5) * fov);
        return Math.Abs(offset) <= 35 ? offset : null;
    }

    // Lead the observed arrow by at most a quarter turn. As it turns the next
    // key rolls into the neighbouring sector, stopping at the chest direction.
    public static int TurnAxis(double camera, double bearing, double? boxOffset, double? arrow = null,
        (int Direction, double View)? rearTap = null)
    {
        if (arrow is double heading)
        {
            double delta = Geometry.Turn(heading, bearing);
            if (Math.Abs(delta) > 90)
            {
                int axis = ApproachWindow.Eighth(camera, heading + Math.CopySign(90, delta));
                if (rearTap is { } last && Math.Abs(delta) >= 135 &&
                    Math.Abs(Geometry.Turn(last.View, camera)) <= 12 && Math.Abs(axis - last.Direction) is >= 3 and <= 5)
                    return last.Direction;
                return axis;
            }
        }
        return ApproachWindow.Eighth(camera, bearing + Math.Clamp(boxOffset ?? 0, -2, 2));
    }

    // A held direction turns the mount towards that camera axis. Change to
    // the next cardinal 15 degrees early, keeping the chosen sense across north.
    public static int RollingAxis(double camera, double arrow, int sign, int? previous = null)
    {
        double phase = sign * Geometry.Turn(camera, arrow);
        int axis = (int)(Math.Floor((phase + 15) / 90) + 1) * 2 * sign;
        // Do not undo a switch when two arrow readings straddle the threshold.
        return previous is int prior && (axis - prior - sign * 2) % 8 != 0 ? prior : axis;
    }

    // A chest prompt disappeared inside a measured turn. The signed time
    // retraces only the observed overshoot, including turns across north.
    public static int PromptReturn(double before, double seen, double after, double bearing, int ms)
    {
        if (!double.IsFinite(before + seen + after + bearing) || ms is < 25 or > 120 ||
            Math.Abs(Geometry.Turn(seen, bearing)) > 25) return 0;
        double sweep = Geometry.Turn(before, after);
        double past = Geometry.Turn(seen, after);
        if (Math.Abs(sweep) is < 8 or > 50 || Math.Abs(past) < 7 ||
            past * sweep <= 0 || Math.Abs(past) > Math.Abs(sweep)) return 0;
        return -Math.Sign(past) * Math.Clamp((int)Math.Round(ms * past / sweep), 25, Math.Min(55, ms));
    }

    // Short taps while turning mostly slew the mount. Budget a wider margin than
    // the last measured speed, then shorten the tap as the arrow comes around.
    public static (int Ms, double Travel) AxisPulse(double distance, double speed, double? error,
        double? measured, int maxMs, int remaining, bool canBack, bool retry, int returnMs = 0,
        double axisError = 0)
    {
        if (!double.IsFinite(distance + speed + axisError) || distance is < .85 or > 2.4 || speed is < 2 or > 26 ||
            remaining < 25 || maxMs is < 60 or > 120 || error > 180 || error == null && retry ||
            (returnMs == 0 ? error <= 25 : error is not (>= 0 and <= 25) || returnMs is < 25 or > 55) ||
            !double.IsFinite((error ?? 0) + (measured ?? 0)) || measured < 0) return default;
        int cap = Math.Min(remaining, maxMs);
        double rate = speed;
        if (error != null && (error >= 65 || measured != null))
        {
            double estimate = Math.Max(2.5, 2 * (measured ?? 0) + .5);
            rate = Math.Min(speed, error < 65 ? estimate * 1.6 : estimate);
        }
        int limit = error switch { null => 45, <= 40 => 60, <= 65 => 85, _ => measured == null ? 80 : 120 };
        if (returnMs > 0) limit = returnMs;
        // Only the inward component spends the gap to the lid. SupportedTurn
        // still checks both swept segments and the outer interaction radius.
        double room = distance - .87;
        if (error is >= 65 && room > 0)
        {
            double angle = Math.Min(error.Value, Math.Abs(axisError));
            room /= Math.Max(.1, Math.Cos(angle * Math.PI / 180));
        }
        int ms = Math.Min(Math.Min(cap, limit), (int)(1000 * Math.Min(.55, room) / rate));
        if (ms >= 25) return (ms, ms * rate / 1000);
        if (!canBack || returnMs > 0 || error == null || distance >= 1.35) return default;
        int back = Math.Min(Math.Min(cap, remaining - 60), (int)(550 / speed));
        return back >= 25 ? (-back, back * speed / 1000) : default;
    }

    public static bool TurnProgress(double? previous, double? current) =>
        current is <= 25 || previous is double before && current is double after && before - after >= 5;

    // After a blocked turn, steer a quarter turn to the other side first.
    public static int AlternateAxis(double camera, double arrow, double bearing) =>
        ApproachWindow.Eighth(camera, arrow - Math.CopySign(90, Geometry.Turn(arrow, bearing)));

    // The mount can initially drift along the old heading as it slews. Validate
    // both directions, allowing one shorter tap if the whole path is too tight.
    public static int SupportedTurn((int Ms, double Travel) tap, WorldPoint from, WorldPoint target,
        double units, double axis, double? priorHeading, Func<WorldPoint, bool> supported)
    {
        if (tap.Ms == 0 || !(tap.Travel > 0 && tap.Travel <= .551)) return 0;
        bool Clear(double direction, double meters)
        {
            var to = Geometry.Offset(from, direction, meters * units);
            return to.DistanceTo(target) <= 2.4 * units &&
                Geometry.Distance(target, from, to) >= .85 * units && supported(to) &&
                (meters <= .35 || supported(Geometry.Lerp(from, to, .5)));
        }
        bool Safe(double meters) => Clear(axis + (tap.Ms < 0 ? 180 : 0), meters) &&
            (tap.Ms < 0 || priorHeading is not double arrow || Clear(arrow, meters));
        if (Safe(tap.Travel)) return tap.Ms;
        return Math.Abs(tap.Ms) >= 50 && Safe(tap.Travel / 2) ? tap.Ms / 2 : 0;
    }

    // Negative means make room, then measure again. Never infer clearance from a key duration.
    public static int TurnPulse(double distance, double speed, double? error, int retryMs,
        bool retry, bool allowBack)
    {
        if (!double.IsFinite(distance + speed) || distance is < .85 or > 2.4 ||
            speed is < 2 or > 20 || error is <= 20) return 0;
        int budget = (int)(1000 * Math.Min(.60, distance - .95) / speed);
        if (retryMs == 0)
        {
            if (budget >= 30) return Math.Min(budget, 40);
            return allowBack && distance <= 1.45 && error is >= 60
                ? -Math.Clamp((int)Math.Round(1000 * (1.55 - distance) / speed), 35, 85) : 0;
        }
        if (retryMs is < 60 or > 120 || error == null && retry) return 0;
        if (allowBack && error != null && budget < (retry ? 60 : 30))
        {
            int back = (int)(1000 * Math.Min(.55, 1.60 - distance) / speed);
            if (back >= 35) return -Math.Min(90, back);
        }
        return budget >= 30 ? Math.Min(budget, retry ? retryMs : 55) : 0;
    }

    // Only the approach to the planned hover height updates the estimate. Contact can
    // stop the extra descent early or push the mount sideways on a slope.
    public static (double Planned, double Extra) MountedDescent(double distance, double heightAboveHover,
        int depthCm, int terrainLimitCm)
    {
        if (!double.IsFinite(distance + heightAboveHover) || distance is < .85 or > 2.4 ||
            heightAboveHover is < -2 or > 8 || depthCm <= 0 || terrainLimitCm <= 0) return default;
        double planned = Math.Max(0, heightAboveHover);
        return (planned, Math.Min(8 - planned, Math.Min(depthCm, terrainLimitCm) / 100d));
    }

    // A level stop and the vertical hold that follows it can share the same XY.
    public static int InboundIndex(Waypoint[] points)
    {
        int i = points.Length - 1;
        while (i > 0 && points[i - 1].Position == points[i].Position) i--;
        return i;
    }

    public static bool InboundBrake(WorldPoint start, WorldPoint planned, WorldPoint here,
        double radius, double units, int leadCm)
    {
        double length = start.DistanceTo(planned);
        double lead = Math.Min(length * .10, leadCm * units / 100);
        double remaining = here.DistanceTo(planned);
        return length > 2 * (radius + lead) && remaining > radius && remaining <= radius + lead &&
            Geometry.Distance(here, start, planned) <= .8 * units;
    }

    public static bool OffPad(WorldPoint chest, WorldPoint planned, WorldPoint here, double units)
    {
        double gap = here.DistanceTo(planned) / units;
        if (planned.DistanceTo(chest) / units is < .95 or > 2.4 || here.DistanceTo(chest) / units > 3.2) return false;
        double side = Geometry.Turn(Geometry.Bearing(chest, planned), Geometry.Bearing(chest, here));
        return gap > 2 || gap > 1.35 && Math.Abs(side) > 90;
    }

    // Correct the next short move only. Motion lag must never train the camera calibration.
    public struct LandingDrift
    {
        private double? _prior;
        public double Trim { get; private set; }

        public void Observe(double moved, double camera, double heading)
        {
            double error = Geometry.Turn(heading, camera);
            if (moved is < .12 or > 1.6 || Math.Abs(error) > 105)
            {
                this = default;
                return;
            }
            Trim = _prior is double previous && Math.Abs(previous - error) <= 30 && previous * error > 0
                ? Math.Clamp((previous + error) * .4, -45, 45) : 0;
            _prior = error;
        }
    }

    // Search from the measured fix, then fall back to the box rings for a distant or opposite ledge.
    // Keep the target just inside a supported patch so small errors do not immediately hit its edge.
    public WorldPoint? NearbyLanding(WorldPoint chest, WorldPoint from, double units, Func<WorldPoint, bool> safe,
        bool localOnly = false)
    {
        double bearing = Geometry.Bearing(from, chest);
        bool Reachable(WorldPoint p) => p.DistanceTo(chest) / units is >= .95 and <= 2.4 && safe(p);
        for (int ring = 1; ring <= 8; ring++)
        {
            WorldPoint? best = null;
            double error = double.PositiveInfinity;
            for (int i = 0; i < 24; i++)
            {
                double angle = bearing + i * 15;
                var at = Geometry.Offset(from, angle, ring * .15 * units);
                if (!Reachable(at)) continue;
                var inside = Geometry.Offset(at, angle, .1 * units);
                if (Reachable(inside)) at = inside;
                double delta = Math.Abs(at.DistanceTo(chest) / units - DistanceCm / 100d);
                if (delta >= error) continue;
                best = at;
                error = delta;
            }
            if (best != null) return best;
        }
        if (localOnly) return null;
        var fallback = LandingStep(chest, from, units, safe)
            ?? FindLanding(chest, from, 1.75 * units, safe)
            ?? FindLanding(chest, from, 2.10 * units, safe);
        if (fallback != null) return fallback;

        // A thin shelf can lie entirely between the nominal rings. This bounded
        // search runs once per failed approach, never on every recognition frame.
        WorldPoint? nearest = null;
        double distance = double.PositiveInfinity;
        for (int angle = 0; angle < 360; angle += 5)
        for (int radius = 105; radius <= 240; radius += 15)
        {
            var point = Geometry.Offset(chest, angle, radius * units / 100);
            double moved = point.DistanceTo(from);
            if (moved >= distance || !safe(point)) continue;
            nearest = point;
            distance = moved;
        }
        return nearest;
    }

    // Extra moves are earned only by measurable progress toward the same landing site.
    public static bool CanReposition(int used, int budget, int extra, double previous, double remaining) =>
        used < budget || used < budget + extra && double.IsFinite(previous) && previous - remaining >= .04 &&
        remaining <= 1.2;

    // On a slow, converging approach allow for the mount's start-up lag. Never
    // extrapolate a stalled or receding move, or carry speed to another pad.
    public static int LandingPulse(double meters, double speed, double gain, int priorMs)
    {
        double normal = 1000 * meters / speed;
        int pulse = Math.Clamp((int)Math.Round(normal), 70, 140);
        if (priorMs <= 0 || !double.IsFinite(gain) || gain < .04 || meters > 1.2) return pulse;
        double adjusted = Math.Min(2 * normal, .5 * meters * priorMs / gain);
        return Math.Clamp((int)Math.Round(adjusted), pulse, 190);
    }

    // Search outwards from the approach side. The caller must recheck the actual landing position.
    public WorldPoint? LandingStep(WorldPoint chest, WorldPoint from, double units, Func<WorldPoint, bool> safe)
    {
        return FindLanding(chest, from, DistanceCm * units / 100, safe);
    }

    public static WorldPoint LandingHop(WorldPoint chest, WorldPoint from, WorldPoint destination, double units)
    {
        double side = Geometry.Bearing(chest, from);
        double turn = Geometry.Turn(side, Geometry.Bearing(chest, destination));
        // Intermediate points are for airborne transit only. Check support again at the actual stop.
        return Math.Abs(turn) <= 60 ? destination :
            Geometry.Offset(chest, side + Math.Sign(turn) * 60, 1.65 * units);
    }

    public static WorldPoint? FindLanding(WorldPoint chest, WorldPoint from, double radius, Func<WorldPoint, bool> safe)
    {
        double bearing = Geometry.Bearing(chest, from);
        for (int i = 0; i < 24; i++)
        {
            int offset = (i + 1) / 2 * (i % 2 == 0 ? -15 : 15);
            var candidate = Geometry.Offset(chest, bearing + offset, radius);
            if (safe(candidate)) return candidate;
        }
        return null;
    }

    public double FanOffset(int step) => step switch { 1 => -FanDeg, 2 => FanDeg, _ => 0 };
}
