using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

/// <summary>
/// Captures the exact in-combat Scene intercepted by GameSession so DailyChestsActivity can safely
/// forward it to IChestHandoffController during exclusive handoff without dispatching duplicate inputs.
/// </summary>
public sealed class DailyChestsCombatBridge
{
    private readonly Lock _gate = new();
    private bool _handoffActive;
    private Scene? _captured;

    public void SetHandoffActive(bool active)
    {
        lock (_gate)
        {
            _handoffActive = active;
            _captured = null;
        }
    }

    public void Clear()
    {
        lock (_gate) _captured = null;
    }

    /// <summary>Wired to GameSession's optional combat callback. Never returns an InputAction.</summary>
    public InputAction? OnGameSessionCombat(Scene scene)
    {
        lock (_gate)
        {
            if (_handoffActive) _captured = scene;
            else _captured = null;
        }
        return null;
    }

    public bool TryConsume(Frame frame, out Scene? scene)
    {
        lock (_gate)
        {
            var candidate = _captured;
            _captured = null;
            if (_handoffActive && candidate != null && candidate.FrameId == frame.Sequence)
            {
                scene = candidate;
                return true;
            }
            scene = null;
            return false;
        }
    }
}

/// <summary>
/// Isolated DailyChests activity: APAP-NEXT GroundTravel owns transit up to each chest viewpoint,
/// then hands exclusive control to IChestHandoffController, and re-observes before resuming transit.
/// </summary>
public sealed partial class DailyChestsActivity : IActivity
{
    public static readonly PluginSpec Spec = new(
        "daily-chests",
        "task.dailyChests",
        "0.1.0",
        ["rounds", "resume"],
        OutputField.Skipped);

    public static bool Accepts(Job job) => DailyChestSelection.Accepts(job);

    private enum Mode { Traveling, Handoff }

    private readonly GameSession _game;
    private readonly AtlasInfo _atlas;
    private readonly List<PlannedChestSegment> _segments;
    private readonly IChestHandoffController _handoff;
    private readonly IDailyChestLedger _ledger;
    private readonly IChestRoutePlanner? _planner;
    private readonly DailyChestsCombatBridge? _combatBridge;
    private readonly double _mountedTeleportLiftMeters;
    private readonly ChestPlannerOptions _flightOptions;
    private readonly DateOnly _cycleDate;
    private readonly BossEscapeGuard _travelBoss = new();
    private Positioning? _escape;
    private WorldPoint _escapeAnchor;
    private Waypoint? _escapeDeparture;
    private CaveTouchdownSequence? _touchdown;
    private int _touchdownContinuity;
    private Positioning? _walkTeleport;
    private WalkApproachSequence? _walkApproach;
    private int _walkContinuity;

    private int _segmentIndex;
    private Route? _publishedRoute;
    public event Action<RunContext, Route>? SegmentStarted;
    private int _waypointIndex;
    private int _firstPendingWaypoint;
    private GroundTravel? _travel;
    private bool _targetSet;
    private bool _continuous;
    private bool _freshResume;
    private bool _carryFreshHeading;
    private WorldPoint? _hint;
    private Mode _mode = Mode.Traveling;
    private ChestCheckpointSpec? _activeCheckpoint;
    private long _handoffCaptureId = -1;
    private long _handoffWaitSince;
    private long _handoffWaitLogged;
    private string _handoffWaitReason = "";
    private int _completedChests;
    private int _skippedChests;

    public string Label => "task.dailyChests";
    public string MapId => _atlas.Id;
    public int RetryLimit => 0;
    public int Count { get; }

    public DailyChestsActivity(
        GameSession game,
        AtlasInfo atlas,
        IReadOnlyList<PlannedChestSegment> segments,
        IChestHandoffController handoff,
        IDailyChestLedger ledger,
        DateTimeOffset utcNow,
        IChestRoutePlanner? planner = null,
        DailyChestsCombatBridge? combatBridge = null,
        double mountedTeleportLiftMeters = 7.0,
        ChestPlannerOptions? flightOptions = null)
    {
        _game = game;
        _atlas = atlas;
        _segments = segments as List<PlannedChestSegment> ?? [.. segments];
        _handoff = handoff;
        _ledger = ledger;
        _planner = planner;
        _combatBridge = combatBridge;
        _mountedTeleportLiftMeters = mountedTeleportLiftMeters;
        _flightOptions = flightOptions ?? new ChestPlannerOptions();
        _cycleDate = ledger.ResolveCycleDate(utcNow);
        Count = _segments.Sum(s => s.CheckpointsByWaypointIndex.Count);
    }

