namespace Apap.Core;

public enum RunState { Idle, Running, Paused, Stopped, Done, Failed }
public enum StepResult { Continue, Done, Partial, Unavailable, Review }

/// <summary>A new instance owns one round and one goal. All volatile navigation state is reset on resume.</summary>
public interface IActivity : IDisposable
{
    string Label { get; }
    bool RouteBoundary => false;
    string MapId => "";
    int RetryLimit => 0;
    int Count { get; }
    // A control refresh or transient fault only invalidates observations. A user pause
    // can also mean the player moved while the activity did not own the input.
    void Reset(long releasedAt);
    void Resume(long releasedAt) => Reset(releasedAt);
    // A route may be able to re-register locally after manual takeover.
    bool ResumeAfterTakeover => false;
    void RestartRoute(long releasedAt) => Resume(releasedAt);
    ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel);
}

public sealed record ProductionProgress(int? Recipe, int Completed, int Total, int Occupied);
public sealed record SteeringView(double? Degrees, string Source, long CaptureId, long CapturedMs);

public sealed record ProgressView(
    string Status = "task.idle", string Page = "", string Overlay = "",
    int GoalIndex = 0, WorldPoint? Target = null, WorldPoint? Pose = null,
    double? HeadingDeg = null, double? CameraDeg = null, double Confidence = 0,
    WorldPoint[]? Prediction = null, WorldPoint[]? Rejoin = null, int CompletedActions = 0, long WaitUntilMs = 0,
    long PoseMs = 0, bool Mounted = false, bool Flying = false, string? ActiveLine = null, long PoseCapture = 0,
    SpatialFix? Spatial = null, ProductionProgress? MillProgress = null, SteeringView? Steering = null, double? RejoinHeight = null,
    WorldPoint[]? RejoinAreas = null, long PageCapture = 0, long PageMs = 0, CaptureMode PageSource = CaptureMode.Auto,
    HeightObservation? Height = null)
{
    public bool PageCurrent(DeviceStatus device, long now, long since) => device.State == "device.live" &&
        PageCapture != 0 && PageCapture == device.CaptureId && PageSource == device.Capture &&
        PageMs > since && now - PageMs is >= 0 and <= 1500;
}

public sealed record RunView(
    long RunId, RunState State, string Plugin, string RouteId, string RouteName, int GoalCount,
    int Round, int Rounds, Job[] Queue, ProgressView Live, TrackPoint[] Measured, long MeasuredCount, FlowProgress? Workflow,
    long StartId, long PageAfterMs)
{
    public long ViewedMs { get; } = Environment.TickCount64;
    public string MapId { get; init; } = "";
    public string ActivityStatus { get; init; } = Live.Status;
    public string? GameLocale { get; init; }
    public FlowProgress? StoppedFlow { get; init; }
}

public sealed class RunContext
{
    private readonly Lock _gate = new();
    private readonly Queue<TrackPoint> _track = new(256);
    private long _measuredCount;
    private long _lastFixFrame = -1;
    private readonly Action<long, InputAction> _dispatch;
    private WorldPoint? _saved;
    private long _lease;
    private ProgressView _current = new("task.starting");
    private long _lastStatusAt;
    private readonly string _runTag;
    internal volatile bool WasPaused;
    internal bool ResumePending;
    internal bool RestartAfterTakeover;
    internal string? ReviewReason { get; set; }
    public void RequestReview() => ReviewReason = Live.Status;

    internal RunContext(long id, RunJournal journal, RecentLog log, Action<long, InputAction> dispatch)
    {
        Id = id;
        _runTag = $"run={id}";
        Journal = journal;
        Log = log;
        _dispatch = dispatch;
    }

    public long Id { get; }
    public RunJournal Journal { get; }
    public RecentLog Log { get; }
    public ProgressView Live => Volatile.Read(ref _current);
    public long MeasuredCount { get { lock (_gate) return _measuredCount; } }
    public long NowMs => Environment.TickCount64;
    // Set by the scheduler, including adjacent map jobs sharing the same rounds.
    public bool LastInBatch { get; internal init; }

