using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.EggThief;

internal enum ViewSource { Camera, Arrow, Mouse, Motion, Probe, Weak }

internal struct EggRecheck
{
    private long? _firstUnknown;
    internal long? Started { get; private set; }
    internal bool SawBattle { get; private set; }

    // A battle shares the stage deadline but never renews the HUD window.
    internal bool Accept(string? reason, bool airborne, int interruptions, long now, bool worldVisible = false)
    {
        if (interruptions != 1) return false;
        if (reason == "session.battle") SawBattle = true;
        else if (reason == "session.waitPage" && (airborne || SawBattle)) _firstUnknown ??= now;
        else return false;
        // A passive mine lookup can return straight to the world with the old battle reason.
        if ((worldVisible || reason == "session.waitPage") && _firstUnknown is long since && now - since > 1500) return false;
        Started ??= now;
        return true;
    }
}

// Re-estimate the response after each isolated pulse. The camera, not the character arrow,
// defines the movement axes. Do not carry the acceleration estimate across a dismount.
public sealed class FineApproach(AtlasInfo atlas, bool airborne, bool justLanded = false)
{
    private const double DismountShift = .52;
    private const double Gap = DismountShift + .18;

    // Use the last horizontal leg in world coordinates, even after a turn or a vertical hold.
    internal static double? Inbound(AtlasInfo map, Waypoint[] points)
    {
        var end = points[^1].Position;
        for (int i = points.Length - 2; i >= 0; i--)
        {
            var start = points[i].Position;
            if (start != end) return map.DistanceMeters(start, end) >= 1 ? Geometry.Bearing(start, end) : null;
        }
        return null;
    }

    internal (double Ahead, double Side) Project(WorldPoint here, WorldPoint nest, double inbound)
    {
        double angle = Geometry.Turn(inbound, Geometry.Bearing(here, nest)) * Math.PI / 180;
        double meters = atlas.DistanceMeters(here, nest);
        return (meters * Math.Cos(angle), meters * Math.Sin(angle));
    }

    internal static bool FacingIn(double? inbound, double? heading) =>
        inbound is double axis && heading is double arrow && Math.Abs(Geometry.Turn(axis, arrow)) <= 30;

    // A small disc around the nest, extended only on the inbound side. Neither
    // the camera nor a lateral pulse can rotate the extension toward a cliff.
    internal bool InZone(WorldPoint here, WorldPoint latest, WorldPoint nest, double? inbound,
        double core = .32, double reach = .75)
    {
        bool Inside(WorldPoint at)
        {
            double d = atlas.DistanceMeters(at, nest);
            if (d <= core) return true;
            if (inbound is not double axis || d > reach) return false;
            var (ahead, side) = Project(at, nest, axis);
            return ahead > 0 && Math.Abs(side) <= Math.Min(.18, ahead * .45);
        }
        return Inside(here) && Inside(latest);
    }

    // The high stop only needs to put the vertical descent over the nest.
    // The low stop gets its own three fixes and makes the stricter release decision.
    internal static bool CanDescend(double error, bool narrow, bool inZone) =>
        error <= (narrow ? .65 : 1.10) || inZone;

    // Only descend here. The fresh hover fixes still decide whether to dismount.
    internal static bool FinishDescent(double error, bool narrow, int steps, bool ending, bool reliable) =>
        reliable && (ending || steps >= 6 && narrow && error <= .80) && error <= (narrow ? .95 : 1.5);

    // A direct site can still be searched on foot. Never use a remote or ambiguous
    // fix as a reason to drop, even on the last step.
    internal static double FootRange(bool narrow) => narrow ? .80 : 1.25;

    internal static bool TryOnFoot(double error, bool narrow, bool ending, bool reliable) =>
        ending && reliable && error <= FootRange(narrow);

    internal static bool AtCore(double error, bool reliable) => error <= (reliable ? .40 : .32);

    internal WorldPoint LineUp(WorldPoint here, WorldPoint nest, double? inbound)
    {
        if (inbound is not double axis) return nest;
        var (ahead, side) = Project(here, nest, axis);
        // Aim through the inbound gap only with room to converge. No sideways
        // target or reverse tap to manufacture a gap once we are close.
        return ahead - Gap > Math.Abs(side)
            ? Geometry.Offset(nest, axis + 180, Gap * atlas.UnitsPerMeter) : nest;
    }

