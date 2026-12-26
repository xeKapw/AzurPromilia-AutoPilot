using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

public sealed partial class ChestHandoffController
{
    private enum TouchdownPhase { None, Descending, ConfirmLanded, Ascending }
    private enum OverheadPhase { None, Hopping }

    private TouchdownPhase _touchdownPhase;
    private OverheadPhase _overheadPhase;
    private bool _overheadAttempted, _overheadBraking;
    private int _overheadHops, _overheadTurns;
    private long _overheadStartMs;
    private double _overheadBestDist = double.PositiveInfinity;
    private double _pendingTouchdownFloorZ, _touchdownAscendBaseZ, _touchdownAscendTotalMeters;
    private long _touchdownStartMs, _touchdownHoldEndMs, _touchdownLandedSince;
    private long _touchdownAscendStartMs, _touchdownAscendEndMs, _touchdownRelaunchWaitSince;
    private bool _touchdownWasGrounded, _touchdownRelaunchRetried;
    private double? _touchdownSawHeading;
    private readonly ChestSweepWindow _ascendWindow = new();

    private void ResetTouchdownState()
    {
        _touchdownPhase = TouchdownPhase.None;
        _pendingTouchdownFloorZ = _touchdownAscendBaseZ = _touchdownAscendTotalMeters = 0;
        _touchdownStartMs = _touchdownHoldEndMs = _touchdownLandedSince = 0;
        _touchdownAscendStartMs = _touchdownAscendEndMs = _touchdownRelaunchWaitSince = 0;
        _touchdownWasGrounded = _touchdownRelaunchRetried = false;
        _touchdownSawHeading = null;
        _ascendWindow.Reset();
    }

    private void ResetOverheadState()
    {
        _overheadPhase = OverheadPhase.None;
        _overheadAttempted = _overheadBraking = false;
        _overheadHops = _overheadTurns = 0;
        _overheadStartMs = 0;
        _overheadBestDist = double.PositiveInfinity;
    }

    private double? ResolveTouchdownFloorZ()
    {
        if (_segment.WalkApproach != null || _segment.TouchdownResetsByWaypointIndex != null ||
            _spec.ViewpointAltitudeAboveChestMeters < 0)
            return null;
        if (_game.NavMesh != null)
            return ChestFlightMath.ResolveSafeTouchdownFloorZ(_atlas, _game.NavMesh, _spec.ViewpointPosition, TargetZ, _options);
        return _options.BakedTouchdownFloorZ?.Invoke(_spec.ChestId);
    }

    private HandoffStepResult? TryStartEmptyTouchdown(RunContext run, Scene scene)
    {
        if (_touchdownCalibrated || !scene.Flying) return null;
        if (_position.DistanceTo(_spec.ViewpointPosition) > 2.5) return null;
        if (ResolveTouchdownFloorZ() is not { } floorZ) return null;

        long now = run.NowMs;
        double? speed = EffectiveFlightSpeed(now);
        int holdMs = ChestFlightMath.TouchdownHoldMs(_options.EmptyTouchdownDepthMeters, speed, _options);
        if (holdMs <= 0) return null;

        _touchdownCalibrated = true;
        _pendingTouchdownFloorZ = floorZ;
        _touchdownPhase = TouchdownPhase.Descending;
        _touchdownStartMs = now;
        _touchdownHoldEndMs = now + holdMs;
        _touchdownLandedSince = 0;
        _touchdownSawHeading = null;
        _ascendWindow.Reset();
        ClearWait();

        string spd = ChestHeight.Text(speed);
        run.Log.Add("dailyChests.touchdown",
            $"{_spec.ChestId} start floorZ={floorZ:F2} targetZ={TargetZ:F2} depth={_options.EmptyTouchdownDepthMeters:F1}m speed={spd} hold={holdMs}ms");
        long issued = run.NowMs;
        run.Send(new(InputKind.Hold, _game.Settings.Bindings["descend"], holdMs));
        double descent = ChestFlightMath.MetersForHold(-holdMs / 1000.0, _options.Flight, speed);
        ObserveAction(run, "descending", issued, holdMs, floorZ, _z, Math.Clamp(floorZ - _z, descent, 0), speed, "descend");
        _ready = now + Math.Min(150, holdMs);
        return Pending;
    }

