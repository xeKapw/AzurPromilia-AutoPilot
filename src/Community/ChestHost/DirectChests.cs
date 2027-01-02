using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests : IActivity
{
    private readonly ChestSignals _signals;
    private readonly GameSession game;
    private readonly AtlasInfo atlas;
    private readonly ChestRequest request;
    private readonly ChestPerceptionEngine vision;
    private readonly ChestHandoffOptions options = new();
    private readonly ChestTour tour;
    private readonly ChestStop[] stops;
    private readonly DailyChestsCombatBridge bridge;
    private readonly bool _detectMimic;

    public DirectChests(GameSession game, AtlasInfo atlas, ChestTour tour, ChestStop[] stops,
        DailyChestsFactory.Plan plan, string content, ChestRequest request, DailyChestsCombatBridge bridge,
        string locale, ReadChestLabels? labels)
    {
        if (stops.Length == 0 || !tour.Current) throw new DataError("community.expired");
        (this.game, this.atlas, this.tour, this.stops, this.request, this.bridge) =
            (game, atlas, tour, stops, request, bridge);
        _detectMimic = tour.Routine?.UsesMimicModel ?? true;
        _useLoot = labels == null && locale == "zh-CN";
        vision = new(new(plan.ModelPath, plan.TemplateDir) { ReadHudRewards = !_useLoot }, game.ReadHudText, locale, labels);
        try { _signals = new(content, plan.TemplateDir); }
        catch { vision.Dispose(); throw; }
    }

    private readonly MouseCourse _course = new();
    private readonly BossEscapeGuard _boss = new();
    private readonly ConfirmTracker _offMount = new(2, 2);
    private ChestCheckpointSpec _spec = null!;
    private WorldPoint _position;
    private readonly Queue<(WorldPoint At, long Time, double? Heading)> _fixes = [];
    private WorldPoint? _moveFrom;
    private long _nextFix, _lastFixLog;
    private int _pulseMs, _rescues;
    private double _rate;
    private bool _lastForward, _stablePosition;
    private long _start, _ready, _source, _sequence, _stamp, _dismount;
    private long? _verticalAt, _measuringAt;
    private long _measureMs;
    private bool _heightChecked, _samplePending;
    private bool HeightGap => !_heightChecked && _travel is TimedFlight { HandoffLiftGap: true };
    private double _z, _distance, _previous, _bearing;
    private int _moves, _turns, _stalls, _fan;
    private string _state = "start";
    private bool _depthTried, _retryProbe, _stepped, _seekLanding;
    private bool _alignmentDone;
    private bool _interacting, _ground, _aimed, _logged;
    private WorldPoint Target => _spec.ChestPosition.ToWorld2D();
    private HandoffStepResult Pending => new(false, HandoffStage.ApproachAndInteract,
        StatusKey: _fighting ? "dailyChests.combat" :
            _interacting ? "dailyChests.interact" : "dailyChests.dash");

    public void Dispose()
    {
        bridge.SetHandoffActive(false);
        _signals.Dispose();
        vision.Dispose();
        game.Dispose();
        if (_record is { } pending)
        {
            pending.GetAwaiter().GetResult();
            Recorded?.Invoke(tour.History);
            _record = null;
        }
    }

    private void ResetInteractionState()
    {
        _boss.Reset();
        _rescues = 0;
        _lastFixLog = _nextFix = 0;
        _distance = double.PositiveInfinity;
        _source = _stamp = _sequence = -1;
        ResetInteraction();
        ResetHover();
        ResetBox();
        _offMount.Reset();
        _ready = _dismount = 0;
        _verticalAt = _measuringAt = null;
        _measureMs = 0;
        _heightChecked = _samplePending = false;
        _alignmentDone = false;
        _depthTried = _retryProbe = _stepped = _seekLanding = _interacting = _logged = _ground = false;
        ResetApproach();
    }

    private void ResetApproach()
    {
        _course.Reset(false);
        _rearTap = null;
        _fixes.Clear();
        _moveFrom = null;
        _rate = 0;
        _stablePosition = false;
        _turns = _moves = _stalls = _fan = 0;
        _probe = false;
        _aimed = false;
        _state = "start";
        _previous = double.NaN;
        _landingTarget = _missingAt = null;
        _seekingSupport = _evading = _checkFacing = _turned = false;
        _facingFrom = null;
        _turnSign = null;
        _tapSpeed = ArrowError = null;
        _padStalls = 0;
        _landingPulse = null;
        _drift = default;
        _landingGap = double.PositiveInfinity;
    }

    private void Begin(ChestCheckpointSpec spec, WorldPoint arrivalPosition, long nowMs)
    {
        spec.Validate();
        ResetInteractionState();
        _spec = spec;
        _start = _ready = nowMs;
        _position = arrivalPosition;
        _ground = stops[_index].Walk != null;
        _z = _ground ? _leg.End : (_travel as TimedFlight)?.EstimatedZ ?? _leg.End;
    }

    private async ValueTask<HandoffStepResult> Interact(Frame frame, Scene scene,
        RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        long now = run.NowMs;
        if (scene.FrameId != frame.Sequence || scene.Page != "ap.world" || scene.Overlay != null || !game.IsCurrent(frame))
            return Pending;
        if (_verticalAt is long pulse && _travel is TimedFlight flight)
        {
            flight.ObserveHandoffLift(frame, scene, pulse, run);
            if (frame.CapturedMs >= _ready) _verticalAt = null;
        }
        if (frame.CaptureId != _source)
        {
            if (_source != -1) _inbound = null;
            _rearTap = null;
            _lastBoxView = null;
            _boxOffset = null;
            _facingFrom = null;
            _turnSign = null;
            _tapSpeed = ArrowError = null;
            _probe = false;
            _course.Reset(false);
            _fixes.Clear();
            _stablePosition = false;
            _moveFrom = null;
            _landingPulse = null;
            _drift = default;
            _nextFix = 0;
            _offMount.Reset();
            _cameraLostAt = _mountWaitAt = _fixWaitAt = null;
            _source = frame.CaptureId;
            _sequence = _stamp = -1;
            _boss.Reset();
        }
        bool boss = ChestPerceptionEngine.DetectBossHpBar(frame, vision.BossBar).Hit;
        if (_boss.Observe(_source, frame.Sequence, boss, vision.BossBar))
        {
            run.Release();
            return BossEscapeGuard.Escape((now - _start) / 1000.0);
        }
        if (boss) return Pending;
        bool settling = now < _ready || frame.CapturedMs < _ready;
        if (frame.CapturedMs <= _stamp ||
            frame.Sequence > 0 && frame.Sequence <= _sequence) return Pending;
        _sequence = frame.Sequence;
        _stamp = frame.CapturedMs;
        if (_useLoot && _firstPress != 0 && WantsAmount(now))
        {
            await ReadLoot(frame, run, cancel).ConfigureAwait(false);
            if (!game.IsCurrent(frame)) return Pending;
        }
        // Once a receipt is confirmed, no prompt, mount or enemy inference is needed.
        if (_useLoot && _earned != null)
            return settling ? Pending : FinishReward(frame, scene, run, cancel, _earned);
        if (_turnSign is int sign)
        {
            ContinueTurn(frame, scene, run, cancel, sign);
            return Pending;
        }
        if (settling && _pressedAt == 0)
        {
            WatchPrompt(frame, scene);
            return Pending;
        }
        if (!_logged)
        {
            _logged = true;
            run.Stage("dailyChests.handoff", $"direct id={_spec.ChestId} stop={request.DistanceCm}cm fan={request.FanDeg} z={_z:F1}");
        }
        if (!double.IsFinite(_z)) return Review(run, "missing_takeoff_altitude");

        var snap = await vision.InspectAsync(frame, scene, now,
            _detectMimic && !settling && (_fighting || _interacting && !_probing), cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (snap.FrameSequence != frame.Sequence || !game.IsCurrent(frame)) return Pending;
        // Sample short-lived pickups even during movement and skill cooldowns.
        if (!_useLoot && _pressedAt != 0) ReadReward(snap.Reward, run);
        if (settling)
        {
            WatchPrompt(frame, scene, snap.InteractPromptVisible);
            return Pending;
        }
        int budget = _interacting ? 60000 : tour.Limit("approachMs", 24000);
        if (_earned == null && now - _start >= Math.Min(_spec.MaxStaySeconds * 1000, budget + _measureMs))
            return Review(run, "direct_timeout");
        if (_pressedAt != 0 && ObserveInteraction(frame, scene, snap, run, cancel) is { } step) return step;
        bool offMount = !scene.Mounted && snap.MountHudVisible == false;
        bool confirmed = !_ground && _offMount.ConfirmCurrent(offMount, frame.CapturedMs, 80);
        if (_dismount != 0)
        {
            if (!confirmed)
                return now - _dismount > 2200 ? Review(run, "direct_dismount_failed") : Pending;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} dismounted ms={now - _dismount}");
            _dismount = 0;
        }
        if (confirmed)
        {
            _ground = true;
            _blindAtLanding = _blindAttempts;
            _z = _spec.ChestPosition.Z;
            _seekLanding = false;
            _corrections = 0;
            ResetApproach();
        }
        if (_ground && scene.Flying && stops[_index].Walk == null)
        {
            _ground = false;
            _offMount.Reset();
            ResetApproach();
        }
        if (_ground && !offMount || !_ground && !scene.Mounted && snap.MountHudVisible != true)
        {
            _mountWaitAt ??= now;
            return now - _mountWaitAt > 2000 ? Review(run, "direct_mount_unknown") : Pending;
        }
        _mountWaitAt = null;
        if (!Locate(frame, scene, run, cancel))
        {
            WatchPrompt(frame, scene, snap.InteractPromptVisible);
            _fixWaitAt ??= now;
            return now - _fixWaitAt > (frame.Source == CaptureMode.Cloud ? 9000 : 4000)
                ? Review(run, "direct_fix_lost") : Pending;
        }
        _fixWaitAt = null;
        if (_samplePending)
        {
            _samplePending = false;
            if ((_travel as TimedFlight)?.TakeHandoffHeight(_position, scene, run) is double altitude)
            {
                run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} measured={altitude:F2} prior={_z:F2}");
                _retryProbe = Math.Abs(altitude - _z) > .4;
                _z = altitude;
                if (_retryProbe) _depthTried = false;
            }
        }
        if (_distance > 3.2) _probe = false;
        if (_distance <= 3.2 && TryMenu(frame, scene, snap, run, cancel) is { } menu) return menu;
        if (!scene.Flying && !_ground && snap.MountHudVisible == true && !_aimed)
        {
            // Mounted on the ground: stale planned altitude must not govern a later drop.
            if (_distance <= 2.4) _z = _spec.ChestPosition.Z;
        }
        var cone = game.Locator?.ReadCamera(frame, scene, _position, run.Live.Confidence);
        if (!game.IsCurrent(frame)) return Pending;
        cone = ArrivalCone(frame, scene, cone);
        double? facing = _course.Observe(cone, null, UseAxes && !_ground ? null : scene.HeadingDeg,
            frame.CapturedMs, scene.Flying);
        if (facing == null && (scene.CameraDeg ?? game.FarmCamera(frame, scene, _position, run.Live.Confidence) ??
            HeldDropView(frame, scene)) is { } angle)
        {
            _course.Seed(angle, frame.CapturedMs);
            facing = angle;
        }
        _dropView = null;
        if (!game.IsCurrent(frame)) return Pending;
        if (facing != null) _cameraLostAt = null;
        else if (_cameraLostAt == null)
        {
            _cameraLostAt = now;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} wait=camera state={_state} dist={_distance:F2} fan={_fan}");
        }
        InspectBox(frame, scene, run, facing);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return Pending;
        return Approach(scene with { CameraDeg = facing }, run);
    }

    private bool Locate(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        if (frame.CapturedMs < _nextFix) return false;
        _cloudView = frame.Source == CaptureMode.Cloud;
        _nextFix = frame.CapturedMs + (UseAxes && _facingFrom != null && !_cloudView ? 45 : 65);
        var fix = game.Locator?.LocatePrecise(frame, scene, _position, cancel);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return false;
        if (fix is not { Ambiguous: false, Position: { } point } ||
            !ChestRequest.AcceptFix(fix.Score, atlas.DistanceMeters(_position, point), atlas.DistanceMeters(point, Target)))
        {
            _fixes.Clear();
            _stablePosition = false;
            if (run.NowMs - _lastFixLog > 1200)
            {
                run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} fix=rejected score={fix?.Score:F2} xy={fix?.Position}");
                _lastFixLog = run.NowMs;
            }
            return false;
        }
        if (_fixes.TryPeek(out var first) && frame.CapturedMs - first.Time > (_cloudView ? 9000 : 1250)) _fixes.Clear();
        bool wasStable = _stablePosition;
        _stablePosition = false;
        if (ApproachWindow.Add(_fixes, point, frame.CapturedMs, scene.HeadingDeg, atlas.UnitsPerMeter, tour.Limit("fixSpreadCm", 35) / 100d) is not { } here)
            return false;
        double jump = atlas.DistanceMeters(_position, here);
        if (_landingPulse is { } hop)
        {
            double moved = atlas.DistanceMeters(hop.From, here);
            _padStalls = moved < .16 ? _padStalls + 1 : 0;
            _drift.Observe(moved, hop.Camera, Geometry.Bearing(hop.From, here));
            _landingPulse = null;
        }
        if (_moveFrom is { } from)
        {
            double moved = atlas.DistanceMeters(from, here);
            double direction = Geometry.Bearing(from, here);
            double expected = _lastForward ? _bearing : _bearing + 180;
            if (moved is > .24 and < 4 && Math.Abs(Geometry.Turn(expected, direction)) <= 35)
            {
                _rate = .6 * _rate + .4 * Math.Clamp(1000 * moved / _pulseMs, 2, scene.Flying ? 18 : 9);
                _course.Seed(_lastForward ? direction : (direction + 180) % 360, frame.CapturedMs);
            }
            _moveFrom = null;
        }
        _position = here;
        _distance = atlas.DistanceMeters(here, Target);
        if (!wasStable || jump > .5 || run.NowMs - _lastFixLog >= 1500)
        {
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} fix=precise3 score={fix.Score:F2} xy={here} dist={_distance:F2} jump={jump:F2} z={_z:F2} fly={scene.Flying}");
            _lastFixLog = run.NowMs;
        }
        _stablePosition = true;
        ObserveFacing(run, scene);
        run.Measure(here, fix.Score);
        return true;
    }

    private HandoffStepResult Approach(Scene scene, RunContext run)
    {
        if (tour.Routine?.DirectDescent == true && !_ground && scene.Flying && !scene.InCombat &&
            !_fighting && !_interacting && !ChestRequest.ClearOfLid(_distance, _offsetDistance.HasValue))
        {
            if (scene.CameraDeg is not double view) return WaitForCamera(scene, run);
            return OffsetFromLid(run, view, false) ? Pending : Review(run, "direct_over_lid");
        }
        _offsetDistance = null;
        if (_seekLanding && !_ground)
        {
            var support = tour.DropSupport(stops[_index], _position);
            if (scene.Flying && _distance <= 3.2 && Supported(support) && LowerToBox(run)) return Pending;
            if (SafeDrop(support))
                return ProbeAfterMove(scene, run, support) ?? Dismount(run, support);
            if (_distance > 4 && Reacquire(run)) return Pending;
            if (_distance > 4) return Review(run, "direct_no_safe_drop");
            if (scene.CameraDeg is not double heading) return WaitForCamera(scene, run);
            return MoveToLanding(scene, run, heading, support) ?? ProbeAfterMove(scene, run, support)
                ?? Review(run, "direct_no_safe_drop");
        }
        if (_ground && stops[_index].Walk == null && _distance > 5)
            return Review(run, "direct_landing_drift");
        if (_distance > (_ground ? 6 : 40)) return Review(run, "direct_out_of_range");
        double error = Math.Abs(_distance - request.DistanceCm / 100.0);
        if (double.IsFinite(_previous))
        {
            _stalls = _previous - error < .16 ? _stalls + 1 : 0;
            _previous = double.NaN;
        }
        bool reachable = _distance is >= .82 and <= 3.2;
        double reach = tour.Limit("reachCm", 215) / 100d;
        bool near = _distance >= (_descents > 0 ? .85 : .95) && _distance <= reach;
        if (_evading && near && (tour.PlanDescent(stops[_index], _leg, _position, _z).Extra > 0 ||
            Supported(tour.DropSupport(stops[_index], _position)) &&
            (_landingTarget is not { } goal || atlas.DistanceMeters(_position, goal) <= .35)))
        {
            _evading = false;
            _landingTarget = null;
            _alignmentDone = true;
        }
        var pad = _leg.Route.Points[^1].Position;
        bool canAlign = !_alignmentDone && !_aimed && !_ground && !stops[_index].Cave && _approachConfirmed;
        bool offPad = canAlign &&
            (_landingTarget != null || ChestRequest.OffPad(Target, pad, _position, atlas.UnitsPerMeter));
        bool drift = !reachable || _checkFacing && (_distance is < .85 or > 2.4);
        var steps = RouteRoutine.Steps(tour.Routine, _state,
            scene.Flying ? "flying" : "", _ground ? "ground" : "", near ? "near" : "",
            reachable ? "reachable" : "", _distance < .85 ? "tooClose" : "", _distance > 3.2 ? "far" : "",
            _stalls >= 2 || _padStalls >= 2 ? "stalled" : "", _blindAttempts > 0 ? "probed" : "", _otherRows ? "other" : "",
            _spec.AllowWalkDismount == false ? "mountedOnly" : "", _depthTried ? "deepened" : "",
            _stepped ? "stepped" : "", _fan == 0 ? "front" : "", _fan == 3 ? "last" : "",
            _aimed && drift ? "drift" : "", _corrections > 0 ? "corrected" : "", _rescues > 0 ? "rescued" : "",
            offPad ? "offPad" : "", HeightGap ? "heightGap" : "");
        if (!_aimed || _checkFacing || UseAxes && !_ground)
            _bearing = _distance > .25 ? Geometry.Bearing(_position, Target) : scene.CameraDeg ?? 0;
        _checkFacing = false;
        foreach (var (action, next) in steps)
        {
            if (scene.CameraDeg == null && action is ("face" or "move" or "sidestep" or "nudge" or "search" or "align"))
            {
                // Never steer with an assumed heading. A stable close fix still permits a stationary attempt.
                if (!reachable || _distance < .85 || _distance > 2.4) return WaitForCamera(scene, run);
                if (run.NowMs - _cameraLostAt < 650) return Pending;
                if (action != "search") continue;
            }
            double camera = scene.CameraDeg ?? 0;
            double turn = Geometry.Turn(camera, _bearing);
            int limit = tour.Limit("maxCorrections", 2);
            HandoffStepResult? result = null;
            switch (action)
            {
                case "lift":
                    result = LiftToClear(scene, run);
                    break;
                case "align" when canAlign && (offPad || _distance < .85 || near && !_depthTried) && scene.Flying &&
                    _spec.AllowWalkDismount != false && _distance <= (_evading ? 6 : 3.2):
                    var support = tour.DropSupport(stops[_index], _position);
                    if (_seekingSupport || !offPad && near)
                    {
                        // The package requested alignment after a declined descent. Only try a
                        // nearby offset on this side, then recheck the real fix after each pulse.
                        if (_descents != 0 || !near || tour.PlanDescent(stops[_index], _leg, _position, _z).Extra > 0)
                        {
                            _alignmentDone = true;
                            break;
                        }
                        if (!_seekingSupport)
                        {
                            _alignmentDone = true;
                            var target = tour.NearbyDescent(request, stops[_index], _leg, _position);
                            run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} support={support} nearby={target}");
                            if (target == null) break;
                            _landingTarget = target;
                            _seekingSupport = true;
                            _alignmentDone = false;
                        }
                    }
                    else if (!_evading && Supported(support)) { _alignmentDone = true; break; }
                    else if (_landingTarget == null)
                    {
                        double gap = atlas.DistanceMeters(_position, pad);
                        // A nearby planned pad is preferable, but never fly straight through the box.
                        if (gap <= 1.5 && _distance >= .85 && SafeSurface(pad)) _landingTarget = pad;
                        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} offPad={gap:F2} support={support} plan={pad}");
                    }
                    result = MoveToLanding(scene, run, camera, support);
                    if (result == null) { _alignmentDone = true; _evading = false; }
                    break;
                case "measure" when HeightGap && _blindAttempts > 0 && !_otherRows && !_ground && !_interacting:
                    // Keep watching for a new health bar throughout the normal post-F window.
                    if (run.NowMs - _pressedAt <= 2400) return Pending;
                    if (BeginHeightCheck(scene, run)) result = Pending;
                    break;
                case "lower" when scene.Flying && !_ground && reachable:
                    if (LowerToBox(run)) result = Pending;
                    break;
                case "descend":
                    result = DescendMounted(scene, run);
                    break;
                case "orient" when VerifyFacing && scene.CameraDeg is double view:
                    result = OrientMount(scene, run, view, arrival: true);
                    break;
                case "face" when Math.Abs(turn) > 9 && (!near || !UseAxes || _turns < 3) &&
                    (!near || tour.Routine?.DirectFacing != true || !FacingConfirmed):
                    result = Aim(run, scene, turn);
                    break;
                case "move" when Math.Abs(turn) <= 10 && !near:
                    result = MoveCloser(scene, run, error, reach);
                    break;
                case "sidestep" when scene.Flying && _distance is > 3.2 and <= 6 && _corrections < limit:
                case "nudge" when (_distance > 2.4 || _distance < .82) && _distance <= 6 &&
                    Math.Abs(turn) <= 10 && _corrections < limit:
                    _corrections++;
                    _stalls = _turns = 0;
                    result = action == "sidestep" ? Key(run, _corrections == 1 ? "left" : "right", 105, 280) :
                        _distance < .82 ? Key(run, "backward", _ground ? 150 : 110, 280) :
                        Key(run, "forward", _ground ? 120 : 80, 280);
                    break;
                case "restart" when _corrections < limit && _distance <= 5:
                    _corrections++;
                    ResetApproach();
                    result = Pending;
                    break;
                case "reacquire":
                    if (Reacquire(run)) result = Pending;
                    break;
                case "deepen":
                    result = ProbeBelow(scene, run);
                    break;
                case "search" when reachable:
                    if (!_aimed)
                    {
                        _aimed = true;
                        _turns = 0;
                        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} fly={scene.Flying} dist={_distance:F2} moves={_moves}");
                    }
                    Transition(run, action, next);
                    return Search(run, scene, scene.CameraDeg);
                case "review":
                    return Review(run, _aimed ? "direct_drift" : "direct_stalled");
            }
            if (result == null) continue;
            Transition(run, action, next);
            return result;
        }
        return Review(run, "direct_stalled");
    }

    private void Transition(RunContext run, string action, string next)
    {
        if (_state != next || action != "search")
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} state={_state} action={action} next={next} dist={_distance:F2}");
        _state = next;
    }

    private HandoffStepResult? MoveCloser(Scene scene, RunContext run, double error, double reach)
    {
        if (_rate <= 0) _rate = _ground ? options.WalkMetersPerSecond : game.ForwardFlightRate(run.NowMs);
        int pulse = request.FinePulse(_distance, scene.Flying, _rate, _stalls, reach, tour.Limit("movePercent", 72));
        if (pulse == 0 || _stepped && _ground && _distance is >= .9 and <= 2.4 ||
            _moves >= Math.Min(_ground ? 4 : 9, tour.Limit("maxMoves", 9)) || _stalls >= 2) return null;
        _previous = error;
        _moves++;
        _turns = 0;
        _moveFrom = _position;
        _pulseMs = Math.Abs(pulse);
        _lastForward = pulse > 0;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} move={pulse} dist={_distance:F2} rate={_rate:F2} camera={scene.CameraDeg:F1} bearing={_bearing:F1}");
        return Key(run, pulse > 0 ? "forward" : "backward", _pulseMs, scene.Flying ? tour.Limit("settleMs", 280) : 180);
    }

    private HandoffStepResult Search(RunContext run, Scene scene, double? camera)
    {
        bool mountedOnly = _spec.AllowWalkDismount == false;
        int attempts = _ground ? Math.Max(2, _blindAtLanding + 1) : mountedOnly ? 2 : 1;
        bool box = _boxOffset.HasValue && !_ground;
        bool extraProbe = box && !_boxProbe && _blindAttempts >= attempts;
        bool canProbe = (_retryProbe || _blindAttempts < attempts || extraProbe) &&
            (_fan == 0 || _fan == 3 || box) && !_otherRows && _distance <= 2.65 &&
            Math.Abs(_z - _spec.ChestPosition.Z) <= 2 && _presses < tour.Limit("maxPress", 5);
        bool axes = UseAxes && !_ground;
        double yaw = camera is double angle ? Geometry.Turn(angle, _bearing + request.FanOffset(_fan)) : 0;
        var choices = tour.Routine?.Choices(_ground ? "ground" : "hover",
            _fan == 0 ? "front" : "", _fan == 3 ? "last" : "", _blindAttempts > 0 ? "probed" : "",
            mountedOnly ? "mountedOnly" : "", _otherRows ? "other" : "", _stepped ? "stepped" : "",
            VerifyFacing && !_ground && !FacingConfirmed ? "misaligned" : "", box ? "box" : "")
            ?? (_ground ? new[] { "probe", "scan", "step", "finish" } : ["probe", "scan", "land", "review"]);
        foreach (string action in choices)
        {
            // Keep the camera established by the package's face action until
            // the body turn or interaction finishes. Scan owns the side views.
            bool keepView = axes && (action == "orient" || action == "probe" && canProbe &&
                FacingConfirmed && (_blindAttempts == 0 || _retryProbe || box));
            if (!keepView && Math.Abs(yaw) > 10) return Aim(run, scene, yaw);
            if (!keepView) _turns = 0;
            switch (action)
            {
                case "orient" when camera is double view:
                    if (OrientMount(scene, run, view) is { } facing) return facing;
                    break;
                case "probe" when canProbe && (!axes || FacingConfirmed):
                    if (_lastBlind != 0 && run.NowMs - _lastBlind <= 1200) return Pending;
                    _pendingBoxProbe = extraProbe && !_retryProbe;
                    _probe = true;
                    return Pending;
                case "descend" when !_ground && !_otherRows:
                    if (DescendMounted(scene, run) is { } descent) return descent;
                    break;
                case "scan" when _fan < 3 && (camera != null || axes && !scene.InCombat):
                    _fan++;
                    run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} fan={_fan} other={_otherRows} dist={_distance:F2}");
                    // A missing cone cannot exhaust an unvisited fan. Turn the
                    // view by the relative sweep only, then check the next HUD.
                    if (camera == null)
                        return Aim(run, scene, request.FanOffset(_fan) - request.FanOffset(_fan - 1));
                    _ready = run.NowMs + 100;
                    return Pending;
                case "land" when !mountedOnly:
                    var support = tour.DropSupport(stops[_index], _position);
                    if (SafeDrop(support)) return Dismount(run, support);
                    _seekLanding = true;
                    _turns = 0;
                    return Pending;
                case "step" when camera is { } direction:
                    if (StepCloser(run, direction) is { } move) return move;
                    break;
                case "review":
                    return Review(run, mountedOnly ? "direct_mounted_only" : "direct_unconfirmed");
                case "finish":
                    return FinishSearch(run);
            }
        }
        return Review(run, "direct_unconfirmed");
    }

    private bool BeginHeightCheck(Scene scene, RunContext run)
    {
        if (_fighting || !_approachConfirmed || _distance > 2.4 || _travel is not TimedFlight flight ||
            run.NowMs - _start + 23000 >= _spec.MaxStaySeconds * 1000 || _deadline - run.NowMs <= 23000) return false;
        _heightChecked = true;
        if (!SafeSurface(_position) || !tour.ClearLaunch(_position, _spec.ChestPosition.Z) ||
            !flight.CheckHandoffHeight(_position, _spec.ChestPosition.Z, scene, run)) return false;
        _measuringAt = run.NowMs;
        _aimed = false;
        _fan = _turns = 0;
        run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} measure=liftGap z={_z:F2}");
        return true;
    }

    private HandoffStepResult? ProbeBelow(Scene scene, RunContext run)
    {
        // A timed descent is not a height measurement. After a missed probe, allow one
        // extra downward pulse over supported ground. Never subtract it from the datum.
        if (!_depthTried && _spec.AllowWalkDismount != false && !_ground && scene.Flying && _blindAttempts > 0 &&
            !_otherRows && !_interacting && !_fighting && !scene.InCombat && _distance is >= .95 and <= 2.4 &&
            _approachConfirmed && Math.Abs(_z - _spec.ChestPosition.Z) <= 2 &&
            tour.CanProbeBelow(stops[_index], _leg, _position))
        {
            _depthTried = true;
            int ms = (int)Math.Round(Math.Abs(game.StationaryFlightSeconds(-tour.Limit("probeDepthCm", 500) / 100d, run.NowMs)) * 1000);
            if (ms > 0)
            {
                _retryProbe = true;
                _fan = 0;
                run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} groundProbe dist={_distance:F2} ms={Math.Min(ms, 800)}");
                return Key(run, "descend", Math.Min(ms, 800), 260);
            }
        }
        return null;
    }

    private bool LowerToBox(RunContext run)
    {
        double goal = tour.PickupZ(stops[_index], _position);
        return (tour.Routine?.DirectDescent != true || _z > goal) && Adjust(run, goal);
    }

    private bool Reacquire(RunContext run)
    {
        if (_rescues != 0 || _distance * 100 > tour.Limit("reacquireCm", 1200) || _ground || _fighting) return false;
        _rescues++;
        run.Release();
        _seekLanding = false;
        _corrections = 0;
        ResetApproach();
        _ready = run.NowMs + 350;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} reacquire dist={_distance:F2}");
        return true;
    }

    private HandoffStepResult? StepCloser(RunContext run, double camera)
    {
        if (!_stepped && !_otherRows && _distance is >= .9 and <= 2.4)
        {
            _stepped = true;
            double offset = _distance < 1.4 ? .55 : -.45;
            var next = Geometry.Offset(Target, Geometry.Bearing(Target, _position), (_distance + offset) * atlas.UnitsPerMeter);
            if (SafeSurface(next) && Math.Abs(Geometry.Turn(camera, _bearing)) <= 12)
            {
                ResetApproach();
                _retryProbe = true;
                run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} ground_step={offset:F2} dist={_distance:F2}");
                return Key(run, offset > 0 ? "backward" : "forward",
                    Math.Clamp((int)(1000 * Math.Abs(offset) / options.WalkMetersPerSecond), 60, 180), 200);
            }
        }
        return null;
    }

    private HandoffStepResult FinishSearch(RunContext run)
    {
        if (!_ground)
        {
            if (_pressedAt > 0 && run.NowMs - _pressedAt <= 2400) return Pending;
            if (!_sawChest && _fan == 3 && _cameraLostAt == null && _descents == 2 && _blindAttempts >= 2 && _blindAttempts == _presses &&
                _presses > _pressesAtDescent && !_otherRows && _scrolls == 0 && _reported == null &&
                _distance is >= .85 and <= 2.4 && SafeSurface(_position) &&
                (!VerifyFacing || FacingConfirmed && !_unverifiedPress) &&
                _travel is not TimedFlight { HandoffLiftGap: true })
                return Exit(run, new(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted,
                    "direct_no_prompt", ElapsedSeconds: (run.NowMs - _start) / 1000.0));
            return Review(run, "direct_unconfirmed");
        }
        if (!_sawChest && _blindAttempts > _blindAtLanding && _presses == _blindAttempts && !_otherRows && _distance <= 2.4)
            return Exit(run, new(ChestOutcomeStatus.Empty, RecoveryHint.OffMountDrifted,
                "direct_no_prompt", ElapsedSeconds: (run.NowMs - _start) / 1000.0));
        return Review(run, "direct_unconfirmed");
    }

    private HandoffStepResult Dismount(RunContext run, LandingSupport support)
    {
        _offMount.Reset();
        _dismount = run.NowMs;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} dismount dist={_distance:F2} z={_z:F2} support={support}");
        return Send(run, new(InputKind.Tap, options.DismountKey, options.TapMs), options.DismountSettleMs);
    }

    private bool Supported(LandingSupport support) =>
        support is LandingSupport.Full or LandingSupport.Inset || support == LandingSupport.Canopy && _approachConfirmed;

    private bool SafeDrop(LandingSupport support, bool combat = false) =>
        (combat || !_ground) && _spec.AllowWalkDismount != false && _distance >= .85 && _distance <= (combat ? 3.6 : 3.2) &&
        Math.Abs(_z - _spec.ChestPosition.Z) <= 2 && Supported(support);

    private bool SafeSurface(WorldPoint point) => tour.LandingSurface(stops[_index], point);

    private HandoffStepResult Aim(RunContext run, Scene scene, double yaw)
    {
        if (++_turns > 6) return Review(run, "direct_turn_limit");
        _inbound = null;
        _rearTap = null;
        _turned = true;
        game.TurnToward(run, scene, yaw, options.TurnSettleMs, _course);
        _ready = run.NowMs + options.TurnSettleMs;
        return Pending;
    }

    private bool Adjust(RunContext run, double goal)
    {
        double delta = goal - _z;
        if (Math.Abs(delta) <= .4) return false;
        double meters = Math.Clamp(delta, -8, 8);
        int ms = (int)Math.Round(Math.Abs(game.StationaryFlightSeconds(meters, run.NowMs)) * 1000);
        if (ms <= 0) return false;
        if (delta > 0 && _descents > 0) _depthTried = false;
        Key(run, delta > 0 ? "jump" : "descend", ms, 160);
        run.Log.Add("dailyChests.height", $"direct id={_spec.ChestId} z={_z:F2} target={goal:F2} delta={meters:F2} ms={ms}");
        _z += meters;
        return true;
    }

    private HandoffStepResult Key(RunContext run, string binding, int ms, int settle)
    {
        if (binding is "jump" or "descend") _verticalAt = run.NowMs;
        else if (binding != "interact") _inbound = null;
        return Send(run, new(binding == "interact" ? InputKind.Tap : InputKind.Hold, game.Settings.Bindings[binding], ms), settle);
    }

    private HandoffStepResult Send(RunContext run, InputAction command, int settle)
    {
        if (command.Kind == InputKind.Hold)
        {
            _fixes.Clear();
            _stablePosition = false;
        }
        run.Send(command);
        _ready = run.NowMs + command.DurationMs + settle;
        return Pending;
    }

    private HandoffStepResult Review(RunContext run, string reason) =>
        Exit(run, new(ChestOutcomeStatus.Review, _ground ? RecoveryHint.OffMountDrifted : RecoveryHint.NearPointMounted,
            reason, ElapsedSeconds: (run.NowMs - _start) / 1000.0) { Detected = _interacting && !_probing });

    private HandoffStepResult Exit(RunContext run, ChestOutcome outcome)
    {
        run.Release();
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} end={outcome.Reason} dist={_distance:F2} moves={_moves} presses={_presses} scrolls={_scrolls} corrections={_corrections} landingMoves={_landMoves} descents={_descents} turns={_orientations} turnMs={_facingMs} error={ArrowError:F1} boxSamples={_boxSamples}");
        return new(true, HandoffStage.Complete, outcome with
        {
            Detected = outcome.Detected || _sawChest || _presses > _blindAttempts || _fighting || _scrolls > 0,
            MimicTriggered = outcome.MimicTriggered || _fighting
        });
    }
}
