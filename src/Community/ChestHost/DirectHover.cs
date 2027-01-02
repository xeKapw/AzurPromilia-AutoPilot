using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    private int _descents, _pressesAtDescent, _offsetMoves;
    private double? _offsetDistance;
    private int _offsetMs;
    private bool _partialDrop;
    private SteeringView? _dropView;
    private LandingSupport? _blockedDescent;
    private long? _overLidAt;
    private int _dropContinuity;
    private long? _cameraLostAt, _mountWaitAt, _fixWaitAt;
    private bool _cameraTurned, _seekingSupport;
    private int _orientations, _padStalls;
    private bool _turned, _checkFacing, _lifted, _evading;

    private void ResetHover()
    {
        _descents = _pressesAtDescent = _offsetMoves = 0;
        _partialDrop = false;
        _offsetDistance = null;
        _blockedDescent = null;
        _overLidAt = null;
        _cameraLostAt = _mountWaitAt = _fixWaitAt = null;
        _cameraTurned = _seekingSupport = false;
        _orientations = _padStalls = 0;
        _turned = _checkFacing = _lifted = _evading = false;
        ResetFacing();
    }

    // The route has braked above the site. Refine XY before authorizing its
    // final hold, and bind the hold to the measured side, not the old pad.
    private async ValueTask<StepResult> PrepareDrop(Frame? frame, RunContext run, TimedFlight flight,
        Waypoint point, CancellationToken cancel)
    {
        if (run.NowMs - _start > tour.Limit("approachMs", 24000))
            return Blocked(run, "direct_drop_alignment");
        if (frame == null || frame.CapturedMs < _ready ||
            frame.CaptureId == _source && frame.CapturedMs <= _stamp) return StepResult.Continue;
        var scene = await game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (game.BlockedReason is { } problem) return run.Unavailable(problem);
        if (scene is not { Flying: true, Page: "ap.world", Overlay: null, InCombat: false } ||
            scene.FrameId != frame.Sequence || !game.IsCurrent(frame)) return StepResult.Continue;
        if (_source != frame.CaptureId || game.Discontinuity != _dropContinuity)
        {
            _source = frame.CaptureId;
            _dropContinuity = game.Discontinuity;
            _fixes.Clear();
        }
        _stamp = frame.CapturedMs;
        if (!Locate(frame, scene, run, cancel)) return StepResult.Continue;
        double goal = point.HoldTarget!.Z!.Value;
        double nearest = _fixes.Min(f => atlas.DistanceMeters(f.At, Target));
        var target = ChestRequest.DropTarget(_distance, nearest, _offsetMoves, flight.EstimatedZ, goal);
        var cone = game.Locator?.ReadCamera(frame, scene, _position, run.Live.Confidence);
        var view = cone is { Reliable: true } measured ? measured.Angle :
            scene.CameraDeg ?? game.FarmCamera(frame, scene, _position, run.Live.Confidence);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return StepResult.Continue;
        if (target == null)
        {
            double? camera = view ?? cone?.Angle;
            if (camera == null)
            {
                _cameraLostAt ??= run.NowMs;
                if (WaitForCamera(scene, run).Finished) return Blocked(run, "direct_camera_lost");
                return StepResult.Continue;
            }
            _cameraLostAt = null;
            if (OffsetFromLid(run, camera.Value, true)) return StepResult.Continue;
            return Blocked(run, "direct_drop_alignment");
        }
        _hint = _position;
        _partialDrop = target > goal;
        _dropView = !_partialDrop && view.HasValue
            ? new(view, "drop", frame.CaptureId, frame.CapturedMs) : null;
        if (flight.EstimatedZ is double altitude && altitude <= goal)
        {
            _approachConfirmed = true;
            return Arrive(run, _position);
        }
        flight.TargetFinalHeight(_position, _partialDrop ? target : null);
        _assigned = true;
        run.Update(run.Live with { Target = _position });
        run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} {(_partialDrop ? "dropStage" : "dropReady")} dist={_distance:F2} nearest={nearest:F2} fromZ={_z:F2} targetZ={target:F2} corrections={_offsetMoves}");
        return StepResult.Continue;
    }

    private void RecheckDrop(TimedFlight flight, long now)
    {
        _partialDrop = _assigned = false;
        _dropView = null;
        _overLidAt = null;
        _fixes.Clear();
        _z = flight.EstimatedZ ?? _z;
        _start = now;
        _ready = now + 190;
    }

    // Only bridge the first missing cone across a stationary vertical hold.
    // The arrow remains an independent measurement of the character's facing.
    private double? HeldDropView(Frame frame, Scene scene) =>
        _dropView is { } view && _approachConfirmed && scene.Flying && !scene.InCombat &&
        view.CaptureId == frame.CaptureId && _dropContinuity == game.Discontinuity &&
        ChestFlightMath.CanHoldStationaryHeading(view.CapturedMs, frame.CapturedMs, options.StationaryHeadingHoldMs)
            ? view.Degrees : null;

    // A coarse fix can only pause descent. Require the precise three-frame
    // window again before moving sideways or resuming the remaining drop.
    private void CheckDropDrift(Frame? frame, RunContext run, TimedFlight flight)
    {
        if (frame == null || run.Live.Spatial is not { Flying: true } fix ||
            fix.CapturedMs != frame.CapturedMs || !game.IsCurrent(frame) ||
            atlas.DistanceMeters(fix.Position, Target) >= .85)
        {
            _overLidAt = null;
            return;
        }
        long elapsed = frame.CapturedMs - (_overLidAt ??= frame.CapturedMs);
        if (elapsed < 80 || !flight.InterruptFinalHeight(run.NowMs)) return;
        run.Release();
        RecheckDrop(flight, run.NowMs);
        run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} dropPaused dist={atlas.DistanceMeters(fix.Position, Target):F2} z={_z:F2}");
    }

    private bool OffsetFromLid(RunContext run, double camera, bool high)
    {
        if (_offsetMoves >= tour.Limit("maxMoves", 9) || !double.IsFinite(camera)) return false;
        double goal = Math.Clamp(request.DistanceCm / 100d, 1.45, 1.8);
        // Judge a blocked outward tap by the next precise distance. Try the
        // adjacent outward diagonals without rising or crossing the lid.
        int side = _offsetDistance is double prior && prior < goal && _distance < goal && _distance < prior + .04 &&
            _offsetMoves >= 2 ? (_offsetMoves % 2 == 1 ? 1 : -1) : 0;
        int axis = ChestRequest.OffsetAxis(Target, _leg.Route.Points[^1].Position, _position, _distance, camera, goal, side);
        int ms = ChestRequest.OffsetPulse(_distance, goal, AxisSpeed(run.NowMs, axis), high, _offsetDistance, _offsetMs);
        var keys = ApproachWindow.Keys(axis);
        foreach (string key in keys) run.Send(new(InputKind.Hold, game.Settings.Bindings[key], ms));
        _ready = run.NowMs + ms + 190;
        _offsetMoves++;
        _offsetDistance = _distance;
        _offsetMs = ms;
        _inbound = null;
        ResetApproach();
        if (!high)
        {
            // A different side needs a new bearing and a fresh descent request.
            // Keep the per-site press, turn time and descent budgets.
            _seekLanding = _depthTried = _alignmentDone = false;
            _directDepth = -1;
            _noTurnProgress = _turnsHere = 0;
            _sweptDegrees = 0;
            _retryProbe |= _blindAttempts > 0;
        }
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} lidOffset={_offsetMoves} high={high} dist={_distance:F2} side={side} keys={string.Join('+', keys)} ms={ms}");
        return true;
    }

    private HandoffStepResult? LiftToClear(Scene scene, RunContext run)
    {
        var stop = stops[_index];
        if (_lifted || !scene.Flying || scene.InCombat || !_approachConfirmed || !_stablePosition ||
            _ground || _fighting || _interacting || _dismount != 0 || stop.Cave || stop.Walk != null ||
            _spec.AllowWalkDismount == false || _distance > 6 || _aimed ||
            !_depthTried && Math.Max(_stalls, _padStalls) < 2 ||
            _distance is >= .85 and <= 2.4) return null;
        double floor = _spec.ChestPosition.Z;
        if (_z < floor - 2 || _z > floor + 2.2) return null;
        var to = tour.RecoveryPad(stop, _leg, _position, request.DistanceCm / 100d, Math.Max(_stalls, _padStalls) >= 2);
        if (to == null) return null;
        bool lift = tour.ClearLaunch(_position, floor);
        if (lift && !Adjust(run, floor + 2.7)) return null;
        _lifted = _evading = true;
        _alignmentDone = _seekingSupport = _depthTried = _probe = false;
        _retryProbe |= _blindAttempts > 0;
        _landingTarget = to;
        _landingGap = double.PositiveInfinity;
        _drift = default;
        _padStalls = _stalls = _turns = _fan = 0;
        _previous = double.NaN;
        run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} liftClear={lift} dist={_distance:F2} to={to}");
        return Pending;
    }

    private HandoffStepResult WaitForCamera(Scene scene, RunContext run)
    {
        long elapsed = run.NowMs - (_cameraLostAt ?? run.NowMs);
        if (elapsed >= 1800) return Review(run, "direct_camera_lost");
        if (elapsed >= 450 && !_cameraTurned && !scene.InCombat)
        {
            // Change the minimap background once, then re-read. Never walk on a guessed bearing.
            _cameraTurned = true;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} camera=retry dist={_distance:F2}");
            game.TurnToward(run, scene, 25, options.TurnSettleMs);
            _course.Reset(false);
            _ready = run.NowMs + options.TurnSettleMs;
        }
        return Pending;
    }

    // A second scan-stage descent may be requested after a blocked body turn.
    // Never force a blind F just to unlock it. Recheck the new ground and XY.
    private HandoffStepResult? DescendMounted(Scene scene, RunContext run, bool persistent = false)
    {
        bool blockedTurn = _descents == 1 && _aimed && !_otherRows && !FacingConfirmed &&
            tour.Routine?.DirectDescent == true;
        bool shifted = _descents == 1 && !_depthTried && _offsetMoves > 0 && !_otherRows;
        if (tour.Routine?.DirectDescent == true && !ChestRequest.ClearOfLid(_distance, false)) return null;
        if (!scene.Flying || !_approachConfirmed || !_stablePosition || _ground || _fighting ||
            scene.InCombat || _dismount != 0 || _interacting && !persistent ||
            _descents >= 2 || _descents != 0 && !blockedTurn && !shifted &&
                (_presses <= _pressesAtDescent || VerifyFacing && !persistent && (_unverifiedPress || !FacingConfirmed)) ||
            _presses >= tour.Limit("maxPress", 5) || _distance is < .85 or > 2.4) return null;
        var (planned, extra, support) = tour.PlanDescent(stops[_index], _leg, _position, _z);
        if (extra <= 0)
        {
            if (_blockedDescent != support)
                run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} mountedDescent=skip support={support} dist={_distance:F2} z={_z:F2} depth={_descents}");
            _blockedDescent = support;
            return null;
        }
        int ms = (int)Math.Round(Math.Abs(game.StationaryFlightSeconds(-planned - extra, run.NowMs)) * 1000);
        if (ms is <= 0 or > 2000) return null;
        _descents++;
        if (blockedTurn) _noTurnProgress = 0;
        _blockedDescent = null;
        _tapSpeed = null;
        _turnsHere = 0;
        _lastFacingFan = -1;
        _pressesAtDescent = _presses;
        _depthTried = true;
        _retryProbe = !persistent && _blindAttempts > 0;
        _probe = _aimed = _alignmentDone = _seekingSupport = _evading = false;
        _landingTarget = null;
        _landingGap = double.PositiveInfinity;
        _drift = default;
        _turns = _fan = _stalls = 0;
        _previous = double.NaN;
        _z -= planned;
        run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} mountedDescent={_descents} dist={_distance:F2} support={support} plan={planned:F2} extra={extra:F2} ms={ms} z={_z:F2} blockedTurn={blockedTurn} arrowError={ArrowError:F1}");
        return Key(run, "descend", ms, 190);
    }
}