    internal string Plugin { get; init; } = "";
    internal string AttemptDetail { get; init; } = "";
    internal string MapId { get; set; } = "";
    internal string LogContext => $"{_runTag} plugin={Plugin} map={MapId} {AttemptDetail}";
    internal string Summary { get; private set; } = "";
    internal readonly HashSet<string> Warnings = [];
    public void Describe(string key) => Summary = key;
    public void Warn(string key) => Warnings.Add(key);
    internal readonly Dictionary<string, object> Submitted = new();
    public void Submit(PluginSpec spec, OutputField field, object value)
    {
        if (spec.Id != Plugin || OutputField.Common.Any(f => f.Key == field.Key) || !spec.Extra.Contains(field) || !field.Accepts(value)) throw new DataError("wf.invalidVariable");
        Submitted[field.Key] = value;
    }

    internal void Bind(long lease) => _lease = lease;
    internal long CaptureId { get; set; }
    internal long CapturedMs { get; set; }
    internal long FrameSequence { get; set; }
    // Record a specific failure, independent of transient UI statuses or the next route's logs.
    public string FailureReason { get; private set; } = "";
    // When the first part of the round came to an end. A task that loops on its own counts the interval
    // before its next round from here when it reports one, and from the end of the round otherwise.
    internal long? FirstEndedMs { get; private set; }
    public void PartEnded() => FirstEndedMs ??= NowMs;
    // A part can restart with a new activity and the same run. A following line
    // can reuse the same goal number when its predecessor stopped early.
    private readonly Dictionary<(string? Line, int Goal, string Subject, DateOnly Day), int> _actions = [];

    public int CompletedHere(int goal, string subject) =>
        _actions.GetValueOrDefault((Live.ActiveLine, goal, subject, GameDay.Today));

    public int CompleteAction(int goal, string subject, DateTimeOffset at)
    {
        int today = Journal.Complete(Id, goal, subject, at);
        var key = (Live.ActiveLine, goal, subject, GameDay.Of(at));
        _actions[key] = _actions.GetValueOrDefault(key) + 1;
        Update(Live with { CompletedActions = Live.CompletedActions + 1 });
        return today;
    }

    public void Fail(string key, string detail = "")
    {
        FailureReason = key;
        var live = Live;
        string context = $"{LogContext} goal={live.GoalIndex} page={live.Page} status={live.Status}";
        Log.Add(key, detail.Length == 0 ? context : $"{detail} {context}", failure: true);
    }

    public StepResult Unavailable(string key, string detail = "")
    {
        Fail(key, detail);
        return StepResult.Unavailable;
    }

    public long LastCommandFrame { get; private set; } = -1;

    public void Send(InputAction action)
    {
        if (action.Kind is not (InputKind.ReleaseAll or InputKind.Release)) LastCommandFrame = FrameSequence;
        _dispatch(_lease, action with { CaptureId = CaptureId });
    }
    public void Release() => Send(new(InputKind.ReleaseAll));

    public void Stage(string key, string detail = "") => Log.Add(key, detail.Length == 0 ? _runTag : $"{detail} {_runTag}");

    // Explicit milestones survive the throttle; ordinary observations only log status transitions.
    public void Stage(ProgressView value, string detail = "")
    {
        Stage(value.Status, detail);
        _lastStatusAt = NowMs;
        Publish(value);
    }

    public void Update(ProgressView value)
    {
        if (value.Status != _current.Status && NowMs - _lastStatusAt >= 250) Stage(value);
        else Publish(value);
    }

    private void Publish(ProgressView value)
    {
        if (value.Height is { CaptureId: 0 } height && !ReferenceEquals(height, _current.Height))
            value = value with { Height = height with { CaptureId = CaptureId } };
        Volatile.Write(ref _current, value);
    }

