namespace Apap.Games.AzurPromilia;

/// <summary>Count only scheduled flight input. A missing observation cannot prolong a held key.</summary>
public sealed class VerticalMotion
{
    private long? _sent;
    internal long? PulseAt => _sent;

    private long _partyAfter;
    // Let a stationary climb or descent settle before starting forward motion.
    internal const int ForwardSettleMs = 800;
    private long _forwardAfter;
    internal bool Settling(long now) => !Pending && now < _forwardAfter;
    private int _pulse;
    private int _remaining;
    private int _duration;
    private FlightDisplacement? _action;
    private FlightHeight? _tracker;
    public bool Pending => _remaining > 0;
    internal double CountedSeconds => (_duration - _remaining) / (Ascending ? 1000d : -1000d);
    public bool Ascending { get; private set; }
    internal bool SustainedClimb => Pending && Ascending && _sent.HasValue && _duration - _remaining >= 600;

    internal static double? StationaryHold(FlightSpeed speed, long at, double seconds, double extra,
        bool sprinting, bool authored)
    {
        if (authored) return speed.Duration(seconds, AltitudeMode.Stop, at, extra);
        double hold = speed.ChestHold(FlightSpeed.Meters(seconds, AltitudeMode.Stop) + extra, at, sprinting);
        return Math.Abs(hold) <= FlightSpeed.MaxHoldSeconds ? hold : null;
    }

    internal static (int Milliseconds, double Meters) Adjustment(FlightSpeed speed, long now, double delta, int limitMs, bool sprinting = false)
    {
        if (delta == 0 || !double.IsFinite(delta) || limitMs <= 0) return default;
        double seconds = speed.ChestHold(delta, now, sprinting);
        int ms = (int)Math.Clamp(Math.Round(Math.Abs(seconds) * 1000), 1, limitMs);
        return (ms, speed.ChestDelta(now, ms, delta > 0, sprinting));
    }

    // Space/Ctrl can still suppress a party change on the first frame after release.
    public bool BlocksParty(long capturedMs) => Pending || capturedMs < _partyAfter;

    // Only the portion above the entire sampled ridge may overlap forward travel.
    internal static double? MovingLimit(double start, double goal, double? peak, double tolerance)
    {
        if (peak is not double z || !double.IsFinite(z)) return null;
        double floor = z + 6;
        if (Math.Abs(goal - start) <= tolerance || Math.Max(start, goal) - floor <= tolerance) return null;
        return goal > start ? goal : Math.Max(goal, floor);
    }

    internal readonly record struct Correction(double Seconds, double Meters);

    // Zero: no stationary hold here. Null: no safe plan; never truncate a long leg.
    internal static Correction? Plan(FlightSpeed speed, long now, double delta, double tolerance,
        int attempts, bool climbOnly)
    {
        if (Math.Abs(delta) <= tolerance || climbOnly && delta < 0) return new(0, 0);
        if (attempts >= 3 || !double.IsFinite(delta)) return null;
        return speed.DurationForDistance(delta, AltitudeMode.Stop, now) is double seconds
            ? new(seconds, delta) : null;
    }

    internal bool Reached(double remaining) => Ascending ? remaining <= 0 : remaining >= 0;

    internal void TrackHold(FlightHeight? height, long at, int ms) =>
        height?.Hold(at, ms, Ascending ? VerticalDirection.Up : VerticalDirection.Down,
            _action?.Mode ?? AltitudeMode.Stop, _action, _duration - _remaining);

    public void Cancel()
    {
        _remaining = 0;
        _sent = null;
    }