    private void InterruptHandoff()
    {
        if (_activeCheckpoint is { } point && _handoff is ChestHandoffController controller &&
            controller.InterruptedOutcome() is { } outcome)
            _ledger.RecordOutcome(point.ChestId, _cycleDate, outcome, DateTimeOffset.UtcNow);
        _handoff.Reset();
    }

    public void Reset(long releasedAt)
    {
        _heightContinuity = -1;
        _game.Reset();
        _touchdown = null;
        _touchdownContinuity = 0;
        _walkTeleport = null;
        _walkApproach = null;
        _walkContinuity = 0;
        _travelBoss.Reset();
        _escape?.Reset(_escapeAnchor, departure: _escapeDeparture, requireTeleport: true);
        _travel?.Reobserve(releasedAt);
        InterruptHandoff();
        _combatBridge?.SetHandoffActive(_escape != null);
        _mode = Mode.Traveling;
        _activeCheckpoint = null;
        _handoffCaptureId = -1;
        _handoffWaitSince = _handoffWaitLogged = 0;
        _handoffWaitReason = "";
        _continuous = false;
        _freshResume = false;
        _carryFreshHeading = false;
    }

    public void RestartRoute(long releasedAt)
    {
        // Keep this plan, cycle and counters. A second takeover on the way back cannot undo progress.
        _firstPendingWaypoint = Math.Max(_firstPendingWaypoint, _waypointIndex);
        RewindSegment();
        Reset(releasedAt);
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        try
        {
            return await AdvanceCoreAsync(frame, run, cancel).ConfigureAwait(false);
        }
        catch
        {
            ChestHeight.Clear(run, "interrupted");
            throw;
        }
    }

    private async ValueTask<StepResult> AdvanceCoreAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        CheckHeightContinuity(run);
        if (frame != null && run.Live.Height is { Model: "chest" } last && last.CaptureId != frame.CaptureId)
        {
            if (last.CaptureId != 0) ChestHeight.Clear(run, "capture_changed");
            else if (last is { KeepTarget: true, Stage: { } stage, TargetZ: { } target } && _game.IsCurrent(frame))
                ChestHeight.Plan(run, stage, target);
        }
        if (_game.Locator == null)
        {
            ChestHeight.Clear(run, "atlas.required");
            run.Fail("atlas.required");
            return StepResult.Unavailable;
        }
        cancel.ThrowIfCancellationRequested();
        if (_escape != null)
            return await EscapeAsync(frame, run, cancel).ConfigureAwait(false);
        if (_segments.Count == 0 || _segmentIndex >= _segments.Count)
            return Finish(run);

        var segment = _segments[_segmentIndex];
        if (!ReferenceEquals(segment.Route, _publishedRoute))
        {
            _publishedRoute = segment.Route;
            ChestHeight.Clear(run, "new_segment");
            SegmentStarted?.Invoke(run, segment.Route);
        }
        if (segment.WalkApproach != null && _mode == Mode.Traveling)
            return await AdvanceWalkChainAsync(frame, segment, run, cancel).ConfigureAwait(false);
        double teleportLift = segment.DepartureLaunchLiftMeters is { } clearLift
            ? ChestFlightMath.DepartureClearMountedLift(clearLift)
            : _mountedTeleportLiftMeters;
        double groundLaunchAdjust = segment.DepartureLaunchLiftMeters is { } clearLaunch
            ? ChestFlightMath.DepartureClearGroundLaunchAdjustSeconds(clearLaunch, _flightOptions)
            : 0;
        _travel ??= GroundTravel.ForStationaryCommands(_game, _atlas, segment.Route, teleportLift, groundLaunchAdjust,
            (sec, extra, speed) => ChestFlightMath.StationaryHoldSeconds(sec, extra, _flightOptions, speed));

