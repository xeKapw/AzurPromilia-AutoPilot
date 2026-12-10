using Apap.Patrol;

namespace Apap.Navigation.Tests;

public sealed class RouteGuidanceTests
{
    [Theory]
    [InlineData(60, 0, 0)]
    [InlineData(0, 60, 90)]
    [InlineData(-60, 0, 180)]
    [InlineData(0, -60, 270)]
    public void UsesEastZeroAndCounterclockwiseWorldHeadings(double x, double y, double degrees)
    {
        var guidance = CreateGuidance(targetX: x, targetY: y);

        var decision = Tick(guidance, 0, 0, heading: degrees);

        Assert.Equal(degrees, decision.DesiredHeadingDegrees);
        Assert.Equal(20, decision.DistanceMeters);
    }

    [Theory]
    [InlineData(359, 1)]
    [InlineData(1, -1)]
    [InlineData(180, -180)]
    [InlineData(719, 1)]
    [InlineData(-719, -1)]
    public void WrapsTheShortestSignedHeadingError(double heading, double turn)
    {
        var decision = Tick(CreateGuidance(), 0, 0, heading: heading);

        Assert.Equal(turn, decision.HeadingErrorDegrees);
    }

    [Fact]
    public void UsesTheForwardLookAheadCircleIntersectionOnTheCurrentLeg()
    {
        var route = Route(new("start", 0, 0, 1), new("via", 300, 0, 7), new("end", 300, 300, 1));
        var guidance = new RouteGuidance(route, 1, new(300, 300), TimeSpan.Zero);

        var decision = Tick(guidance, 0, 120, y: 39.6, speed: 20, forwardHeld: true);

        // At 20 m/s the radius is capped at 22 m. The circle intersection is 17.6 m ahead and 13.2 m south.
        Assert.Equal(323.13010235, decision.DesiredHeadingDegrees!.Value, precision: 6);
        Assert.Equal(61.43484353, decision.DistanceMeters!.Value, precision: 6);
    }

    [Fact]
    public void FallsBackToAimingDirectlyAtTheTargetForZeroLengthLegs()
    {
        var route = Route(new("start", 0, 0, 1), new("end", 0, 0, 1));
        var guidance = new RouteGuidance(route, 1, new(50, 0), TimeSpan.Zero);

        var decision = Tick(guidance, 0, 0, y: 30, heading: 270);

        Assert.Equal(270, decision.DesiredHeadingDegrees);
        Assert.Equal(10, decision.DistanceMeters);
    }

