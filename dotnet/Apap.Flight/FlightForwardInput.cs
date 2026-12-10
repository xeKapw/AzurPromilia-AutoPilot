using Apap.Input;
using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight;

/// <summary>Binds one flight's forward intent to a movement lease on one monotonic clock.</summary>
public sealed class FlightForwardInput
{
    private readonly MovementInput _movement;
    private readonly FlightSequence _sequence;
    private readonly TimeProvider _clock;
    private readonly long _origin;
    private MovementLease? _lease;
    private long _leaseDeadline;

    public FlightForwardInput(FlightSequence sequence, IMovementInputTransport transport, TimeSpan evidenceMaximumAge, TimeProvider? clock = null)
    {
        _sequence = sequence ?? throw new ArgumentNullException(nameof(sequence));
        _clock = clock ?? TimeProvider.System;
        var maximumAge = evidenceMaximumAge < RouteGuidance.HeadingMaximumAge ? evidenceMaximumAge : RouteGuidance.HeadingMaximumAge;
        _movement = new MovementInput(transport, maximumAge, _clock);
        _origin = _clock.GetTimestamp();
    }

    public TimeSpan ToFlightTime(long captureTimestamp) => _clock.GetElapsedTime(_origin, captureTimestamp);

    /// <summary>Applies one new guidance decision. The deadline and both samples use <see cref="ToFlightTime"/>.</summary>
    public bool Apply(FlightDecision decision, TimeSpan hardDeadline, CancellationToken cancellation = default)
        => TryTimestamp(hardDeadline, out var deadline) ? Apply(decision, deadline, cancellation) : ReleaseForward();

    internal bool Apply(FlightDecision decision, CancellationToken cancellation)
        => Apply(decision, long.MaxValue, cancellation);

    private bool Apply(FlightDecision decision, long deadline, CancellationToken cancellation)
    {
        var now = _clock.GetTimestamp();
        if (!ReferenceEquals(decision, _sequence.State) || decision.Phase != FlightPhase.FollowingLeg || decision.TravelMode != TravelMode.Flight
            || decision.Guidance.Intent != GuidanceIntent.AdvanceCandidate || cancellation.IsCancellationRequested
            || decision.Guidance.PositionCapturedAt is not { } position || decision.Guidance.HeadingCapturedAt is not { } heading
            || position > ToFlightTime(now) || heading > ToFlightTime(now)
            || !TryTimestamp(position < heading ? position : heading, out var evidence) || deadline <= now)
            return ReleaseForward();

        if (_lease is not null && !_movement.CheckSafety())
            _lease = null;
        if (_lease is not null && (deadline < _leaseDeadline || !_movement.TryHeartbeat(_lease, evidence)))
            return ReleaseForward();

        if (_lease is null)
        {
            _leaseDeadline = deadline;
            _lease = _movement.TryBegin(deadline, evidence, cancellation);
        }

        if (_lease is not null && _movement.TryPress(_lease, MovementKey.W))
            return true;

        return ReleaseForward();
    }

    /// <summary>A caller can check leases independently of the guidance loop.</summary>
    public bool CheckSafety() => _movement.CheckSafety();

    public bool AllKeysReleased => _movement.AllKeysReleased;

    public bool Stop() => _movement.Stop();

    internal bool Suspend()
    {
        ReleaseForward();
        return AllKeysReleased;
    }

    private bool TryTimestamp(TimeSpan time, out long timestamp)
    {
        timestamp = 0;
        if (time < TimeSpan.Zero)
            return false;

        var absolute = _origin + (decimal)time.Ticks * _clock.TimestampFrequency / TimeSpan.TicksPerSecond;
        if (absolute < long.MinValue || absolute > long.MaxValue)
            return false;
        timestamp = (long)absolute;
        return true;
    }

    private bool ReleaseForward()
    {
        if (_lease is { } lease)
        {
            _movement.End(lease);
            _lease = null;
        }
        return false;
    }
}
