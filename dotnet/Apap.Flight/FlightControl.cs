using Apap.Input;
using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight;

public interface IFlightControls : IMovementInputTransport
{
    bool CanSend { get; }
    bool TryAlign(double headingErrorDegrees);
}

/// <summary>A verified position and heading measured from one source frame on the worker's clock.</summary>
public readonly record struct FlightPose(long CapturedTimestamp, GroundPoint Position, double SpeedMetersPerSecond,
    PositionSource Source, double HeadingDegrees);

public enum FlightHoldReason { None, NoFreshPose, InputUnavailable, InputRejected, ReleaseUnconfirmed, NoProgress }

public sealed record FlightControlState(FlightDecision Decision, FlightHoldReason HoldReason, bool ForwardHeld, bool AllKeysReleased);

/// <summary>Applies flight decisions to acknowledged input. The watchdog can check safety while perception is waiting.</summary>
public sealed class FlightControl
{
    private static readonly TimeSpan MaximumFrameAge = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumTimeWithoutProgress = TimeSpan.FromSeconds(2);
    private readonly Lock _sync = new();
    private readonly TimeProvider _clock;
    private readonly IFlightControls _controls;
    private readonly FlightSequence _sequence;
    private readonly FlightForwardInput _forward;
    private readonly double _progressDistance;
    private long _captureBoundary;
    private FlightPose? _progressAnchor;
    private FlightHoldReason _holdReason = FlightHoldReason.NoFreshPose;
    private bool _forwardHeld;

    public FlightControl(RoutePlan route, GroundPoint initialPosition, IFlightControls controls, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _controls = controls ?? throw new ArgumentNullException(nameof(controls));
        _sequence = new FlightSequence(route, initialPosition, TimeSpan.Zero);
        _forward = new FlightForwardInput(_sequence, controls, MaximumFrameAge, _clock);
        _progressDistance = 2 * route.UnitsPerMeter;
        _captureBoundary = _clock.GetTimestamp();
    }

    public FlightControlState State { get { lock (_sync) return Read(); } }

    public TimeSpan ToFlightTime(long timestamp) => _forward.ToFlightTime(timestamp);

    public FlightControlState Step(FlightPose? frame, CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (cancellationToken.IsCancellationRequested)
                return Stop();
            if (_sequence.State.Phase != FlightPhase.FollowingLeg)
                return Read();

            var timestamp = _clock.GetTimestamp();
            var now = ToFlightTime(timestamp);
            if (!_controls.CanSend)
                return Wait(FlightHoldReason.InputUnavailable, timestamp);
            if (frame is not { } pose || pose.CapturedTimestamp <= _captureBoundary || pose.CapturedTimestamp > timestamp
                || _clock.GetElapsedTime(pose.CapturedTimestamp, timestamp) >= MaximumFrameAge)
                return Wait(FlightHoldReason.NoFreshPose, timestamp);

            _captureBoundary = pose.CapturedTimestamp;
            var capturedAt = ToFlightTime(pose.CapturedTimestamp);
            var position = new PositionSample(pose.Position, pose.SpeedMetersPerSecond, capturedAt, pose.Source);
            var heading = new HeadingSample(pose.HeadingDegrees, capturedAt, IsVerified: true);
            var decision = _sequence.Tick(now, position, heading, _forwardHeld);
            _holdReason = decision.Guidance.PositionCapturedAt is null && decision.Phase == FlightPhase.FollowingLeg
                ? FlightHoldReason.NoFreshPose : FlightHoldReason.None;
            if (decision.Guidance.Intent == GuidanceIntent.AdvanceCandidate && decision.TravelMode == TravelMode.Flight)
            {
                if (IsBlocked(pose))
                    return Fail(Release() ? FlightHoldReason.NoProgress : FlightHoldReason.ReleaseUnconfirmed);
                _forwardHeld = _forward.Apply(decision, cancellationToken);
                if (_forwardHeld)
                    _progressAnchor ??= pose;
                return _forwardHeld ? Read() : RejectedInput();
            }

            if (!Release())
                return Fail(FlightHoldReason.ReleaseUnconfirmed);
            if (decision.Guidance.Intent == GuidanceIntent.Align && decision.Guidance.HeadingErrorDegrees is double error)
            {
                if (cancellationToken.IsCancellationRequested)
                    return Stop();
                if (!_controls.TryAlign(error))
                    return RejectedInput();
                _captureBoundary = _clock.GetTimestamp();
            }
            return Read();
        }
    }

    public bool Confirm(Guid requestId, bool succeeded, FlightDepartureFix? departure = null)
    {
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (!_forward.AllKeysReleased || !_sequence.Confirm(requestId, ToFlightTime(now), succeeded, departure))
                return false;
            _captureBoundary = now;
            _holdReason = FlightHoldReason.None;
            return true;
        }
    }

    public FlightControlState CheckSafety()
    {
        lock (_sync)
        {
            var now = _clock.GetTimestamp();
            if (_sequence.State.Phase is FlightPhase.Departing or FlightPhase.FollowingLeg or FlightPhase.ExecutingAction
                && !_controls.CanSend)
                return Wait(FlightHoldReason.InputUnavailable, now);

            if (!_forward.CheckSafety() && _forwardHeld)
                return Wait(FlightHoldReason.NoFreshPose, now);
            return Read();
        }
    }

    public FlightControlState Stop()
    {
        lock (_sync)
        {
            _sequence.Stop();
            _forwardHeld = false;
            _progressAnchor = null;
            if (!_forward.Stop())
                _holdReason = FlightHoldReason.ReleaseUnconfirmed;
            return Read();
        }
    }

    private FlightControlState Wait(FlightHoldReason reason, long timestamp)
    {
        _captureBoundary = timestamp;
        _sequence.Tick(ToFlightTime(timestamp), null, null);
        _holdReason = reason;
        return Release() ? Read() : Fail(FlightHoldReason.ReleaseUnconfirmed);
    }

    private bool Release()
    {
        _forwardHeld = false;
        _progressAnchor = null;
        return _forward.Suspend();
    }

    private bool IsBlocked(FlightPose pose)
    {
        if (_progressAnchor is not { } anchor)
            return false;
        if (double.Hypot(pose.Position.X - anchor.Position.X, pose.Position.Y - anchor.Position.Y) >= _progressDistance)
        {
            _progressAnchor = pose;
            return false;
        }
        return _clock.GetElapsedTime(anchor.CapturedTimestamp, pose.CapturedTimestamp) >= MaximumTimeWithoutProgress;
    }

    private FlightControlState RejectedInput()
    {
        if (!_forward.AllKeysReleased)
            return Fail(FlightHoldReason.ReleaseUnconfirmed);
        return _controls.CanSend ? Fail(FlightHoldReason.InputRejected) : Wait(FlightHoldReason.InputUnavailable, _clock.GetTimestamp());
    }

    private FlightControlState Fail(FlightHoldReason reason)
    {
        _sequence.Fail();
        _forwardHeld = false;
        _holdReason = reason;
        return Read();
    }

    private FlightControlState Read() => new(_sequence.State, _holdReason, _forwardHeld, _forward.AllKeysReleased);
}
