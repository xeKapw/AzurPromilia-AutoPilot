using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight.Tests;

public sealed class FlightSequenceTests
{
    [Fact]
    public void RequiresADepartureReceiptAndRunsWaypointActionsInOrder()
    {
        var route = new RoutePlan("route", "map", 1,
            [new("first", 20, 30, 1) { Actions = [new("launch", RouteActionKind.Takeoff), new("up", RouteActionKind.Ascend, 2, AltitudeMode.Stop)] },
                new("last", 35, 30, 1) { ArrivalMode = TravelMode.Ground }],
            departure: new DepartureReference(DepartureKind.Teleport, 20, 30));
        var sequence = new FlightSequence(route, new GroundPoint(0, 0), TimeSpan.Zero);

        var teleport = Assert.IsType<FlightRequest>(sequence.State.Request);
        Assert.Equal(FlightRequestKind.Departure, teleport.Kind);
        Assert.Equal(FlightPhase.Departing, Tick(sequence, 100, 20, 30).Phase);
        Assert.False(sequence.Confirm(teleport.Id, At(110), true));
        Assert.False(sequence.Confirm(teleport.Id, At(90), true, new FlightDepartureFix("other", new GroundPoint(25, 30), true, At(90))));
        Assert.False(sequence.Confirm(teleport.Id, At(90), true, new FlightDepartureFix("map", new GroundPoint(25, 30), true, At(-10))));
        // A Boss/teleport marker identifies the transfer, not the measured landing location.
        Assert.True(sequence.Confirm(teleport.Id, At(90), true, new FlightDepartureFix("map", new GroundPoint(25, 30), true, At(90))));
        var reached = sequence.State;
        Assert.Equal(FlightPhase.ExecutingAction, reached.Phase);
        Assert.Equal(GuidanceIntent.NoForwardPermit, reached.Guidance.Intent);
        var launch = Assert.IsType<FlightRequest>(reached.Request);
        Assert.Equal(RouteActionKind.Takeoff, launch.Action!.Kind);
        Assert.False(sequence.Confirm(teleport.Id, At(410), true));
        Assert.Equal(FlightPhase.ExecutingAction, Tick(sequence, 415, 25, 30).Phase);
        Assert.True(sequence.Confirm(launch.Id, At(410), true));
        var ascend = Assert.IsType<FlightRequest>(sequence.State.Request);
        Assert.Equal(2, ascend.Action!.Seconds);
        Assert.Equal(RouteActionKind.Ascend, ascend.Action.Kind);
        Assert.False(sequence.Confirm(launch.Id, At(420), true));
        Assert.True(sequence.Confirm(ascend.Id, At(420), true));

        Assert.Equal(FlightPhase.FollowingLeg, sequence.State.Phase);
        Assert.Equal(1, sequence.State.WaypointIndex);
        Assert.Equal(TravelMode.Ground, sequence.State.TravelMode);
        Assert.Null(sequence.State.Request);
    }

    [Fact]
    public void FailedActionAndStoppedRunCannotBeResumedByLateReceipts()
    {
        var route = new RoutePlan("route", "map", 1, [new("start", 0, 0, 1)],
            departure: new DepartureReference(DepartureKind.Teleport, 0, 0));
        var failure = new FlightSequence(route, new GroundPoint(1, 0), TimeSpan.Zero);
        var request = failure.State.Request!;
        Assert.True(failure.Confirm(request.Id, At(100), false));
        Assert.Equal(FlightPhase.Failed, failure.State.Phase);
        Assert.False(failure.Confirm(request.Id, At(200), true, new FlightDepartureFix("map", new GroundPoint(0, 0), true, At(200))));

        var stopped = new FlightSequence(route, new GroundPoint(1, 0), TimeSpan.Zero);
        var pending = stopped.State.Request!;
        stopped.Stop();
        Assert.Equal(FlightPhase.Stopped, stopped.State.Phase);
        Assert.False(stopped.Confirm(pending.Id, At(100), true, new FlightDepartureFix("map", new GroundPoint(0, 0), true, At(100))));
        Assert.Null(Tick(stopped, 200, 0, 0).Request);
    }

    [Fact]
    public void DoesNotCompleteFinalLegUntilStationaryEvidenceIsSufficient()
    {
        var route = new RoutePlan("route", "map", 1, [new("end", 4, 3, 1)]);
        var sequence = new FlightSequence(route, new GroundPoint(0, 0), TimeSpan.Zero);
        Assert.Equal(FlightPhase.FollowingLeg, Tick(sequence, 100, 4, 3).Phase);
        Assert.Equal(FlightPhase.FollowingLeg, Tick(sequence, 200, 4, 3).Phase);
        Assert.Equal(FlightPhase.FollowingLeg, Tick(sequence, 400, 4, 3).Phase);
        Assert.Equal(FlightPhase.Completed, Tick(sequence, 650, 4, 3).Phase);
        Assert.Equal(GuidanceIntent.NoForwardPermit, sequence.State.Guidance.Intent);
    }

    private static TimeSpan At(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    private static FlightDecision Tick(FlightSequence session, int now, double x, double y, int? captured = null)
    {
        var timestamp = At(captured ?? now);
        return session.Tick(At(now), new PositionSample(new GroundPoint(x, y), 0, timestamp, PositionSource.Sift),
            new HeadingSample(0, timestamp, true));
    }
}
