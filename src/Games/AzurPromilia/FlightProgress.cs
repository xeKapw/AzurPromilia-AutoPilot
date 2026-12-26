using Apap.Core;

namespace Apap.Games.AzurPromilia;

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

    internal FlightAction Observe(WorldPoint here, double remaining, double speed, bool cloudFlight = false)
    {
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