    // Shorten the final high-altitude pulse along the measured approach, even after
    // a bend. Aiming at the centre here can spend the entire dismount allowance.
    internal WorldPoint DescentAim(WorldPoint here, WorldPoint nest)
    {
        double distance = atlas.DistanceMeters(here, nest);
        return distance > DismountShift ? Geometry.Lerp(nest, here, DismountShift / distance) : nest;
    }

    // A repeated XY hands off to Center before descent. A horizontal finish hands
    // straight to Hover. Never anticipate a bend, a lift or a stationary target.
    internal static bool BrakeForAlignment(AtlasInfo map, Waypoint[] points, int index, WorldPoint here,
        bool direct = false)
    {
        if (index <= 0 || index >= points.Length ||
            points[index] is not { Kind: WaypointKind.Stop, Travel: Travel.Air, AltitudeSeconds: 0 } stop ||
            index < points.Length - 1 && points[index + 1].Position != stop.Position) return false;
        var from = points[index - 1].Position;
        double length = from.DistanceTo(stop.Position);
        double distance = here.DistanceTo(stop.Position);
        // At 12 m/s the old 0.6 m band was only 50 ms wide. A direct approach
        // can brake across a broader corridor without relaxing the release point.
        double units = map.UnitsPerMeter;
        bool straight = direct && index == points.Length - 2;
        double lead = straight ? Math.Min(1.70 * units, length * .10) : Math.Min(.60 * units, length * .05);
        if (length <= 2 * (stop.Radius + lead) || distance <= stop.Radius || distance > stop.Radius + lead)
            return false;
        // Only extend the incoming side. A lateral miss or overshoot still uses the normal stop.
        double width = straight ? 1.50 * units : Math.Min(.80 * units, stop.Radius * .5);
        return Geometry.Distance(here, from, stop.Position) <= width;
    }

    public static WorldPoint LandingPoint(AtlasInfo map, WorldPoint nest, double[]? landingOffsetPx) =>
        landingOffsetPx is [var x, var y]
            ? new(nest.X + x * map.MetersPerPixel, nest.Y + y * map.MetersPerPixel) : nest;

    // A surveyed landing is on the ground. Release a little farther out, facing the nest.
    public static WorldPoint ReleasePoint(AtlasInfo map, WorldPoint nest, double[]? landingOffsetPx)
    {
        var landing = LandingPoint(map, nest, landingOffsetPx);
        double distance = map.DistanceMeters(nest, landing);
        if (distance <= 0) return nest;
        return Geometry.Lerp(nest, landing, 1 + DismountShift / distance);
    }

    private readonly Queue<(WorldPoint At, long Time, double? Heading)> _window = [];
    private WorldPoint? _last;
    private WorldPoint? _probeStart;
    private static readonly string[][] Directions = [
        ["forward"], ["forward", "right"], ["right"], ["backward", "right"],
        ["backward"], ["backward", "left"], ["left"], ["forward", "left"]
    ];
    private double _rate = airborne ? 7.5 : 4;
    private WorldPoint? _shortStart;
    private int _shortMs;
    private double? _shortHeading;
    private double _shortGain = 1;
    private int _lastMs;
    private double _axis;
    private double? _observedCamera;
    private bool _landingArrow = !airborne && justLanded;
    private bool _afterForward;
    private double? _beforeForward;
    internal MouseCourse GroundCourse { get; } = new();

    public WorldPoint? Stable(WorldPoint p, long time, double spread, double? heading = null)
    {
        if (_window.TryPeek(out var first) && time - first.Time > 1250) Clear();
        _window.Enqueue((p, time, heading));
        if (_window.Count > 3) _window.Dequeue();
        if (_window.Count != 3 || time - _window.Peek().Time < 85) return null;
        double Median(IEnumerable<double> values) => values.Order().ElementAt(1);
        var center = new WorldPoint(Median(_window.Select(i => i.At.X)), Median(_window.Select(i => i.At.Y)));
        if (_window.Any(i => atlas.DistanceMeters(i.At, center) > spread)) return null;
        if (_last is { } start)
        {
            double meters = atlas.DistanceMeters(start, center);
            if (_shortStart is { } origin && _shortHeading is double axis)
            {
                double moved = atlas.DistanceMeters(origin, center);
                if (meters > .24 || moved > .6 || _shortMs > 400) ResetShortRun();
                else if (_shortMs > 110 && moved >= .12)
                {
                    double turn = Geometry.Turn(axis, Geometry.Bearing(origin, center));
                    _shortGain = Math.Abs(turn) <= 25 ? Math.Clamp(_rate * _shortMs / (1000 * moved), 1, 1.5) : 1;
                    _shortStart = null;
                    _shortMs = 0;
                }
            }
            if (meters is > .24 and < 4)
            {
                _rate = .6 * _rate + .4 * Math.Clamp(1000 * meters / _lastMs, 2, airborne ? 18 : 9);
                _observedCamera = Geometry.Bearing(start, center) - _axis;
            }
            // Several very short W pulses can each be below the noise floor.
            if (_probeStart is { } probe && atlas.DistanceMeters(probe, center) is > .3 and < 3)
            {
                _observedCamera = Geometry.Bearing(probe, center);
                _probeStart = null;
            }
            _last = null;
        }
        return center;
    }

