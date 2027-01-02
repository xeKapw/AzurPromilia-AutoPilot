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
    // Called only after local recovery has been exhausted inside the activity.
    bool TrySkipFaultedLine(RunContext run, long sequence) => false;
    ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel);
}

public sealed record ProductionProgress(int? Recipe, int Completed, int Total, int Occupied);
public sealed record DuelObservation(int Active, int Energy, int Hand, int Bars, int Reserve, int Rings,
    int Hp, int Lead, int Weak, string? Card, string Reason);
public sealed record SteeringView(double? Degrees, string Source, long CaptureId, long CapturedMs);

public sealed record ProgressView(
    string Status = "task.idle", string Page = "", string Overlay = "",
    int GoalIndex = 0, WorldPoint? Target = null, WorldPoint? Pose = null,
    double? HeadingDeg = null, double? CameraDeg = null, double Confidence = 0,
    WorldPoint[]? Prediction = null, WorldPoint[]? Rejoin = null, int CompletedActions = 0, long WaitUntilMs = 0,
    long PoseMs = 0, bool Mounted = false, bool Flying = false, string? ActiveLine = null, long PoseCapture = 0,
    SpatialFix? Spatial = null, ProductionProgress? MillProgress = null, SteeringView? Steering = null, double? RejoinHeight = null,
    WorldPoint[]? RejoinAreas = null, long PageCapture = 0, long PageMs = 0, CaptureMode PageSource = CaptureMode.Auto,
    HeightObservation? Height = null, DuelObservation? DuelObservation = null)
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
    // Sample under the engine lock. A visit can restore an older RunId;
    // command replies and periodic snapshots can arrive out of order.
    public long SnapshotSequence { get; } = System.Diagnostics.Stopwatch.GetTimestamp();
    public string MapId { get; init; } = "";
    public string ActivityStatus { get; init; } = Live.Status;
    public bool ReadOnly { get; init; }
    public string? GameLocale { get; init; }
    public FlowProgress? StoppedFlow { get; init; }
}

