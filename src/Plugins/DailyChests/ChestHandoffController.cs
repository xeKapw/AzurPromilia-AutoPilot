using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

/// <summary>Uses the activity's session and segments. Reset is per checkpoint, Dispose is per run.</summary>
public sealed partial class ChestHandoffController : IChestHandoffController, IDisposable
{
    private readonly GameSession _game;
    private readonly AtlasInfo _atlas;
    private readonly IReadOnlyList<PlannedChestSegment> _segments;
    private readonly IChestPerceptionEngine _vision;
    private readonly IChestCheckpointPolicy _policy;
    private readonly ChestHandoffOptions _options;
    private readonly TurnCalibration _turn;
    private readonly BossEscapeGuard _bossGuard = new();
    internal BossBarOptions BossBar => (_vision as ChestPerceptionEngine)?.BossBar ?? BossBarOptions.Default;
    internal void ResetBossGuard() => _bossGuard.Reset();
    private static readonly string[] Directions = ["forward", "right", "backward", "left"];

    private ChestCheckpointSpec _spec = null!;
    private PlannedChestSegment _segment = null!;
    private ChestOutcome? _outcome;
    private HandoffStage _stage;
    private long _start, _ready, _lastSequence, _lastStamp, _recoverAt, _flyingSince, _launchAt, _source;
    private long _dashStart, _dismountAt, _walkStart, _airInteractStartMs, _noCameraSince, _mountUnknownSince, _waitSince, _lastWaitLog, _lastCombatLog;
    private double _z, _returnZ, _sweepBestScore, _dashBestDist, _dashSegmentStartDist, _walkBestDist, _lastChestCenterX = 0.5;
    private ChestDetectionBox? _sweepBestBox;
    private double[] _angles = [];
    private int _angle, _angleTurns, _nudge, _jump, _attempts, _dismountTries, _walkHops, _walkStalls, _walkTurns, _walkVisualTurns, _walkVisualSteps, _walkVisualAimTurns, _walkVisualPreAimTurns, _walkVisualBlindSteps, _blindAngle, _dashLimitMs, _dashSegmentsDone, _dashSegmentLimit;
    private string _waitReason = "";
    private bool _dashing, _dashDone, _dashAwaitingSettleLog, _landed, _dismountSent, _dismountEscaped, _interacting, _everPressedInteract, _airInteractFallbackUsed, _settling, _walkMovedSinceEval, _walkOriented, _walkVisualDone, _walkVisualPreAimed, _walkVisualLocked, _walkBackoffRescanUsed, _sweepCheckedCurrentView, _touchdownCalibrated;
    private WorldPoint _position;
    private ChestPoint3D Chest => _spec.ChestPosition;
    private double TargetZ => Chest.Z + Math.Max(0.0, _spec.ViewpointAltitudeAboveChestMeters);
    private HandoffStepResult Pending => new(false, _stage, StatusKey: _stage == HandoffStage.CaptureViews
        ? "dailyChests.viewsBegin" : "dailyChests.handoff");

    public ChestHandoffController(GameSession game, AtlasInfo atlas, IReadOnlyList<PlannedChestSegment> segments,
        IChestPerceptionEngine vision, IChestCheckpointPolicy policy, ChestHandoffOptions? options = null,
        TurnCalibration? turn = null)
    {
        _options = options ?? new();
        _options.Validate();
        (_game, _atlas, _segments, _vision, _policy) = (game, atlas, segments, vision, policy);
        _turn = turn ?? new(game.Settings.TurnProfile());
    }

    public void Dispose() => _vision.Dispose();

    public void Reset()
    {
        ResetBossGuard();
        _policy.Reset();
        _outcome = null;
        _stage = HandoffStage.Idle;
        _ready = _recoverAt = _flyingSince = _launchAt = _dashStart = _dismountAt = _walkStart = _airInteractStartMs = 0;
        _noCameraSince = _mountUnknownSince = _waitSince = _lastWaitLog = _lastCombatLog = 0;
        _lastSequence = _lastStamp = -1;
        _source = -1;
        _heightLocationLost = false;
        _heightPlan = null;
        _sweepBestScore = 0;
        _lastChestCenterX = 0.5;
        _dashBestDist = _dashSegmentStartDist = _walkBestDist = double.PositiveInfinity;
        _sweepBestBox = null;
        _angle = _angleTurns = _nudge = _jump = _attempts = _dismountTries = _walkHops = _walkStalls = _walkTurns = _walkVisualTurns = _walkVisualSteps = _walkVisualAimTurns = _walkVisualPreAimTurns = _walkVisualBlindSteps = _dashLimitMs = _dashSegmentsDone = _dashSegmentLimit = 0;
        _blindAngle = -1;
        _waitReason = "";
        _dashing = _dashDone = _dashAwaitingSettleLog = _landed = _dismountSent = _dismountEscaped = _interacting = _everPressedInteract = _airInteractFallbackUsed = _settling = _walkMovedSinceEval = _walkOriented = _walkVisualDone = _walkVisualPreAimed = _walkVisualLocked = _walkBackoffRescanUsed = _sweepCheckedCurrentView = _touchdownCalibrated = false;
        _mapDashUsed = _preDashDropped = _bodyAligned = false;
        ResetSweepEvidence();
        _chestDetected = _missedSweep = false;
        ResetAim();
        ResetCameraCourse();
        ResetTouchdownState();
        ResetOverheadState();
        // Keep the popup watermark until the next run, including during transit.
    }