    private void ResetShortRun()
    {
        _shortStart = null;
        _shortHeading = null;
        _shortMs = 0;
        _shortGain = 1;
    }

    public void Clear()
    {
        _window.Clear();
        ResetShortRun();
    }

    // Near the centre a small position error can reverse the bearing. Keep the blind
    // fallback there, but give a clearly misaligned character a chance to turn first.
    internal static bool CanReachNest(double distance, double bearing, double? heading)
    {
        if (distance < .18 || heading is null) return distance <= .35;
        return distance <= 1.25 && Math.Abs(Geometry.Turn(heading.Value, bearing)) <= (distance <= .35 ? 60 : 35);
    }

    // A rear target needs a camera turn first. Finish that turn before tapping
    // forward, but keep the original key fallback when the turn budget runs out.
    internal static bool ReadyForLandingTap(double? yaw, int turns, bool timeToTurn) =>
        !timeToTurn || turns >= 4 || yaw is double angle && Math.Abs(angle) <= (turns == 0 ? 90 : 30);

    // The arrow says whether to turn. Movement keys are relative to the camera.
    internal static string[]? LandingKeys(double distance, double bearing, double latestBearing,
        double? camera, double? heading, bool afterBlind = false)
    {
        if (distance is < .18 or > 1.25 || camera is not double view || heading is not double arrow ||
            Math.Abs(Geometry.Turn(latestBearing, bearing)) > 25) return null;
        // A failed blind pickup may need a small approach even when already facing the nest.
        if (afterBlind ? distance <= .38 : Math.Abs(Geometry.Turn(arrow, bearing)) <= 60) return null;
        int eighth = (int)Math.Round(Geometry.Turn(view, bearing) / 45);
        return Directions[(eighth + 8) % 8];
    }

    // A surveyed offset protects the edge of a tree or roof. Measure from the release
    // point in that case, and keep a tighter tolerance even on the last attempt.
    internal static bool CanDropNearby(double error, bool offset, int steps, bool stalled, bool exhausted, bool perched)
    {
        if (!perched && !exhausted && !(steps >= 5 && stalled)) return false;
        return error <= (offset ? .50 : exhausted || perched ? .80 : .65);
    }

    internal static bool BlindOpportunity(int steps, int lastStep, bool turnedSince, bool finishing) =>
        lastStep < 0 || turnedSince || steps - lastStep >= 2 || finishing && steps > lastStep;

    // Reuse the position samples. A turn changes the camera while the arrow can stay put.
    internal static double? StableArrow(double? previous, double? current, double? beforeForward, double? predicted)
    {
        if (previous is not double a || current is not double b || Math.Abs(Geometry.Turn(a, b)) is not <= 12)
            return null;
        if (predicted is double view)
        {
            double error = Math.Abs(Geometry.Turn(view, b));
            if (error > 60 || error > 25 && beforeForward is double old && Math.Abs(Geometry.Turn(old, b)) <= 10)
                return null;
        }
        return b;
    }

    internal (double? Angle, ViewSource Source) GroundView(double? camera, long stamp)
    {
        if (airborne) return (camera, camera.HasValue ? ViewSource.Camera : ViewSource.Weak);
        if (camera is double seen)
        {
            GroundCourse.Seed(seen, stamp);
            _afterForward = _landingArrow = false;
            _observedCamera = null;
            return (seen, ViewSource.Camera);
        }
        double? predicted = GroundCourse.Observe(null, null, null, stamp);
        if ((_landingArrow || _afterForward) && _window.Count == 3 &&
            StableArrow(_window.ElementAt(1).Heading, _window.Last().Heading, _beforeForward,
                predicted ?? _observedCamera ?? GroundCourse.Angle) is double arrow)
        {
            GroundCourse.Seed(arrow, stamp);
            _afterForward = _landingArrow = false;
            _observedCamera = null;
            return (arrow, ViewSource.Arrow);
        }
        if (_observedCamera.HasValue) return (_observedCamera, ViewSource.Motion);
        // Once W has been sent, require fresh evidence before making a longer move.
        if (_afterForward || !predicted.HasValue) return (null, ViewSource.Probe);
        return (predicted, ViewSource.Mouse);
    }