        if (_mode == Mode.Handoff)
        {
            if (frame is null)
            {
                (_handoff as ChestHandoffController)?.ResetBossGuard();
                _combatBridge?.Clear();
                return StepResult.Continue;
            }
            if (!_game.IsCurrent(frame))
            {
                (_handoff as ChestHandoffController)?.ResetBossGuard();
                _combatBridge?.Clear();
                LogActivityWait(run, "frame_not_current");
                return StepResult.Continue;
            }
            if (_handoffCaptureId >= 0 && frame.CaptureId != _handoffCaptureId)
            {
                // Capture source rebuilt during handoff: adopt the new current capture ID so handoff can resync cleanly.
                _handoffCaptureId = frame.CaptureId;
                (_handoff as ChestHandoffController)?.ResetBossGuard();
                _combatBridge?.Clear();
            }

            _combatBridge?.Clear();
            var scene = await _game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
            CheckHeightContinuity(run);
            if (_game.BlockedReason is { } blocked)
            {
                ChestHeight.Clear(run, blocked);
                _combatBridge?.SetHandoffActive(false);
                run.Fail(blocked);
                return _completedChests > 0 ? StepResult.Partial : StepResult.Unavailable;
            }

            // Forward intercepted combat Scene ONLY when it matches this exact frame sequence & capture.
            if (scene == null) _combatBridge?.TryConsume(frame, out scene);
            if (scene == null)
            {
                (_handoff as ChestHandoffController)?.ResetBossGuard();
                LogActivityWait(run, "no_scene");
                return StepResult.Continue;
            }
            _handoffWaitSince = 0;
            _handoffWaitReason = "";

            var pos = run.Live.Pose ?? _activeCheckpoint!.ViewpointPosition;
            var step = await _handoff.AdvanceAsync(frame, scene, pos, run, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            run.Status(step.StatusKey);
            if (!step.Finished) return StepResult.Continue;
            if (step.Outcome?.Reason == BossEscapeGuard.Reason)
                return StartEscape(segment, scene, step, run);

            if (step.Outcome is { } outcome)
            {
                outcome.Validate();
                string resultKey = outcome.Status switch
                {
                    ChestOutcomeStatus.Empty => "dailyChests.sweepEmpty",
                    ChestOutcomeStatus.Review => "dailyChests.review",
                    _ => "dailyChests.result"
                };
                run.Stage(resultKey, $"{_activeCheckpoint!.ChestId} {outcome.Status} {outcome.Reason} {outcome.ElapsedSeconds:F1}s");
                if (outcome.Status is ChestOutcomeStatus.Empty or ChestOutcomeStatus.CollectedNormal or ChestOutcomeStatus.CollectedMimic)
                {
                    _ledger.RecordOutcome(_activeCheckpoint!.ChestId, _cycleDate, outcome, DateTimeOffset.UtcNow);
                    _completedChests++;
                    if (outcome.Status != ChestOutcomeStatus.Empty)
                        run.Update(run.Live with { CompletedActions = run.Live.CompletedActions + 1 });
                }
                else
                {
                    if (outcome.Detected || outcome is { Status: ChestOutcomeStatus.Review, Views: not null })
                        _ledger.RecordOutcome(_activeCheckpoint!.ChestId, _cycleDate, outcome, DateTimeOffset.UtcNow);
                    _skippedChests++;
                }
            }

            // Clean handoff back to APAP-NEXT GroundTravel: reset continuity and force re-observation.
            var finishedCheckpoint = _activeCheckpoint!;
            ChestHeight.Clear(run, "handoff_end");
            _mode = Mode.Traveling;
            _activeCheckpoint = null;
            _handoffCaptureId = -1;
            _combatBridge?.SetHandoffActive(false);
            _handoff.Reset();

            if (finishedCheckpoint.ExitPolicy == ChestExitPolicy.SegmentEndTeleport)
            {
                // Segment-terminal chest (indoor/cave/one-way): skip in-place takeoff and advance straight to next teleport segment.
                AdvanceSegment();
                return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
            }

            if (step.RequireTeleportRecovery)
            {
                // Unexpected mount-blocked fallback: re-plan ALL remaining uncompleted chests from teleport anchor across as many legs as needed.
                var remainingIds = RemainingUncompletedChestIds(segment, _waypointIndex + 1);
                if (remainingIds.Count > 0 && segment.Route.Points[0].Teleport is { } anchor)
                    InsertRecoverySegments(anchor, remainingIds);
                else
                    _skippedChests += remainingIds.Count;
                AdvanceSegment();
                return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
            }

            // Avoid forcing a full big-map Reobserve when the mount remained airborne near the viewpoint,
            // while clearing stale pre-chest heading/motion so GroundTravel aligns cleanly before accelerating.
            if (step.Outcome?.Recovery == RecoveryHint.OffMountDrifted)
                _travel.Reobserve();
            _continuous = step.FlightRestored;
            _freshResume = true;
            _carryFreshHeading = step.FlightRestored;
            _hint = run.Live.Pose;
            AdvanceWaypoint(run);
            return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
        }

        // Probe before GroundTravel can dispatch inputs. Only candidates need a separate page observation.
        var options = (_handoff as ChestHandoffController)?.BossBar ?? BossBarOptions.Default;
        if (frame != null && _game.IsCurrent(frame) && ChestPerceptionEngine.DetectBossHpBar(frame, options).Hit)
        {
            _combatBridge?.SetHandoffActive(true);
            var world = await _game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            CheckHeightContinuity(run);
            if (world == null) _combatBridge?.TryConsume(frame, out world);
            _combatBridge?.SetHandoffActive(false);
            if (world is { Page: "ap.world", Overlay: null } && world.FrameId == frame.Sequence && _game.IsCurrent(frame))
            {
                if (!_travelBoss.Observe(frame.CaptureId, frame.Sequence, true, options)) return StepResult.Continue;
                run.Release();
                return StartEscape(segment, world, BossEscapeGuard.Escape(0), run);
            }
        }
        _travelBoss.Reset();
        if (_touchdown != null)
        {
            var scene = await _game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            CheckHeightContinuity(run);
            if (_game.BlockedReason is { } blocked)
            {
                ChestHeight.Clear(run, blocked);
                return run.Unavailable(blocked);
            }
            if (_touchdownContinuity != _game.Discontinuity)
            {
                // Session releases may have cut a hold short. Reconfirm arrival before a fresh reset.
                _touchdown = null;
                _travel.Reobserve();
                return StepResult.Continue;
            }
            if (frame == null || !_game.IsCurrent(frame) || scene is not { Page: "ap.world", Overlay: null } ||
                scene.FrameId != frame.Sequence) return StepResult.Continue;
            return AdvanceTouchdown(run);
        }
        var point = segment.Route.Points[_waypointIndex];
        if (!_targetSet)
        {
            run.Update(run.Live with
            {
                GoalIndex = _completedChests + _skippedChests,
                Target = point.Position,
                Height = null,
                Prediction = null,
                Rejoin = null,
                Status = "dailyChests.transit"
            });
            _travel.Target(_waypointIndex, _hint, _continuous, _waypointIndex + 1 == segment.Route.Points.Length, keepMotion: !_freshResume);
            if (point.Teleport == null && frame != null &&
                run.Live.Steering is { Degrees: { } deg, Source: not "lost", CaptureId: var cid, CapturedMs: var ms } &&
                cid == frame.CaptureId && frame.CapturedMs >= ms && frame.CapturedMs - ms <= 2500)
                _travel.SeedHeading(deg, _carryFreshHeading ? frame.CapturedMs : ms);
            _freshResume = false;
            _carryFreshHeading = false;
            _targetSet = true;
            string detail = segment.CheckpointsByWaypointIndex.TryGetValue(_waypointIndex, out var bound)
                ? $"{segment.SegmentId} wp={_waypointIndex} {bound.ChestId}"
                : $"{segment.SegmentId} wp={_waypointIndex} {point.Kind}";
            _transitZ = ChestHeight.Finite(NextTransitZ(segment));
            ChestHeight.Plan(run, "transit", _transitZ);
            run.Stage("dailyChests.target", $"{detail} planZ={ChestHeight.Text(_transitZ)} refHold={point.AltitudeSeconds:F3}s");
        }

        var arrival = await _travel.AdvanceAsync(frame, run, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        CheckHeightContinuity(run);
        if (arrival == Arrival.Approaching)
        {
            // Positioning clears height on loss. Restore only this waypoint's plan on a new fix.
            if (_transitZ.HasValue && frame != null && run.Live is { Height: null, Pose: not null } live &&
                live.PoseCapture == frame.CaptureId && live.PoseMs == frame.CapturedMs && _game.IsCurrent(frame))
                ChestHeight.Plan(run, "transit", _transitZ);
            return StepResult.Continue;
        }
        if (arrival != Arrival.Confirmed) ChestHeight.Clear(run, arrival.ToString());
        if (arrival == Arrival.Unavailable || (arrival == Arrival.Skip && segment.TouchdownResetsByWaypointIndex != null))
        {
            // Fatal session-level block (e.g. session.blocked / nav.menuBlocked) must stop cleanly instead of cascading skips.
            if (_game.BlockedReason is not null)
                return _completedChests > 0 ? StepResult.Partial : StepResult.Unavailable;
            _skippedChests += RemainingUncompletedChestIds(segment, _waypointIndex).Count;
            AdvanceSegment();
            return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
        }

        if (arrival == Arrival.Confirmed &&
            segment.TouchdownResetsByWaypointIndex?.TryGetValue(_waypointIndex, out var reset) == true)
        {
            run.Release();
            _touchdown = new CaveTouchdownSequence(reset, run.NowMs);
            _touchdownContinuity = _game.Discontinuity;
            run.Status("dailyChests.caveReset");
            ChestHeight.Plan(run, "caveReset", reset.PostResetAltitudeMeters);
            run.Log.Add("dailyChests.caveReset", $"{segment.SegmentId} wp={_waypointIndex} hold={reset.HoldMs}ms lift={reset.LiftMs}ms plannedZ={reset.PostResetAltitudeMeters:F3}m");
            return AdvanceTouchdown(run);
        }

        if (arrival == Arrival.Confirmed && _waypointIndex >= _firstPendingWaypoint &&
            segment.CheckpointsByWaypointIndex.TryGetValue(_waypointIndex, out var checkpoint) &&
            !_ledger.IsCompletedForCycle(checkpoint.ChestId, _cycleDate))
        {
            // GroundTravel stops here; isolated handoff controller takes exclusive control.
            // Skip redundant remount/takeoff when no uncompleted chests remain in this segment.
            var effectiveCheckpoint = ChestFlightMath.ResolveEffectiveExitPolicy(
                checkpoint, RemainingUncompletedChestIds(segment, _waypointIndex + 1).Count);
            effectiveCheckpoint.Validate();
            run.Release();
            _activeCheckpoint = effectiveCheckpoint;
            _handoffCaptureId = frame?.CaptureId ?? -1;
            _combatBridge?.SetHandoffActive(true);
            _handoff.Begin(effectiveCheckpoint, run.Live.Pose ?? point.Position, run.NowMs);
            _mode = Mode.Handoff;
            ObserveHandoff(run, effectiveCheckpoint);
            run.Status("dailyChests.handoff");
            return StepResult.Continue;
        }

        _continuous = arrival == Arrival.Confirmed;
        _carryFreshHeading = _continuous && point.Kind == WaypointKind.Stop && point.Teleport == null &&
            !segment.CheckpointsByWaypointIndex.ContainsKey(_waypointIndex) &&
            _hint is { } stopHint && stopHint.DistanceTo(point.Position) <= Math.Max(point.Radius, 4.0);
        if (_continuous) _hint = run.Live.Pose;
        AdvanceWaypoint(run);
        return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
    }

    private StepResult AdvanceTouchdown(RunContext run)
    {
        var (pulse, done) = _touchdown!.Advance(run.NowMs);
        if (pulse != 0)
        {
            var key = pulse < 0 ? _game.Settings.Bindings["descend"] : _game.Settings.Bindings["jump"];
            long issued = run.NowMs;
            run.Send(new(InputKind.Hold, key, Math.Abs(pulse)));
            if (run.Live.Height is { Model: "chest", Stage: "caveReset", TargetZ: { } target })
            {
                var panel = _game.EffectiveFlightSpeed(issued);
                double delta = ChestFlightMath.MetersForHold(pulse / 1000.0, _flightOptions, panel);
                ChestHeight.Action(run, "caveReset", issued, Math.Abs(pulse), target, null, delta, panel,
                    _flightOptions, pulse < 0 ? "descend" : "jump");
            }
        }
        if (done)
        {
            if (run.Live.Height is { Stage: "caveReset", TargetZ: { } z })
            {
                run.Update(run.Live with { Height = null });
                run.Log.Add("dailyChests.caveReset", $"{_segments[_segmentIndex].SegmentId} wp={_waypointIndex} done plannedZ={z:F3}m");
            }
            _touchdown = null;
            _continuous = true;
            _hint = run.Live.Pose;
            AdvanceWaypoint(run);
        }
        return StepResult.Continue;
    }

    private StepResult StartEscape(PlannedChestSegment segment, Scene scene, HandoffStepResult step, RunContext run)
    {
        ChestHeight.Clear(run, "boss_escape");
        var (skipped, remaining) = BossEscapeGuard.Split(
            RemainingUncompletedChestIds(segment, _waypointIndex), _activeCheckpoint?.ChestId);
        string detail = $"{segment.SegmentId} wp={_waypointIndex} chest={skipped} stage={_mode}";
        if (_mode == Mode.Traveling) run.Stage(BossEscapeGuard.StatusKey, detail);
        if (skipped != null)
        {
            _skippedChests++;
            run.Stage("dailyChests.result", $"{skipped} {step.Outcome!.Status} {step.Outcome.Reason}");
        }
        // Never pass a boss incident to the ledger or the normal segment-end/launch branches.
        if (segment.Route.Points[0].Teleport is not { } anchor) return run.Unavailable("nav.unavailable");
        _mode = Mode.Traveling;
        _activeCheckpoint = null;
        _handoffCaptureId = -1;
        _handoff.Reset();
        _combatBridge?.SetHandoffActive(true);
        _escapeAnchor = anchor;
        _escapeDeparture = segment.Route.Points[0];
        _escape = new Positioning(_game);
        _escape.Reset(anchor, departure: _escapeDeparture, requireTeleport: true);
        run.Update(run.Live with { Status = BossEscapeGuard.StatusKey, Target = anchor, Prediction = null,
            GoalIndex = _completedChests + _skippedChests, Rejoin = null, WaitUntilMs = 0 });
        _game.Key(run, scene, "map");

        InsertRecoverySegments(anchor, remaining);
        AdvanceSegment();
        return StepResult.Continue;
    }

    private void InsertRecoverySegments(WorldPoint anchor, List<string> remaining)
    {
        // The route planner can return a subset. Keep all outstanding IDs, even across multiple legs.
        int insert = _segmentIndex + 1;
        while (remaining.Count > 0 && _planner != null)
        {
            var leg = _planner.BuildRecoverySegment(_atlas.Id, _atlas, _game.NavMesh, anchor, remaining);
            if (leg == null) break;
            var picked = leg.CheckpointsByWaypointIndex.Values.Select(c => c.ChestId).ToHashSet(StringComparer.Ordinal);
            if (!picked.IsSubsetOf(remaining) || remaining.RemoveAll(picked.Contains) == 0) break;
            _segments.Insert(insert++, leg);
        }
        _skippedChests += remaining.Count;
    }

    private async ValueTask<StepResult> EscapeAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        // Require an actual teleport even at the last chest or when already close to the pin.
        var position = _escape!;
        _combatBridge?.Clear();
        var scene = await _game.ObserveAsync(frame, run, cancel, position: position).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (_game.BlockedReason is { } blocked) return run.Unavailable(blocked);
        if (frame == null || !_game.IsCurrent(frame)) return StepResult.Continue;
        if (scene == null) _combatBridge?.TryConsume(frame, out scene);
        if (scene == null || scene.FrameId != frame.Sequence) return StepResult.Continue;
        var state = position.Observe(frame, scene, run, cancel);
        if (state == LocationState.Unavailable) return run.Unavailable("nav.unavailable");
        if (state != LocationState.Measured) return StepResult.Continue;
        _combatBridge?.SetHandoffActive(false);
        _escape = null;
        _escapeDeparture = null;
        return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
    }

