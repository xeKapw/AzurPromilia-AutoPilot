using Apap.Input;

namespace Apap.Input.Tests;

public sealed class MovementInputTests
{
    [Fact]
    public void RepeatedPressAndReleaseSendExactlyOnePair()
    {
        var fixture = new Fixture();
        var lease = fixture.Begin();

        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        Assert.True(fixture.Input.TryRelease(lease, MovementKey.W));
        Assert.True(fixture.Input.TryRelease(lease, MovementKey.W));
        Assert.True(fixture.Input.End(lease));

        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Theory]
    [InlineData(1000, 1000)]
    [InlineData(999, 1000)]
    [InlineData(1100, 750)]
    [InlineData(1100, 749)]
    [InlineData(1100, 1001)]
    [InlineData(1100, long.MinValue)]
    public void ExpiredDeadlineAndStaleOrFutureEvidenceAreDeniedAtAdmission(long deadline, long evidence)
    {
        var fixture = new Fixture();

        Assert.Null(fixture.Input.TryBegin(deadline, evidence));
        Assert.Empty(fixture.Transport.Events);
    }

    [Theory]
    [InlineData(1100)]
    [InlineData(1101)]
    public void WatchdogReleasesEveryHeldKeyOnceAtOrAfterDeadline(long observedAt)
    {
        var fixture = new Fixture();
        var lease = fixture.Begin(deadline: 1100);
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        Assert.True(fixture.Input.TryPress(lease, MovementKey.Space));
        fixture.Clock.Now = 1099;
        Assert.True(fixture.Input.CheckSafety());
        fixture.Clock.Now = observedAt;

        Assert.False(fixture.Input.CheckSafety());
        Assert.False(fixture.Input.TryPress(lease, MovementKey.D));
        Assert.False(fixture.Input.End(lease));
        Assert.False(fixture.Input.CheckSafety());
        Assert.Equal([(MovementKey.W, true), (MovementKey.Space, true),
            (MovementKey.W, false), (MovementKey.Space, false)], fixture.Transport.Events);
    }

