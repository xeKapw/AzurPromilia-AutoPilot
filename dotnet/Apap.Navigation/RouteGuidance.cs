using Apap.Patrol;

namespace Apap.Navigation;

/// <summary>Evaluates one route leg from sequential ticks on a single monotonic clock.</summary>
public sealed class RouteGuidance
{
    private static readonly TimeSpan PositionMaximumAge = TimeSpan.FromSeconds(1.5);
    // Use the fresh-arrow limit from aa_continuity.straight_heading for verified heading observations.
    public static TimeSpan HeadingMaximumAge { get; } = TimeSpan.FromSeconds(0.6);
    private static readonly TimeSpan AlignmentSettle = TimeSpan.FromSeconds(0.15);
    private static readonly TimeSpan ArrivalMinimumSpan = TimeSpan.FromSeconds(0.15);
    private static readonly TimeSpan EndpointSettle = TimeSpan.FromSeconds(0.05);
    private static readonly TimeSpan EndpointMinimumSpan = TimeSpan.FromSeconds(0.35);
    private const double AlignmentToleranceDegrees = 4.0;
    private const double StoppedSpeedMetersPerSecond = 0.8;
    private const double EndpointSpreadMeters = 3.0;
    private const int EndpointFixCount = 3;

    private readonly GroundPoint _start;
    private readonly GroundPoint _target;
    private readonly double _unitsPerMeter;
    private readonly double _arrivalRadiusMeters;
    private readonly bool _endpointProofRequired;
    private readonly bool _stopRequired;
    private readonly TimeSpan _startedAt;
    private readonly Queue<PositionSample> _arrivalFixes = new();
    private TimeSpan _lastTick;
    private TimeSpan? _lastPositionCapture;
    private TimeSpan? _lastHeadingCapture;
    private TimeSpan? _alignedSince;
    private TimeSpan? _stoppedSince;