    private List<string> RemainingUncompletedChestIds(PlannedChestSegment segment, int fromWaypoint) =>
        DailyChestSelection.Pending(segment, fromWaypoint, _firstPendingWaypoint, _ledger, _cycleDate);

    private void AdvanceWaypoint(RunContext run)
    {
        ChestHeight.Clear(run, "waypoint_end");
        _travelBoss.Reset();
        _waypointIndex++;
        _targetSet = false;
        run.Update(run.Live with { GoalIndex = _completedChests + _skippedChests, Target = null, Prediction = null, Rejoin = null });
        if (_waypointIndex >= _segments[_segmentIndex].Route.Points.Length)
            AdvanceSegment();
    }

    private async ValueTask<StepResult> AdvanceWalkChainAsync(Frame? frame, PlannedChestSegment segment, RunContext run, CancellationToken cancel)
    {
        var startPt = segment.Route.Points[0];
        if (_walkApproach == null)
        {
            if (_walkTeleport == null)
            {
                if (startPt.Teleport is not { } anchor) return run.Unavailable("nav.unavailable");
                run.Release();
                _combatBridge?.SetHandoffActive(true);
                _walkTeleport = new Positioning(_game);
                _walkTeleport.Reset(anchor, departure: startPt, requireTeleport: true);
                run.Update(run.Live with
                {
                    Status = "dailyChests.transit",
                    Target = anchor,
                    Prediction = null,
                    GoalIndex = _completedChests + _skippedChests,
                    Rejoin = null,
                    WaitUntilMs = 0
                });
                run.Stage("dailyChests.target", $"{segment.SegmentId} wp=0 WalkTeleport");
            }
            var scene = await _game.ObserveAsync(frame, run, cancel, position: _walkTeleport).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (_game.BlockedReason is { } blocked) return run.Unavailable(blocked);
            if (frame == null || !_game.IsCurrent(frame)) return StepResult.Continue;
            if (scene == null) _combatBridge?.TryConsume(frame, out scene);
            if (scene == null || scene.FrameId != frame.Sequence) return StepResult.Continue;
            var state = _walkTeleport.Observe(frame, scene, run, cancel);
            if (state == LocationState.Unavailable) return run.Unavailable("nav.unavailable");
            if (state != LocationState.Measured) return StepResult.Continue;
            _walkTeleport = null;
            _walkApproach = new WalkApproachSequence(segment.WalkApproach!, run.NowMs);
            _walkContinuity = _game.Discontinuity;
            run.Status("dailyChests.transit");
            run.Stage("dailyChests.walkChain", $"{segment.SegmentId} start steps={segment.WalkApproach!.Steps.Length} mnt={scene.Mounted} fly={scene.Flying}");
            return StepResult.Continue;
        }

        var walkScene = await _game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (_game.BlockedReason is { } walkBlocked) return run.Unavailable(walkBlocked);
        if (walkScene == null && frame != null) _combatBridge?.TryConsume(frame, out walkScene);
        if (_walkContinuity != _game.Discontinuity)
        {
            run.Release();
            _walkApproach = null;
            _walkTeleport = null;
            return StepResult.Continue;
        }
        if (frame == null || !_game.IsCurrent(frame) || walkScene == null || walkScene.FrameId != frame.Sequence ||
            walkScene.Page != "ap.world" || walkScene.Overlay != null)
            return StepResult.Continue;

        if (segment.CheckpointsByWaypointIndex.TryGetValue(1, out var walkCp) &&
            !walkScene.Flying && !walkScene.Mounted && _walkApproach.CurrentStepIndex >= 0 &&
            _game.Locator?.LocateMini(frame, walkScene, run.Live.Pose ?? segment.Route.Points[0].Position, token: cancel) is { Ambiguous: false, Position: { } curPos })
        {
            run.Measure(curPos, 1.0);
            if (curPos.DistanceTo(walkCp.ViewpointPosition) <= 2.5)
            {
                run.Release();
                run.Log.Add("dailyChests.walkChain",
                    $"{segment.SegmentId} arrived_early dist={curPos.DistanceTo(walkCp.ViewpointPosition):F1}m elapsed={_walkApproach.ElapsedMs(run.NowMs) / 1000.0:F1}s");
                _walkApproach = null;
                _waypointIndex = 1;
                _activeCheckpoint = walkCp;
                _handoff.Begin(walkCp, curPos, run.NowMs);
                _handoffCaptureId = frame.CaptureId;
                _handoffWaitSince = 0;
                _handoffWaitReason = "";
                _combatBridge?.SetHandoffActive(true);
                _mode = Mode.Handoff;
                run.Status("dailyChests.handoff");
                ObserveHandoff(run, walkCp);
                return StepResult.Continue;
            }
        }

        var act = _walkApproach.Step(run.NowMs, walkScene.Mounted || walkScene.Flying);
        switch (act.Kind)
        {
            case WalkApproachActionKind.TapDismount:
                run.Log.Add("dailyChests.walkChain", $"{segment.SegmentId} dismount_T mnt={walkScene.Mounted} fly={walkScene.Flying}");
                run.Send(new(InputKind.Tap, "T", act.DurationMs));
                return StepResult.Continue;
            case WalkApproachActionKind.HoldKey:
                if (act.StepStarted)
                {
                    var st = segment.WalkApproach!.Steps[act.StepIndex];
                    run.Log.Add("dailyChests.walkChain", $"{segment.SegmentId} step={act.StepIndex + 1}/{segment.WalkApproach.Steps.Length} key={st.Binding} ms={st.DurationMs}");
                }
                run.Send(new(InputKind.Hold, _game.Settings.Bindings[act.Binding], act.DurationMs));
                return StepResult.Continue;
            case WalkApproachActionKind.Release:
                run.Release();
                return StepResult.Continue;
            case WalkApproachActionKind.Done:
                run.Release();
                run.Stage("dailyChests.walkChain", $"{segment.SegmentId} handoff elapsed={_walkApproach.ElapsedMs(run.NowMs) / 1000.0:F1}s");
                _walkApproach = null;
                _waypointIndex = 1;
                if (!segment.CheckpointsByWaypointIndex.TryGetValue(1, out var cp))
                {
                    AdvanceSegment();
                    return _segmentIndex >= _segments.Count ? Finish(run) : StepResult.Continue;
                }
                _activeCheckpoint = cp;
                _handoff.Begin(cp, run.Live.Pose ?? cp.ViewpointPosition, run.NowMs);
                _handoffCaptureId = frame.CaptureId;
                _handoffWaitSince = 0;
                _handoffWaitReason = "";
                _combatBridge?.SetHandoffActive(true);
                _mode = Mode.Handoff;
                run.Status("dailyChests.handoff");
                ObserveHandoff(run, cp);
                return StepResult.Continue;
            default:
                return StepResult.Continue;
        }
    }