    internal void AfterFacingTap(double? heading)
    {
        AfterTurn();
        _afterForward = !airborne;
        _beforeForward = heading;
    }

    // Only the authored walk-in can extend the search radius of a narrow nest.
    public bool WalkingIn(WorldPoint here, WorldPoint nest, WorldPoint? landing) =>
        !airborne && landing is { } start && atlas.DistanceMeters(here, nest) is > .75 and <= 4.5 &&
        Geometry.Distance(here, start, nest) <= 1.5 * atlas.UnitsPerMeter;

    // Landing can pull the camera back toward the character. Use their current angles.
    public static bool NeedsFacingTap(double distance, double? yaw, double camera, double? heading, bool turned,
        bool estimated = false) =>
        distance > .38 && yaw is >= -30 and <= 30 &&
        (estimated || (heading is double arrow
            ? Math.Abs(Geometry.Turn(arrow, camera + yaw.Value)) > Math.Abs(yaw.Value) + 10
            : turned));

    // The measured dismount shift follows the character arrow, even after a camera turn.
    internal static (double Ahead, double Side, double Error) Landing(double distance, double bearing, double heading)
    {
        double angle = Geometry.Turn(heading, bearing) * Math.PI / 180;
        double side = distance * Math.Sin(angle), ahead = distance * Math.Cos(angle) - DismountShift;
        return (ahead, side, Math.Sqrt(side * side + ahead * ahead));
    }

    public bool AlignedLanding(double distance, double bearing, double? camera, double? heading, bool narrow)
    {
        if (!airborne || heading is not double forward || camera is not double view ||
            Math.Abs(Geometry.Turn(view, bearing)) > 30 || distance < .45 ||
            distance > (narrow ? .84 : 1.0)) return false;
        var landing = Landing(distance, bearing, forward);
        return landing.Ahead >= -.10 && landing.Error <= (narrow ? .32 : .52);
    }

    // Use the same fixes as Stable. A noisy bearing near the centre can reverse the chosen side.
    internal double? HoverArrow(WorldPoint here, WorldPoint nest)
    {
        if (!airborne || _window.Count != 3) return null;
        var latest = _window.Last();
        if (atlas.DistanceMeters(latest.At, here) > .12 ||
            Math.Abs(Geometry.Turn(Geometry.Bearing(here, nest), Geometry.Bearing(latest.At, nest))) > 12)
            return null;
        return StableArrow(_window.ElementAt(1).Heading, latest.Heading, null, null);
    }

    // Both fixes must predict a safe touchdown. Off the inbound line a small
    // overrun is preferable to another pulse that would push us past the nest.
    internal bool ForwardLanding(WorldPoint here, WorldPoint latest, WorldPoint nest, double heading,
        bool narrow, bool allowNear = false)
    {
        double radius = allowNear ? (narrow ? .32 : .38) : (narrow ? .24 : .32);
        bool Safe(WorldPoint at)
        {
            double distance = atlas.DistanceMeters(at, nest);
            var hit = Landing(distance, Geometry.Bearing(at, nest), heading);
            return distance <= .75 && hit.Ahead >= (allowNear ? -.10 : 0) && hit.Error <= radius;
        }
        return airborne && Safe(here) && Safe(latest);
    }

    // Already inside the preferred gap. Another W would carry the rider even farther past the nest.
    // Require a tighter landing radius on both the median and the latest fix.
    internal bool CloseLanding(WorldPoint here, WorldPoint latest, WorldPoint nest, double heading)
    {
        bool Safe(WorldPoint from) => Landing(atlas.DistanceMeters(from, nest), Geometry.Bearing(from, nest), heading)
            is { Ahead: >= -.12 and <= 0, Error: <= .20 };
        return airborne && Safe(here) && Safe(latest);
    }