public sealed partial class RunContext
{
    private readonly Action<long, InputAction> _dispatch;
    private long _lease;
    private ProgressView _current = new("task.starting");
    private long _lastStatusAt;
    private readonly string _runTag;
    internal volatile bool WasPaused;
    internal bool ResumePending;
    internal RunContext? Interrupted { get; init; }
    internal long ReleasedAt = Environment.TickCount64;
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
        if (ReadOnly) return;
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
                    StoppedFlow = _stoppedFlow, ReadOnly = job?.ReadOnly == true };
        }
    }

    // Build and release activities off the UI thread. The next queue cannot overtake a retiring decision.
    public void Start(Job[] jobs, Func<Job, IActivity> create, Workflow? workflow = null, Action? shutdown = null,
        string? gameLocale = null, Func<Job[]>? dueVisits = null, Action<long, long, bool>? ended = null,
        Action<ModuleLog, bool>? queueReport = null, Func<RunContext, CancellationToken, Task?>? prepareDevice = null)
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
            _prepareDevice = prepareDevice;
            _index = 0;
            _upcoming = [];
            _flow = progress;
            _round = 1;
            _label = "";
            _count = 0;
            _run = null;
            _visitJob = null;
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
                // Runs created from here on belong to this start.
                long before = Interlocked.Read(ref _id);
                bool early = true;
                void Finish()
                {
                    // The shutdown countdown already counts as finished, so report only once.
                    Interlocked.Exchange(ref ended, null)?.Invoke(before, Interlocked.Read(ref _id), early);
                }
                void Finished() { early = false; Finish(); }
                try
                {
                    if (workflow == null) await ExecuteQueue(queue, life.Token, create, report: queueReport);
                    else await ExecuteWorkflow(workflow, queue, create, shutdown, progress!, Finished, life.Token);
                    early = false;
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
                    Finish();
                    life.Dispose();
                }
            });
        }
    }

    public void ConfirmTakeover()
    {
        lock (_gate)
        {
            if (_state != RunState.Paused || _run == null) return;
            _run.RestartAfterTakeover = true;
            if (_run.Interrupted is { } parent) parent.RestartAfterTakeover = true;
        }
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
            if (_run?.Interrupted is { } parent) parent.WasPaused = parent.ResumePending = true;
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
        string key = error switch { DataError e => e.Key, VisitFault => "home.visitFailed", _ => "task.exception" };
        _log.Add(key, RecentLog.ExceptionDetail(error), failure: key != "task.failed");
    }

    private async Task<(QueueResult Result, int? Restart)> ExecuteBatch(DateOnly day, Job[] jobs, CancellationToken lifetime, Func<Job, IActivity> create,
        int first, int? count, FlowProgress? flow, Action<ModuleLog, bool>? report)
    {
        lifetime.ThrowIfCancellationRequested();
        long batch = Interlocked.Increment(ref _id);
        var selection = JobPlan.SelectBatch(jobs, first, count);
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
        bool partial = false, completed = selection.Length == 0, unresolved = false;
        int slotIndex = 0;
        // Adjacent map jobs of one line batch share rounds and one cooldown clock.
        for (int startIndex = first, next; startIndex < end; startIndex = next)
        {
            var leader = jobs[startIndex];
            next = startIndex + 1;
            while (leader.Lines != null && next < end && jobs[next].Lines != null &&
                jobs[next].Plugin == leader.Plugin && jobs[next].Rounds == leader.Rounds &&
                jobs[next].IntervalSec == leader.IntervalSec) next++;
            if (leader.SkipCompleted(results))
            {
                // An earlier job may have run past reset since we read yesterday's route badges.
                if (JobPlan.RestartIndex(jobs, first, startIndex, day, DateTimeOffset.UtcNow) is int rollover)
                    return (QueueResult.Failed, rollover);
                continue;
            }
            int firstSlot = slotIndex;
            slotIndex += next - startIndex;
            var pending = Enumerable.Range(startIndex, next - startIndex).ToList();
            var rotation = pending.ToDictionary(i => i, i => jobs[i].ForRounds());
            for (int round = 1; pending.Count > 0 && (leader.Rounds == 0 || round <= leader.Rounds); round++)
            {
                RunContext? clock = null;
                foreach (int index in pending.ToArray())
                {
                    var job = rotation[index];
                    if (job.Plugin != "home") await VisitAtBoundary(create, lifetime).ConfigureAwait(false);
                    int retry = 0;
                    while (true)
                    {
                        lifetime.ThrowIfCancellationRequested();
                        while (Paused(lifetime)) await Task.Delay(70, lifetime).ConfigureAwait(false);
                        var now = DateTimeOffset.UtcNow;
                        if (JobPlan.RestartIndex(jobs, first, index, day, now) is int restart)
                            return (QueueResult.Failed, restart);
                        RunContext run;
                        var slot = new RunSlot(batch, firstSlot + index - startIndex, round, retry);
                        lock (_gate)
                        {
                            lifetime.ThrowIfCancellationRequested();
                            _run = run = new RunContext(Interlocked.Increment(ref _id), _journal, _log, _send)
                            {
                                Plugin = job.Plugin, MapId = job.Plan?.MapId ?? "", WasPaused = _state == RunState.Paused,
                                LastInBatch = round == leader.Rounds && index == pending[^1],
                                ReadOnly = job.ReadOnly, PrepareDevice = job.ReadOnly ? null : _prepareDevice,
                                AttemptDetail = $"route={job.RouteId} round={round} retry={retry}" +
                                    (job.SourcePack is { } pack ? $" pack={pack.Id} version={pack.Version}" : "") +
                                    (job.Community is { } c ? $" community={c.Source}/{c.Id} version={c.Version} plan={c.Plan}" : "")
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
                        string result = "task.failed";
                        string? interruptedBy = null;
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
                                    await _journal.WriteAttemptAsync(attempt, slot, cancel: lifetime,
                                        archiveVersion: job.Plan?.ArchiveVersion).ConfigureAwait(false);
                                }
                                try
                                {
                                    outcome = await ExecuteRound(activity, run, lifetime, current.Plan?.ResumeByRoute == true, create).ConfigureAwait(false);
                                }
                                finally
                                {
                                    // Revoke before the activity drains any outstanding review work.
                                    RevokeIfCurrent(run);
                                }
                            } while (outcome == null);
                            result = TerminalStatus(outcome.Value);
                        }
                        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { throw; }
                        catch (Exception ex) when (ex is VisitFault or OutOfMemoryException)
                        {
                            interruptedBy = ex is VisitFault ? "home.visitFailed" : "task.exception";
                            throw;
                        }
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
                            attempt = attempt.Finish(result, run.Live, run.NowMs - start, interruptedBy ?? run.FailureReason);
                            bool ok = result == "task.done";
                            var entry = ModuleLog.FromRun(attempt, job, slot, flow, began, DateTimeOffset.UtcNow,
                                run.Submitted, run.Summary, [.. run.Warnings]);
                            var timing = slot.SampleKey(job, ok, run.WasPaused, attempt.GoalIndex, attempt.GoalCount);
                            await run.PendingDayClose.ConfigureAwait(false);
                            await _journal.WriteAttemptAsync(attempt, slot, entry, timing, archiveVersion: job.Plan?.ArchiveVersion,
                                observations: run.ObservationSnapshot(true)).ConfigureAwait(false);
                            report?.Invoke(entry, interruptedBy == null && retry < limit && result is "task.failed" or "task.unavailable");
                            string context = $"{run.LogContext} goal={attempt.GoalIndex}/{attempt.GoalCount} actions={attempt.CompletedActions}";
                            _log.Add(result, attempt.Reason.Length == 0 ? context : $"{context} reason={attempt.Reason}",
                                failure: (result is "task.unavailable" or "task.failed") && attempt.Reason.Length == 0);
                        }
                        lifetime.ThrowIfCancellationRequested();
                        if (count != null && job.EndsWorkflowStep(result, retry >= limit, run.Id))
                        {
                            if (job.Plan?.ReviewBatch is { } close) await close(batch, lifetime).ConfigureAwait(false);
                            return (QueueResult.Failed, null);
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
                        if (job.Faults is { } faults && job.Lines!.All(faults.Excluded))
                            pending.Remove(index);
                        if (clock?.FirstEndedMs == null) clock = run;
                        break;
                    }
                }
                if (pending.Count == 0 || clock == null || leader.Rounds == round) break;
                if (leader.Lines != null)
                {
                    // Keep held maps eligible for manual release while another map is still running.
                    var held = _journal.OpenLines(leader.Plugin);
                    if (pending.All(index => rotation[index].AllLinesHeld(held)))
                    {
                        _log.Add("wf.idle");
                        break;
                    }
                }
                if (leader.IntervalSec > 0) await RoundInterval(clock, leader.IntervalSec, lifetime, create).ConfigureAwait(false);
            }
            // Defer a faulted line's workflow policy until the other maps and rounds finish.
            unresolved |= rotation.Values.Any(job => job.Faults?.Unresolved == true);
            // Activity disposal has drained the route's evidence and released the input lease.
            // Finish the last selected line before a later module can read the journal.
            if (leader.Plan?.ReviewBatch is { } review &&
                !jobs[next..end].Any(job => job.Plan?.ReviewBatch != null &&
                    job.Plugin == leader.Plugin && !job.SkipCompleted(results)))
                await review(batch, lifetime).ConfigureAwait(false);
        }
        if (count != null) return (unresolved ? QueueResult.UnresolvedLines : QueueResult.Done, null);
        lock (_gate)
        {
            lifetime.ThrowIfCancellationRequested();
            _state = completed ? RunState.Done : RunState.Failed;
            if (partial) _run?.Status("task.partial");
            return (completed ? QueueResult.Done : QueueResult.Failed, null);
        }
    }

    private static string TerminalStatus(StepResult result) => result switch
    {
        StepResult.Done => "task.done",
        StepResult.Partial => "task.partial",
        _ => "task.unavailable"
    };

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
        var faults = new RoundFaults();
        bool reset = false, claimed = false;
        long? faultAt = null;
        while (true)
        {
            while (Paused(lifetime)) await Task.Delay(70, lifetime).ConfigureAwait(false);
            if (create != null && activity.RouteBoundary) await VisitAtBoundary(create, lifetime, run).ConfigureAwait(false);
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
                if (resume || restart)
                {
                    faults.Clear();
                    faultAt = null;
                }
                if (restart && resumeByRoute && !activity.ResumeAfterTakeover)
                {
                    run.ReviewReason = null;
                    run.Update(new("task.starting"));
                    return null;
                }
                if (run.ReadOnly) reset |= resume || restart;
                else if (_lease == 0)
                {
                    _lease = Interlocked.Increment(ref _id);
                    reset |= claimed;
                    claimed = true;
                    _claim(_lease);
                    run.Bind(_lease);
                }
                pulse = _pulse.Token;
                releasedAt = faultAt ?? run.ReleasedAt;
            }
            bool inActivity = false;
            try
            {
                if (reset || restart)
                {
                    inActivity = true;
                    run.ReviewReason = null;
                    if (restart) activity.RestartRoute(releasedAt);
                    else if (resume) activity.Resume(releasedAt);
                    else activity.Reset(releasedAt);
                    inActivity = false;
                    faultAt = null;
                    reset = false;
                }
                int wait;
                if (run.PrepareDevice?.Invoke(run, pulse) is { } preparing)
                {
                    await WaitForDeviceAsync(preparing, run, pulse).ConfigureAwait(false);
                    continue;
                }
                if (!run.ReadOnly) await run.CheckInputAsync(RecoverInput, pulse).ConfigureAwait(false);
                using (var frame = _acquire())
                {
                    run.CaptureId = frame?.CaptureId ?? 0;
                    run.FrameSequence = frame?.Sequence ?? -1;
                    run.CapturedMs = frame?.CapturedMs ?? 0;
                    inActivity = true;
                    var result = await activity.AdvanceAsync(frame, run, pulse).ConfigureAwait(false);
                    inActivity = false;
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
                    faults.Clear();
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
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lifetime.ThrowIfCancellationRequested();
                if (!pulse.IsCancellationRequested) run.Release();
                FaultAction action;
                lock (_gate)
                {
                    lifetime.ThrowIfCancellationRequested();
                    // Pause revokes input under this lock. Discard late faults from that pulse.
                    action = faults.Record(inActivity, pulse.IsCancellationRequested);
                }
                if (action == FaultAction.Interrupted)
                {
                    reset = true;
                    continue;
                }
                faultAt = run.NowMs;
                if (action != FaultAction.Retry)
                {
                    lifetime.ThrowIfCancellationRequested();
                    run.Fail(ex is DataError problem ? problem.Key : "task.exception", RecentLog.ExceptionDetail(ex));
                    if (action == FaultAction.TrySkipLine && activity.TrySkipFaultedLine(run, run.FrameSequence))
                    {
                        faults.Clear();
                        faultAt = null;
                        reset = false;
                        run.ReviewReason = null;
                        continue;
                    }
                    return StepResult.Unavailable;
                }
                ReportError(ex);
                run.Status("task.recovering");
                reset = true;
                await Task.Delay(350, lifetime).ConfigureAwait(false);
            }
        }
    }
}