    private void AdvanceSegment()
    {
        _touchdown = null;
        _walkTeleport = null;
        _walkApproach = null;
        _travelBoss.Reset();
        _segmentIndex++;
        _firstPendingWaypoint = 0;
        RewindSegment();
    }

    private void RewindSegment()
    {
        _publishedRoute = null;
        _waypointIndex = 0;
        _transitZ = null;
        _afterCaveReset = false;
        _travel = null;
        _targetSet = false;
        _continuous = false;
        _freshResume = false;
        _carryFreshHeading = false;
        _hint = null;
    }

    private void LogActivityWait(RunContext run, string reason)
    {
        long now = run.NowMs;
        if (_handoffWaitReason != reason)
        {
            _handoffWaitReason = reason;
            _handoffWaitSince = now;
            return;
        }
        if (now - _handoffWaitSince < 1500 || now - _handoffWaitLogged < 1500) return;
        _handoffWaitLogged = now;
        run.Log.Add("dailyChests.wait", $"{_activeCheckpoint?.ChestId} stage=Activity reason={reason} wait={(now - _handoffWaitSince) / 1000.0:F1}s");
    }

    private StepResult Finish(RunContext run)
    {
        ChestHeight.Clear(run, "finished");
        run.Submit(Spec, OutputField.Skipped, _skippedChests);
        if (_skippedChests > 0) run.Warn("dailyChests.skipped");
        if (Count > 0 && _completedChests == 0 && _skippedChests > 0) return StepResult.Unavailable;
        return _skippedChests > 0 ? StepResult.Partial : StepResult.Done;
    }

    public void Dispose()
    {
        _combatBridge?.SetHandoffActive(false);
        InterruptHandoff();
        if (_handoff is IDisposable disposableHandoff)
            disposableHandoff.Dispose();
        _game.Dispose();
    }
}