    [Fact]
    public void PressChecksExpiryWithoutWaitingForWatchdog()
    {
        var fixture = new Fixture();
        var lease = fixture.Begin(deadline: 1100);
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        fixture.Clock.Now = 1100;

        Assert.False(fixture.Input.TryPress(lease, MovementKey.Space));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Fact]
    public void HeartbeatUsesEvidenceTimestampAndCannotReviveAtItsExpiry()
    {
        var fixture = new Fixture();
        var lease = fixture.Begin();
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        fixture.Clock.Now = 1200;
        Assert.True(fixture.Input.TryHeartbeat(lease, 1150));
        fixture.Clock.Now = 1300;
        Assert.False(fixture.Input.TryHeartbeat(lease, 1150));
        Assert.False(fixture.Input.TryHeartbeat(lease, 1149));
        fixture.Clock.Now = 1399;
        Assert.True(fixture.Input.CheckSafety());
        fixture.Clock.Now = 1400;

        Assert.False(fixture.Input.TryHeartbeat(lease, 1400));
        Assert.False(fixture.Input.TryPress(lease, MovementKey.D));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Fact]
    public void FreshHeartbeatCannotExtendAbsoluteLeaseDeadline()
    {
        var fixture = new Fixture();
        var lease = fixture.Begin(deadline: 1100);
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        fixture.Clock.Now = 1099;
        Assert.True(fixture.Input.TryHeartbeat(lease, 1099));
        fixture.Clock.Now = 1100;

        Assert.False(fixture.Input.TryHeartbeat(lease, 1100));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Theory]
    [InlineData(800)]
    [InlineData(1101)]
    public void StaleOrFutureEvidenceRevokesTheCurrentLease(long evidence)
    {
        var fixture = new Fixture();
        var lease = fixture.Begin();
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        fixture.Clock.Now = 1100;

        Assert.False(fixture.Input.TryHeartbeat(lease, evidence));
        Assert.False(fixture.Input.TryPress(lease, MovementKey.D));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Fact]
    public void EndedLeaseOperationsCannotChangeItsSuccessor()
    {
        var fixture = new Fixture();
        var oldLease = fixture.Begin();
        Assert.True(fixture.Input.TryPress(oldLease, MovementKey.W));
        Assert.Null(fixture.Input.TryBegin(3000, 1000));
        Assert.True(fixture.Input.End(oldLease));
        fixture.Clock.Now = 1100;
        Assert.Null(fixture.Input.TryBegin(3000, 1000));
        var current = fixture.Begin();
        Assert.True(fixture.Input.TryPress(current, MovementKey.W));

        Assert.False(fixture.Input.TryHeartbeat(oldLease, long.MaxValue));
        Assert.False(fixture.Input.TryPress(oldLease, MovementKey.A));
        Assert.False(fixture.Input.TryRelease(oldLease, MovementKey.W));
        Assert.False(fixture.Input.End(oldLease));
        Assert.True(fixture.Input.CheckSafety());
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false), (MovementKey.W, true)],
            fixture.Transport.Events);
    }

    [Fact]
    public void CancellationBeforeAdmissionOrWhileHeldBlocksInput()
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture();
        var lease = fixture.Begin(cancellationToken: cancellation.Token);
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        cancellation.Cancel();
        fixture.Clock.Now = 1100;

        Assert.False(fixture.Input.CheckSafety());
        Assert.False(fixture.Input.TryPress(lease, MovementKey.Space));
        Assert.Null(fixture.Input.TryBegin(2000, 1100, cancellation.Token));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiryOrCancellationDuringDownIsCheckedBeforeReturning(bool cancel)
    {
        using var cancellation = new CancellationTokenSource();
        var fixture = new Fixture();
        var lease = fixture.Begin(deadline: 1100, cancellationToken: cancellation.Token);
        fixture.Transport.OnSend = (_, down) =>
        {
            if (down && cancel)
                cancellation.Cancel();
            else if (down)
                fixture.Clock.Now = 1100;
            return true;
        };

        Assert.False(fixture.Input.TryPress(lease, MovementKey.W));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Fact]
    public void StopIsTerminalAndIdempotent()
    {
        var fixture = new Fixture();
        var lease = fixture.Begin();
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));

        Assert.True(fixture.Input.Stop());
        Assert.True(fixture.Input.Stop());
        fixture.Clock.Now = 1100;
        Assert.Null(fixture.Input.TryBegin(2000, 1100));
        Assert.False(fixture.Input.TryPress(lease, MovementKey.Space));
        Assert.Equal([(MovementKey.W, true), (MovementKey.W, false)], fixture.Transport.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnconfirmedDownAttemptsCleanupAndBlocksNewInput(bool throws)
    {
        var fixture = new Fixture();
        var lease = fixture.Begin();
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        fixture.Transport.OnSend = (key, down) =>
        {
            if (key != MovementKey.Space || !down)
                return true;
            return throws ? throw new IOException("Disconnected") : false;
        };

        Assert.False(fixture.Input.TryPress(lease, MovementKey.Space));
        Assert.False(fixture.Input.TryPress(lease, MovementKey.D));
        fixture.Clock.Now = 1100;
        Assert.Null(fixture.Input.TryBegin(2000, 1100));
        Assert.Equal([(MovementKey.W, true), (MovementKey.Space, true),
            (MovementKey.W, false), (MovementKey.Space, false)], fixture.Transport.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedKeyUpKeepsOnlyThatKeyForASeparateCleanupRetry(bool throws)
    {
        var fixture = new Fixture();
        var lease = fixture.Begin();
        Assert.True(fixture.Input.TryPress(lease, MovementKey.W));
        Assert.True(fixture.Input.TryPress(lease, MovementKey.Space));
        fixture.Transport.OnSend = (key, down) =>
        {
            if (key != MovementKey.W || down)
                return true;
            return throws ? throw new IOException("Disconnected") : false;
        };

        Assert.False(fixture.Input.TryRelease(lease, MovementKey.W));
        Assert.Equal([(MovementKey.W, true), (MovementKey.Space, true),
            (MovementKey.W, false), (MovementKey.Space, false)], fixture.Transport.Events);
        Assert.False(fixture.Input.Stop());
        fixture.Transport.OnSend = null;
        Assert.True(fixture.Input.Stop());
        Assert.True(fixture.Input.Stop());
        fixture.Clock.Now = 1100;
        Assert.Null(fixture.Input.TryBegin(2000, 1100));
        Assert.Equal([(MovementKey.W, true), (MovementKey.Space, true),
            (MovementKey.W, false), (MovementKey.Space, false), (MovementKey.W, false),
            (MovementKey.W, false)], fixture.Transport.Events);
    }

    private sealed class Fixture
    {
        public readonly ManualClock Clock = new();
        public readonly RecordingTransport Transport = new();
        public readonly MovementInput Input;

        public Fixture() => Input = new(Transport, TimeSpan.FromMilliseconds(250), Clock);

        public MovementLease Begin(long deadline = 2000, CancellationToken cancellationToken = default)
            => Assert.IsType<MovementLease>(Input.TryBegin(deadline, Clock.Now, cancellationToken));
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Now { get; set; } = 1000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private sealed class RecordingTransport : IMovementInputTransport
    {
        public List<(MovementKey Key, bool Down)> Events { get; } = [];
        public Func<MovementKey, bool, bool>? OnSend { get; set; }

        public bool TrySend(MovementKey key, bool down)
        {
            Events.Add((key, down));
            return OnSend?.Invoke(key, down) ?? true;
        }
    }
}