    public void Begin(ChestCheckpointSpec spec, WorldPoint arrivalPosition, long nowMs)
    {
        spec.Validate();
        Reset();
        _spec = spec;
        _position = arrivalPosition;
        _start = nowMs;
        _segment = _segments.FirstOrDefault(s =>
            s.CheckpointsByWaypointIndex.TryGetValue(spec.WaypointIndex, out var checkpoint) &&
            ChestFlightMath.MatchesCheckpointIdentity(checkpoint, spec))
            ?? throw new DataError("dailyChests.invalidSpec");
        double? arrival = _segment.WalkApproach != null
            ? Chest.Z
            : PlannedArrivalZ(_segment, spec.WaypointIndex);
        _z = _returnZ = arrival ?? double.NaN;
        _angles = ChestFlightMath.Sweep(Geometry.Bearing(arrivalPosition, Chest.ToWorld2D()),
            _options.SweepStepDeg, spec.ForceApproach || !_options.SweepFullCircle).ToArray();
        _stage = HandoffStage.AdjustAltitudeAndSettle;
    }

    public async ValueTask<HandoffStepResult> AdvanceAsync(Frame frame, Scene scene, WorldPoint currentPosition,
        RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        long now = run.NowMs;
        if (_stage is HandoffStage.Idle or HandoffStage.Complete) throw new DataError("dailyChests.handoffInactive");
        // Check before cooldowns, dash, combat and recovery. A candidate suspends further inputs.
        bool boss = scene.FrameId == frame.Sequence && scene is { Page: "ap.world", Overlay: null } &&
            _game.IsCurrent(frame) && ChestPerceptionEngine.DetectBossHpBar(frame, BossBar).Hit;
        if (_bossGuard.Observe(frame.CaptureId, frame.Sequence, boss, BossBar))
        {
            run.Release();
            run.Stage(BossEscapeGuard.StatusKey, $"{_spec.ChestId} wp={_spec.WaypointIndex} stage={_stage}");
            _stage = HandoffStage.Complete;
            return BossEscapeGuard.Escape((now - _start) / 1000.0);
        }
        if (boss) return Pending;
        if (!double.IsFinite(_z))
        {
            _outcome = Review("missing_takeoff_altitude", now);
            return Finish(run, false);
        }
        if (_stage == HandoffStage.CaptureViews && now >= _viewsUntil)
            return EndViews(run);
        if (_stage is not (HandoffStage.RecoverFlight or HandoffStage.CaptureViews) && now - _start >= _spec.MaxStaySeconds * 1000)
            return Exit(run, Review("checkpoint_timeout", now));
        if (_stage == HandoffStage.RecoverFlight && now - _recoverAt >= _options.RecoveryBudgetMs)
            return Finish(run, false);
        if (_source != frame.CaptureId)
        {
            _source = frame.CaptureId;
            _lastSequence = _lastStamp = -1;
            _flyingSince = 0;
            _dashing = false;
            _window.Reset();
            _ascendWindow.Reset();
            ResetCameraCourse();
        }
        if (now < _ready) return Pending;
        if (frame.CapturedMs < _ready || scene.FrameId != frame.Sequence ||
            frame.Sequence > 0 && frame.Sequence <= _lastSequence || frame.CapturedMs <= _lastStamp)
        {
            LogWait(run, now, frame.CapturedMs < _ready ? "frame_before_ready" : "stale_frame", scene, null);
            return Pending;
        }
        if (scene.Page != "ap.world" || scene.Overlay != null || !_game.IsCurrent(frame))
        {
            LogWait(run, now, scene.Overlay != null ? $"overlay:{scene.Overlay}" : $"page:{scene.Page}", scene, null);
            return Pending;
        }
        (_lastSequence, _lastStamp) = (frame.Sequence, frame.CapturedMs);
        if (run.Live.Pose.HasValue) _position = currentPosition;
        scene = scene with { CameraDeg = ObserveFusedCamera(frame, scene, run, cancel) };
        if (_stage == HandoffStage.CaptureViews) return Photograph(frame, scene, run, cancel);

        if (_touchdownPhase != TouchdownPhase.None)
            return await AdvanceTouchdownAsync(frame, scene, run, cancel).ConfigureAwait(false);

        if (_stage == HandoffStage.AdjustAltitudeAndSettle)
        {
            if (scene.Flying && Adjust(run, TargetZ)) { ClearWait(); return Pending; }
            if (!_settling)
            {
                ClearWait();
                _settling = true;
                _ready = now + _options.SettleMs;
                return Pending;
            }
            ClearWait();
            _stage = HandoffStage.SweepVisual;
        }
        if (_stage == HandoffStage.RecoverFlight)
            return Recover(frame, scene, run, cancel);

        // Single-frame F-prompt fast path on arrival: interact immediately before spinning through sweep turns.
        if (_stage == HandoffStage.SweepVisual && _window.Frames == 0 && _vision is ChestPerceptionEngine fastEngine)
        {
            var fastSnap = await fastEngine.InspectAsync(frame, scene, now, detectObjects: false, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (fastSnap.FrameSequence != frame.Sequence || !_game.IsCurrent(frame))
            {
                LogWait(run, now, "snap_mismatch", scene, fastSnap);
                return Pending;
            }
            if (fastSnap.InteractPromptVisible)
            {
                _chestDetected = true;
                ClearWait();
                _sweepCheckedCurrentView = true;
                _stage = HandoffStage.ApproachAndInteract;
                run.Log.Add("dailyChests.sweep", $"{_spec.ChestId} hit=prompt_fast");
                return Interact(frame, scene, fastSnap, run);
            }
        }
        if (_stage == HandoffStage.SweepVisual && !(_segment.WalkApproach != null && !_sweepCheckedCurrentView))
        {
            if (scene.CameraDeg is { } camera)
            {
                _noCameraSince = 0;
                double yaw = Geometry.Turn(camera, SweepHeading);
                if (Math.Abs(yaw) > _options.SweepAimToleranceDeg && _window.Frames == 0)
                {
                    int turnLimit = _angle == 0 && !_recheckHeading.HasValue
                        ? ChestFlightMath.EffectiveTurnBudget(Math.Max(_options.MaxSweepTurnsPerAngle, _options.InitialSweepMaxTurns), 180.0, _turn.PixelsPerDegree, maxCap: 12)
                        : ChestFlightMath.EffectiveTurnBudget(_options.MaxSweepTurnsPerAngle, _options.SweepStepDeg * 2, _turn.PixelsPerDegree, maxCap: 8);
                    if (_angleTurns < turnLimit)
                    {
                        _angleTurns++;
                        ClearWait();
                        return Turn(run, yaw, _options.SweepWindowSettleMs);
                    }
                    run.Log.Add("dailyChests.wait", $"{_spec.ChestId} stage={_stage} reason=turn_cap angle={_angle}/{_angles.Length} yaw={yaw:F0} cap={turnLimit} ppd={_turn.PixelsPerDegree:F2}");
                }
                else if (_window.Drifted(camera, _options.SweepAimToleranceDeg))
                {
                    _window.Reset();
                    _ready = now + _options.SweepWindowSettleMs;
                    return Pending;
                }
            }
            else
            {
                if (_noCameraSince == 0) _noCameraSince = now;
                if (now - _noCameraSince < _options.CameraMissingFallbackMs)
                {
                    LogWait(run, now, "no_camera", scene, null);
                    return Pending;
                }
                if (_blindAngle != _angle && !_recheckHeading.HasValue)
                {
                    _blindAngle = _angle;
                    // On arrival (angle 0), scan the current facing first instead of blindly turning +45 deg away.
                    if (_angle > 0)
                    {
                        double delta = Geometry.Turn(_angles[_angle - 1], _angles[_angle]);
                        if (Math.Abs(delta) < _options.AimToleranceDeg) delta = _options.SweepStepDeg;
                        run.Log.Add("dailyChests.wait", $"{_spec.ChestId} stage={_stage} reason=blind_turn angle={_angle}/{_angles.Length} delta={delta:F0}");
                        ClearWait();
                        return Turn(run, delta, _options.SweepWindowSettleMs);
                    }
                }
            }
        }
        // Keep YOLO active during initial grounded walk 360-degree visual scan; skip YOLO during fast air dash and post-scan nudges.
        bool walkVisualActive = _stage == HandoffStage.ApproachAndInteract && !_interacting && !scene.Flying && (_landed || _dismountSent) && !_walkVisualDone;
        bool hudOnly = _stage == HandoffStage.ApproachAndInteract && !_interacting && !walkVisualActive && (!scene.Flying || _dashing || _dashDone);
        var snap = hudOnly && _vision is ChestPerceptionEngine engine
            ? await engine.InspectAsync(frame, scene, now, detectObjects: false, cancel).ConfigureAwait(false)
            : await _vision.InspectAsync(frame, scene, now, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (snap.FrameSequence != frame.Sequence || !_game.IsCurrent(frame))
        {
            LogWait(run, now, "snap_mismatch", scene, snap);
            return Pending;
        }
        if (_stage == HandoffStage.SweepVisual)
        {
            bool wasCurrentViewProbe = _segment.WalkApproach != null && !_sweepCheckedCurrentView;
            if (_vision is ChestPerceptionEngine pe)
            {
                foreach (var (isMimic, box) in pe.Detections)
                {
                    if (!isMimic && box.Confidence > _sweepBestScore)
                    {
                        _sweepBestScore = box.Confidence;
                        _sweepBestBox = box;
                    }
                }
            }
            if (snap.BestChest is { } bc && bc.Confidence > _sweepBestScore)
            {
                _sweepBestScore = bc.Confidence;
                _sweepBestBox = bc;
            }
            if (snap.BestChest is { } other && scene.CameraDeg is { } sweepFacing &&
                !ChestFlightMath.MatchesSearchBearing(_position, Chest.ToWorld2D(), sweepFacing, other, _options))
            {
                run.Log.Add("dailyChests.sweep", $"{_spec.ChestId} off_bearing camera={sweepFacing:F0} x={other.CenterX:F2}");
                snap = snap with { BestChest = null };
            }
            if (!snap.InteractPromptVisible)
            {
                _ready = frame.CapturedMs + ChestSweepWindow.IntervalMs;
                if (!_window.Add(snap.BestChest, scene.CameraDeg))
                    return Pending;
                if (!_window.Confirmed && snap.MountHudVisible is null && !scene.Flying)
                {
                    if (_mountUnknownSince == 0) _mountUnknownSince = now;
                    if (now - _mountUnknownSince < _options.MountUnknownLimitMs)
                    {
                        LogWait(run, now, "mount_unknown", scene, snap);
                        return Pending;
                    }
                }
                else _mountUnknownSince = 0;
                snap = snap with { BestChest = FinishSweepWindow(scene, run, wasCurrentViewProbe) };
            }
            _sweepCheckedCurrentView = true;
            if (snap.BestChest is null && !snap.InteractPromptVisible)
            {
                ClearWait();
                _angleTurns = 0;
                if (wasCurrentViewProbe) return Pending;
                if (_recheckHeading.HasValue)
                {
                    _recheckHeading = null;
                    if (_angle < _angles.Length) return Pending;
                }
                else
                {
                    if (_angle == 0) run.Log.Add("dailyChests.sweepCenter", _spec.ChestId);
                    if (++_angle < _angles.Length) return Pending;
                    if (_suspect is { } suspect)
                    {
                        _recheckHeading = suspect.Heading;
                        _suspect = null;
                        return Pending;
                    }
                }
                if (TryStartEmptyTouchdown(run, scene) is { } calibrated) return calibrated;
                string bestInfo = _sweepBestBox is { } b ? $"{b.Confidence:F2}@({b.CenterX:F2},{b.CenterY:F2})" : "none";
                run.Log.Add("dailyChests.sweep", $"{_spec.ChestId} maxChest={bestInfo} force={_spec.ForceApproach}");
                _missedSweep = true;
                if (!_spec.ForceApproach)
                    return Exit(run, new(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "sweep_empty",
                        ElapsedSeconds: (run.NowMs - _start) / 1000.0));
            }
            else
            {
                ClearWait();
                if (snap.BestChest is { } found) _lastChestCenterX = found.CenterX;
                string hitInfo = snap.BestChest is { } hb ? $"{hb.Confidence:F2}@({hb.CenterX:F2},{hb.CenterY:F2})" : "prompt";
                run.Log.Add("dailyChests.sweep", $"{_spec.ChestId} hit={hitInfo}");
            }
            _stage = HandoffStage.ApproachAndInteract;
        }

        if (snap.InteractPromptVisible) _chestDetected = true;
        bool walking = !scene.Flying && snap.MountHudVisible == false;
        bool located = false;
        if (!_interacting || scene.Flying || walking && !_landed)
        {
            located = Locate(frame, scene, run, cancel);
            if (located && walking) CalibrateStanding(run);
        }
        cancel.ThrowIfCancellationRequested();
        if (!_game.IsCurrent(frame)) return Pending;
        if (_interacting)
        {
            ClearWait();
            return Interact(frame, scene, snap, run);
        }
        if (ChestFlightMath.ShouldCompleteOnLateReward(_everPressedInteract, snap.Reward, _options.RewardMinYuni))
        {
            ClearWait();
            run.Log.Add("dailyChests.interact",
                $"{_spec.ChestId} reward_after_fallback kind={snap.Reward.Kind} yuni={snap.Reward.YuniAmount} fly={scene.Flying}");
            return Exit(run, new(ChestOutcomeStatus.CollectedNormal,
                scene.Flying ? RecoveryHint.InPlaceMounted : RecoveryHint.OffMountDrifted,
                "reward_confirmed", Reward: snap.Reward, ElapsedSeconds: (now - _start) / 1000.0,
                MinSingleYuniChecked: _options.RewardMinYuni));
        }
        if (_dashing)
        {
            if (snap.InteractPromptVisible)
            {
                _dashing = false;
                _dashDone = true;
                _dashSegmentsDone++;
                _dashAwaitingSettleLog = false;
                ClearWait();
                run.Release();
                run.Log.Add("dailyChests.dash",
                    $"{_spec.ChestId} stop reason=prompt seg={_dashSegmentsDone}/{_dashSegmentLimit} elapsed={(now - _dashStart) / 1000.0:F2}s");
                if (scene.Flying)
                    return Key(run, "backward", _options.PromptBrakeMs, _options.PromptBrakeSettleMs);
                return Pending;
            }
            return ContinueDash(scene, located, run);
        }
        if (snap.InteractPromptVisible && !(_airInteractFallbackUsed && scene.Flying))
        {
            ClearWait();
            return Interact(frame, scene, snap, run);
        }
        if (!located)
        {
            LogWait(run, now, "no_locate", scene, snap);
            return Pending;
        }
        if (walking)
            return WalkAndNudge(scene, snap, run);
        if (_dismountSent)
        {
            if (now - _dismountAt >= _options.DismountRetryMs)
            {
                if (_dismountTries < 3)
                {
                    if (_dismountTries == 1 && scene.Flying && !_dismountEscaped)
                    {
                        _dismountEscaped = true;
                        ClearWait();
                        return Key(run, "backward", _options.EscapeMs, 120);
                    }
                    _dismountSent = false;
                    return Dismount(run);
                }
                if (ChestFlightMath.ShouldAbortDismount(_dismountTries, now - _dismountAt, _options.DismountRetryMs))
                {
                    double dist = _position.DistanceTo(Chest.ToWorld2D());
                    run.Log.Add("dailyChests.interact",
                        $"{_spec.ChestId} dismount_failed tries={_dismountTries} fly={scene.Flying} mnt={snap.MountHudVisible} dist={dist:F1}m");
                    return Exit(run, Review("dismount_failed", now));
                }
            }
            LogWait(run, now, "await_dismount", scene, snap);
            return Pending;
        }
        if (!scene.Flying && snap.MountHudVisible != true)
        {
            LogWait(run, now, "mount_hud_unknown", scene, snap);
            return Pending;
        }
        return Approach(scene, snap, run);
    }

    private bool Locate(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        var fix = _game.Locator?.LocateMini(frame, scene, _position, token: cancel);
        if (fix is not { Ambiguous: false, Position: { } point } || !_game.IsCurrent(frame))
        {
            _heightLocationLost = true;
            ChestHeight.Clear(run, "position_lost");
            return false;
        }
        if (_heightLocationLost)
        {
            _heightLocationLost = false;
            if (_heightPlan is { } plan) ChestHeight.Plan(run, plan.Stage, plan.Target);
        }
        _position = point;
        run.Measure(point, fix.Score);
        return true;
    }

    private HandoffStepResult Approach(Scene scene, ChestPerceptionSnapshot snap, RunContext run)
    {
        if (scene.Flying)
        {
            if (_overheadPhase != OverheadPhase.None)
                return AdvanceOverheadReposition(scene, run);
            double distance = _position.DistanceTo(Chest.ToWorld2D());
            if (_dashAwaitingSettleLog)
            {
                _dashAwaitingSettleLog = false;
                double moved = double.IsFinite(_dashSegmentStartDist) ? _dashSegmentStartDist - distance : 0;
                run.Log.Add("dailyChests.dash",
                    $"{_spec.ChestId} settle seg={_dashSegmentsDone}/{_dashSegmentLimit} dist={distance:F1}m moved={moved:F1}m");
            }
            if (_dashDone) return TryOverheadRepositionOrDismount(scene, run, "dash_done");
            if (distance <= _options.DashStopRadiusMeters)
            {
                _dashDone = true;
                return TryOverheadRepositionOrDismount(scene, run, "arrived_radius");
            }
            if (_dashSegmentsDone > 0 &&
                ChestFlightMath.ShouldStopDashRetry(distance, _dashSegmentStartDist, _dashSegmentsDone, _dashSegmentLimit, _options))
            {
                _dashDone = true;
                run.Log.Add("dailyChests.dash",
                    $"{_spec.ChestId} stop reason=stalled seg={_dashSegmentsDone}/{_dashSegmentLimit} dist={distance:F1}m");
                return TryOverheadRepositionOrDismount(scene, run, "dash_stalled");
            }
            if (TryPreDashDrop(run, scene) is { } drop) return drop;
            if (AimForDash(scene, snap, run, distance) is { } aiming) return aiming;
            if (_dashSegmentLimit == 0)
                _dashSegmentLimit = ChestFlightMath.PlanDashSegments(distance, _options);
            var dashPanel = EffectiveFlightSpeed(run.NowMs);
            int limitMs = ChestFlightMath.PlanDashSegmentMs(distance, _options, dashPanel);
            if (_dashSegmentLimit <= 0 || limitMs <= 0)
            {
                _dashDone = true;
                return TryOverheadRepositionOrDismount(scene, run, "dash_zero");
            }
            ClearWait();
            _window.Reset();
            _dashing = true;
            _dashStart = run.NowMs;
            _dashBestDist = distance;
            _dashSegmentStartDist = distance;
            _dashLimitMs = limitMs;
            int pulseMs = Math.Min(_options.DashPulseMs, limitMs);
            run.Send(new(InputKind.Hold, _game.Settings.Bindings["forward"], pulseMs));
            run.Log.Add("dailyChests.dash",
                $"{_spec.ChestId} start seg={_dashSegmentsDone + 1}/{_dashSegmentLimit} dist={distance:F1}m max={_dashLimitMs}ms {ChestHeight.HorizontalSpeedLog(dashPanel)}");
            return Pending;
        }
        if (!_landed)
        {
            CalibrateStanding(run);
            _ready = run.NowMs + _options.LandingSettleMs;
            return Pending;
        }
        return Dismount(run);
    }

    private HandoffStepResult ContinueDash(Scene scene, bool located, RunContext run)
    {
        ClearWait();
        long now = run.NowMs;
        long elapsed = now - _dashStart;
        double distance = _position.DistanceTo(Chest.ToWorld2D());
        if (located && distance < _dashBestDist) _dashBestDist = distance;

        int limitMs = _dashLimitMs > 0 ? _dashLimitMs : _options.DashMaxMs;
        string? stopReason = null;
        if (!scene.Flying) stopReason = "landed";
        else if (located && distance <= _options.DashStopRadiusMeters) stopReason = "arrived";
        else if (located && elapsed >= _options.DashMinOvershootMs && distance - _dashBestDist >= _options.DashOvershootMeters)
            stopReason = "overshoot";
        else if (elapsed >= limitMs) stopReason = "segment_time";

        if (stopReason != null)
        {
            _dashing = false;
            _dashSegmentsDone++;
            bool finished = stopReason != "segment_time" || _dashSegmentsDone >= _dashSegmentLimit;
            _dashDone = finished;
            _dashAwaitingSettleLog = scene.Flying && stopReason == "segment_time";
            _lostAt = _searchTurns = _searchSide = _aimTurns = 0;
            _confirmedAtMs = _visualCenteredAtMs = 0;
            _window.Reset();
            run.Release();
            run.Log.Add("dailyChests.dash",
                $"{_spec.ChestId} stop reason={stopReason} seg={_dashSegmentsDone}/{_dashSegmentLimit} dist={distance:F1}m elapsed={elapsed / 1000.0:F2}s");
            if (scene.Flying)
                return Key(run, "backward", _options.BrakeMs, _options.BrakeSettleMs);
            return Pending;
        }
        // Keep W held seamlessly with rolling pulses clamped to the segment limit.
        int pulseMs = Math.Clamp((int)(limitMs - elapsed), 1, _options.DashPulseMs);
        run.Send(new(InputKind.Hold, _game.Settings.Bindings["forward"], pulseMs));
        return Pending;
    }

    private HandoffStepResult WalkAndNudge(Scene scene, ChestPerceptionSnapshot snap, RunContext run)
    {
        double distance = _position.DistanceTo(Chest.ToWorld2D());
        if (!_walkVisualDone)
        {
            if (_walkStart == 0) _walkStart = run.NowMs;
            if (run.NowMs - _walkStart >= _options.WalkApproachBudgetMs)
            {
                _walkVisualDone = true;
            }
            else
            {
                if (!_walkVisualPreAimed && _walkVisualSteps == 0 && _walkVisualTurns == 0)
                {
                    if (distance >= _options.WalkBearingFilterMinDistMeters && scene.CameraDeg is { } initCam)
                    {
                        double aimYaw = Geometry.Turn(initCam, Geometry.Bearing(_position, Chest.ToWorld2D()));
                        if (Math.Abs(aimYaw) > _options.SweepAimToleranceDeg && _walkVisualPreAimTurns < 3)
                        {
                            _walkVisualPreAimTurns++;
                            ClearWait();
                            return Turn(run, aimYaw);
                        }
                    }
                    _walkVisualPreAimed = true;
                }
                var walkBox = snap.BestChest is { } wb &&
                    ChestFlightMath.MatchesWalkBearing(_position, Chest.ToWorld2D(), scene.CameraDeg, wb, _options)
                    ? wb : null;
                if (walkBox != null && !_walkVisualLocked)
                {
                    _chestDetected = _walkVisualLocked = true;
                    _walkStart = run.NowMs;
                }
                var vPlan = ChestFlightMath.PlanWalkVisual(
                    walkBox, _walkVisualTurns, _walkVisualSteps, _walkVisualAimTurns, _options,
                    _walkVisualBlindSteps, distance, afterBackoff: _walkBackoffRescanUsed);
                if (walkBox is { } seenBox) _lastChestCenterX = seenBox.CenterX;
                if (vPlan.Action == "turn")
                {
                    double yaw = vPlan.YawDeg;
                    if (walkBox == null)
                    {
                        if (_walkVisualTurns == 0 && Math.Abs(_lastChestCenterX - 0.5) > 0.12)
                            yaw = Math.CopySign(_options.WalkVisualStepDeg, _lastChestCenterX - 0.5);
                        _walkVisualTurns++;
                    }
                    else _walkVisualAimTurns++;
                    ClearWait();
                    return Turn(run, yaw);
                }
                if (vPlan.Action == "forward")
                {
                    _walkVisualSteps++;
                    _walkVisualAimTurns = 0;
                    _walkVisualTurns = 0;
                    _walkVisualBlindSteps = 0;
                    _walkOriented = true;
                    var b = walkBox!;
                    run.Log.Add("dailyChests.walk",
                        $"{_spec.ChestId} visual_step={_walkVisualSteps}/{_options.WalkVisualMaxSteps} conf={b.Confidence:F2}@({b.CenterX:F2},{b.CenterY:F2}) ms={vPlan.DurationMs}");
                    ClearWait();
                    return Key(run, "forward", vPlan.DurationMs, _options.WalkSettleMs);
                }
                if (vPlan.Action == "blind_forward")
                {
                    _walkVisualSteps++;
                    _walkVisualBlindSteps++;
                    _walkOriented = true;
                    run.Log.Add("dailyChests.walk",
                        $"{_spec.ChestId} visual_blind_step={_walkVisualSteps}/{_options.WalkVisualMaxSteps} dist={distance:F1}m ms={vPlan.DurationMs}");
                    ClearWait();
                    return Key(run, "forward", vPlan.DurationMs, _options.WalkSettleMs);
                }
                _walkVisualDone = true;
            }
        }
        if (distance > _options.WalkMapStopRadiusMeters && _walkStalls < _options.ApproachStallLimit)
        {
            if (_walkStart == 0) _walkStart = run.NowMs;
            if (run.NowMs - _walkStart < _options.WalkApproachBudgetMs)
            {
                var progress = ChestFlightMath.EvaluateWalkProgress(
                    distance, _walkBestDist, _walkStalls, _walkMovedSinceEval, _options);
                _walkBestDist = progress.BestDistance;
                _walkStalls = progress.Stalls;
                _walkMovedSinceEval = false;

                if (!progress.Aborted)
                {
                    if (scene.CameraDeg is { } camera)
                    {
                        _noCameraSince = 0;
                        double yaw = Geometry.Turn(camera, Geometry.Bearing(_position, Chest.ToWorld2D()));
                        if (Math.Abs(yaw) > _options.AimToleranceDeg * 2)
                        {
                            if (_walkTurns < _options.MaxWalkTurns)
                            {
                                _walkTurns++;
                                ClearWait();
                                return Turn(run, yaw);
                            }
                            _walkStalls = _options.ApproachStallLimit;
                        }
                        else
                        {
                            _walkOriented = true;
                        }
                    }
                    else
                    {
                        if (_noCameraSince == 0) _noCameraSince = run.NowMs;
                        if (run.NowMs - _noCameraSince < _options.CameraMissingFallbackMs)
                        {
                            LogWait(run, run.NowMs, "walk_no_camera", scene, null);
                            return Pending;
                        }
                    }

                    if (_walkStalls < _options.ApproachStallLimit)
                    {
                        var step = ChestFlightMath.PlanWalkStep(
                            distance, _walkBestDist, _walkHops, _dashDone, scene.CameraDeg.HasValue, _options);
                        if (!step.AbortWalk && step.Key != null)
                        {
                            _walkHops++;
                            _walkTurns = 0;
                            _walkMovedSinceEval = true;
                            if (!scene.CameraDeg.HasValue) _noCameraSince = 0;
                            if (step.Key == "backward" && !_walkBackoffRescanUsed)
                            {
                                _walkBackoffRescanUsed = true;
                                _walkVisualDone = false;
                                _walkVisualTurns = _walkVisualSteps = _walkVisualAimTurns = _walkVisualPreAimTurns = _walkVisualBlindSteps = 0;
                                _walkVisualPreAimed = _walkVisualLocked = false;
                                _walkStart = run.NowMs;
                                _walkBestDist = double.PositiveInfinity;
                                _walkStalls = 0;
                                run.Log.Add("dailyChests.walk", $"{_spec.ChestId} backoff_reopen_visual dist={distance:F1}m ms={step.DurationMs}");
                            }
                            ClearWait();
                            return Key(run, step.Key, step.DurationMs, _options.WalkSettleMs);
                        }
                        _walkStalls = _options.ApproachStallLimit;
                    }
                }
            }
        }
        ClearWait();
        if (_nudge >= Directions.Length * _options.NudgeRounds)
        {
            double pScore = (_vision as ChestPerceptionEngine)?.LastPromptScore ?? -1;
            string cam = scene.CameraDeg is { } c ? $"{c:F0}" : "null";
            string best = double.IsFinite(_walkBestDist) ? $"{_walkBestDist:F1}m" : "n/a";
            run.Log.Add("dailyChests.walk",
                $"{_spec.ChestId} review dist={distance:F1}m best={best} hops={_walkHops} stalls={_walkStalls} turns={_walkTurns} cam={cam} pScore={pScore:F2}");
            return Exit(run, Review("no_prompt_after_nudges", run.NowMs));
        }
        return Key(run, ChestFlightMath.NudgeDirection(_nudge++, _dashDone && !_walkOriented), _options.NudgeMs, _options.NudgeSettleMs);
    }

    private HandoffStepResult Dismount(RunContext run)
    {
        if (_dismountSent) return Pending;
        _dismountSent = true;
        _dismountAt = run.NowMs;
        _dismountTries++;
        run.Send(new(InputKind.Tap, _options.DismountKey, _options.TapMs));
        _ready = run.NowMs + _options.DismountSettleMs;
        _heightPlan = null;
        ChestHeight.Clear(run, "dismount");
        return Pending;
    }

    private HandoffStepResult Interact(Frame frame, Scene scene, ChestPerceptionSnapshot snap, RunContext run)
    {
        if (!_interacting)
        {
            _policy.Begin(_spec, _start);
            _interacting = true;
        }
        var context = new ChestCheckpointContext(_spec.MapId, _segment.SegmentId, _segment.Route.Id,
            _spec.WaypointIndex, _spec.WaypointId, _spec.ChestId, _position, (run.NowMs - _start) / 1000.0,
            scene.HeadingDeg, scene.CameraDeg, scene.Mounted ? true : null, scene.Flying);
        var decision = _policy.Step(context, snap);
        switch (decision.Intent)
        {
            case ChestIntent.PressF when snap.InteractPromptVisible:
                _everPressedInteract = true;
                if (scene.Flying && _airInteractStartMs == 0) _airInteractStartMs = run.NowMs;
                double pressScore = (_vision as ChestPerceptionEngine)?.LastPromptScore ?? -1;
                double textScore = (_vision as ChestPerceptionEngine)?.LastPromptTextScore ?? -1;
                run.Log.Add("dailyChests.interact", $"{_spec.ChestId} press=F fly={scene.Flying} mnt={snap.MountHudVisible} pScore={pressScore:F2} tScore={textScore:F2}");
                return Key(run, "interact", !scene.Flying && snap.MountHudVisible == false ? _options.WalkInteractTapMs : _options.TapMs, 0);
            case ChestIntent.DismountT when snap.MountHudVisible == true || scene.Flying:
                run.Log.Add("dailyChests.combat", $"{_spec.ChestId} action=dismount_T note={decision.Note}");
                _dismountSent = false;
                return Dismount(run);
            case ChestIntent.TurnYaw:
                return Turn(run, decision.YawDeltaDeg, decision.Phase == ChestPhase.Combat ? _options.CombatTurnSettleMs : _options.TurnSettleMs);
            case ChestIntent.NudgeWasd when ChestFlightMath.CanRunGroundCombatAction(snap.MountHudVisible, scene.Flying, decision.Phase == ChestPhase.Combat):
                int faceMs = Math.Clamp((int)Math.Round(1000 * decision.HoldSeconds), 40, 150);
                run.Log.Add("dailyChests.combat", $"{_spec.ChestId} action=face_{decision.NudgeKey} ms={faceMs} note={decision.Note}");
                return Key(run, decision.NudgeKey switch { "A" => "left", "S" => "backward", "D" => "right", _ => "forward" }, faceMs, 70);
            case ChestIntent.CastSkillE when ChestFlightMath.CanRunGroundCombatAction(snap.MountHudVisible, scene.Flying, isCombatPhase: true):
                run.Send(new(InputKind.Tap, _options.SkillEKey, _options.TapMs));
                _ready = run.NowMs + _options.TapMs + _options.SkillESettleMs;
                run.Log.Add("dailyChests.combat", $"{_spec.ChestId} action=cast_E note={decision.Note}");
                return Pending;
            case ChestIntent.AttackLmb when ChestFlightMath.CanRunGroundCombatAction(snap.MountHudVisible, scene.Flying, isCombatPhase: true):
                int burst = (int)Math.Round(1000 * decision.AttackBurstSeconds);
                run.Send(new(InputKind.Click, DurationMs: burst, From: frame.Content.Center));
                _ready = run.NowMs + burst + _options.ClickHoverMs + _options.AttackCooldownMs;
                if (run.NowMs - _lastCombatLog >= 1500)
                {
                    _lastCombatLog = run.NowMs;
                    run.Log.Add("dailyChests.combat", $"{_spec.ChestId} action=attack_LMB ms={burst} note={decision.Note}");
                }
                return Pending;
            case ChestIntent.Finish when decision.Outcome is { } outcome:
                if (outcome.Status == ChestOutcomeStatus.Review)
                {
                    double pScore = (_vision as ChestPerceptionEngine)?.LastPromptScore ?? -1;
                    double dist = _position.DistanceTo(Chest.ToWorld2D());
                    run.Log.Add("dailyChests.interact",
                        $"{_spec.ChestId} review reason={outcome.Reason} fly={scene.Flying} mnt={snap.MountHudVisible} pScore={pScore:F2} dist={dist:F1}m");
                }
                return Exit(run, outcome);
            default:
                if (!scene.Flying) _airInteractStartMs = 0;
                else if (_airInteractStartMs > 0 && ChestFlightMath.ShouldFallbackAirInteract(
                    scene.Flying, decision.Phase == ChestPhase.AwaitReward, snap.Reward.HasEvidence(),
                    snap.EnemyHpBars.Length > 0 || snap.BestMimic != null, _airInteractFallbackUsed,
                    run.NowMs - _airInteractStartMs, _options.AirInteractFallbackMs,
                    snap.InteractPromptVisible, _options.AirInteractPromptGoneFallbackMs,
                    _position.DistanceTo(Chest.ToWorld2D()), _options.AirInteractOvershootMeters,
                    _options.AirInteractOvershootFallbackMs, dashed: _dashSegmentsDone > 0))
                {
                    double pScore = (_vision as ChestPerceptionEngine)?.LastPromptScore ?? -1;
                    double dist = _position.DistanceTo(Chest.ToWorld2D());
                    run.Log.Add("dailyChests.interact",
                        $"{_spec.ChestId} air_f_fallback elapsed={(run.NowMs - _airInteractStartMs) / 1000.0:F1}s fly={scene.Flying} mnt={snap.MountHudVisible} pScore={pScore:F2} dist={dist:F1}m");
                    _interacting = false;
                    _airInteractStartMs = 0;
                    _airInteractFallbackUsed = true;
                    _dashDone = true;
                    _dismountSent = false;
                    _policy.Reset();
                    return TryOverheadRepositionOrDismount(scene, run, "air_f_fallback");
                }
                return Pending;
        }
    }
}
