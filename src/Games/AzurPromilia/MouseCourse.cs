using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

/// <summary>Legacy APAP mouse integration, in NEXT's clockwise pixel convention. Rebase on a measured fix.</summary>
public sealed class MouseCourse
{
    private double? _origin;
    private double _degrees;
    private double? _candidate;
    private long _candidateAt;
    private long _lastFix;
    private long? _verticalAt;
    private long _heldMs;
    private const int MaxAgeMs = 2500, MaxGapMs = 500, MaxTurnCreditMs = 3000;
    internal const int BrakeMs = 320;
    private (long Start, int Limit)? _pendingTurn;
    internal long TurnCreditMs { get; private set; }
    public double? Angle => (_origin + _degrees + 360) % 360;
    public long Age(long now) => now - _lastFix - _heldMs - TurnCreditMs;
    public string Source { get; private set; } = "mouse";
    public bool Visual => Source == "atlas";
    internal bool InitialArrow { get; private set; }
    internal bool RecheckFlight { get; private set; }

    // Scale Movement's turn-without-motion limit when learned ppd narrows the per-turn angular reach.
    public static int TurnLimit(double pixelsPerDegree)
    {
        if (!double.IsFinite(pixelsPerDegree) || pixelsPerDegree <= 0) return 10;
        double maxDegPerTurn = Geometry.MaxTurnPixels / pixelsPerDegree;
        if (!double.IsFinite(maxDegPerTurn) || maxDegPerTurn <= 0) return 10;
        return Math.Clamp((int)Math.Ceiling(360.0 / maxDegPerTurn), 10, 18);
    }

    // A cloud turn can take several frames to appear. Trust earlier feedback only
    // when a fresh displacement after the turn agrees closely with the moving arrow.
    internal static double? CloudArrow(double? arrow, double? travel, long forwardMs, long afterTurnMs,
        long progressAgeMs)
    {
        if (arrow is not double heading || travel is not double direction || progressAgeMs is < 0 or > 300 ||
            forwardMs < 650 || afterTurnMs < 200 || progressAgeMs >= Math.Min(afterTurnMs, forwardMs)) return null;
        return Math.Abs(Geometry.Turn(heading, direction)) <= 10 ? heading : null;
    }

    public void Reset(bool keep)
    {
        InitialArrow = RecheckFlight = false;
        Source = "mouse";
        _verticalAt = null;
        _pendingTurn = null;
        _candidate = null;
        if (!keep) _origin = null;
    }

    public void Seed(double angle, long stamp)
    {
        if (double.IsFinite(angle)) Anchor((angle % 360 + 360) % 360, stamp);
    }

    public void Turn(int pixels, double pixelsPerDegree) => Turn(pixels, pixelsPerDegree, flight: false);

    internal void BrakeForTurn(long stamp) => ScheduleCredit(stamp, BrakeMs);

    private void ScheduleCredit(long? stamp, int limit)
    {
        // A weak camera reading is equivalent to no reading. Keep disputed fixes on the V2 path.
        _pendingTurn = stamp is long at && !Visual && _candidate == null && Angle != null &&
            Age(at) is >= 0 and <= MaxAgeMs ? (at, limit) : null;
    }

    internal void Turn(int pixels, double pixelsPerDegree, bool flight, long? inPlaceAt = null)
    {
        ScheduleCredit(flight && Math.Abs((long)pixels) == Geometry.MaxTurnPixels ? inPlaceAt : null, MaxGapMs);
        Source = "mouse";
        _verticalAt = null;
        double delta = pixels / pixelsPerDegree;
        _degrees = (_degrees + delta) % 360;
        // Only transit flight compares a pending fix across a commanded turn.
        _candidate = flight ? _candidate + delta : null;
        RecheckFlight = false;
    }

    public double? Observe(CameraBearing? map, double? settledArrow, double? initialArrow, long stamp,
        bool stationaryFlight = false)
    {
        // A clipped turn can take several captures before forward motion supplies an arrow.
        // Credit only the next short interval, never refresh the measured fix or reuse a stale arrow.
        if (!stationaryFlight && _pendingTurn is { } pending && stamp - pending.Start is > 0 and <= MaxGapMs)
            TurnCreditMs = Math.Min(MaxTurnCreditMs, TurnCreditMs + Math.Min(pending.Limit, stamp - pending.Start));
        _pendingTurn = null;
        if (stationaryFlight && _verticalAt is long previousFrame && stamp - previousFrame is > 0 and <= MaxGapMs &&
            Angle != null && Age(previousFrame) <= MaxAgeMs) _heldMs += stamp - previousFrame;
        _verticalAt = stationaryFlight ? stamp : null;
        Source = "mouse";
        RecheckFlight = false;
        if (map is { Reliable: true } fix)
        {
            // A single conflicting snapshot must not take over steering. Confirm on another capture.
            double error = Angle is { } prior ? Math.Abs(Geometry.Turn(prior, fix.Angle)) : 0;
            bool repeated = _candidate is { } last && stamp > _candidateAt && stamp - _candidateAt <= 450 &&
                Math.Abs(Geometry.Turn(last, fix.Angle)) <= 6;
            if (error < 21 || repeated)
            {
                Source = "atlas";
                _candidate = null;
                return Anchor(fix.Angle, stamp);
            }
            // Give the first disputed fix one more capture, not a rolling wait on noisy vision.
            RecheckFlight = _candidate == null && !stationaryFlight && settledArrow == null &&
                (InitialArrow || error > 42);
            _candidate = fix.Angle;
            _candidateAt = stamp;
        }
        else _candidate = null;
        if (!stationaryFlight && (settledArrow ?? (Angle == null ? initialArrow : null)) is { } arrow)
        {
            Source = "arrow";
            return Anchor(arrow, stamp, initialArrow: settledArrow == null);
        }
        return Age(stamp) <= MaxAgeMs ? Angle : null;
    }

    private double Anchor(double angle, long stamp, bool initialArrow = false)
    {
        InitialArrow = initialArrow;
        RecheckFlight = false;
        _origin = angle;
        _degrees = 0;
        _lastFix = stamp;
        _heldMs = 0;
        _pendingTurn = null;
        TurnCreditMs = 0;
        return angle;
    }
}
