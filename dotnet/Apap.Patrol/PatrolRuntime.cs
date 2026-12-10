using System.Threading.Channels;

namespace Apap.Patrol;

/// <summary>Capture workers obtain this identity before acquiring frames numbered within this window.</summary>
public readonly record struct ObservationScope(Guid RunId, Guid WindowId);

public sealed record PatrolRuntimeState(Guid? RunId, RoutePlan? Route, PatrolSnapshot Patrol, TimeSpan Elapsed);

public sealed record PatrolCommandResult(bool Ok, PatrolRuntimeState State, string? Error = null);

/// <summary>Serializes commands and observations for one patrol session at a time.</summary>
public sealed class PatrolRuntime(TimeProvider clock)
{
    private readonly object _sync = new();
    private readonly HashSet<Channel<PatrolRuntimeState>> _subscribers = [];
    private RoutePlan? _selected;
    private Run? _run;

    public PatrolRuntimeState State { get { lock (_sync) return ReadState(); } }
    public ObservationScope? CaptureScope { get { lock (_sync) return _run?.Scope; } }
    public int SubscriberCount { get { lock (_sync) return _subscribers.Count; } }

    public PatrolCommandResult Select(RoutePlan route)
    {
        ArgumentNullException.ThrowIfNull(route);
        lock (_sync)
        {
            if (IsActive())
                return Failure("请先停止当前巡航再切换航线。");

            _selected = route;
            return new PatrolCommandResult(true, ReadState());
        }
    }

    public PatrolCommandResult Start(string? mapId = null, string? routeId = null)
    {
        lock (_sync)
        {
            if (IsActive())
                return Failure("已有巡航在运行或暂停中。");
            if (_selected is null)
                return Failure("请先选择一条航线。");
            if ((mapId is not null || routeId is not null) && (_selected.MapId != mapId || _selected.Id != routeId))
                return Failure("航线选择已改变，请重新选择再启动。");

            var run = new Run(_selected);
            if (!run.Session.Start())
                return Failure("该航线包含传送、陆行或航点动作，当前模拟引擎无法执行。");

            _run = run;
            BeginCapture(run);
            return new PatrolCommandResult(true, Publish());
        }
    }

    public PatrolCommandResult Pause() => Change(static session => session.Pause(), "当前没有运行中的巡航。");

    public PatrolCommandResult Resume() => Change(static session => session.Resume(), "当前没有已暂停的巡航。");

    public PatrolCommandResult Stop() => Change(static session => session.Stop(), "当前没有需要停止的巡航。");

    /// <summary>Returns whether a frame from the current capture window reached the current waypoint.</summary>
    public bool Observe(ObservationScope scope, VerifiedPose pose)
    {
        lock (_sync)
        {
            if (_run is null || _run.Scope != scope || !_run.Session.Observe(pose))
                return false;

            if (_run.Session.Snapshot.Phase == PatrolPhase.Completed)
                EndCapture(_run);
            Publish();
            return true;
        }
    }

    public PatrolSubscription Subscribe()
    {
        var channel = Channel.CreateBounded<PatrolRuntimeState>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });

        lock (_sync)
        {
            _subscribers.Add(channel);
            channel.Writer.TryWrite(ReadState());
        }

        return new PatrolSubscription(channel.Reader, () => Unsubscribe(channel));
    }

    private void Unsubscribe(Channel<PatrolRuntimeState> channel)
    {
        lock (_sync)
        {
            if (_subscribers.Remove(channel))
                channel.Writer.TryComplete();
        }
    }

    private PatrolCommandResult Change(Func<PatrolSession, bool> change, string error)
    {
        lock (_sync)
        {
            if (_run is null || !change(_run.Session))
                return Failure(error);

            if (_run.Session.Snapshot.Phase == PatrolPhase.Running)
                BeginCapture(_run);
            else
                EndCapture(_run);

            return new PatrolCommandResult(true, Publish());
        }
    }

    private bool IsActive() => _run?.Session.Snapshot.Phase is PatrolPhase.Running or PatrolPhase.Paused;

    private PatrolCommandResult Failure(string error) => new(false, ReadState(), error);

    private void BeginCapture(Run run)
    {
        run.Session.ResetFrameSequence();
        run.Scope = new ObservationScope(run.Id, Guid.NewGuid());
        run.RunningSince = clock.GetTimestamp();
    }

    private void EndCapture(Run run)
    {
        if (run.RunningSince is long since)
            run.Elapsed += clock.GetElapsedTime(since);
        run.RunningSince = null;
        run.Scope = null;
    }

    private PatrolRuntimeState ReadState()
    {
        if (_run is null)
            return new PatrolRuntimeState(null, null, new PatrolSnapshot(PatrolPhase.Ready, 0, null), TimeSpan.Zero);

        var elapsed = _run.Elapsed;
        if (_run.RunningSince is long since)
            elapsed += clock.GetElapsedTime(since);
        return new PatrolRuntimeState(_run.Id, _run.Route, _run.Session.Snapshot, elapsed);
    }

    private PatrolRuntimeState Publish()
    {
        var snapshot = ReadState();
        foreach (var channel in _subscribers)
            channel.Writer.TryWrite(snapshot);
        return snapshot;
    }

    private sealed class Run(RoutePlan route)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public RoutePlan Route { get; } = route;
        public PatrolSession Session { get; } = new(route);
        public ObservationScope? Scope { get; set; }
        public long? RunningSince { get; set; }
        public TimeSpan Elapsed { get; set; }
    }
}

public sealed class PatrolSubscription : IDisposable
{
    private readonly Action _close;

    internal PatrolSubscription(ChannelReader<PatrolRuntimeState> states, Action close)
    {
        States = states;
        _close = close;
    }

    public ChannelReader<PatrolRuntimeState> States { get; }

    public void Dispose() => _close();
}
