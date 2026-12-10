using Apap.Altitude;

namespace Apap.Altitude.Tests;

public sealed class VerticalMotionTests
{
    [Theory]
    [InlineData(2, VerticalFlightMode.Stationary, 14.5084)]
    [InlineData(-2, VerticalFlightMode.Stationary, -14.3008)]
    [InlineData(2, VerticalFlightMode.Moving, 10.6812)]
    [InlineData(-2, VerticalFlightMode.Moving, -10.9686)]
    public void CalibratedRatesMatchPythonAndInvert(double seconds, VerticalFlightMode mode, double meters)
    {
        Assert.Equal(meters, VerticalMotion.DeltaMeters(seconds, mode), 10);
        Assert.Equal(seconds, VerticalMotion.SecondsForDelta(meters, mode), 10);
    }

    [Theory]
    [InlineData(0.34, VerticalFlightMode.Stationary)]
    [InlineData(-0.36, VerticalFlightMode.Stationary)]
    [InlineData(0.28, VerticalFlightMode.Moving)]
    [InlineData(-0.19, VerticalFlightMode.Moving)]
    [InlineData(double.NaN, VerticalFlightMode.Moving)]
    public void DeadbandAndNonFiniteTimeProduceNoMovement(double seconds, VerticalFlightMode mode)
    {
        Assert.Equal(0, VerticalMotion.DeltaMeters(seconds, mode));
    }

    [Theory]
    [InlineData(0.4999)]
    [InlineData(-0.4999)]
    [InlineData(double.PositiveInfinity)]
    public void UnresolvableHeightProducesNoCommand(double distance)
    {
        Assert.Equal(0, VerticalMotion.SecondsForDelta(distance));
    }

    [Theory]
    [InlineData(1, VerticalDirection.Ascend, 1.0505263157894738)]
    [InlineData(1, VerticalDirection.Descend, 1.0549541284403667)]
    [InlineData(0.05, VerticalDirection.Ascend, 0)]
    public void MovingRemainderUsesSteadySpeedAndRestartsStationaryDeadband(
        double seconds, VerticalDirection direction, double expected)
    {
        Assert.Equal(expected, VerticalMotion.StationarySecondsForRemainingMovingSeconds(seconds, direction), 12);
    }
}