    public void Status(string key)
    {
        if (_current.Status != key) Update(_current with { Status = key });
    }

    public void Measure(SpatialFix spatial, double score, HeightObservation? height = null) =>
        PublishMeasurement(spatial.Position, score, height == null ? null : Live with { Height = height }, spatial);

    public void Measure(WorldPoint position, double score, ProgressView? observation = null, int scanMeters = 0) =>
        PublishMeasurement(position, score, observation, null, scanMeters);

    private void PublishMeasurement(WorldPoint position, double score, ProgressView? observation, SpatialFix? spatial, int scanMeters = 0)
    {
        Update((observation ?? Live) with { Pose = position, PoseMs = CapturedMs, PoseCapture = CaptureId,
            Confidence = score, Spatial = spatial });
        _lastFixFrame = FrameSequence;
        AddSample(position, false, scanMeters);
    }

    // A pulse marks a requested refresh at a measured position, never an input acknowledgement.
    public void MarkPulse(int scanMeters = 0)
    {
        if (_lastFixFrame == FrameSequence && Live.Pose is { } position) AddSample(position, true, scanMeters);
    }

    private void AddSample(WorldPoint position, bool pulse, int scanMeters)
    {
        var point = new TrackPoint(position.X, position.Y, pulse);
        lock (_gate)
        {
            if (!pulse && scanMeters == 0 && _track.Count > 0 && _last is { } p && p.DistanceTo(position) < .75) return;
            if (_track.Count == 256) _track.Dequeue();
            _measuredCount++;
            _track.Enqueue(point);
            _last = position;
        }
        if (pulse || scanMeters > 0 || _saved == null || _saved.Value.DistanceTo(position) >= 4)
        {
            Journal.Sample(Id, point, _measuredCount, scanMeters);
            _saved = position;
        }
    }

    internal void FlushEndpoint()
    {
        if (_last is { } end && end != _saved) Journal.Sample(Id, new(end.X, end.Y), _measuredCount);
    }

    private WorldPoint? _last;
    internal TrackPoint[] Track(out long count, long knownCount)
    {
        lock (_gate)
        {
            count = _measuredCount;
            return count == knownCount ? [] : _track.ToArray();
        }
    }
}