    // Authored time and measured distance are alternative inputs to the same hold.
    // A residual has already been priced once and never receives a second launch lift.
    internal (double Hold, double Meters, AltitudeMode Mode) StartRoute(FlightSpeed speed, long at,
        double seconds, AltitudeMode mode, double extra = 0, double? residual = null,
        bool final = false, FlightHeight? tracker = null)
    {
        // A final point has no outgoing leg. Convert the displacement, not the raw key time.
        double meters = residual ?? (FlightSpeed.ReferenceMeters(seconds, mode) + extra);
        bool brake = final && mode == AltitudeMode.Smooth;
        var execution = brake ? AltitudeMode.Stop : mode;
        double hold = residual.HasValue || brake
            ? speed.ForMeters(meters, execution, at)
            : speed.Duration(seconds, mode, at, extra);
        if (!residual.HasValue && !brake)
            meters = speed.VerticalDelta(at, at, at + (long)Math.Round(Math.Abs(hold) * 1000),
                hold > 0 ? VerticalDirection.Up : VerticalDirection.Down, execution);
        Start(hold);
        _action = new(meters, execution, _duration);
        _tracker = tracker ?? new FlightHeight(speed);
        _tracker.BeginAction();
        return (hold, _action.Value.Meters, execution);
    }

    // A scheduled route action can wait through a turn before its first moving pulse.
    // Do not reprice an action after a renewal, a release or a partial interruption.
    internal FlightDisplacement? BeginForward(FlightSpeed speed, long now, long leadMs)
    {
        if (_sent.HasValue || _remaining != _duration || _action is not { Mode: AltitudeMode.Smooth } action)
            return null;
        var adjusted = action.AtForwardStart(speed, now, leadMs);
        if (adjusted.Duration == action.Duration) return null;
        _action = adjusted;
        _remaining = _duration = adjusted.Duration;
        return adjusted;
    }

    internal void StartDistance(Correction plan)
    {
        Start(plan.Seconds);
        _action = new(plan.Meters, AltitudeMode.Stop, _duration);
    }

    public void Start(double seconds)
    {
        if (Pending || !double.IsFinite(seconds) || Math.Abs(seconds) is <= 0 or > FlightSpeed.MaxHoldSeconds)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        Ascending = seconds > 0;
        _tracker = null;
        _action = null;
        _remaining = Math.Max(1, (int)Math.Round(Math.Abs(seconds) * 1000));
        _duration = _remaining;
        _sent = null;
    }

    // Pulses expire on the input thread, even if capture or recognition fails.
    public int Pulse(long now) => Pulse(now, null);

    // A moving key may only share the remaining forward lease. It must not delay
    // normal forward flight after release like a stationary Space/Ctrl hold does.
    internal int Pulse(long now, int? forwardMs)
    {
        if (_sent.HasValue)
            _remaining -= (int)Math.Clamp(now - _sent.Value, 0, _pulse);
        _pulse = Math.Min(Math.Clamp(forwardMs ?? 300, 0, 300), _remaining);
        if (_pulse == 0) { _tracker?.Release(now); _sent = null; return 0; }
        _partyAfter = now + _pulse + 400;
        if (!forwardMs.HasValue) _forwardAfter = now + _pulse + ForwardSettleMs;
        _sent = now;
        TrackHold(_tracker, now, _pulse);
        return _pulse;
    }

    internal void Advance(long at) => _tracker?.Advance(at);

    internal static bool SmallTimedTail(Waypoint departure, double executed, double left) =>
        departure is { AltitudeMode: AltitudeMode.Smooth, HoldMeters: null, HoldTarget: null, AutoHold: false,
            Vertical: null, Altitude: null, AltitudeSeconds: not 0 } &&
        Math.Abs(left) is > 0 and <= 1.2 && executed * left > 0;

    internal double RemainingMeters
    {
        get
        {
            if (!Pending || _action is not { } action || _tracker == null) return 0;
            double left = action.Meters - _tracker.ExecutedMeters;
            // A faster-than-planned leg must not schedule a reverse pulse on handoff.
            return Reached(left) ? 0 : left;
        }
    }
    internal bool HasDisplacement => _action is { Meters: not 0 };

    public void Clear()
    {
        _remaining = 0;
        _sent = null;
    }

    internal bool StopPulse(long now)
    {
        if (_sent is not { } sent || !Pending) return false;
        _tracker?.Release(now);
        _remaining -= (int)Math.Clamp(now - sent, 0, _pulse);
        _sent = null;
        return true;
    }

    public void Interrupt(long now) => StopPulse(now);
}