    [Fact]
    public void RequiresVerifiedAlignmentToSettleBeforeConsideringForwardMovement()
    {
        var guidance = CreateGuidance();

        Assert.Equal(GuidanceIntent.Align, Tick(guidance, 0, 0, heading: 5).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 100, 0, heading: 4).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 249, 0, heading: 0).Intent);
        Assert.Equal(GuidanceIntent.AdvanceCandidate, Tick(guidance, 250, 0, heading: 0).Intent);
    }

    [Fact]
    public void DeliveryDelayDoesNotCountAsAlignedObservationTime()
    {
        var guidance = CreateGuidance();
        Tick(guidance, 100, 0);
        var delayed = guidance.Tick(At(250), new(new(0, 0), 0, At(101), PositionSource.Sift), new(0, At(101), true));
        Assert.Equal(GuidanceIntent.NoForwardPermit, delayed.Intent);
    }

    [Fact]
    public void AnInvalidPairRevokesAPreviousAdvanceCandidate()
    {
        var guidance = CreateGuidance();
        Tick(guidance, 0, 0);
        Assert.Equal(GuidanceIntent.AdvanceCandidate, Tick(guidance, 150, 0).Intent);

        var rejected = guidance.Tick(At(200), new(new(0, 0), 0, At(200), PositionSource.Sift), heading: null);

        Assert.Equal(GuidanceIntent.NoForwardPermit, rejected.Intent);
        Assert.Null(rejected.DesiredHeadingDegrees);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 210, 0).Intent);
    }

    [Theory]
    [InlineData(300, 100, 101)] // Duplicate position.
    [InlineData(300, 101, 100)] // Duplicate heading.
    [InlineData(300, 99, 101)] // Older position.
    [InlineData(300, 101, 99)] // Older heading.
    [InlineData(300, 301, 101)] // Future position.
    [InlineData(300, 101, 301)] // Future heading.
    [InlineData(1000, 1000, 399)] // Stale heading.
    public void RejectsDuplicateOutOfOrderFutureOrStaleObservations(int now, int positionAt, int headingAt)
    {
        var guidance = CreateGuidance();
        Tick(guidance, 100, 0);

        var decision = guidance.Tick(At(now), new(new(0, 0), 1, At(positionAt), PositionSource.Sift),
            new(45, At(headingAt), true));

        Assert.Equal(GuidanceIntent.NoForwardPermit, decision.Intent);
        Assert.Null(decision.PositionCapturedAt);
        Assert.Null(decision.HeadingCapturedAt);
    }

    [Fact]
    public void RejectsAStalePositionWithAFreshHeading()
    {
        var guidance = CreateGuidance();

        var decision = guidance.Tick(At(1600), new(new(0, 0), 1, At(99), PositionSource.Sift), new(45, At(1600), true));

        Assert.Equal(GuidanceIntent.NoForwardPermit, decision.Intent);
        Assert.Null(decision.DistanceMeters);
    }

    [Fact]
    public void DiscardsObservationsBeforeTheLegStarted()
    {
        var guidance = CreateGuidance(startedAt: 900);

        var decision = guidance.Tick(At(910), new(new(0, 0), 1, At(899), PositionSource.Sift), new(45, At(905), true));

        Assert.Equal(GuidanceIntent.NoForwardPermit, decision.Intent);
        Assert.Null(decision.DistanceMeters);
    }

    [Fact]
    public void RejectsABackwardsEvaluationClock()
    {
        var guidance = CreateGuidance();
        guidance.Tick(At(500), new(new(0, 0), 0, At(100), PositionSource.Sift), new(0, At(100), true));

        var decision = guidance.Tick(At(499), new(new(0, 0), 0, At(499), PositionSource.Sift), new(45, At(499), true));

        Assert.Equal(GuidanceIntent.NoForwardPermit, decision.Intent);
        Assert.Null(decision.PositionCapturedAt);
    }

    [Theory]
    [InlineData(double.NaN, 0, 0, PositionSource.Sift, true)]
    [InlineData(0, double.PositiveInfinity, 0, PositionSource.Sift, true)]
    [InlineData(0, -1, 0, PositionSource.Sift, true)]
    [InlineData(0, 0, double.NegativeInfinity, PositionSource.Sift, true)]
    [InlineData(0, 0, 0, PositionSource.Unverified, true)]
    [InlineData(0, 0, 0, (PositionSource)99, true)]
    [InlineData(0, 0, 0, PositionSource.Sift, false)]
    public void RejectsUnverifiedAndNonFiniteSamples(double x, double speed, double heading, PositionSource source, bool verified)
    {
        var guidance = CreateGuidance();

        var decision = guidance.Tick(At(10), new(new(x, 0), speed, At(10), source), new(heading, At(10), verified));

        Assert.Equal(GuidanceIntent.NoForwardPermit, decision.Intent);
        Assert.Null(decision.HeadingErrorDegrees);
    }

    [Fact]
    public void RejectsNonFiniteDerivedDistance()
    {
        var guidance = CreateGuidance(targetX: double.MaxValue);

        var decision = Tick(guidance, 0, -double.MaxValue);

        Assert.Equal(GuidanceIntent.NoForwardPermit, decision.Intent);
        Assert.Null(decision.DistanceMeters);
    }

    [Fact]
    public void RejectsInvalidDeparture()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RouteGuidance(
            Route(new Waypoint("end", 100, 0, 3)), 0, new(double.NaN, 0), TimeSpan.Zero));
    }

    [Fact]
    public void TransitArrivalNeedsTwoDistinctFreshFixesSpanningAtLeast150Milliseconds()
    {
        var guidance = CreateGuidance(transit: true);

        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 0, 99).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 149, 100, source: PositionSource.DenseNcc).Intent);

        var arrival = Tick(guidance, 150, 101, source: PositionSource.SpectralDense);

        Assert.Equal(GuidanceIntent.AtTarget, arrival.Intent);
        Assert.Equal(At(150), arrival.PositionCapturedAt);
    }

    [Fact]
    public void TransitArrivalExcludesExpiredAndReplayedFixes()
    {
        var guidance = CreateGuidance(transit: true);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 0, 100).Intent);

        var replay = guidance.Tick(At(200), new(new(100, 0), 0, At(0), PositionSource.Sift), new(0, At(200), true));

        Assert.Equal(GuidanceIntent.NoForwardPermit, replay.Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 1501, 100).Intent);
        Assert.Equal(GuidanceIntent.AtTarget, Tick(guidance, 1651, 100).Intent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StoppedEndpointProofNeedsThreeStableFixesSpanningAtLeast350Milliseconds(bool mustReach)
    {
        var guidance = CreateGuidance(transit: mustReach, mustReach: mustReach);

        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 0, 100).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 50, 100).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 200, 101).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 399, 100).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 400, 100).Intent);
        Assert.Equal(GuidanceIntent.AtTarget, Tick(guidance, 750, 101).Intent);
    }

    [Fact]
    public void EndpointMovementInvalidatesPreviouslyCollectedStationaryFixes()
    {
        var guidance = CreateGuidance();
        Tick(guidance, 0, 100);
        Tick(guidance, 50, 100);
        Tick(guidance, 200, 100);

        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 400, 100, forwardHeld: true).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 450, 100, speed: 0.81).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 500, 100).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 550, 100).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 700, 100).Intent);
        Assert.Equal(GuidanceIntent.AtTarget, Tick(guidance, 900, 100).Intent);
    }

    [Fact]
    public void EndpointFixesTooFarApartCannotConfirmArrival()
    {
        var guidance = CreateGuidance();
        Tick(guidance, 0, 100);
        Tick(guidance, 50, 95);
        Tick(guidance, 200, 105);

        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 400, 100).Intent);
    }

    [Fact]
    public void ActionWaypointWaitsForFixesAfterStopping()
    {
        var action = new RouteAction("action", RouteActionKind.Dismount);
        var route = Route(new Waypoint("action", 100, 0, 3) { Actions = [action] }, new("end", 300, 0, 3));
        var guidance = new RouteGuidance(route, 0, new(0, 0), TimeSpan.Zero);

        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 0, 100, forwardHeld: true).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 150, 100, forwardHeld: true).Intent);
        Assert.Equal(GuidanceIntent.NoForwardPermit, Tick(guidance, 200, 100).Intent);
        Assert.Equal(GuidanceIntent.AtTarget, Tick(guidance, 350, 100).Intent);
    }

    private static RouteGuidance CreateGuidance(double targetX = 100, double targetY = 0, bool transit = false,
        bool mustReach = false, int startedAt = 0)
    {
        var waypoint = new Waypoint("target", targetX, targetY, 3) { MustReach = mustReach };
        var route = transit ? Route(waypoint, new Waypoint("end", 300, 0, 3)) : Route(waypoint);
        return new(route, 0, new(0, 0), At(startedAt));
    }

    private static RoutePlan Route(params Waypoint[] waypoints) => new("route", "map", 3, waypoints);

    private static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    private static GuidanceDecision Tick(RouteGuidance guidance, int milliseconds, double x, double y = 0,
        double heading = 0, double speed = 0, bool forwardHeld = false, PositionSource source = PositionSource.Sift)
    {
        var time = At(milliseconds);
        return guidance.Tick(time, new(new(x, y), speed, time, source), new(heading, time, true), forwardHeld);
    }
}
