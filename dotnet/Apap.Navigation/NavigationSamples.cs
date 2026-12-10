namespace Apap.Navigation;

/// <summary>A point in map units with X pointing east and Y pointing north.</summary>
public readonly record struct GroundPoint(double X, double Y);

public enum PositionSource { Unverified, Sift, DenseNcc, SpectralDense }

/// <summary>A position fix with its capture time on the route's monotonic clock.</summary>
public readonly record struct PositionSample(GroundPoint Position, double SpeedMetersPerSecond, TimeSpan CapturedAt,
    PositionSource Source);

/// <summary>An observed steering heading in world degrees, increasing counterclockwise from east.</summary>
public readonly record struct HeadingSample(double Degrees, TimeSpan CapturedAt, bool IsVerified);

public enum GuidanceIntent { NoForwardPermit, Align, AdvanceCandidate, AtTarget }

/// <summary>The intent for the current tick. Accepted input times let the caller trace the evidence.</summary>
public readonly record struct GuidanceDecision(GuidanceIntent Intent, double? DesiredHeadingDegrees,
    double? HeadingErrorDegrees, double? DistanceMeters, TimeSpan? PositionCapturedAt, TimeSpan? HeadingCapturedAt);
