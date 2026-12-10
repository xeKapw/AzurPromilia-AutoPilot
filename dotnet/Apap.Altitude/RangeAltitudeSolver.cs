namespace Apap.Altitude;

/// <summary>APAP horizontal coordinates in map units. X points east and Y points north.</summary>
public readonly record struct MapPoint(double X, double Y);

/// <summary>A known map position with an absolute altitude in meters.</summary>
public readonly record struct RangeAnchor(MapPoint Position, double ZMeters, string Key = "");

/// <summary>A 3D range in meters and its age, measured using the consumer's monotonic clock.</summary>
public readonly record struct RangeReading(double DistanceMeters, TimeSpan Age);

/// <summary>A solved absolute altitude and its one-standard-deviation uncertainty, both in meters.</summary>
public sealed record RangeAltitudeObservation(double ZMeters, double SigmaMeters, string AnchorKey);

/// <summary>Range admission limits and independent input uncertainties in meters.</summary>
public sealed record RangeAltitudeOptions
{
    public double MinimumVerticalMeters { get; init; } = 15;
    public double MaximumDistanceMeters { get; init; } = 250;
    public double MaximumHorizontalToDistanceRatio { get; init; } = 0.995;
    public double MaximumJumpMeters { get; init; } = 25;
    public double DistanceSigmaMeters { get; init; } = 0.5;
    public double HorizontalSigmaMeters { get; init; } = 0.5;
    public double AnchorAltitudeSigmaMeters { get; init; } = 0.5;
    public TimeSpan MaximumAge { get; init; } = TimeSpan.FromSeconds(3);
}

public static class RangeAltitudeSolver
{
    private static readonly RangeAltitudeOptions DefaultOptions = new();

    /// <summary>Solves altitude from a fresh range. Invalid inputs, ambiguous branches and outliers return null.</summary>
    /// <remarks>
    /// Use the player position at capture time. If it is unavailable, the caller can provide a current position
    /// with a larger horizontal sigma to account for motion since capture. The Python runner used 2 meters
    /// plus absolute horizontal speed in meters per second times the age in seconds for this fallback.
    /// The caller owns read deduplication and position-quality checks. A missing or non-finite prior sigma
    /// disables the ambiguity check.
    /// </remarks>
    public static RangeAltitudeObservation? Solve(RangeAnchor anchor, MapPoint playerPosition, RangeReading reading,
        double mapUnitsPerMeter, double? previousZMeters = null, double? previousSigmaMeters = null,
        RangeAltitudeOptions? options = null)
    {
        options ??= DefaultOptions;
        var distance = reading.DistanceMeters;
        if (reading.Age < TimeSpan.Zero || reading.Age > options.MaximumAge
            || !IsValid(options) || !double.IsFinite(distance) || distance < 1 || distance > options.MaximumDistanceMeters
            || !double.IsFinite(mapUnitsPerMeter) || mapUnitsPerMeter <= 0 || !double.IsFinite(anchor.ZMeters)
            || (previousZMeters is double prior && !double.IsFinite(prior)))
        {
            return null;
        }

        var radius = double.Hypot(playerPosition.X - anchor.Position.X, playerPosition.Y - anchor.Position.Y)
            / mapUnitsPerMeter;
        var ratio = radius / distance;
        if (!double.IsFinite(ratio) || ratio > options.MaximumHorizontalToDistanceRatio)
            return null;

        var vertical = distance * Math.Sqrt((1 - ratio) * (1 + ratio));
        if (vertical <= 0 || vertical < options.MinimumVerticalMeters
            || (previousSigmaMeters is double priorSigma && double.IsFinite(priorSigma) && vertical / 2 < priorSigma))
        {
            return null;
        }

        var z = anchor.ZMeters + vertical;
        if (previousZMeters is double previous)
        {
            var below = anchor.ZMeters - vertical;
            if (Math.Abs(below - previous) < Math.Abs(z - previous))
                z = below;
            if (Math.Abs(z - previous) > options.MaximumJumpMeters)
                return null;
        }

        // The two derivatives of sqrt(distance² - radius²) give each input's contribution to the altitude sigma.
        var rangeError = distance / vertical * options.DistanceSigmaMeters;
        var horizontalError = radius / vertical * options.HorizontalSigmaMeters;
        var sigma = double.Hypot(double.Hypot(rangeError, horizontalError), options.AnchorAltitudeSigmaMeters);
        return double.IsFinite(z) && double.IsFinite(sigma)
            ? new RangeAltitudeObservation(z, sigma, anchor.Key ?? string.Empty)
            : null;
    }

    private static bool IsValid(RangeAltitudeOptions options) =>
        IsNonnegativeFinite(options.MinimumVerticalMeters)
        && IsNonnegativeFinite(options.MaximumDistanceMeters)
        && options.MaximumHorizontalToDistanceRatio is >= 0 and <= 1
        && IsNonnegativeFinite(options.MaximumJumpMeters)
        && IsNonnegativeFinite(options.DistanceSigmaMeters)
        && IsNonnegativeFinite(options.HorizontalSigmaMeters)
        && IsNonnegativeFinite(options.AnchorAltitudeSigmaMeters);

    private static bool IsNonnegativeFinite(double value) => double.IsFinite(value) && value >= 0;
}