    // Keeps YOLO active throughout touchdown descent and ascent:
    // - Descent always completes to anchor ground Z (recording any glimpsed heading).
    // - Ascent stops immediately on 2 consistent visual frames (or F prompt) and enters ApproachAndInteract.
    private async ValueTask<HandoffStepResult> AdvanceTouchdownAsync(
        Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        long now = run.NowMs;
        var snap = await _vision.InspectAsync(frame, scene, now, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (snap.FrameSequence != frame.Sequence || !_game.IsCurrent(frame))
        {
            LogWait(run, now, "touchdown_snap_mismatch", scene, snap);
            return Pending;
        }
        if (snap.InteractPromptVisible) _chestDetected = true;
        if (snap.MountHudVisible == false)
        {
            run.Release();
            ResetTouchdownState();
            run.Log.Add("dailyChests.touchdown", $"{_spec.ChestId} abort=dismounted_during_touchdown");
            return Exit(run, Review("touchdown_dismounted", now));
        }

        if (_touchdownPhase == TouchdownPhase.Descending)
        {
            if (snap.BestChest is { } seen &&
                (scene.CameraDeg is not { } cam || ChestFlightMath.MatchesSearchBearing(_position, Chest.ToWorld2D(), cam, seen, _options)))
                _touchdownSawHeading = scene.CameraDeg;

            if (!scene.Flying || now >= _touchdownHoldEndMs)
            {
                ObservePlan(run, "confirmLanded", _pendingTouchdownFloorZ);
                _touchdownPhase = TouchdownPhase.ConfirmLanded;
                _touchdownLandedSince = frame.CapturedMs;
                _ready = now + 100;
                return Pending;
            }
            _ready = Math.Min(_touchdownHoldEndMs, now + 150);
            return Pending;
        }

        if (_touchdownPhase == TouchdownPhase.ConfirmLanded)
        {
            if (snap.BestChest is { } seen &&
                (scene.CameraDeg is not { } cam || ChestFlightMath.MatchesSearchBearing(_position, Chest.ToWorld2D(), cam, seen, _options)))
                _touchdownSawHeading = scene.CameraDeg;

            long waitElapsed = now - _touchdownHoldEndMs;
            if (waitElapsed >= _options.TouchdownLimitMs + _options.EmptyTouchdownSettleMs)
            {
                run.Release();
                ResetTouchdownState();
                run.Log.Add("dailyChests.touchdown", $"{_spec.ChestId} abort=landing_unconfirmed fly={scene.Flying} mnt={snap.MountHudVisible}");
                return Exit(run, Review("touchdown_unconfirmed", now));
            }
            if (snap.MountHudVisible != true)
            {
                _ready = now + 100;
                return Pending;
            }
            bool grounded = !scene.Flying;
            bool fullPressSettled = waitElapsed >= _options.EmptyTouchdownSettleMs;
            if (!grounded && !fullPressSettled)
            {
                _ready = now + 100;
                return Pending;
            }
            if (grounded && frame.CapturedMs - _touchdownLandedSince < _options.EmptyTouchdownSettleMs)
            {
                _ready = now + 100;
                return Pending;
            }

            bool located = Locate(frame, scene, run, cancel);
            cancel.ThrowIfCancellationRequested();
            if (!_game.IsCurrent(frame)) return Pending;
            if (located && _position.DistanceTo(_spec.ViewpointPosition) > 2.5)
            {
                run.Release();
                ResetTouchdownState();
                run.Log.Add("dailyChests.touchdown",
                    $"{_spec.ChestId} abort=drifted dist={_position.DistanceTo(_spec.ViewpointPosition):F1}m");
                return Exit(run, Review("touchdown_drifted", now));
            }

            double hoverFloor = grounded ? 0.0 : _options.EmptyTouchdownHoverFloorMeters;
            _z = _pendingTouchdownFloorZ + hoverFloor;
            _returnZ = TargetZ;
            double riseDelta = TargetZ - _z;
            ObserveHeight(run, "touchdown", TargetZ, ground: located && grounded ? _pendingTouchdownFloorZ : null);
            run.Log.Add("dailyChests.touchdown",
                $"{_spec.ChestId} confirmed floorZ={_pendingTouchdownFloorZ:F2} hover={hoverFloor:F2}m z={_z:F2} fly={scene.Flying} rise={riseDelta:F2}m");
            if (riseDelta <= _options.AltitudeToleranceMeters && scene.Flying)
                return FinishTouchdownToResweep(now, run);

            double commandDelta = Math.Max(riseDelta, 0.5);
            var panel = EffectiveFlightSpeed(now);
            var (ascendMs, riseMeters) = ChestFlightMath.StationaryAdjustment(
                commandDelta, _options.MaxVerticalHoldMs, _options.Flight, panel);
            _touchdownPhase = TouchdownPhase.Ascending;
            _touchdownWasGrounded = grounded;
            _touchdownRelaunchRetried = false;
            _touchdownRelaunchWaitSince = 0;
            _touchdownAscendBaseZ = _z;
            _touchdownAscendTotalMeters = Math.Abs(riseMeters);
            _touchdownAscendStartMs = now;
            _touchdownAscendEndMs = now + ascendMs;
            _ascendWindow.Reset();
            run.Log.Add("dailyChests.touchdown",
                $"{_spec.ChestId} ascend baseZ={_z:F2} goalZ={TargetZ:F2} estRise={_touchdownAscendTotalMeters:F2}m ms={ascendMs}");
            long issued = run.NowMs;
            run.Send(new(InputKind.Hold, _game.Settings.Bindings["jump"], ascendMs));
            ObserveAction(run, "ascending", issued, ascendMs, TargetZ, _z, _touchdownAscendTotalMeters, panel, "jump");
            _ready = now + Math.Min(120, ascendMs);
            return Pending;
        }

        // TouchdownPhase.Ascending
        var matchBox = snap.BestChest is { } cand &&
            (scene.CameraDeg is not { } facing || ChestFlightMath.MatchesSearchBearing(_position, Chest.ToWorld2D(), facing, cand, _options))
            ? cand : null;
        _ascendWindow.Add(matchBox, scene.CameraDeg, maxDx: 0.06, maxDy: 0.09);

        if (snap.InteractPromptVisible || _ascendWindow.ConfirmedEarly)
        {
            run.Release();
            int held = (int)Math.Clamp(now - _touchdownAscendStartMs, 0, _touchdownAscendEndMs - _touchdownAscendStartMs);
            _z = _touchdownAscendBaseZ + ChestFlightMath.MetersForHold(
                held / 1000.0, _options.Flight, EffectiveFlightSpeed(_touchdownAscendStartMs));
            _returnZ = TargetZ;
            ObservePlan(run, "ascendVisual", TargetZ);
            if (_touchdownWasGrounded) _game.ConfirmLaunch(_touchdownAscendStartMs);
            if (_ascendWindow.Best is { } hit)
                RememberChest(hit, _ascendWindow.BestHeading ?? scene.CameraDeg, now);
            string hitTag = _ascendWindow.Best is { } hb ? $"{hb.Confidence:F2}@({hb.CenterX:F2},{hb.CenterY:F2})" : "prompt";
            run.Log.Add("dailyChests.touchdown",
                $"{_spec.ChestId} ascend_visual_hit={hitTag} startZ={_touchdownAscendBaseZ:F2} expectedEndZ={_z:F2} dz={_z - _touchdownAscendBaseZ:F2} targetZ={TargetZ:F2} held={held}ms");
            ResetTouchdownState();
            ClearWait();
            _stage = HandoffStage.ApproachAndInteract;
            _ready = now + 180;
            return Pending;
        }

        if (now < _touchdownAscendEndMs)
        {
            _ready = Math.Min(_touchdownAscendEndMs, now + 120);
            return Pending;
        }

        if (!scene.Flying)
        {
            if (_touchdownRelaunchWaitSince == 0) _touchdownRelaunchWaitSince = now;
            if (now - _touchdownRelaunchWaitSince < _options.FlightConfirmMs)
            {
                _ready = now + 100;
                return Pending;
            }
            if (!_touchdownRelaunchRetried)
            {
                _touchdownRelaunchRetried = true;
                _touchdownRelaunchWaitSince = 0;
                int retryMs = _options.JumpHoldMs;
                _touchdownAscendStartMs = now;
                _touchdownAscendEndMs = now + retryMs;
                var panel = EffectiveFlightSpeed(now);
                _touchdownAscendTotalMeters = ChestFlightMath.MetersForHold(
                    retryMs / 1000.0, _options.Flight, panel);
                run.Log.Add("dailyChests.touchdown", $"{_spec.ChestId} relaunch_retry ms={retryMs}");
                long issued = run.NowMs;
                run.Send(new(InputKind.Hold, _game.Settings.Bindings["jump"], retryMs));
                ObserveAction(run, "relaunchRetry", issued, retryMs, TargetZ, _touchdownAscendBaseZ,
                    _touchdownAscendTotalMeters, panel, "jump");
                _ready = now + Math.Min(120, retryMs);
                return Pending;
            }
            run.Release();
            ResetTouchdownState();
            run.Log.Add("dailyChests.touchdown", $"{_spec.ChestId} abort=relaunch_unconfirmed");
            return Exit(run, Review("touchdown_relaunch_failed", now));
        }

        _z = _touchdownAscendBaseZ + _touchdownAscendTotalMeters;
        _returnZ = TargetZ;
        ObservePlan(run, "ascended", TargetZ);
        if (_touchdownWasGrounded) _game.ConfirmLaunch(_touchdownAscendStartMs);
        run.Log.Add("dailyChests.touchdown", $"{_spec.ChestId} relaunched startZ={_touchdownAscendBaseZ:F2} expectedEndZ={_z:F2} dz={_touchdownAscendTotalMeters:F2} targetZ={TargetZ:F2}");
        return FinishTouchdownToResweep(now, run);
    }

    private HandoffStepResult FinishTouchdownToResweep(long now, RunContext run)
    {
        double? sawHeading = _touchdownSawHeading;
        ResetTouchdownState();
        ResetSweepEvidence();
        _angle = 0;
        _angleTurns = 0;
        _blindAngle = -1;
        _sweepBestScore = 0;
        _sweepBestBox = null;
        if (sawHeading is { } yaw && double.IsFinite(yaw))
            _recheckHeading = yaw;
        _settling = true;
        _stage = HandoffStage.AdjustAltitudeAndSettle;
        _ready = now + _options.SettleMs;
        ClearWait();
        return Pending;
    }

    // Post-dash overhead drop: if already within <= OverheadDropRadiusMeters (2.0m) of the chest XY,
    // dismount straight onto the chest; otherwise climb +1m once and micro-hop onto the chest XY before T.
    private HandoffStepResult TryOverheadRepositionOrDismount(Scene scene, RunContext run, string reason)
    {
        if (_segment.WalkApproach != null || _segment.TouchdownResetsByWaypointIndex != null)
            return Dismount(run);
        double dist = _position.DistanceTo(Chest.ToWorld2D());
        if (dist <= _options.OverheadDropRadiusMeters)
            return Dismount(run);
        if (_overheadAttempted || !scene.Flying)
            return TrySafeDismount(run, reason);

        _dashDone = true;
        _overheadAttempted = true;
        _overheadPhase = OverheadPhase.Hopping;
        _overheadBraking = false;
        _overheadHops = _overheadTurns = 0;
        _overheadStartMs = run.NowMs;
        _overheadBestDist = dist;
        _noCameraSince = 0;
        if (scene.CameraDeg is { } knownCam && double.IsFinite(knownCam))
            _course.Seed(knownCam, _lastStamp);
        else if (_course.Angle is { } prevCam && _course.Age(_lastStamp) <= 4500)
            _course.Seed(prevCam, _lastStamp);
        ClearWait();

        double climb = _options.OverheadRepositionClimbMeters;
        if (climb > 0)
        {
            long now = run.NowMs;
            var panel = EffectiveFlightSpeed(now);
            var (ms, meters) = ChestFlightMath.StationaryAdjustment(
                climb, _options.MaxVerticalHoldMs, _options.Flight, panel);
            if (ms > 0)
            {
                double before = _z;
                _z += meters;
                run.Log.Add("dailyChests.reposition",
                    $"{_spec.ChestId} climb reason={reason} dist={dist:F1}m z={before:F2}->{_z:F2} ms={ms}");
                long issued = run.NowMs;
                var step = Key(run, "jump", ms, _options.PreDashSettleMs);
                ObserveAction(run, "reposition", issued, ms, before + climb, before, meters, panel, "jump");
                return step;
            }
        }
        return AdvanceOverheadReposition(scene, run);
    }

    private HandoffStepResult AdvanceOverheadReposition(Scene scene, RunContext run)
    {
        if (_overheadBraking)
        {
            _overheadBraking = false;
            ClearWait();
            return Key(run, "backward", _options.BrakeMs, _options.BrakeSettleMs);
        }
        double dist = _position.DistanceTo(Chest.ToWorld2D());
        if (dist <= _options.OverheadDropRadiusMeters)
        {
            run.Log.Add("dailyChests.reposition", $"{_spec.ChestId} arrived dist={dist:F1}m hops={_overheadHops}");
            _overheadPhase = OverheadPhase.None;
            return Dismount(run);
        }

        string? stopReason = null;
        if (_overheadHops > 0 && dist > _overheadBestDist + 0.8) stopReason = "overshoot";
        else if (_overheadHops >= 2 && _overheadBestDist - dist < 0.5) stopReason = "stalled";
        else if (_overheadHops >= _options.OverheadRepositionMaxHops) stopReason = "max_hops";
        else if (run.NowMs - _overheadStartMs >= _options.OverheadRepositionBudgetMs) stopReason = "budget";
        if (dist < _overheadBestDist) _overheadBestDist = dist;

        if (stopReason != null)
        {
            run.Log.Add("dailyChests.reposition", $"{_spec.ChestId} done reason={stopReason} dist={dist:F1}m hops={_overheadHops}");
            _overheadPhase = OverheadPhase.None;
            return TrySafeDismount(run, "reposition_" + stopReason);
        }

        if (scene.CameraDeg is not { } cam || !double.IsFinite(cam))
        {
            if (_noCameraSince == 0) _noCameraSince = run.NowMs;
            if (run.NowMs - _noCameraSince < _options.CameraMissingFallbackMs)
            {
                LogWait(run, run.NowMs, "reposition_no_camera", scene, null);
                return Pending;
            }
            run.Log.Add("dailyChests.reposition", $"{_spec.ChestId} done reason=no_camera dist={dist:F1}m");
            _overheadPhase = OverheadPhase.None;
            return TrySafeDismount(run, "reposition_no_camera");
        }
        _noCameraSince = 0;

        double yaw = Geometry.Turn(cam, Geometry.Bearing(_position, Chest.ToWorld2D()));
        if (Math.Abs(yaw) > _options.OverheadRepositionAimToleranceDeg)
        {
            if (++_overheadTurns <= _options.OverheadRepositionMaxTurns)
            {
                ClearWait();
                return Turn(run, yaw);
            }
            run.Log.Add("dailyChests.reposition", $"{_spec.ChestId} done reason=turn_cap dist={dist:F1}m");
            _overheadPhase = OverheadPhase.None;
            return TrySafeDismount(run, "reposition_turn_cap");
        }

        var hopPanel = EffectiveFlightSpeed(run.NowMs);
        int hopMs = ChestFlightMath.PlanOverheadHopMs(dist, _options, hopPanel);
        if (hopMs <= 0)
        {
            _overheadPhase = OverheadPhase.None;
            return Dismount(run);
        }
        _overheadHops++;
        _overheadTurns = 0;
        _overheadBraking = true;
        ClearWait();
        run.Log.Add("dailyChests.reposition",
            $"{_spec.ChestId} hop={_overheadHops}/{_options.OverheadRepositionMaxHops} dist={dist:F1}m ms={hopMs} baseMps={_options.MountedMetersPerSecond} {ChestHeight.HorizontalSpeedLog(hopPanel)}");
        return Key(run, "forward", hopMs, 0);
    }

    // Guards against dismounting into a >= 3m cliff drop after overshooting a cliff-edge chest.
    private HandoffStepResult TrySafeDismount(RunContext run, string reason)
    {
        if (_segment.WalkApproach != null || _segment.TouchdownResetsByWaypointIndex != null)
            return Dismount(run);
        var bakedRadii = _options.BakedSafeDismountRadii?.Invoke(_spec.ChestId);
        bool safe = ChestFlightMath.IsSafeToDismount(
            _position, _z, Chest.ToWorld2D(), Chest.Z, bakedRadii, _atlas, _game.NavMesh, _options);
        if (!safe)
        {
            double dist = _position.DistanceTo(Chest.ToWorld2D());
            int sector = ChestFlightMath.DismountSector(Chest.ToWorld2D(), _position);
            string safeR = bakedRadii is { Length: 8 } ? $"{bakedRadii[sector]:F1}m" : "nav";
            run.Log.Add("dailyChests.dismount",
                $"{_spec.ChestId} blocked_drop reason={reason} dist={dist:F1}m sec={sector} safeR={safeR} z={_z:F1} chestZ={Chest.Z:F1}");
            return Exit(run, Review("unsafe_dismount_drop", run.NowMs));
        }
        return Dismount(run);
    }
}
