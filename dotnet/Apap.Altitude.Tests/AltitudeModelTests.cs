using Apap.Altitude;

namespace Apap.Altitude.Tests;

public sealed class AltitudeModelTests
{
    [Fact]
    public void GroundResetAddsTakeoffHeightAndRestoresInitialSigma()
    {
        var reset = Assert.IsType<AltitudeEstimate>(AltitudeModel.ResetAtGround(100));

        Assert.Equal(104.03, reset.ZMeters, 12);
        Assert.Equal(2, reset.SigmaMeters);
        Assert.Equal(103, AltitudeModel.ResetAtGround(100, ceilingZMeters: 103)?.ZMeters);
        Assert.Null(AltitudeModel.ResetAtGround(double.NaN));
    }

    [Fact]
    public void PredictionAddsEachCompletedMotionAndAccumulatesSigmaByHeldTime()
    {
        var reset = Assert.IsType<AltitudeEstimate>(AltitudeModel.ResetAtGround(100));
        var moving = Assert.IsType<AltitudeEstimate>(AltitudeModel.Predict(reset, 5, VerticalFlightMode.Moving));
        var stopped = Assert.IsType<AltitudeEstimate>(AltitudeModel.Predict(moving, -2));

        Assert.Equal(133.3412, moving.ZMeters, 12);
        Assert.Equal(2.75, moving.SigmaMeters);
        Assert.Equal(119.0404, stopped.ZMeters, 12);
        Assert.Equal(3.05, stopped.SigmaMeters);
        Assert.Equal(104.03, reset.ZMeters, 12);
    }

    [Fact]
    public void PredictionClampsHeightAndPreservesUnknownSigma()
    {
        var estimate = new AltitudeEstimate(103, null);
        var bounds = new AltitudeBounds(102, 105);

        var lower = Assert.IsType<AltitudeEstimate>(AltitudeModel.Predict(estimate, -2, bounds: bounds));
        var upper = Assert.IsType<AltitudeEstimate>(AltitudeModel.Predict(estimate, 2, bounds: bounds));

        Assert.Equal(102, lower.ZMeters);
        Assert.Equal(105, upper.ZMeters);
        Assert.Null(lower.SigmaMeters);
        Assert.Same(estimate, AltitudeModel.Predict(estimate, double.NaN, bounds: bounds));
    }

    [Theory]
    [InlineData(104.03, 2, 114.03, 6.43, 104.91212786884523, 1.9097509922662455)]
    [InlineData(150, 12, 170, 1.3, 169.76800054911115, 1.2924380242007314)]
    [InlineData(100, 2, 110, null, 100.38461538461539, 1.9611613513818402)]
    public void InverseVarianceMatchesPythonFixture(
        double priorZ, double priorSigma, double observedZ, double? observedSigma, double fusedZ, double fusedSigma)
    {
        var correction = Assert.IsType<AltitudeCorrection>(AltitudeModel.FuseAbsolute(
            new AltitudeEstimate(priorZ, priorSigma), observedZ, observedSigma));

        Assert.Equal(fusedZ, correction.Estimate.ZMeters, 12);
        Assert.Equal(fusedSigma, correction.Estimate.SigmaMeters!.Value, 12);
        Assert.Equal((fusedZ - priorZ) / (observedZ - priorZ), correction.ObservationWeight, 12);
    }

    [Fact]
    public void MissingPriorAdoptsClampedObservationAndMissingUncertaintyUsesTenMeters()
    {
        var correction = Assert.IsType<AltitudeCorrection>(AltitudeModel.FuseAbsolute(null, 50,
            bounds: new AltitudeBounds(102, 500)));
        var fromUnknownSigma = Assert.IsType<AltitudeCorrection>(AltitudeModel.FuseAbsolute(
            new AltitudeEstimate(120, null), 150, 1.25));

        Assert.Equal(102, correction.Estimate.ZMeters);
        Assert.Equal(10, correction.Estimate.SigmaMeters);
        Assert.Equal(1, correction.ObservationWeight);
        Assert.Equal(new AltitudeEstimate(150, 1.25), fromUnknownSigma.Estimate);
    }

    [Fact]
    public void JumpGateUsesTheClampedObservation()
    {
        var correction = Assert.IsType<AltitudeCorrection>(AltitudeModel.FuseAbsolute(
            new AltitudeEstimate(480, null), 10000, bounds: new AltitudeBounds(102, 500)));

        Assert.Equal(500, correction.Estimate.ZMeters);
    }

    [Theory]
    [InlineData(105, 0.5, true)]
    [InlineData(141, 1, false)]
    [InlineData(101, 30.1, false)]
    [InlineData(101, -1, false)]
    [InlineData(101, double.NaN, false)]
    [InlineData(double.PositiveInfinity, 1, false)]
    public void RejectsActiveMovementAndUntrustworthyObservations(double z, double sigma, bool verticalInProgress)
    {
        Assert.Null(AltitudeModel.FuseAbsolute(new AltitudeEstimate(100, 2), z, sigma,
            verticalInProgress: verticalInProgress));
    }

    [Fact]
    public void ZeroUncertaintiesAvoidDivisionByZero()
    {
        var correction = Assert.IsType<AltitudeCorrection>(AltitudeModel.FuseAbsolute(new AltitudeEstimate(100, 0), 130, 0));

        Assert.Equal(115, correction.Estimate.ZMeters, 12);
        Assert.Equal(7.071067811865476e-10, correction.Estimate.SigmaMeters!.Value, 15);
        Assert.Equal(0.5, correction.ObservationWeight);
    }

    [Fact]
    public void FreshRangeAndExplicitUncertaintyCanCorrectADeadReckonedEstimate()
    {
        var prior = new AltitudeEstimate(78, 2);
        var observation = Assert.IsType<RangeAltitudeObservation>(RangeAltitudeSolver.Solve(
            new RangeAnchor(new MapPoint(0, 0), 50), new MapPoint(0, 0),
            new RangeReading(30, TimeSpan.FromSeconds(1)), 1, prior.ZMeters, prior.SigmaMeters));

        var correction = Assert.IsType<AltitudeCorrection>(AltitudeModel.FuseAbsolute(
            prior, observation.ZMeters, observation.SigmaMeters));

        Assert.Equal(79.77777777777777, correction.Estimate.ZMeters, 12);
        Assert.Equal(0.6666666666666666, correction.Estimate.SigmaMeters!.Value, 12);
        Assert.Equal(0.8888888888888888, correction.ObservationWeight, 12);
    }
}