    // Keep a little of the final approach in front of the rider. Never move outwards
    // to manufacture this gap, and always judge landing against the actual nest.
    public WorldPoint Approach(WorldPoint here, WorldPoint nest, bool narrow)
    {
        double distance = atlas.DistanceMeters(here, nest);
        if (distance <= (narrow ? .32 : .62) || distance > 1.6) return nest;
        return Geometry.Lerp(nest, here, (narrow ? .18 : .34) / distance);
    }

    public void AfterTurn()
    {
        Clear();
        _afterForward = _landingArrow = false;
        _observedCamera = null;
        _probeStart = _last = null;
    }

    public (string[] Keys, int Ms) Step(WorldPoint position, WorldPoint target, double? camera, int attempt, bool narrow,
        bool reliableView = false)
        => Apply(position, Plan(position, target, camera, attempt, narrow, reliableView));

    internal (int Eighth, int Ms, double? Facing) Plan(WorldPoint position, WorldPoint target, double? camera,
        int attempt, bool narrow, bool reliableView, bool scaleShort = false)
    {
        double distance = atlas.DistanceMeters(position, target);
        double? facing = reliableView && camera.HasValue ? camera : _observedCamera ?? camera;
        bool probe = facing == null;
        double turn = Geometry.Turn(facing ?? 0, Geometry.Bearing(position, target));
        // In the final approach, a diagonal key can turn the character away before dismount.
        int eighth = probe || reliableView && Math.Abs(turn) <= 30 ? 0 : (int)Math.Round(turn / 45);
        // At the centre a blind forward tap can carry the player past a branch.
        // Start with a short step back, then approach the measured centre again.
        bool close = !airborne && distance <= (narrow ? .38 : .75);
        bool search = close && (distance < .18 || attempt == 0 && distance <= .38 && (probe || Math.Abs(turn) < 45));
        if (search) eighth = 4;
        int ms = close ? (narrow ? 30 : 40) : probe ? (narrow ? 45 : 65) :
            (int)Math.Clamp(720 * distance / _rate, narrow ? 32 : 45, airborne ? 260 : narrow ? 90 : 185);
        // Only lengthen measured short forward pulses, outside the final gap.
        if (scaleShort && airborne && reliableView && eighth == 0 && distance > .32 && ms <= 100 &&
            _shortHeading is double axis && facing is double view && Math.Abs(Geometry.Turn(axis, view)) <= 12)
            ms = Math.Min(110, (int)Math.Round(ms * _shortGain));
        return (eighth, ms, facing);
    }

    internal bool WouldCross(WorldPoint here, WorldPoint nest, (int Eighth, int Ms, double? Facing) pulse)
    {
        if (!airborne || pulse.Facing is not double view) return false;
        double heading = view + pulse.Eighth * 45;
        var (ahead, side) = Project(here, nest, heading);
        return ahead > 0 && Math.Abs(side) <= .20 && ahead < _rate * pulse.Ms / 1000 + DismountShift;
    }

    internal bool HoldBeforeCrossing(WorldPoint here, WorldPoint latest, WorldPoint nest, double? inbound,
        double? heading, (int Eighth, int Ms, double? Facing) pulse)
    {
        if (heading is not double arrow || !FacingIn(inbound, heading) ||
            !InZone(here, latest, nest, inbound, reach: .80)) return false;
        bool Safe(WorldPoint at) => Landing(atlas.DistanceMeters(at, nest), Geometry.Bearing(at, nest), arrow)
            is { Ahead: >= -.17, Error: <= .32 };
        return Safe(here) && Safe(latest) && WouldCross(here, nest, pulse) && WouldCross(latest, nest, pulse);
    }

    internal (string[] Keys, int Ms) Apply(WorldPoint position, (int Eighth, int Ms, double? Facing) pulse)
    {
        var (eighth, ms, facing) = pulse;
        if (facing == null && eighth == 0) _probeStart ??= position;
        else _probeStart = null;
        if (airborne && eighth == 0 && facing is double view && ms <= 110)
        {
            if (_shortHeading is double axis && Math.Abs(Geometry.Turn(axis, view)) > 12) ResetShortRun();
            _shortHeading ??= view;
            _shortStart ??= position;
            _shortMs += ms;
        }
        else ResetShortRun();
        _axis = eighth * 45;
        _last = position;
        _landingArrow = false;
        _afterForward = !airborne && eighth == 0;
        _beforeForward = _afterForward ? _window.LastOrDefault().Heading : null;
        _window.Clear();
        _lastMs = ms;
        return (Directions[(eighth + 8) % 8], _lastMs);
    }
}