    /// <summary>Uses the supplied departure for the first leg and the previous waypoint for subsequent legs.</summary>
    public RouteGuidance(RoutePlan route, int waypointIndex, GroundPoint departure, TimeSpan startedAt,
        GroundPoint? measuredLegStart = null)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentOutOfRangeException.ThrowIfNegative(waypointIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(waypointIndex, route.Waypoints.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(startedAt, TimeSpan.Zero);
        if (!IsFinite(departure))
            throw new ArgumentOutOfRangeException(nameof(departure), "Departure coordinates must be finite.");

        if (measuredLegStart is { } measured && !IsFinite(measured))
            throw new ArgumentOutOfRangeException(nameof(measuredLegStart));
        _start = measuredLegStart ?? (waypointIndex == 0 ? departure : ToPoint(route.Waypoints[waypointIndex - 1]));
        var waypoint = route.Waypoints[waypointIndex];
        _target = ToPoint(waypoint);
        _unitsPerMeter = route.UnitsPerMeter;
        _arrivalRadiusMeters = waypoint.ArrivalRadiusMeters;
        _endpointProofRequired = waypoint.MustReach || waypointIndex == route.Waypoints.Count - 1;
        _stopRequired = _endpointProofRequired || waypoint.Actions.Count > 0;
        _startedAt = startedAt;
        _lastTick = startedAt;
    }

    /// <summary>Evaluates a new position and heading pair. The caller supplies whether forward input is held.</summary>
    public GuidanceDecision Tick(TimeSpan now, PositionSample? position, HeadingSample? heading, bool forwardHeld = false)
    {
        if (now < _lastTick)
            return RejectPair();

        _lastTick = now;
        if (position is not { } fix || !IsPositionValid(fix, now) || heading is not { } direction || !IsHeadingValid(direction, now))
            return RejectPair();

        var distance = Distance(fix.Position, _target) / _unitsPerMeter;
        var desired = StraightLegCourse.Find(_start, _target, fix.Position, _unitsPerMeter,
            forwardHeld ? fix.SpeedMetersPerSecond : 0.0, precise: forwardHeld && _arrivalRadiusMeters <= 6.0);
        if (!double.IsFinite(distance) || desired is null)
            return RejectPair();

        _lastPositionCapture = fix.CapturedAt;
        _lastHeadingCapture = direction.CapturedAt;
        var error = StraightLegCourse.AngleDifference(desired.Value, direction.Degrees);
        var alignedObservation = fix.CapturedAt < direction.CapturedAt ? fix.CapturedAt : direction.CapturedAt;
        var intent = ChooseIntent(now, alignedObservation, fix, forwardHeld, distance, error);
        return new(intent, desired, error, distance, fix.CapturedAt, direction.CapturedAt);
    }

    private GuidanceIntent ChooseIntent(TimeSpan now, TimeSpan alignedObservation, PositionSample position, bool forwardHeld, double distance,
        double headingError)
    {
        if (distance <= _arrivalRadiusMeters)
        {
            _alignedSince = null;
            return ConfirmArrival(now, position, forwardHeld) ? GuidanceIntent.AtTarget : GuidanceIntent.NoForwardPermit;
        }

        ResetStoppedEvidence();
        if (Math.Abs(headingError) > AlignmentToleranceDegrees)
        {
            _alignedSince = null;
            return GuidanceIntent.Align;
        }

        _alignedSince ??= alignedObservation;
        return alignedObservation - _alignedSince.Value >= AlignmentSettle
            ? GuidanceIntent.AdvanceCandidate
            : GuidanceIntent.NoForwardPermit;
    }

    private bool ConfirmArrival(TimeSpan now, PositionSample position, bool forwardHeld)
    {
        if (_stopRequired)
        {
            if (forwardHeld || position.SpeedMetersPerSecond > StoppedSpeedMetersPerSecond)
            {
                ResetStoppedEvidence();
                return false;
            }

            _stoppedSince ??= now;
            var delay = _endpointProofRequired ? EndpointSettle : TimeSpan.Zero;
            if (position.CapturedAt - _stoppedSince.Value < delay)
                return false;
        }

        while (_arrivalFixes.TryPeek(out var oldest) && now - oldest.CapturedAt > PositionMaximumAge)
            _arrivalFixes.Dequeue();
        _arrivalFixes.Enqueue(position);

        if (!_endpointProofRequired)
            return position.CapturedAt - _arrivalFixes.Peek().CapturedAt >= ArrivalMinimumSpan;

        if (_arrivalFixes.Count > EndpointFixCount)
            _arrivalFixes.Dequeue();
        if (_arrivalFixes.Count < EndpointFixCount || position.CapturedAt - _arrivalFixes.Peek().CapturedAt < EndpointMinimumSpan)
            return false;

        var fixes = _arrivalFixes.ToArray();
        for (var i = 0; i < fixes.Length; i++)
        {
            for (var j = i + 1; j < fixes.Length; j++)
            {
                if (Distance(fixes[i].Position, fixes[j].Position) / _unitsPerMeter > EndpointSpreadMeters)
                    return false;
            }
        }

        return true;
    }

    private GuidanceDecision RejectPair()
    {
        _alignedSince = null;
        ResetStoppedEvidence();
        return default;
    }

    private void ResetStoppedEvidence()
    {
        if (_stopRequired)
        {
            _stoppedSince = null;
            _arrivalFixes.Clear();
        }
    }

    private bool IsPositionValid(PositionSample sample, TimeSpan now)
        => sample.Source is PositionSource.Sift or PositionSource.DenseNcc or PositionSource.SpectralDense
            && IsFinite(sample.Position)
            && double.IsFinite(sample.SpeedMetersPerSecond) && sample.SpeedMetersPerSecond >= 0.0
            && IsFresh(sample.CapturedAt, _lastPositionCapture, now, PositionMaximumAge);

    private bool IsHeadingValid(HeadingSample sample, TimeSpan now)
        => sample.IsVerified && double.IsFinite(sample.Degrees)
            && IsFresh(sample.CapturedAt, _lastHeadingCapture, now, HeadingMaximumAge);

    private bool IsFresh(TimeSpan capturedAt, TimeSpan? previous, TimeSpan now, TimeSpan maximumAge)
        => capturedAt >= _startedAt && capturedAt <= now && now - capturedAt <= maximumAge
            && (previous is null || capturedAt > previous.Value);

    private static GroundPoint ToPoint(Waypoint waypoint) => new(waypoint.X, waypoint.Y);

    private static bool IsFinite(GroundPoint point) => double.IsFinite(point.X) && double.IsFinite(point.Y);

    private static double Distance(GroundPoint a, GroundPoint b) => double.Hypot(a.X - b.X, a.Y - b.Y);
}
