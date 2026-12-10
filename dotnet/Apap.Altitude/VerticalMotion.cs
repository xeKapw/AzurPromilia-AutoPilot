namespace Apap.Altitude;

public enum VerticalFlightMode
{
    Stationary,
    Moving
}

public enum VerticalDirection
{
    Ascend,
    Descend
}

/// <summary>Calibrated APAP vertical motion. Signed durations and displacements are positive upward.</summary>
public static class VerticalMotion
{
    public static double DeltaMeters(double signedSeconds, VerticalFlightMode mode = VerticalFlightMode.Stationary)
    {
        if (!double.IsFinite(signedSeconds))
            return 0;

        var (rate, deadband) = Parameters(mode, signedSeconds >= 0);
        return Math.CopySign(Math.Max(0, Math.Abs(signedSeconds) - deadband) * rate, signedSeconds);
    }

    public static double SecondsForDelta(double deltaMeters, VerticalFlightMode mode = VerticalFlightMode.Stationary)
    {
        if (!double.IsFinite(deltaMeters) || Math.Abs(deltaMeters) < 0.5)
            return 0;

        var (rate, deadband) = Parameters(mode, deltaMeters > 0);
        return Math.CopySign(Math.Abs(deltaMeters) / rate + deadband, deltaMeters);
    }

    /// <summary>Converts a remaining steady-motion hold to an unsigned stationary hold in the same direction.</summary>
    public static double StationarySecondsForRemainingMovingSeconds(double remainingMovingSeconds,
        VerticalDirection direction = VerticalDirection.Ascend)
    {
        if (!double.IsFinite(remainingMovingSeconds) || remainingMovingSeconds <= 0.05)
            return 0;

        var ascending = direction switch
        {
            VerticalDirection.Ascend => true,
            VerticalDirection.Descend => false,
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };
        var (movingRate, _) = Parameters(VerticalFlightMode.Moving, ascending);
        var (stationaryRate, stationaryDeadband) = Parameters(VerticalFlightMode.Stationary, ascending);
        return remainingMovingSeconds * (movingRate / stationaryRate) + stationaryDeadband;
    }

    // Calibration from terrain_altitude.py, measured 2026-12-02. Values are (m/s, seconds).
    private static (double Rate, double Deadband) Parameters(VerticalFlightMode mode, bool ascending) => (mode, ascending) switch
    {
        (VerticalFlightMode.Stationary, true) => (8.74, 0.34),
        (VerticalFlightMode.Stationary, false) => (8.72, 0.36),
        (VerticalFlightMode.Moving, true) => (6.21, 0.28),
        (VerticalFlightMode.Moving, false) => (6.06, 0.19),
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };
}
