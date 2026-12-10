namespace Apap.Patrol.Tests;

public sealed class PatrolSessionTests
{
    private static PatrolSession CreateSession() => new(new RoutePlan(
        "forest-flight", "sprout-valley", 2.5,
        [new("start", 0, 0, 2), new("end", 25, -5, 1)]));

    [Fact]
    public void AdvancesInOrderUsingArrivalRadiusInMeters()
    {
        var session = CreateSession();

        Assert.Equal(new PatrolSnapshot(PatrolPhase.Ready, 0, "start"), session.Snapshot);
        Assert.True(session.Start());
        Assert.False(session.Observe(new VerifiedPose(1, 25, -5)));
        Assert.False(session.Observe(new VerifiedPose(2, 5.1, 0)));
        Assert.True(session.Observe(new VerifiedPose(3, 3, 4)));
        Assert.Equal(new PatrolSnapshot(PatrolPhase.Running, 1, "end"), session.Snapshot);
        Assert.True(session.Observe(new VerifiedPose(4, 27.5, -5)));
        Assert.Equal(new PatrolSnapshot(PatrolPhase.Completed, 2, null), session.Snapshot);
        Assert.False(session.Start());
        Assert.False(session.Observe(new VerifiedPose(5, 25, -5)));
    }

    [Fact]
    public void OneObservationCanOnlyReachOneWaypoint()
    {
        var session = new PatrolSession(new RoutePlan("route", "map", 1,
            [new("a", 0, 0, 2), new("b", 0, 0, 2)]));
        session.Start();

        Assert.True(session.Observe(new VerifiedPose(4, 0, 0)));
        Assert.False(session.Observe(new VerifiedPose(4, 0, 0)));
        Assert.Equal("b", session.Snapshot.TargetWaypointId);
        Assert.True(session.Observe(new VerifiedPose(5, 0, 0)));
        Assert.Equal(PatrolPhase.Completed, session.Snapshot.Phase);
    }

    [Fact]
    public void PauseRejectsProgressAndResumeRejectsPreviouslySeenFrames()
    {
        var session = CreateSession();
        session.Start();
        session.Pause();

        Assert.False(session.Observe(new VerifiedPose(10, 0, 0)));
        Assert.Equal(new PatrolSnapshot(PatrolPhase.Paused, 0, "start"), session.Snapshot);
        Assert.True(session.Resume());
        Assert.False(session.Observe(new VerifiedPose(10, 0, 0)));
        Assert.False(session.Observe(new VerifiedPose(9, 0, 0)));
        Assert.True(session.Observe(new VerifiedPose(11, 0, 0)));
    }

    [Fact]
    public void ANewerFrameOutsideRadiusPreventsOutOfOrderArrival()
    {
        var session = CreateSession();
        session.Start();

        Assert.False(session.Observe(new VerifiedPose(5, 50, 50)));
        Assert.False(session.Observe(new VerifiedPose(4, 0, 0)));
        Assert.Equal("start", session.Snapshot.TargetWaypointId);
    }

    [Fact]
    public void RejectsInvalidPositionsAndKeepsStopTerminal()
    {
        var session = CreateSession();
        Assert.False(session.Pause());
        Assert.False(session.Resume());
        session.Start();

        Assert.False(session.Observe(new VerifiedPose(-1, 0, 0)));
        Assert.False(session.Observe(new VerifiedPose(1, double.NaN, 0)));
        Assert.True(session.Observe(new VerifiedPose(2, 0, 0)));
        Assert.True(session.Pause());
        Assert.True(session.Stop());
        Assert.False(session.Resume());
        Assert.False(session.Observe(new VerifiedPose(3, 25, -5)));
        Assert.Equal(new PatrolSnapshot(PatrolPhase.Stopped, 1, null), session.Snapshot);
    }
}
