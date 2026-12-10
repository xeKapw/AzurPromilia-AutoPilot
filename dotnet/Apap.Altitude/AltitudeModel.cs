namespace Apap.Altitude;

/// <summary>An absolute altitude and its uncertainty (one standard deviation), in meters.</summary>
public sealed record AltitudeEstimate(double ZMeters, double? SigmaMeters);

/// <summary>The allowed interval for absolute altitude, in meters.</summary>
/// <remarks>The Python terrain loop used the sampled ground altitude plus 2 meters as the lower bound.</remarks>
public readonly record struct AltitudeBounds(double MinimumZMeters, double MaximumZMeters);

/// <summary>The corrected estimate and the fraction of weight given to the new observation.</summary>
public sealed record AltitudeCorrection(AltitudeEstimate Estimate, double ObservationWeight);

public static class AltitudeModel
{
    private const double DefaultCeilingMeters = 9999;
    private const double TakeoffHeightMeters = 4.03;
    private const double GroundSigmaMeters = 2;
    private const double SigmaDriftPerSecond = 0.15;
    private const double UnknownObservationSigmaMeters = 10;
    private const double MinimumWeightedSigmaMeters = 1e-9;
    private static readonly AltitudeBounds DefaultBounds = new(-1000, DefaultCeilingMeters);

    /// <summary>Initializes a new estimate from terrain height plus the calibrated takeoff offset.</summary>
    public static AltitudeEstimate? ResetAtGround(double groundZMeters, double ceilingZMeters = DefaultCeilingMeters)
    {
        if (!double.IsFinite(groundZMeters) || !double.IsFinite(ceilingZMeters))
            return null;

        return new AltitudeEstimate(Math.Min(ceilingZMeters, groundZMeters + TakeoffHeightMeters), GroundSigmaMeters);
    }

    /// <summary>Applies a completed vertical motion and accumulates dead-reckoning uncertainty over the hold.</summary>
    public static AltitudeEstimate? Predict(AltitudeEstimate estimate, double signedSeconds,
        VerticalFlightMode mode = VerticalFlightMode.Stationary, AltitudeBounds? bounds = null)
    {
        var limits = bounds ?? DefaultBounds;
        if (!IsValid(estimate) || !IsValid(limits))
            return null;
        if (!double.IsFinite(signedSeconds))
            return estimate;

        var z = Clamp(estimate.ZMeters + VerticalMotion.DeltaMeters(signedSeconds, mode), limits);
        var sigma = estimate.SigmaMeters + SigmaDriftPerSecond * Math.Abs(signedSeconds);
        return IsValidSigma(sigma) ? new AltitudeEstimate(z, sigma) : null;
    }

    /// <summary>Applies an absolute observation with inverse-variance weighting. Rejected observations return null.</summary>
    /// <remarks>
    /// An active vertical hold must finish before correction to avoid counting its displacement twice.
    /// The caller is responsible for observation timing and supplies the applicable terrain floor and ceiling.
    /// </remarks>
    public static AltitudeCorrection? FuseAbsolute(AltitudeEstimate? estimate, double observedZMeters,
        double? observedSigmaMeters = null, bool verticalInProgress = false, AltitudeBounds? bounds = null,
        double maximumSigmaMeters = 30, double maximumJumpMeters = 40)
    {
        var limits = bounds ?? DefaultBounds;
        if (verticalInProgress || !IsValid(limits) || !double.IsFinite(observedZMeters) || !IsValidSigma(observedSigmaMeters)
            || !IsValidSigma(maximumSigmaMeters) || !IsValidSigma(maximumJumpMeters) || observedSigmaMeters > maximumSigmaMeters)
        {
            return null;
        }

        var observedZ = Clamp(observedZMeters, limits);
        if (estimate is not null && (!IsValid(estimate) || Math.Abs(observedZ - estimate.ZMeters) > maximumJumpMeters))
            return null;

        var observedSigma = observedSigmaMeters ?? UnknownObservationSigmaMeters;
        if (estimate?.SigmaMeters is not double priorSigma)
            return new AltitudeCorrection(new AltitudeEstimate(observedZ, observedSigma), 1);

        // Normalize the sigmas before squaring so extreme values cannot overflow the inverse-variance calculation.
        priorSigma = Math.Max(priorSigma, MinimumWeightedSigmaMeters);
        observedSigma = Math.Max(observedSigma, MinimumWeightedSigmaMeters);
        var scale = Math.Max(priorSigma, observedSigma);
        var relativePrior = priorSigma / scale;
        var relativeObserved = observedSigma / scale;
        var relativePriorVariance = relativePrior * relativePrior;
        var combinedRelativeVariance = relativePriorVariance + relativeObserved * relativeObserved;
        var weight = relativePriorVariance / combinedRelativeVariance;
        var correctedZ = estimate.ZMeters + (observedZ - estimate.ZMeters) * weight;
        var correctedSigma = Math.Min(priorSigma, observedSigma) / Math.Sqrt(combinedRelativeVariance);
        return new AltitudeCorrection(new AltitudeEstimate(correctedZ, correctedSigma), weight);
    }

    private static double Clamp(double z, AltitudeBounds bounds) => Math.Clamp(z, bounds.MinimumZMeters, bounds.MaximumZMeters);

    private static bool IsValid(AltitudeBounds bounds) => double.IsFinite(bounds.MinimumZMeters)
        && double.IsFinite(bounds.MaximumZMeters) && bounds.MinimumZMeters <= bounds.MaximumZMeters;

    private static bool IsValid(AltitudeEstimate estimate) => double.IsFinite(estimate.ZMeters) && IsValidSigma(estimate.SigmaMeters);

    private static bool IsValidSigma(double? sigma) => sigma is null || double.IsFinite(sigma.Value) && sigma.Value >= 0;
}
