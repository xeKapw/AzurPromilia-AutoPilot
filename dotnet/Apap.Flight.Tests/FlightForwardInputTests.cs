using Apap.Input;
using Apap.Navigation;
using Apap.Patrol;

namespace Apap.Flight.Tests;

public sealed class FlightForwardInputTests
{
    [Fact]
    public void HoldsForwardOnlyForFreshAlignedFlightFramesAndReleasesOnOldFrame()
    {
        var clock = new ManualClock();
        var transport = new RecordingTransport();
        var route = new RoutePlan("route", "map", 1, [new("end", 100, 0, 1)]);
        var flight = new FlightSequence(route, new GroundPoint(0, 0), TimeSpan.Zero);
        var forward = new FlightForwardInput(flight, transport, TimeSpan.FromMilliseconds(400), clock);

        Assert.False(forward.Apply(Tick(flight, clock, forward, 25), TimeSpan.FromSeconds(1)));
        Assert.True(forward.Apply(Tick(flight, clock, forward, 200), TimeSpan.FromSeconds(1)));
        Assert.True(forward.Apply(Tick(flight, clock, forward, 300), TimeSpan.FromSeconds(1)));
        Assert.Equal(new[] { (MovementKey.W, true) }, transport.Events);
        Assert.False(forward.AllKeysReleased);

        var queued = Tick(flight, clock, forward, 310);
        var stale = flight.Tick(TimeSpan.FromMilliseconds(320), Position(TimeSpan.FromMilliseconds(200)),
            new HeadingSample(0, TimeSpan.FromMilliseconds(200), true));
        Assert.False(forward.Apply(stale, TimeSpan.FromSeconds(1)));
        Assert.False(forward.Apply(queued, TimeSpan.FromSeconds(1)));
        Assert.Equal(new[] { (MovementKey.W, true), (MovementKey.W, false) }, transport.Events);
        Assert.True(forward.AllKeysReleased);
    }

    [Fact]
    public void IndependentSafetyCheckStopsForwardWhenCameraEvidenceExpires()
    {
        var clock = new ManualClock();
        var transport = new RecordingTransport();
        var flight = new FlightSequence(new RoutePlan("route", "map", 1, [new("end", 100, 0, 1)]),
            new GroundPoint(0, 0), TimeSpan.Zero);
        var forward = new FlightForwardInput(flight, transport, TimeSpan.FromSeconds(2), clock);
        forward.Apply(Tick(flight, clock, forward, 50), TimeSpan.FromSeconds(1));
        Assert.True(forward.Apply(Tick(flight, clock, forward, 220), TimeSpan.FromSeconds(1)));

        clock.Now = 10_820;
        Assert.False(forward.CheckSafety());
        Assert.True(forward.Stop());
        Assert.Equal(new[] { (MovementKey.W, true), (MovementKey.W, false) }, transport.Events);
    }

    [Fact]
    public void RejectsUnboundDecisionsAndAHeadingFromTheFuture()
    {
        var clock = new ManualClock();
        var transport = new RecordingTransport();
        var flight = new FlightSequence(new RoutePlan("route", "map", 1, [new("end", 100, 0, 1)]),
            new GroundPoint(0, 0), TimeSpan.Zero);
        var forward = new FlightForwardInput(flight, transport, TimeSpan.FromMilliseconds(400), clock);
        Tick(flight, clock, forward, 25);
        var candidate = Tick(flight, clock, forward, 200);
        Assert.False(forward.Apply(candidate with { }, TimeSpan.FromSeconds(1)));
        var later = flight.Tick(TimeSpan.FromMilliseconds(350), Position(TimeSpan.FromMilliseconds(210)),
            new HeadingSample(0, TimeSpan.FromMilliseconds(350), true));
        Assert.Equal(GuidanceIntent.AdvanceCandidate, later.Guidance.Intent);
        clock.Now = 10_215;
        Assert.False(forward.Apply(later, TimeSpan.FromSeconds(1)));
        Assert.Empty(transport.Events);
    }

    [Fact]
    public void ReportsWhenAnExpiredLeaseStillOwesAKeyUp()
    {
        var clock = new ManualClock();
        var transport = new RecordingTransport { ReleaseAcknowledged = false };
        var flight = new FlightSequence(new RoutePlan("route", "map", 1, [new("end", 100, 0, 1)]),
            new GroundPoint(0, 0), TimeSpan.Zero);
        var forward = new FlightForwardInput(flight, transport, TimeSpan.FromMilliseconds(400), clock);
        forward.Apply(Tick(flight, clock, forward, 25), TimeSpan.FromSeconds(1));
        Assert.True(forward.Apply(Tick(flight, clock, forward, 200), TimeSpan.FromSeconds(1)));

        clock.Now = 10_600;
        Assert.False(forward.CheckSafety());
        Assert.False(forward.AllKeysReleased);
        transport.ReleaseAcknowledged = true;
        Assert.False(forward.CheckSafety());
        Assert.True(forward.AllKeysReleased);
    }

    private static FlightDecision Tick(FlightSequence flight, ManualClock clock, FlightForwardInput input, int milliseconds)
    {
        clock.Now = 10_000 + milliseconds;
        var captured = input.ToFlightTime(clock.GetTimestamp());
        return flight.Tick(captured, Position(captured), new HeadingSample(0, captured, true));
    }

    private static PositionSample Position(TimeSpan captured) => new(new GroundPoint(0, 0), 0, captured, PositionSource.Sift);

    private sealed class ManualClock : TimeProvider
    {
        public long Now { get; set; } = 10_000;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1000;
    }

    private sealed class RecordingTransport : IMovementInputTransport
    {
        public List<(MovementKey, bool)> Events { get; } = [];
        public bool ReleaseAcknowledged { get; set; } = true;
        public bool TrySend(MovementKey key, bool down)
        {
            Events.Add((key, down));
            return down || ReleaseAcknowledged;
        }
    }
}
