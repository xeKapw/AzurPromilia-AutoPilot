using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight;

public enum FlightPhase { Departing, FollowingLeg, ExecutingAction, Completed, Stopped, Failed }
public enum FlightRequestKind { Departure, WaypointAction }

public sealed record FlightRequest(Guid Id, FlightRequestKind Kind, string MapId, int WaypointIndex, TimeSpan IssuedAt,
    DepartureReference? Departure = null, RouteAction? Action = null);

public readonly record struct FlightDepartureFix(string MapId, GroundPoint Position, bool IsVerified, TimeSpan CapturedAt);

public sealed record FlightDecision(FlightPhase Phase, int? WaypointIndex, TravelMode? TravelMode,
    GuidanceDecision Guidance, FlightRequest? Request);

/// <summary>Single-owner route workflow. A driver executes requests and returns matching receipts.</summary>
public sealed class FlightSequence
{
    private readonly RoutePlan _route;
    private GroundPoint _departure;
    private TimeSpan _lastTime;
    private TimeSpan _legOpenedAt;
    private int _waypoint;
    private int _actionIndex;
    private FlightPhase _phase;
    private FlightRequest? _pending;
    private RouteGuidance? _guidance;

    public FlightSequence(RoutePlan route, GroundPoint initialPosition, TimeSpan startedAt)
    {
        ArgumentNullException.ThrowIfNull(route);
        ArgumentOutOfRangeException.ThrowIfLessThan(startedAt, TimeSpan.Zero);
        if (!IsFinite(initialPosition))
            throw new ArgumentOutOfRangeException(nameof(initialPosition));

        _route = route;
        _departure = initialPosition;
        _lastTime = startedAt;
        if (route.Departure is { } target)
        {
            _phase = FlightPhase.Departing;
            _pending = new FlightRequest(Guid.NewGuid(), FlightRequestKind.Departure, route.MapId, 0, startedAt, target);
        }
        else EnterLeg(startedAt);

        State = Project();
    }

    public FlightDecision State { get; private set; }

    public FlightDecision Tick(TimeSpan now, PositionSample? position, HeadingSample? heading, bool forwardHeld = false)
    {
        if (now < _lastTime)
            return State = Project(_phase == FlightPhase.FollowingLeg ? _guidance!.Tick(now, null, null) : default);

        _lastTime = now;
        if (_phase != FlightPhase.FollowingLeg)
            return State = Project();

        if (position?.CapturedAt <= _legOpenedAt || heading?.CapturedAt <= _legOpenedAt)
            position = null;
        var decision = _guidance!.Tick(now, position, heading, forwardHeld);
        if (decision.Intent != GuidanceIntent.AtTarget)
            return State = Project(decision);

        ReachWaypoint(now);
        return State = Project();
    }

    public bool Confirm(Guid requestId, TimeSpan observedAt, bool succeeded, FlightDepartureFix? departure = null)
    {
        if (_pending is not { } request || request.Id != requestId || observedAt < request.IssuedAt)
            return false;

        if (succeeded && request.Kind == FlightRequestKind.Departure
            && (departure is not { IsVerified: true } fix || fix.MapId != _route.MapId || !IsFinite(fix.Position)
                || fix.CapturedAt < request.IssuedAt || fix.CapturedAt > observedAt))
            return false;

        // Receipts can be queued behind status polling, but a new leg only accepts observations after processing this receipt.
        if (observedAt > _lastTime)
            _lastTime = observedAt;
        _pending = null;
        if (!succeeded)
            _phase = FlightPhase.Failed;
        else if (request.Kind == FlightRequestKind.Departure)
        {
            _departure = departure!.Value.Position;
            ReachWaypoint(_lastTime);
        }
        else if (++_actionIndex < _route.Waypoints[_waypoint].Actions.Count)
            RequestAction();
        else Advance(_lastTime);

        State = Project();
        return true;
    }

    private void ReachWaypoint(TimeSpan now)
    {
        if (_route.Waypoints[_waypoint].Actions.Count == 0)
        {
            Advance(now);
            return;
        }

        _actionIndex = 0;
        RequestAction();
    }

    public void Stop() => End(FlightPhase.Stopped);

    internal void Fail() => End(FlightPhase.Failed);

    private void End(FlightPhase phase)
    {
        if (_phase is FlightPhase.Completed or FlightPhase.Failed or FlightPhase.Stopped)
            return;
        _pending = null;
        _phase = phase;
        State = Project();
    }

    private void Advance(TimeSpan now)
    {
        if (++_waypoint == _route.Waypoints.Count)
            _phase = FlightPhase.Completed;
        else EnterLeg(now);
    }

    private void EnterLeg(TimeSpan now)
    {
        _phase = FlightPhase.FollowingLeg;
        _legOpenedAt = now;
        var measuredStart = _route.Departure is not null && _waypoint == 1 ? _departure : (GroundPoint?)null;
        _guidance = new RouteGuidance(_route, _waypoint, _departure, now, measuredStart);
    }

    private void RequestAction()
    {
        _phase = FlightPhase.ExecutingAction;
        _pending = new FlightRequest(Guid.NewGuid(), FlightRequestKind.WaypointAction, _route.MapId, _waypoint, _lastTime,
            Action: _route.Waypoints[_waypoint].Actions[_actionIndex]);
    }

    private FlightDecision Project(GuidanceDecision guidance = default)
    {
        if (_phase is FlightPhase.Completed or FlightPhase.Failed or FlightPhase.Stopped)
            return new FlightDecision(_phase, null, null, default, null);

        return new FlightDecision(_phase, _waypoint, _route.Waypoints[_waypoint].ArrivalMode, guidance, _pending);
    }

    private static bool IsFinite(GroundPoint point) => double.IsFinite(point.X) && double.IsFinite(point.Y);
}
