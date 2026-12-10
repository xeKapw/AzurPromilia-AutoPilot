using Apap.Input;
using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight.Tests;

public sealed class FlightControlTests
{
    private readonly TestClock _clock = new();
    private readonly Controls _controls = new();

    [Fact]
    public void ReleasesForwardBeforeTurningAndRejectsReplayedFrames()
    {
        var flight = Flight();
        Frame(flight, 25);
        Assert.True(Frame(flight, 200).ForwardHeld);
        var turning = Frame(flight, 260, heading: 30);

        Assert.Equal(GuidanceIntent.Align, turning.Decision.Guidance.Intent);
        Assert.Equal(["W down", "W up", "align -30"], _controls.Events);
        Assert.Equal(FlightHoldReason.NoFreshPose, Frame(flight, 300, captured: 260, heading: 30).HoldReason);
        Assert.Equal(3, _controls.Events.Count);
    }

    [Fact]
    public void WatchdogRevokesForwardOnFocusLossOrExpiredEvidence()
    {
        var flight = Flight();
        Frame(flight, 25);
        Assert.True(Frame(flight, 200).ForwardHeld);

        _controls.CanSend = false;
        Assert.Equal(FlightHoldReason.InputUnavailable, flight.CheckSafety().HoldReason);
        Assert.Equal(["W down", "W up"], _controls.Events);
        _controls.CanSend = true;
        Assert.False(Frame(flight, 220, captured: 190).ForwardHeld);
        Frame(flight, 250);
        Assert.True(Frame(flight, 430).ForwardHeld);

        _clock.Now = 940;
        Assert.Equal(FlightHoldReason.NoFreshPose, flight.CheckSafety().HoldReason);
        Assert.Equal(["W down", "W up", "W down", "W up"], _controls.Events);
    }

    [Fact]
    public void FailedReleaseBlocksTurningAndCanBeRetriedAfterStop()
    {
        var flight = Flight();
        Frame(flight, 25);
        Assert.True(Frame(flight, 200).ForwardHeld);
        _controls.ReleaseAcknowledged = false;
        var failed = Frame(flight, 260, heading: 40);

        Assert.Equal(FlightPhase.Failed, failed.Decision.Phase);
        Assert.Equal(FlightHoldReason.ReleaseUnconfirmed, failed.HoldReason);
        Assert.Equal(["W down", "W up"], _controls.Events);
        Assert.False(flight.Stop().AllKeysReleased);
        _controls.ReleaseAcknowledged = true;
        Assert.True(flight.CheckSafety().AllKeysReleased);
        Assert.DoesNotContain(_controls.Events, entry => entry.StartsWith("align", StringComparison.Ordinal));
    }

    [Fact]
    public void StopsPushingWhenFreshPositionsShowNoProgressUnderForwardInput()
    {
        var flight = Flight();
        Frame(flight, 25);
        Assert.True(Frame(flight, 200).ForwardHeld);
        for (var timestamp = 400; timestamp < 2_200; timestamp += 200)
            Assert.True(Frame(flight, timestamp).ForwardHeld);

        var blocked = Frame(flight, 2_200);

        Assert.Equal(FlightPhase.Failed, blocked.Decision.Phase);
        Assert.Equal(FlightHoldReason.NoProgress, blocked.HoldReason);
        Assert.True(blocked.AllKeysReleased);
        Assert.Equal(["W down", "W up"], _controls.Events);
    }

    [Fact]
    public void StopInvalidatesPendingRequestsEvenWhenReceiptsArriveLater()
    {
        var route = new RoutePlan("route", "map", 1, [new("start", 0, 0, 1)],
            departure: new DepartureReference(DepartureKind.Teleport, 0, 0));
        var flight = new FlightControl(route, new GroundPoint(0, 0), _controls, _clock);
        var transfer = Assert.IsType<FlightRequest>(flight.State.Decision.Request);

        Assert.Equal(FlightPhase.Stopped, flight.Stop().Decision.Phase);
        Assert.False(flight.Confirm(transfer.Id, true, new FlightDepartureFix("map", new GroundPoint(0, 0), true, TimeSpan.Zero)));
        Assert.Empty(_controls.Events);
    }

    private FlightControl Flight() => new(new RoutePlan("route", "map", 1, [new("finish", 100, 0, 1)]),
        new GroundPoint(0, 0), _controls, _clock);

    private FlightControlState Frame(FlightControl flight, long now, double heading = 0, long? captured = null)
    {
        _clock.Now = now;
        return flight.Step(new FlightPose(captured ?? now, new GroundPoint(0, 0), 0, PositionSource.Sift, heading));
    }

    private sealed class TestClock : TimeProvider
    {
        public long Now { get; set; }
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1_000;
    }

    private sealed class Controls : IFlightControls
    {
        public List<string> Events { get; } = [];
        public bool CanSend { get; set; } = true;
        public bool ReleaseAcknowledged { get; set; } = true;

        public bool TrySend(MovementKey key, bool down)
        {
            Events.Add($"{key} {(down ? "down" : "up")}");
            return down || ReleaseAcknowledged;
        }

        public bool TryAlign(double headingErrorDegrees)
        {
            Events.Add(FormattableString.Invariant($"align {headingErrorDegrees}"));
            return true;
        }
    }
}
