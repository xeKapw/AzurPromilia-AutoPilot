using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

public sealed partial class ChestHandoffController
{
    private (double? Ground, double? Obstacle, double Distance) CalibrateStanding(RunContext run)
    {
        bool first = !_landed;
        var sample = CalibrateStanding();
        // Only the selected local terrain sample is ground, never a roof or the chest fallback.
        double? ground = sample.Ground == _z ? sample.Ground : null;
        bool recovery = _stage == HandoffStage.RecoverFlight;
        bool walk = _segment.WalkApproach != null;
        string stage = recovery ? "takeoff" : walk ? "walkChain" : "standing";
        double? target = recovery ? _returnZ : walk ? TargetZ : null;
        if (ground.HasValue || sample.Obstacle == _z && _z != Chest.Z)
            ObserveHeight(run, stage, target, ground: ground);
        else ObservePlan(run, stage, target);
        if (first && !recovery)
            run.Log.Add("dailyChests.height", $"{_spec.ChestId} standing referenceZ={ChestHeight.Text(_z)} groundZ={ChestHeight.Text(ground)}");
        return sample;
    }

    private (double? Ground, double? Obstacle, double Distance) CalibrateStanding()
    {
        _landed = true;
        double dist = _position.DistanceTo(Chest.ToWorld2D());
        var grid = _game.NavMesh;
        if (grid == null)
        {
            _z = _options.BakedStandingZ?.Invoke(_spec.ChestId) ?? Chest.Z;
            return (null, null, dist);
        }
        double? ground = grid.TryGroundHeight(_atlas, _position, out float g) == true ? g : null;
        double? obstacle = grid.TryObstacleHeight(_atlas, _position, out float o) == true ? o : null;
        if (_segment.TouchdownResetsByWaypointIndex != null &&
            (ground is not { } z || !double.IsFinite(z) || Math.Abs(z - Chest.Z) > _options.SurfaceToleranceMeters))
        {
            _z = Chest.Z;
            return (ground, obstacle, dist);
        }
        _z = ChestFlightMath.ResolveStandingZ(ground, obstacle, Chest.Z, dist, _options);
        return (ground, obstacle, dist);
    }

    private double? EffectiveFlightSpeed(long nowMs) => _game.EffectiveFlightSpeed(nowMs);

    private bool Adjust(RunContext run, double goal)
    {
        double delta = goal - _z;
        if (!double.IsFinite(delta) || Math.Abs(delta) <= _options.AltitudeToleranceMeters) return false;
        long now = run.NowMs;
        var panel = EffectiveFlightSpeed(now);
        var (ms, meters) = ChestFlightMath.StationaryAdjustment(
            delta, _options.MaxVerticalHoldMs, _options.Flight, panel);
        if (ms <= 0) return false;
        ClearWait();
        string binding = delta > 0 ? "jump" : "descend";
        double before = _z;
        long issued = run.NowMs;
        Key(run, binding, ms, 0);
        _z += meters;
        bool recovery = _stage == HandoffStage.RecoverFlight;
        ObserveAction(run, recovery ? "recoverAdjust" : "adjust", issued, ms, goal, before, meters, panel, binding);
        return true;
    }

    private HandoffStepResult Key(RunContext run, string binding, int duration, int settle)
    {
        var kind = binding == "interact" || binding == "jump" && duration == _options.TapMs
            ? InputKind.Tap : InputKind.Hold;
        run.Send(new(kind, _game.Settings.Bindings[binding], duration));
        _ready = run.NowMs + duration + settle;
        return Pending;
    }

