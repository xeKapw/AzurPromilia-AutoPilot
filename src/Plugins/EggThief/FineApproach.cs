using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.EggThief;

internal enum ViewSource { Camera, Arrow, Mouse, Motion, Probe, Weak }

// Re-estimate the response after each isolated pulse. The camera, not the character arrow,
// defines the movement axes. Do not carry the acceleration estimate across a dismount.
public sealed class FineApproach(AtlasInfo atlas, bool airborne, bool justLanded = false)
{
    private const double DismountShift = .52;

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
    private int _lastMs;
    private double _axis;
    private double? _observedCamera;
    private bool _landingArrow = !airborne && justLanded;
    private bool _afterForward;
    private double? _beforeForward;
    internal MouseCourse GroundCourse { get; } = new();

    public WorldPoint? Stable(WorldPoint p, long time, double spread, double? heading = null)
    {
        if (_window.TryPeek(out var first) && time - first.Time > 1250) _window.Clear();
        _window.Enqueue((p, time, heading));
        if (_window.Count > 3) _window.Dequeue();
        if (_window.Count != 3 || time - _window.Peek().Time < 85) return null;
        double Median(IEnumerable<double> values) => values.Order().ElementAt(1);
        var center = new WorldPoint(Median(_window.Select(i => i.At.X)), Median(_window.Select(i => i.At.Y)));
        if (_window.Any(i => atlas.DistanceMeters(i.At, center) > spread)) return null;
        if (_last is { } start)
        {
            double meters = atlas.DistanceMeters(start, center);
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

    public void Clear() => _window.Clear();

    // Near the centre a small position error can reverse the bearing. Keep the blind
    // fallback there, but give a clearly misaligned character a chance to turn first.
    internal static bool CanReachNest(double distance, double bearing, double? heading)
    {
        if (distance < .18 || heading is null) return distance <= .35;
        return distance <= 1.25 && Math.Abs(Geometry.Turn(heading.Value, bearing)) <= (distance <= .35 ? 60 : 35);
    }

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
    // Keep the original error budget on the predicted landing, never widen it for side drift.
    public bool AlignedLanding(double distance, double bearing, double? camera, double? heading, bool narrow)
    {
        if (!airborne || heading is not double forward || camera is not double view ||
            Math.Abs(Geometry.Turn(view, bearing)) > 30 || distance < .45 ||
            distance > (narrow ? .84 : 1.0)) return false;
        double angle = Geometry.Turn(forward, bearing) * Math.PI / 180;
        double across = distance * Math.Sin(angle), ahead = distance * Math.Cos(angle) - DismountShift;
        double limit = narrow ? .32 : .52;
        return ahead >= -.10 && across * across + ahead * ahead <= limit * limit;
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
        if (probe && !search) _probeStart ??= position;
        else _probeStart = null;
        _axis = eighth * 45;
        _last = position;
        _landingArrow = false;
        _afterForward = !airborne && eighth == 0;
        _beforeForward = _afterForward ? _window.LastOrDefault().Heading : null;
        _window.Clear();
        _lastMs = close ? (narrow ? 30 : 40) : probe ? (narrow ? 45 : 65) :
            (int)Math.Clamp(720 * distance / _rate, narrow ? 32 : 45, airborne ? 260 : narrow ? 90 : 185);
        return (Directions[(eighth + 8) % 8], _lastMs);
    }
}