public sealed partial class Engine : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<Frame?> _acquire;
    private readonly Action<long> _claim;
    private readonly Action<long> _revoke;
    private readonly Action<long, InputAction> _send;
    private readonly RunJournal _journal;
    private readonly RecentLog _log;
    private long _id = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private Task _worker = Task.CompletedTask;
    private Task _retiring = Task.CompletedTask;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _pulse;
    private long _lease;
    private long _releasedAt;
    private long _startId, _pageAfterMs;
    private RunState _state;
    private string _pauseStatus = "task.paused";
    private RunContext? _run;
    private Func<Job[]>? _dueVisits;
    private Job[] _jobs = [];
    private string? _gameLocale;
    private Job[] _upcoming = [];
    private int _index;
    private string _label = "";
    private int _count;
    private int _round;
    private bool _closed;

    public Engine(RunJournal journal, RecentLog log, Func<Frame?> acquire,
        Action<long> claim, Action<long> revoke, Action<long, InputAction> send)
    {
        _journal = journal;
        _log = log;
        _acquire = acquire;
        _claim = claim;
        _revoke = revoke;
        _send = send;
    }

    public bool Active { get { lock (_gate) return _state is RunState.Running or RunState.Paused; } }
    // Stop revokes input immediately, but the worker may still be recording its last outcome.
    public Task WhenStopped(bool retiringOnly = false)
    {
        lock (_gate) return retiringOnly && Active ? _retiring : _worker;
    }

    public bool UsesRoute(string id)
    {
        lock (_gate) return !string.IsNullOrEmpty(id) && Active &&
            _jobs.Any(j => j.RouteId == id || j.Lines is { } lines && lines.Contains(id));
    }

    private Job? CurrentJob => _visitJob ?? (_flow is { Phase.Length: > 0 } or { Step.Length: 0 } ? null : _jobs.ElementAtOrDefault(_index));
    public string? ActivePlugin { get { lock (_gate) return Active ? CurrentJob?.Plugin : null; } }

    public RunView View() => View(true, true);
    public RunView? TryMarkView()
    {
        if (!_gate.TryEnter()) return null;
        try { return View(false, false); }
        finally { _gate.Exit(); }
    }

    // Polling consumers can skip the pending queue and unchanged measurement history.
    public RunView View(bool includeQueue, bool includeTrack, long knownCount = -1, long knownRun = -1)
    {
        lock (_gate)
        {
            var job = CurrentJob;
            var live = job == null && _flow != null ? new ProgressView(_flow.Phase == "" ? "task.starting" : _flow.Phase) :
                _run?.Live ?? new();
            var activityStatus = live.Status;
            if (_state != RunState.Running)
            {
                string key = _state switch
                {
                    RunState.Paused => _pauseStatus,
                    RunState.Stopped => "task.stopped",
                    RunState.Failed => "task.failed",
                    RunState.Done when _flow?.Skipped > 0 => "task.partial",
                    RunState.Done when live.Status != "task.partial" => "task.done",
                    _ => live.Status
                };
                live = live with { Status = key };
            }
            long count = 0;
            return new(_run?.Id ?? 0, _state, job?.Plugin ?? (_flow == null ? "" : "wait"), job?.Lines?.FirstOrDefault() ?? job?.RouteId ?? "",
                job == null ? "" : _label, job == null ? 0 : _count,
                _round, job?.Rounds ?? 0, includeQueue && Active && _flow == null ? _upcoming : [],
                live, job == null || !includeTrack ? [] : _run?.Track(out count, _run.Id == knownRun ? knownCount : -1) ?? [],
                count, _flow, _startId, _pageAfterMs)
                { MapId = _run?.MapId ?? "", ActivityStatus = activityStatus, GameLocale = _gameLocale,
                    StoppedFlow = _stoppedFlow };
        }
    }

    // Build and release activities off the UI thread. The next queue cannot overtake a retiring decision.
    public void Start(Job[] jobs, Func<Job, IActivity> create, Workflow? workflow = null, Action? shutdown = null,
        string? gameLocale = null, Func<Job[]>? dueVisits = null)
    {
        if (jobs.Length > 256 || jobs.Length == 0 && workflow == null) throw new DataError("error.queue");
        FlowProgress? progress = workflow == null ? null :
            new(Guid.NewGuid(), workflow.Plan, workflow.Name, DateTimeOffset.Now, workflow.Validate(jobs.Length));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            StopLocked();
            var previous = _retiring = _worker;
            _stoppedFlow = _state == RunState.Stopped && _flow != null
                ? _flow with { Report = _flow.Report is { } report ? report with { Recent = null } : null } : null;
            // Zero rounds loops without an end; validation allows it only where it is meaningful.
            _jobs = jobs.Select(j => j with { Rounds = j.Rounds == 0 ? 0 : Math.Clamp(j.Rounds, 1, 999) }).ToArray();
            _gameLocale = gameLocale;
            _dueVisits = dueVisits;
            _index = 0;
            _upcoming = [];
            _flow = progress;
            _round = 1;
            _label = "";
            _count = 0;
            _run = null;
            _startId++;
            _log.ResetIssues();
            _pageAfterMs = Environment.TickCount64;
            var life = _lifetime = new CancellationTokenSource();
            _pulse = new();
            _state = RunState.Running;
            _log.Add("task.starting");
            var queue = _jobs;
            _worker = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                try
                {
                    if (workflow == null) await ExecuteQueue(queue, life.Token, create);
                    else await ExecuteWorkflow(workflow, queue, create, shutdown, progress!, life.Token);
                }
                catch (OperationCanceledException) when (life.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        if (_lifetime != life) return;
                        ReleaseLocked();
                        if (_flow != null) _flow = _flow with { Finished = DateTimeOffset.Now };
                        _state = RunState.Failed;
                        ReportError(ex);
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        if (_lifetime == life)
                        {
                            _lifetime = null;
                            _pulse?.Dispose();
                            _pulse = null;
                        }
                    }
                    life.Dispose();
                }
            });
        }
    }

    public void ConfirmTakeover()
    {
        lock (_gate)
            if (_state == RunState.Paused && _run != null) _run.RestartAfterTakeover = true;
    }

    public void Pause() => Pause("task.paused", default);

    private void Pause(string status, CancellationToken pulse)
    {
        lock (_gate)
        {
            if (_state != RunState.Running || pulse.IsCancellationRequested) return;
            _pauseStatus = status;
            _state = RunState.Paused;
            if (_run != null) _run.WasPaused = _run.ResumePending = true;
            ReleaseLocked();
            _log.Add("task.paused", status == "task.paused" ? _run?.LogContext ?? "" : $"reason={status} {_run?.LogContext}");
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_state != RunState.Paused) return;
            _pageAfterMs = Environment.TickCount64;
            _pulse = new();
            _state = RunState.Running;
            _log.Add("task.resumed", _run?.LogContext ?? "");
        }
    }

    public void Stop() { lock (_gate) StopLocked(); }

    // Changing the active controls cancels the in-flight observation and all of its queued input.
    public void RefreshControls()
    {
        lock (_gate)
        {
            if (_state != RunState.Running) return;
            ReleaseLocked();
            _pulse = new();
        }
    }

    private void ReleaseLocked()
    {
        if (_lease != 0)
        {
            _releasedAt = Environment.TickCount64;
            _revoke(_lease);
        }
        _lease = 0;
        if (_pulse != null)
        {
            _ = _pulse.CancelAsync();
            _pulse = null;
        }
    }

    private void StopLocked()
    {
        if (!Active) return;
        if (_flow != null) _flow = _flow with { Finished = DateTimeOffset.Now };
        _state = RunState.Stopped;
        ReleaseLocked();
        if (_lifetime != null) _ = _lifetime.CancelAsync();
        _lifetime = null;
        _log.Add("task.stopped");
    }

    private void ReportError(Exception error)
    {
        // The workflow reports task.failed after the attempt has already logged its cause.
        string key = error is DataError e ? e.Key : "task.exception";
        _log.Add(key, RecentLog.ExceptionDetail(error), failure: key != "task.failed");
    }

    private async Task<(bool Done, int? Restart)> ExecuteBatch(DateOnly day, Job[] jobs, CancellationToken lifetime, Func<Job, IActivity> create,
        int first, int? count, FlowProgress? flow, Action<ModuleLog, bool>? report)
    {
        lifetime.ThrowIfCancellationRequested();
        long batch = Interlocked.Increment(ref _id);
        var selection = jobs.AsSpan(first, count ?? jobs.Length).ToArray();
        int end = first + selection.Length;
        Dictionary<string, bool>? results = null;
        if (selection.FirstOrDefault(job => job is { Plan.ResumeByRoute: true, Resume: true }) is { } resume)
        {
            await _journal.FlushAsync(lifetime).ConfigureAwait(false);
            results = _journal.RouteResults(resume.Plugin);
            selection = selection.Where(job => !job.SkipCompleted(results)).ToArray();
            if (selection.Length < end - first) _log.Add("task.resumeSkipped", (end - first - selection.Length).ToString());
        }
        await using var scope = selection.Length > 0
            ? await _journal.BeginBatchAsync(batch, selection, lifetime).ConfigureAwait(false) : null;
        bool partial = false, completed = selection.Length == 0;
        int slotIndex = 0;
        // Adjacent map jobs of one line batch share rounds and one cooldown clock.
        for (int startIndex = first, next; startIndex < end; startIndex = next)
        {
            var leader = jobs[startIndex];
            next = startIndex + 1;
            while (leader.Lines != null && next < end && jobs[next].Lines != null &&
                jobs[next].Plugin == leader.Plugin && jobs[next].Rounds == leader.Rounds &&
                jobs[next].IntervalSec == leader.IntervalSec) next++;
            if (leader.SkipCompleted(results)) continue;
            int firstSlot = slotIndex;
            slotIndex += next - startIndex;
            var pending = Enumerable.Range(startIndex, next - startIndex).ToList();
            for (int round = 1; pending.Count > 0 && (leader.Rounds == 0 || round <= leader.Rounds); round++)
            {
                RunContext? clock = null;
                foreach (int index in pending.ToArray())
                {
                    var job = jobs[index];
                    if (job.Plugin != "home") await VisitAtBoundary(create, lifetime).ConfigureAwait(false);
                    int retry = 0;
                    while (true)
                    {
                        lifetime.ThrowIfCancellationRequested();
                        while (Paused(lifetime)) await Task.Delay(70, lifetime).ConfigureAwait(false);
                        var now = DateTimeOffset.UtcNow;
                        if (JobPlan.RestartIndex(jobs, first, index, day, now) is int restart)
                            return (false, restart);
                        RunContext run;
                        var slot = new RunSlot(batch, firstSlot + index - startIndex, round, retry);
                        lock (_gate)
                        {
                            lifetime.ThrowIfCancellationRequested();
                            _run = run = new RunContext(Interlocked.Increment(ref _id), _journal, _log, _send)
                            {
                                Plugin = job.Plugin, MapId = job.Plan?.MapId ?? "", WasPaused = _state == RunState.Paused,
                                LastInBatch = round == leader.Rounds && index == pending[^1],
                                AttemptDetail = $"route={job.RouteId} round={round} retry={retry}" +
                                    (job.SourcePack is { } pack ? $" pack={pack.Id} version={pack.Version}" : "")
                            };
                            _index = index;
                            _upcoming = flow == null ? slot.Upcoming(selection) : [];
                            _round = round;
                            _label = "";
                            _count = 0;
                        }
                        var attempt = new HistoryRow(run.Id, now, job.Plugin, job.Plan?.Name ?? job.RouteId,
                            "task.running", 0, 0, 0, job.RouteId, run.MapId);
                        long start = run.NowMs;
                        string result = "task.stopped";
                        bool began = false;
                        int limit = 0;
                        try
                        {
                            _log.Add("task.starting", run.LogContext);
                            var current = job with { Resume = round == 1 && retry == 0 && job.Resume };
                            StepResult? outcome;
                            do
                            {
                                lifetime.ThrowIfCancellationRequested();
                                if (current.ReadsJournal) await _journal.FlushAsync(lifetime).ConfigureAwait(false);
                                using var activity = create(current);
                                run.MapId = activity.MapId;
                                if (!began)
                                {
                                    limit = Math.Clamp(activity.RetryLimit, 0, 5);
                                    attempt = attempt with { RouteName = activity.Label, GoalCount = activity.Count, MapId = run.MapId };
                                    began = true;
                                    lock (_gate)
                                    {
                                        lifetime.ThrowIfCancellationRequested();
                                        _label = attempt.RouteName;
                                        _count = attempt.GoalCount;
                                    }
                                    await _journal.WriteAttemptAsync(attempt, slot, cancel: lifetime).ConfigureAwait(false);
                                }
                                try
                                {
                                    outcome = await ExecuteRound(activity, run, lifetime, current.Plan?.ResumeByRoute == true, create).ConfigureAwait(false);
                                }
                                finally
                                {
                                    // Revoke before the activity drains any outstanding review work.
                                    lock (_gate)
                                    {
                                        if (_run == run && _lease != 0)
                                        {
                                            _revoke(_lease);
                                            _lease = 0;
                                        }
                                    }
                                }
                            } while (outcome == null);
                            result = outcome switch
                            {
                                StepResult.Done => "task.done",
                                StepResult.Partial => "task.partial",
                                _ => "task.unavailable"
                            };
                        }
                        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            lifetime.ThrowIfCancellationRequested();
                            run.Fail(ex is DataError problem ? problem.Key : "task.exception", RecentLog.ExceptionDetail(ex));
                            result = "task.failed";
                        }
                        finally
                        {
                            run.FlushEndpoint();
                            if (lifetime.IsCancellationRequested) result = "task.stopped";
                            attempt = attempt.Finish(result, run.Live, run.NowMs - start, run.FailureReason);
                            bool ok = result == "task.done";
                            var entry = ModuleLog.FromRun(attempt, job, slot, flow, began, DateTimeOffset.UtcNow,
                                run.Submitted, run.Summary, [.. run.Warnings]);
                            var timing = slot.SampleKey(job, ok, run.WasPaused, attempt.GoalIndex, attempt.GoalCount);
                            await _journal.WriteAttemptAsync(attempt, slot, entry, timing).ConfigureAwait(false);
                            report?.Invoke(entry, retry < limit && result is "task.failed" or "task.unavailable");
                            string context = $"{run.LogContext} goal={attempt.GoalIndex}/{attempt.GoalCount} actions={attempt.CompletedActions}";
                            _log.Add(result, attempt.Reason.Length == 0 ? context : $"{context} reason={attempt.Reason}",
                                failure: (result is "task.unavailable" or "task.failed") && attempt.Reason.Length == 0);
                        }
                        lifetime.ThrowIfCancellationRequested();
                        if (count != null && (result == "task.partial" ||
                            retry >= limit && result is "task.failed" or "task.unavailable"))
                        {
                            if (job.Plan?.ReviewBatch is { } close) await close(batch, lifetime).ConfigureAwait(false);
                            return (false, null);
                        }
                        if (result is "task.failed" or "task.unavailable")
                        {
                            if (retry >= limit)
                            {
                                partial = true;
                                pending.Remove(index);
                                if (limit > 0) run.Stage("task.exhausted", attempt.RouteName);
                                break;
                            }
                            // Each attempt owns a new input lease, journal row and map session.
                            run.Stage("task.retry", $"{attempt.RouteName} · {++retry}/{limit}");
                            await Task.Delay(600, lifetime).ConfigureAwait(false);
                            continue;
                        }
                        completed = true;
                        partial |= result == "task.partial";
                        if (clock?.FirstEndedMs == null) clock = run;
                        break;
                    }
                }
                if (pending.Count == 0 || clock == null || leader.Rounds == round) break;
                if (leader.Lines != null)
                {
                    // Keep held maps eligible for manual release while another map is still running.
                    var held = _journal.OpenLines(leader.Plugin);
                    if (pending.All(index => jobs[index].AllLinesHeld(held)))
                    {
                        _log.Add("wf.idle");
                        break;
                    }
                }
                if (leader.IntervalSec > 0) await RoundInterval(clock, leader.IntervalSec, lifetime).ConfigureAwait(false);
            }
            // Activity disposal has drained the route's evidence and released the input lease.
            // Finish the last selected line before a later module can read the journal.
            if (leader.Plan?.ReviewBatch is { } review &&
                !jobs[next..end].Any(job => job.Plan?.ReviewBatch != null &&
                    job.Plugin == leader.Plugin && !job.SkipCompleted(results)))
                await review(batch, lifetime).ConfigureAwait(false);
        }
        if (count != null) return (true, null);
        lock (_gate)
        {
            lifetime.ThrowIfCancellationRequested();
            _state = completed ? RunState.Done : RunState.Failed;
            if (partial) _run?.Status("task.partial");
            return (completed, null);
        }
    }

    private bool Paused(CancellationToken lifetime)
    {
        lock (_gate)
        {
            lifetime.ThrowIfCancellationRequested();
            return _state == RunState.Paused;
        }
    }

    // Null asks the owning slot to recreate this route without starting a new round, retry or journal entry.
    private async Task<StepResult?> ExecuteRound(IActivity activity, RunContext run, CancellationToken lifetime, bool resumeByRoute,
        Func<Job, IActivity>? create = null)
    {
        int consecutiveErrors = 0;
        bool reset = false, claimed = false;
        long? faultAt = null;
        while (true)
        {
            while (Paused(lifetime)) await Task.Delay(70, lifetime).ConfigureAwait(false);
            if (create != null && activity.RouteBoundary) await VisitAtBoundary(create, lifetime).ConfigureAwait(false);
            CancellationToken pulse;
            long releasedAt;
            bool restart, resume;
            lock (_gate)
            {
                lifetime.ThrowIfCancellationRequested();
                if (_pulse == null) continue;
                restart = run.RestartAfterTakeover;
                run.RestartAfterTakeover = false;
                resume = run.ResumePending;
                run.ResumePending = false;
                if (restart && resumeByRoute && !activity.ResumeAfterTakeover)
                {
                    run.ReviewReason = null;
                    run.Update(new("task.starting"));
                    return null;
                }
                if (_lease == 0)
                {
                    _lease = Interlocked.Increment(ref _id);
                    reset |= claimed;
                    claimed = true;
                    _claim(_lease);
                    run.Bind(_lease);
                }
                pulse = _pulse.Token;
                releasedAt = faultAt ?? _releasedAt;
            }
            try
            {
                if (reset || restart)
                {
                    run.ReviewReason = null;
                    if (restart) activity.RestartRoute(releasedAt);
                    else if (resume) activity.Resume(releasedAt);
                    else activity.Reset(releasedAt);
                    faultAt = null;
                    reset = false;
                }
                int wait;
                using (var frame = _acquire())
                {
                    run.CaptureId = frame?.CaptureId ?? 0;
                    run.FrameSequence = frame?.Sequence ?? -1;
                    run.CapturedMs = frame?.CapturedMs ?? 0;
                    var result = await activity.AdvanceAsync(frame, run, pulse).ConfigureAwait(false);
                    // Pause cancels a pulse, not a committed result. Stop still cancels the round.
                    if (result is StepResult.Done or StepResult.Partial)
                    {
                        lock (_gate)
                        {
                            lifetime.ThrowIfCancellationRequested();
                            if (pulse.IsCancellationRequested) return result;
                        }
                    }
                    else pulse.ThrowIfCancellationRequested();
                    consecutiveErrors = 0;
                    if (result == StepResult.Review || run.ReviewReason != null)
                    {
                        Pause(run.ReviewReason ?? run.Live.Status, pulse);
                        run.ReviewReason = null;
                    }
                    else if (result != StepResult.Continue) return result;
                    wait = frame == null ? 150 : 38;
                }
                await Task.Delay(wait, pulse).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (pulse.IsCancellationRequested)
            {
                lifetime.ThrowIfCancellationRequested();
                reset = true;
            }
            catch (Exception ex)
            {
                faultAt = run.NowMs;
                run.Release();
                if (++consecutiveErrors >= 3)
                {
                    run.Fail(ex is DataError problem ? problem.Key : "task.exception", RecentLog.ExceptionDetail(ex));
                    return StepResult.Unavailable;
                }
                ReportError(ex);
                run.Status("task.recovering");
                reset = true;
                await Task.Delay(350, lifetime).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            _closed = true;
            StopLocked();
            worker = _worker;
        }
        await worker.ConfigureAwait(false);
    }
}
