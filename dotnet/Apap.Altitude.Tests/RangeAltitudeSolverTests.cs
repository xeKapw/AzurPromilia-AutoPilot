using Apap.Altitude;

namespace Apap.Altitude.Tests;

public sealed class RangeAltitudeSolverTests
{
    private static readonly RangeAnchor GroundAnchor = new(new MapPoint(0, 0), 0);

    [Fact]
    public void OverheadReadingReturnsUpperBranchUncertaintyAndAnchorKey()
    {
        var anchor = new RangeAnchor(new MapPoint(10, 20), 50, "beacon-a");

        var observation = Assert.IsType<RangeAltitudeObservation>(
            RangeAltitudeSolver.Solve(anchor, new MapPoint(10, 20), new RangeReading(30, TimeSpan.Zero), 1));

        Assert.Equal(80, observation.ZMeters);
        Assert.Equal(0.7071067811865476, observation.SigmaMeters, 12);
        Assert.Equal("beacon-a", observation.AnchorKey);
    }

    [Theory]
    [InlineData(60, 0, 50, 2, 40, 0.8838834764831844)]
    [InlineData(65.536, 0, 50, 3.2768, 45.8257569495584, 0.7715167498104596)]
    [InlineData(30, 40, 60, 1, 33.166247903554, 1.2792042981336627)]
    public void AppliesMapScaleAndBothHorizontalAxes(
        double x, double y, double distance, double unitsPerMeter, double zMeters, double sigmaMeters)
    {
        var observation = Assert.IsType<RangeAltitudeObservation>(RangeAltitudeSolver.Solve(
            GroundAnchor, new MapPoint(x, y), new RangeReading(distance, TimeSpan.Zero), unitsPerMeter));

        Assert.Equal(zMeters, observation.ZMeters, 12);
        Assert.Equal(sigmaMeters, observation.SigmaMeters, 12);
    }

    [Theory]
    [InlineData(-39, -40)]
    [InlineData(0, 40)]
    public void PriorChoosesNearestBranchAndTiesGoUp(double priorZ, double expectedZ)
    {
        var observation = Assert.IsType<RangeAltitudeObservation>(RangeAltitudeSolver.Solve(GroundAnchor,
            new MapPoint(30, 0), new RangeReading(50, TimeSpan.Zero), 1, previousZMeters: priorZ,
            options: new RangeAltitudeOptions { MaximumJumpMeters = 40 }));

        Assert.Equal(expectedZ, observation.ZMeters);
    }

    [Theory]
    [InlineData(0, 2, 0)]
    [InlineData(100, 100, 0)]
    [InlineData(0, 300, 275)]
    [InlineData(0, 100, 10)]
    [InlineData(double.NaN, 50, 0)]
    [InlineData(0, double.PositiveInfinity, 25)]
    [InlineData(0, 50, double.NaN)]
    public void RejectsUnusableGeometryAndPriorDiscontinuity(double x, double distance, double priorZ)
    {
        Assert.Null(RangeAltitudeSolver.Solve(GroundAnchor, new MapPoint(x, 0),
            new RangeReading(distance, TimeSpan.Zero), 1, previousZMeters: priorZ));
    }

    [Fact]
    public void RejectsNearHorizontalObservationEvenWhenTheMinimumVerticalDeltaAllowsIt()
    {
        Assert.Null(RangeAltitudeSolver.Solve(GroundAnchor, new MapPoint(99.6, 0),
            new RangeReading(100, TimeSpan.Zero), 1,
            options: new RangeAltitudeOptions { MinimumVerticalMeters = 1 }));
    }

    [Theory]
    [InlineData(0.99, false)]
    [InlineData(1, true)]
    public void DistanceLowerBoundIsOneMeter(double distance, bool accepted)
    {
        var observation = RangeAltitudeSolver.Solve(GroundAnchor, new MapPoint(0, 0),
            new RangeReading(distance, TimeSpan.Zero), 1,
            options: new RangeAltitudeOptions { MinimumVerticalMeters = 0.1 });

        Assert.Equal(accepted, observation is not null);
    }

    [Theory]
    [InlineData(12, false)]
    [InlineData(10, true)]
    [InlineData(2, true)]
    [InlineData(double.PositiveInfinity, true)]
    [InlineData(double.NaN, true)]
    public void PriorUncertaintyGatesAmbiguityWhenFinite(double priorSigma, bool accepted)
    {
        var observation = RangeAltitudeSolver.Solve(GroundAnchor, new MapPoint(0, 0),
            new RangeReading(20, TimeSpan.Zero), 1, previousSigmaMeters: priorSigma);

        Assert.Equal(accepted, observation is not null);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(3_000, true)]
    [InlineData(3_001, false)]
    public void ReadingAgeMustBeFromCaptureThroughTheInclusiveThreeSecondLimit(int ageMs, bool accepted)
    {
        var observation = RangeAltitudeSolver.Solve(GroundAnchor, new MapPoint(0, 0),
            new RangeReading(30, TimeSpan.FromMilliseconds(ageMs)), 1);

        Assert.Equal(accepted, observation is not null);
    }

    [Fact]
    public void HorizontalUncertaintyFromThePositionSourcePropagatesIntoAltitude()
    {
        var capturePosition = new MapPoint(30, 0);
        var reading = new RangeReading(60, TimeSpan.FromSeconds(1));

        var observation = Assert.IsType<RangeAltitudeObservation>(RangeAltitudeSolver.Solve(
            GroundAnchor, capturePosition, reading, 1,
            options: new RangeAltitudeOptions { HorizontalSigmaMeters = 6 }));

        Assert.Equal(51.96152422706632, observation.ZMeters, 12);
        Assert.Equal(3.547299442298794, observation.SigmaMeters, 12);
    }

    [Fact]
    public void InvalidScaleOrNegativeMeasurementSigmaIsRejected()
    {
        var position = new MapPoint(0, 0);
        var reading = new RangeReading(30, TimeSpan.Zero);

        Assert.Null(RangeAltitudeSolver.Solve(GroundAnchor, position, reading, 0));
        Assert.Null(RangeAltitudeSolver.Solve(GroundAnchor, position, reading, 1,
            options: new RangeAltitudeOptions { DistanceSigmaMeters = -0.5 }));
    }
}
