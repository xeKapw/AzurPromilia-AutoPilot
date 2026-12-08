namespace Apap.Patrol.Tests;

public sealed class PatrolRuntimeTests
{
    private static readonly RoutePlan Route = new("flight", "valley", 2,
        [new Waypoint("start", 0, 0, 1), new Waypoint("finish", 10, 0, 1)]);

    [Fact]
    public void ResumingInvalidatesCaptureStartedBeforePause()
    {
        var runtime = new PatrolRuntime(TimeProvider.System);
        Assert.True(runtime.Select(Route).Ok);
        Assert.True(runtime.Start().Ok);
        var original = Assert.IsType<ObservationScope>(runtime.CaptureScope);
        Assert.True(runtime.Observe(original, new VerifiedPose(10, 0, 0)));
        Assert.True(runtime.Pause().Ok);
        Assert.Null(runtime.CaptureScope);
        Assert.True(runtime.Resume().Ok);
        var resumed = Assert.IsType<ObservationScope>(runtime.CaptureScope);

        Assert.Equal(original.RunId, resumed.RunId);
        Assert.NotEqual(original, resumed);
        Assert.False(runtime.Observe(original, new VerifiedPose(100, 10, 0)));
        Assert.Equal(1, runtime.State.Patrol.ReachedWaypoints);
        Assert.True(runtime.Observe(resumed, new VerifiedPose(1, 10, 0)));
    }

    [Fact]
    public void OldRunCannotPublishToAReplacementRun()
    {
        var runtime = new PatrolRuntime(TimeProvider.System);
        runtime.Select(Route);
        runtime.Start();
        var old = Assert.IsType<ObservationScope>(runtime.CaptureScope);
        runtime.Stop();
        runtime.Start();
        var current = Assert.IsType<ObservationScope>(runtime.CaptureScope);

        Assert.NotEqual(old.RunId, current.RunId);
        Assert.False(runtime.Observe(old, new VerifiedPose(9, 0, 0)));
        Assert.Equal(0, runtime.State.Patrol.ReachedWaypoints);
    }

    [Fact]
    public void RejectsStartForASelectionThatChanged()
    {
        var runtime = new PatrolRuntime(TimeProvider.System);
        runtime.Select(Route);

        Assert.False(runtime.Start("valley", "other").Ok);
        Assert.Equal(PatrolPhase.Ready, runtime.State.Patrol.Phase);
        Assert.True(runtime.Start("valley", "flight").Ok);
        Assert.False(runtime.Select(Route).Ok);
        Assert.False(runtime.Start("valley", "flight").Ok);
    }

    [Fact]
    public void ProgressEventsUseLatestStateAndRemoveClosedSubscriber()
    {
        var runtime = new PatrolRuntime(TimeProvider.System);
        using var subscription = runtime.Subscribe();

        Assert.Equal(1, runtime.SubscriberCount);
        runtime.Select(Route);
        runtime.Start();
        var scope = Assert.IsType<ObservationScope>(runtime.CaptureScope);
        runtime.Observe(scope, new VerifiedPose(1, 0, 0));
        runtime.Observe(scope, new VerifiedPose(2, 10, 0));

        Assert.True(subscription.States.TryRead(out var latest));
        Assert.Equal(PatrolPhase.Completed, latest!.Patrol.Phase);
        Assert.Equal(2, latest.Patrol.ReachedWaypoints);
        Assert.Null(runtime.CaptureScope);
        subscription.Dispose();
        Assert.Equal(0, runtime.SubscriberCount);
    }
}
