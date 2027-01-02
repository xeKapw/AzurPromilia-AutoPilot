using Apap.Core;

namespace Apap.Games.AzurPromilia;

// A steering replan or a few metres of sideways drift do not clear an obstacle.
// Leave the area or change the route target to earn another climb.
internal sealed class FlightObstacle
{
    private WorldPoint? _origin;
    private int _sides;
    private bool _climbed;

    internal void Clear()
    {
        _origin = null;
        _sides = 0;
        _climbed = false;
    }

    internal void Track(WorldPoint here, double unitsPerMeter)
    {
        if (_origin is { } origin && here.DistanceTo(origin) > 16 * unitsPerMeter) Clear();
    }

    private bool CanEscalate => _sides >= 2 && !_climbed;

    internal bool BeforeFallback(FlightAction action, bool allowed) =>
        allowed && CanEscalate && action is FlightAction.Reanchor or FlightAction.Timeout;

    internal bool Attempt(WorldPoint here, bool allowed)
    {
        if (!allowed) return false;
        _origin ??= here;
        if (!CanEscalate)
        {
            _sides++;
            return false;
        }
        _climbed = true;
        return true;
    }
}

// A pulse expires independently of the capture loop. A gap is evidence to
// verify altitude, never a reason to credit more lift or repeat the key.
internal sealed class LiftWatch
{
    private long? _unseen, _lastVisible;
    private long _nextCheck;
    internal bool Pending { get; private set; }

    internal void Clear()
    {
        _unseen = _lastVisible = null;
        _nextCheck = 0;
        Pending = false;
    }

    internal bool Observe(long now, long? sent, bool visible, bool cloud)
    {
        // A pulse timestamp may outlive the key. Count only time without a world observation.
        if (sent is long at) _unseen ??= Math.Max(at, _lastVisible ?? at);
        if (!visible) return false;
        var start = _unseen;
        _lastVisible = now;
        _unseen = null;
        if (Pending || start == null || now - start.Value < (cloud ? 6500 : 1500)) return false;
        Pending = true;
        return true;
    }

    internal bool CheckSite(long now)
    {
        if (!Pending || now < _nextCheck) return false;
        _nextCheck = now + 1500;
        return true;
    }
}

internal enum FlightAction { Continue, Replan, Reanchor, Timeout }

/// <summary>One measured flight leg. Steering resets never renew its time allowance.</summary>
internal sealed class FlightProgress
{
    private readonly List<WorldPoint> _recent = new(20);
    private double _best = double.PositiveInfinity;
    private long _lastGain;
    private long _lastSample;
    private long _limit;
    private bool _replanned;
    private bool _approachExtended;
    private long? _lastFrame;
    private long? _seekUntil;
    internal long ActiveMs { get; private set; }

    // Only intervals between consecutive steering observations count, including braking and turns.
    internal void Suspend() => _lastFrame = null;

    internal void Measure(long capturedMs)
    {
        if (_lastFrame is long last)
        {
            if (capturedMs <= last) return;
            ActiveMs += capturedMs - last;
        }
        _lastFrame = capturedMs;
    }

    internal FlightAction Observe(WorldPoint here, double remaining, double speed, bool cloudFlight = false,
        bool seekingPad = false)
    {
        // Only after the climb script finishes. The caller forces measurement on timeout.
        if (seekingPad)
        {
            _seekUntil ??= ActiveMs + 6000;
            return ActiveMs < _seekUntil ? FlightAction.Continue : FlightAction.Timeout;
        }
        // Allow a fixed manoeuvre window plus travel time with a margin for speed variation.
        if (_limit == 0) _limit = Math.Max(24000, 12000 + (long)(2500 * remaining / Math.Clamp(speed, .5, 10)));
        // One short final approach only if recent measurements still show progress.
        if (ActiveMs >= _limit && cloudFlight && !_approachExtended && remaining <= 20 &&
            ActiveMs - _lastGain <= 4000 && remaining <= _best + 1)
        {
            _approachExtended = true;
            _limit += 12000;
        }
        if (ActiveMs >= _limit) return FlightAction.Timeout;
        if (remaining <= _best - 2)
        {
            _best = remaining;
            _lastGain = ActiveMs;
            _recent.Clear();
            _replanned = false;
        }

        long stalled = ActiveMs - _lastGain;
        if (stalled < 8000 && !Returned(here, stalled)) return FlightAction.Continue;
        _lastGain = ActiveMs;
        _recent.Clear();
        if (_replanned) return FlightAction.Reanchor;
        _replanned = true;
        return FlightAction.Replan;
    }

    private bool Returned(WorldPoint here, long stalled)
    {
        if (_recent.Count > 0 && ActiveMs - _lastSample < 400) return false;
        _lastSample = ActiveMs;
        // A revisit needs a real excursion between visits. Nearby samples during a turn do not count.
        bool away = false;
        for (int i = _recent.Count - 1; i >= 0 && stalled >= 4000; i--)
        {
            double gap = here.DistanceTo(_recent[i]);
            if (away && gap <= 3) return true;
            if (gap >= 8) away = true;
        }
        _recent.Add(here);
        return false;
    }
}