    private HandoffStepResult Turn(RunContext run, double yaw, int? settleMs = null)
    {
        int pixels = Geometry.TurnPixels(yaw, _turn.PixelsPerDegree);
        _course.Turn(pixels, _turn.PixelsPerDegree);
        if (_stationaryHeadingDeg is { } held)
            _stationaryHeadingDeg = ChestFlightMath.AdvanceHeading(held, pixels, _turn.PixelsPerDegree);
        else if (_stage is HandoffStage.SweepVisual or HandoffStage.RecoverFlight &&
            double.IsFinite(_turn.PixelsPerDegree) && _turn.PixelsPerDegree > 0)
            _untrackedBlindYawDeg += pixels / _turn.PixelsPerDegree;
        run.Send(new(InputKind.Turn, Value: pixels));
        _ready = run.NowMs + (settleMs ?? _options.TurnSettleMs);
        return Pending;
    }

    private HandoffStepResult? TryUnwindBlindSweep(RunContext run)
    {
        double residual = ChestFlightMath.BlindUnwindResidual(_untrackedBlindYawDeg, _options.SweepAimToleranceDeg);
        if (residual == 0.0) return null;
        int cap = ChestFlightMath.EffectiveTurnBudget(4, 180.0, _turn.PixelsPerDegree, maxCap: 10);
        if (_blindUnwindTurns >= cap) return null;
        if (_blindUnwindTurns == 0)
            run.Log.Add("dailyChests.recover", $"{_spec.ChestId} unwind_blind_yaw residual={residual:F0} cap={cap}");
        _blindUnwindTurns++;
        ClearWait();
        return Turn(run, -residual);
    }

    private ChestOutcome Review(string reason, long now) =>
        new(ChestOutcomeStatus.Review, _landed ? RecoveryHint.OffMountDrifted : RecoveryHint.NearPointMounted,
            reason, ElapsedSeconds: (now - _start) / 1000.0);

    internal ChestOutcome? InterruptedOutcome()
    {
        if (!_chestDetected || _stage is HandoffStage.Idle or HandoffStage.Complete) return null;
        return _outcome ?? Review("interrupted_after_detection", Environment.TickCount64) with { Detected = true };
    }

    private HandoffStepResult Exit(RunContext run, ChestOutcome outcome)
    {
        if (_chestDetected) outcome = outcome with { Detected = true };
        if (!_chestDetected && _stage != HandoffStage.CaptureViews && CaptureView != null &&
            (outcome.Status == ChestOutcomeStatus.Empty || outcome.Status == ChestOutcomeStatus.Review && !_everPressedInteract &&
                (_missedSweep || _stage == HandoffStage.SweepVisual && outcome.Reason == "checkpoint_timeout")))
            return BeginViews(run, outcome);
        _outcome = outcome;
        if (_spec.ExitPolicy == ChestExitPolicy.SegmentEndTeleport) return Finish(run, false);
        run.Release();
        ClearWait();
        _stage = HandoffStage.RecoverFlight;
        _dashing = false;
        _recoverAt = _ready = run.NowMs;
        double? z = run.Live.Height?.At(_source, run.NowMs, _start - 1)?.Z;
        ObserveRecoveryTarget(run, "recover");
        run.Log.Add("dailyChests.recover", $"{_spec.ChestId} begin z={ChestHeight.Text(z)} returnZ={ChestHeight.Text(_returnZ)}");
        return Pending;
    }

