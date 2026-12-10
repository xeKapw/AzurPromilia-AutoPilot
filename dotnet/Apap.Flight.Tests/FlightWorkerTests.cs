using System.Threading.Channels;
using Apap.Input;
using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight.Tests;

public sealed class FlightWorkerTests
{
    [Fact]
    public async Task ReleasesForwardWhilePerceptionIsWaitingForItsNextFrame()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var platform = new TestPlatform();
        var clock = new TestClock();
        var route = new RoutePlan("route", "map", 1, [new("finish", 100, 0, 1)]);
        var worker = new FlightWorker(route, new GroundPoint(0, 0), platform, clock);
        var run = worker.RunAsync(timeout.Token);

        foreach (var timestamp in new long[] { 25, 200 })
        {
            await platform.ReadRequested.Reader.ReadAsync(timeout.Token);
            clock.Now = timestamp;
            await platform.Frames.Writer.WriteAsync(new FlightPose(timestamp, new GroundPoint(0, 0), 0, PositionSource.Sift, 0), timeout.Token);
        }
        await platform.ReadRequested.Reader.ReadAsync(timeout.Token);
        Assert.True(await platform.Keys.Reader.ReadAsync(timeout.Token));

        clock.Now = 750;
        Assert.False(await platform.Keys.Reader.ReadAsync(timeout.Token));
        await timeout.CancelAsync();
        var result = await run;
        Assert.Equal(FlightPhase.Stopped, result.Decision.Phase);
        Assert.True(result.AllKeysReleased);
    }

    [Fact]
    public async Task TerminalWorkerRetainsOwnershipOfKeysWithUnconfirmedReleases()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var platform = new TestPlatform();
        var clock = new TestClock();
        var route = new RoutePlan("route", "map", 1, [new("finish", 100, 0, 1)]);
        var worker = new FlightWorker(route, new GroundPoint(0, 0), platform, clock);
        var run = worker.RunAsync(timeout.Token);
        foreach (var timestamp in new long[] { 25, 200 })
        {
            await platform.ReadRequested.Reader.ReadAsync(timeout.Token);
            clock.Now = timestamp;
            await platform.Frames.Writer.WriteAsync(new FlightPose(timestamp, new GroundPoint(0, 0), 0, PositionSource.Sift, 0), timeout.Token);
        }
        Assert.True(await platform.Keys.Reader.ReadAsync(timeout.Token));
        platform.ReleaseAcknowledged = false;
        await timeout.CancelAsync();

        Assert.False((await run).AllKeysReleased);
        platform.ReleaseAcknowledged = true;
        Assert.True(worker.RetryKeyRelease());
        Assert.True(worker.State.AllKeysReleased);
    }

    [Fact]
    public async Task FailedWaypointRequestDoesNotAdvanceOrReissueTheRequest()
    {
        var route = new RoutePlan("route", "map", 1, [new("start", 0, 0, 1)],
            departure: new DepartureReference(DepartureKind.Teleport, 0, 0));
        var platform = new TestPlatform();
        var worker = new FlightWorker(route, new GroundPoint(0, 0), platform);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var result = await worker.RunAsync(timeout.Token);

        Assert.Equal(FlightPhase.Failed, result.Decision.Phase);
        Assert.Equal(1, platform.RequestsExecuted);
        Assert.True(result.AllKeysReleased);
        Assert.False(platform.Keys.Reader.TryRead(out _));
    }

    [Fact]
    public async Task WaitingForWindowInputNeverDispatchesADeparture()
    {
        var route = new RoutePlan("route", "map", 1, [new("start", 0, 0, 1)],
            departure: new DepartureReference(DepartureKind.Teleport, 0, 0));
        var platform = new TestPlatform { CanSend = false };
        var worker = new FlightWorker(route, new GroundPoint(0, 0), platform);
        using var cancellation = new CancellationTokenSource();

        var run = worker.RunAsync(cancellation.Token);
        Assert.Equal(0, platform.RequestsExecuted);
        Assert.Equal(FlightHoldReason.InputUnavailable, worker.State.HoldReason);

        await cancellation.CancelAsync();
        var stopped = await run;
        Assert.Equal(FlightPhase.Stopped, stopped.Decision.Phase);
        Assert.Equal(0, platform.RequestsExecuted);
    }

    [Fact]
    public async Task DispatchesThePendingDepartureAfterWindowInputReturns()
    {
        var route = new RoutePlan("route", "map", 1, [new("start", 0, 0, 1)],
            departure: new DepartureReference(DepartureKind.Teleport, 0, 0));
        var platform = new TestPlatform { CanSend = false };
        var worker = new FlightWorker(route, new GroundPoint(0, 0), platform);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));

        var run = worker.RunAsync(timeout.Token);
        Assert.Equal(FlightHoldReason.InputUnavailable, worker.State.HoldReason);
        platform.CanSend = true;

        Assert.Equal(FlightPhase.Failed, (await run).Decision.Phase);
        Assert.Equal(1, platform.RequestsExecuted);
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
        public override long TimestampFrequency => 1_000;
    }

    private sealed class TestPlatform : IFlightPlatform
    {
        public Channel<FlightPose?> Frames { get; } = Channel.CreateUnbounded<FlightPose?>();
        public Channel<bool> ReadRequested { get; } = Channel.CreateUnbounded<bool>();
        public Channel<bool> Keys { get; } = Channel.CreateUnbounded<bool>();
        public int RequestsExecuted { get; private set; }
        public bool CanSend { get; set; } = true;
        public bool ReleaseAcknowledged { get; set; } = true;
        public bool TryAlign(double headingErrorDegrees) => true;
        public bool TrySend(MovementKey key, bool down)
        {
            Keys.Writer.TryWrite(down);
            return down || ReleaseAcknowledged;
        }

        public ValueTask<FlightPose?> ReadPoseAsync(CancellationToken cancellationToken)
        {
            ReadRequested.Writer.TryWrite(true);
            return Frames.Reader.ReadAsync(cancellationToken);
        }

        public ValueTask<FlightRequestReceipt> ExecuteAsync(FlightRequest request, Func<long, TimeSpan> toFlightTime,
            CancellationToken cancellationToken)
        {
            RequestsExecuted++;
            return ValueTask.FromResult(new FlightRequestReceipt(false));
        }
    }
}
