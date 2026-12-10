namespace Apap.Patrol;

public enum PatrolPhase
{
    Ready,
    Running,
    Paused,
    Completed,
    Stopped,
}

/// <summary>A verified position in the route's map coordinate space for this session.</summary>
public readonly record struct VerifiedPose(long FrameSequence, double X, double Y);

public readonly record struct PatrolSnapshot(PatrolPhase Phase, int ReachedWaypoints, string? TargetWaypointId);

/// <summary>Processes commands and one ordered stream of position frames on a single owner thread.</summary>
public sealed class PatrolSession
{
    private readonly RoutePlan _route;
    private PatrolPhase _phase = PatrolPhase.Ready;
    private int _reachedWaypoints;
    private long _lastFrameSequence = -1;

    public PatrolSession(RoutePlan route)
    {
        ArgumentNullException.ThrowIfNull(route);
        _route = route;
    }

    public PatrolSnapshot Snapshot => new(_phase, _reachedWaypoints,
        _phase is PatrolPhase.Completed or PatrolPhase.Stopped ? null : _route.Waypoints[_reachedWaypoints].Id);

    public bool Start() => !_route.RequiresFlightExecution && Transition(PatrolPhase.Ready, PatrolPhase.Running);

    public bool Pause() => Transition(PatrolPhase.Running, PatrolPhase.Paused);

    public bool Resume() => Transition(PatrolPhase.Paused, PatrolPhase.Running);

    // The runtime checks the capture window identity before passing frames to this session.
    internal void ResetFrameSequence() => _lastFrameSequence = -1;

    public bool Stop()
    {
        if (_phase is not (PatrolPhase.Running or PatrolPhase.Paused))
            return false;

        _phase = PatrolPhase.Stopped;
        return true;
    }

    /// <summary>Returns whether this frame reached the current waypoint.</summary>
    public bool Observe(VerifiedPose pose)
    {
        if (_phase is PatrolPhase.Completed or PatrolPhase.Stopped
            || pose.FrameSequence <= _lastFrameSequence
            || !double.IsFinite(pose.X) || !double.IsFinite(pose.Y))
            return false;

        // An observation already delivered during pause cannot be replayed after resume.
        _lastFrameSequence = pose.FrameSequence;
        if (_phase != PatrolPhase.Running)
            return false;

        var target = _route.Waypoints[_reachedWaypoints];
        var distance = double.Hypot(pose.X - target.X, pose.Y - target.Y);
        if (distance > target.ArrivalRadiusMeters * _route.UnitsPerMeter)
            return false;

        _reachedWaypoints++;
        if (_reachedWaypoints == _route.Waypoints.Count)
            _phase = PatrolPhase.Completed;

        return true;
    }

    private bool Transition(PatrolPhase from, PatrolPhase to)
    {
        if (_phase != from)
            return false;

        _phase = to;
        return true;
    }
}