    private HandoffStepResult Recover(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        long now = run.NowMs;
        bool dismountedOrLanded = _dismountTries > 0 || _landed;
        bool? mountHud = scene.Flying && dismountedOrLanded && _vision is ChestPerceptionEngine engine
            ? engine.Inspect(frame, scene, now, detectObjects: false).MountHudVisible
            : null;
        if (ChestFlightMath.IsEffectivelyFlyingForRecovery(scene.Flying, mountHud, dismountedOrLanded))
        {
            if (_flyingSince == 0) _flyingSince = frame.CapturedMs;
            if (frame.CapturedMs - _flyingSince < _options.FlightConfirmMs) return Pending;
            if (_jump > 0)
            {
                _game.ConfirmLaunch(_launchAt);
                if (_jump == 3) ObserveRecoveryTarget(run, "launch");
                _jump = 0;
            }
            if (Adjust(run, _returnZ)) return Pending;
            if (!scene.CameraDeg.HasValue && TryUnwindBlindSweep(run) is { } unwind) return unwind;
            Locate(frame, scene, run, cancel);
            return Finish(run, true);
        }
        if (scene.Flying && mountHud == false && _jump == 0)
            run.Log.Add("dailyChests.recover", $"{_spec.ChestId} ignore_stale_flying_hud mnt=False");
        _flyingSince = 0;
        if (_jump == 3)
        {
            if (now - _launchAt < _options.LaunchTimeoutMs) return Pending;
            if (_attempts > _options.LaunchRetries) return Finish(run, false);
            ObserveRecoveryTarget(run, "launchRetry");
            _jump = 0;
            ClearWait();
            return Key(run, _attempts == 1 ? "backward" : "right", _options.EscapeMs, _options.LandingSettleMs);
        }
        if (_jump == 0)
        {
            if (!Locate(frame, scene, run, cancel)) return Pending;
            var (rawG, rawO, dist) = CalibrateStanding(run);
            cancel.ThrowIfCancellationRequested();
            _launchAt = run.NowMs;
            _attempts++;
            string gText = rawG is { } gv ? $"{gv:F1}" : "n/a";
            string oText = rawO is { } ov ? $"{ov:F1}" : "n/a";
            run.Log.Add("dailyChests.recover",
                $"{_spec.ChestId} takeoff try={_attempts} standZ={_z:F1} chestZ={Chest.Z:F1} returnZ={_returnZ:F1} rawG={gText} rawO={oText} dist={dist:F1}m");
        }
        ClearWait();
        _jump++;
        if (_jump < 3) return Key(run, "jump", _options.TapMs, _options.JumpIntervalMs - _options.TapMs);
        double before = _z;
        _z += _options.LaunchLiftMeters;
        long issued = run.NowMs;
        var step = Key(run, "jump", _options.JumpHoldMs, 0);
        ObserveAction(run, "launchPending", issued, _options.JumpHoldMs, _returnZ, before,
            _options.LaunchLiftMeters, null, "jump", fixedLift: true);
        return step;
    }

    private void ClearWait()
    {
        _waitSince = 0;
        _waitReason = "";
    }

    private void LogWait(RunContext run, long now, string reason, Scene scene, ChestPerceptionSnapshot? snap)
    {
        if (_waitReason != reason)
        {
            _waitReason = reason;
            _waitSince = now;
            return;
        }
        if (now - _waitSince < _options.WaitLogIntervalMs || now - _lastWaitLog < _options.WaitLogIntervalMs) return;
        _lastWaitLog = now;
        string cam = scene.CameraDeg is { } c ? $"{c:F0}" : "null";
        string mnt = snap?.MountHudVisible is { } m ? m.ToString() : "null";
        double dist = _position.DistanceTo(Chest.ToWorld2D());
        run.Log.Add("dailyChests.wait",
            $"{_spec.ChestId} stage={_stage} reason={reason} wait={(now - _waitSince) / 1000.0:F1}s fly={scene.Flying} cam={cam} mnt={mnt} dist={dist:F1}m");
    }

    private HandoffStepResult Finish(RunContext run, bool flying)
    {
        run.Release();
        _stage = HandoffStage.Complete;
        if (flying)
        {
            double? restored = run.Live.Height?.At(_source, run.NowMs, _start - 1)?.Z;
            run.Log.Add("dailyChests.recover", $"{_spec.ChestId} restored estZ={ChestHeight.Text(restored)} returnZ={_returnZ:F2} remaining={ChestHeight.Text(_returnZ - restored)}");
        }
        _heightPlan = null;
        ChestHeight.Clear(run, flying ? "restored" : _spec.ExitPolicy == ChestExitPolicy.SegmentEndTeleport ? "segment_end" : "recovery_failed");
        return new(true, _stage, _outcome, flying, !flying && _spec.ExitPolicy == ChestExitPolicy.InPlaceTakeoff);
    }
}
