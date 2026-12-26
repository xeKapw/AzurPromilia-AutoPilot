using Apap.Core;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public enum DriveResult { Moving, Arrived, Blocked, NoPath, Reanchor, TimedOut, Replanning, OffCourse }

/// <summary>Closed-loop ground steering. Only measured points advance the path cursor.</summary>
public sealed class Movement(Settings settings, GroundPlanner planner, TurnCalibration calibration, FlightSpeed flightSpeed)
{
    // Cloud capture yields usable position samples only about every 2-4 s (run-20261226-210721 log:
    // nav.stallDetected continuous / nav.stuckFlightSide every ~5-6 s while distance kept shrinking).
    // The local-capture 2.4 s continuous watchdog therefore fires on sample sparsity alone.
    private const long CloudProgressWindowMs = 6000;

    internal MapLocator? Locator { get; init; }
    private long _nextBearingLog;
    private readonly MouseCourse _course = new();
    private PathCursor? _path;
    private string? _groundExit;
    private WorldPoint? _blockedExit;
    private int _exitSteps;
    internal FlightTerrain? Terrain { get; set; }
    internal double? FlightZ { get; set; }
    internal bool AllowClimb { get; set; }
    internal bool MixedFlight { get; set; }
    private FlightBlock? _flightBlock;
    private long _scanAt;
    private bool _bypass;
    private bool _nudged;
    private long _nextNudge;
    private WorldPoint? _previous;
    private WorldPoint? _lastForward;
    private long _lastAt;
    private long _pulseUntil;
    private long _turnUntil;
    private long _lastProgress;
    private double _speed = settings.MoveMetersPerSecond;
    private double? _beforeTurn;
    private int _turnsWithoutMotion;
    private int _lastTurn;
    private double? _travelHeading;
    private int _recovery;
    private long _recoveryUntil;
    private long _unorientedAt;
    private long _replanAt;
    private long _brakeUntil;
    private long _forwardSince;
    private long? _forwardCommandAt;
    private bool _passed;
    private double _attemptDistance;
    private bool _moving;
    private long _lastAdvance;
    private WorldPoint? _anchor;
    // The same numbers as the farm engine: 3.2 s of commanded movement without 1.8 m of measured progress.
    // Halts report a pause, so the window runs on across the short pulses used near a goal.
    // Turning in place is judged by the turn counter above, not here.
    private readonly StuckDetector _stuck = new();
    private readonly ForwardDrift _drift = new();
    private readonly ActionScript _script = new();
    private readonly KeyActions _keys = new(
        (key, ms) => new(InputKind.Hold, settings.Bindings[key], ms),
        (key, ms) => new(InputKind.Tap, settings.Bindings[key], ms),
        key => new(InputKind.Release, settings.Bindings[key]));
    // Where this route was blocked so far. Memory only: neither the route file nor the stored map change.
    private readonly List<WorldPoint> _obstructions = [];
    private bool _escapeLeft;
    private FlightProgress? _flight;

    public void Reset(bool newTarget = false, bool keepMotion = false, bool keepBearing = false)
    {
        _path = null;
        _groundExit = null;
        _bypass = false;
        _scanAt = 0;
        _passed = false;
        _drift.Reset(newTarget);
        if (newTarget)
        {
            _exitSteps = 0;
            _blockedExit = null;
            _nudged = false;
            _recovery = 0;
            _stuck.Reset();
            _flight = null;
            _flightBlock = null;
        }
        else SuspendFlight();
        _attemptDistance = 0;
        if (keepMotion) return;
        _script.Clear();
        _stuck.RecoveryCompleted();
        _previous = _lastForward = null;
        _pulseUntil = _turnUntil = _recoveryUntil = _unorientedAt = _lastAt = _lastProgress = _replanAt = 0;
        // Braking at an airborne bend can reverse the arrow and expose a false camera cone.
        // Keep a bearing only if the incoming displacement independently agreed with it.
        _course.Reset(keepBearing && _travelHeading is { } travel && _course.Angle is { } camera &&
            Math.Abs(Geometry.Turn(camera, travel)) < 21);
        _beforeTurn = _travelHeading = null;
        _turnsWithoutMotion = 0;
        _speed = settings.MoveMetersPerSecond;
        _moving = false;
        _brakeUntil = 0;
        _lastAdvance = 0;
        _anchor = null;
    }

    internal void SuspendFlight() => _flight?.Suspend();
    internal double Speed => Math.Max(_speed, settings.MoveMetersPerSecond);
    internal Action<long>? OnRelease { private get; set; }
    internal bool Recovering => _script.Busy;
    internal int ForwardLease(long now) => _moving && !_script.Busy && _unorientedAt == 0 && now >= _recoveryUntil
        ? (int)Math.Clamp(_pulseUntil - now, 0, 300) : 0;
    internal int FlightLease(GameSession game, Frame frame, Scene scene, DriveResult result, bool inRadius, long now) =>
        result == DriveResult.Moving && !inRadius && scene.Flying && Cruising(now) &&
        game.Foreground && game.IsCurrent(frame) ? ForwardLease(now) : 0;

    // The first lift after starting W can consume the startup gain. Later waypoints
    // passed under the same forward command must not earn it again.
    internal long TakeLiftLead(long now)
    {
        if (_forwardCommandAt is not long started || !Cruising(now)) return -1;
        _forwardCommandAt = null;
        return now - started;
    }

    internal void FollowLift(VerticalMotion vertical, RunContext run, long now, int lease)
    {
        var key = settings.Bindings[vertical.Ascending ? "jump" : "descend"];
        if (lease <= 0)
        {
            if (vertical.StopPulse(now)) run.Send(new(InputKind.Release, key));
            return;
        }
        long lead = TakeLiftLead(now);
        if (lead >= 0 && vertical.BeginForward(flightSpeed, now, lead) is { } leg)
            run.Log.Add("nav.flightHold", $"startLeadMs={lead} startMeters={leg.StartMeters:F3} adjustedMs={leg.Duration}");
        int ms = vertical.Pulse(now, lease);
        if (ms > 0) run.Send(new(InputKind.Hold, key, ms));
    }

    // Only a recent measured map marker may authorize this probe. It never advances a waypoint.
    internal void TryNudge(GameSession game, Scene scene, RunContext run, Waypoint target, WorldPoint measured,
        VerticalMotion vertical, int index)
    {
        if (vertical.Pending || vertical.Settling(run.NowMs) ||
            _nudged || run.NowMs < _nextNudge || !game.Foreground || target.Travel != Travel.Air ||
            scene.CameraDeg is not { } camera || scene.HeadingDeg is not { } heading) return;
        double bearing = Geometry.Bearing(measured, target.Position);
        double clearance = Math.Max(12, Speed * 1.5);
        if (measured.DistanceTo(target.Position) <= target.Radius + clearance ||
            Math.Abs(Geometry.Turn(camera, bearing)) > 12 || Math.Abs(Geometry.Turn(heading, bearing)) > 12 ||
            !planner.Clear(measured, Geometry.Offset(measured, camera, clearance))) return;
        _nudged = true;
        _nextNudge = run.NowMs + 15000;
        game.Act(run, scene, new(InputKind.Hold, game.Settings.Bindings["forward"], 400), 600);
        run.Status("nav.nudge");
        run.Log.Add("nav.nudge", $"point={index + 1} heading={heading:F1} camera={camera:F1}");
    }

    internal WorldPoint? LastClimb { get; set; }
    internal bool Returning { get; set; }
    internal bool SprintReady { get; private set; }
    internal bool SustainedFlight(long at) => Cruising(at) && at - _forwardSince >= 600;
    internal bool Cruising(long now) => _moving && now < _pulseUntil && now >= _turnUntil &&
        now >= _brakeUntil && now >= _recoveryUntil && _unorientedAt == 0;

    public void Halt(RunContext run, bool worldVisible, bool releaseAll = false)
    {
        if (_moving || _script.Busy || releaseAll)
        {
            OnRelease?.Invoke(run.NowMs);
            run.Release();
        }
        _script.Clear();
        if (_moving) _stuck.Pause(run.NowMs / 1000d);
        if (_moving)
        {
            if (worldVisible && (run.Live.Mounted || run.Live.Flying))
            {
                // Cancel mount inertia without turning the character around. Walking stops on release.
                run.Send(new(InputKind.Tap, settings.Bindings["forward"], 55));
                _brakeUntil = run.NowMs + MouseCourse.BrakeMs;
            }
            if (worldVisible) run.Update(run.Live with { Status = "nav.stopping", Prediction = null });
            _lastForward = null;
        }
        _moving = false;
        _pulseUntil = 0;
    }

    private void NewPath(WorldPoint p, Waypoint target, RunContext run, CancellationToken token, string reason = "target")
    {
        var goal = target.Position;
        _groundExit = null;
        var line = planner.Find(p, goal, token, _obstructions, target);
        // A remembered obstacle must not turn a reachable target into a dead end.
        if (line.Length <= 1 && _obstructions.Count != 0) line = planner.Find(p, goal, token, liveTarget: target);
        if (planner.Layers is { } layers)
            run.Log.Add("nav.layerPath", $"#{run.Live.GoalIndex + 1} Z={layers.CurrentHeight:F1}->{layers.EndHeight:F1} nodes={line.Length} reason={reason} distance={p.DistanceTo(goal):F1}m");
        string mode = "zone";
        bool excluded = target.Travel == Travel.Ground && planner.Excluded(p);
        if (line.Length <= 1 && target.Travel == Travel.Ground && _exitSteps < 6 &&
            (excluded ? planner.ExitZone(p, _blockedExit, token) :
             !target.DirectGround && target.Teleport == null ? planner.Layers?.Exit(p, target, token, out mode, _blockedExit) : null) is { } exit)
        {
            _exitSteps++;
            _groundExit = mode;
            line = [p, exit];
            run.Log.Add("nav.groundExit", $"#{run.Live.GoalIndex + 1} {mode} step={_exitSteps} distance={p.DistanceTo(exit):F1}m");
        }
        else if (line.Length <= 1 && target.Travel == Travel.Ground)
            run.Log.Add("nav.pathMissing", $"#{run.Live.GoalIndex + 1} ({p.X:F1},{p.Y:F1})->({goal.X:F1},{goal.Y:F1}) layers={planner.Layers != null}");
        _bypass = false;
        _path = line.Length > 1 ? new PathCursor(line) : null;
        _replanAt = run.NowMs;
        run.Update(run.Live with { Rejoin = line, Prediction = null });
    }

    internal void SeedHeading(double degrees, long capturedMs) => _course.Seed(degrees, capturedMs);

    private CameraBearing? ReadCamera(Frame frame, Scene scene, WorldPoint p, RunContext run, out int? score)
    {
        score = Locator?.CameraScore(p);
        return CameraQuality.Allows(score) ? Locator?.Camera(frame, scene, p, run.Live.Confidence) : null;
    }

    private void Publish(Frame frame, RunContext run, double? facing)
    {
        var view = new SteeringView(facing, facing.HasValue ? _course.Source : "lost", frame.CaptureId, frame.CapturedMs);
        run.Update(run.Live with { Steering = view });
    }

    internal void StationaryFlight(Frame frame, Scene scene, WorldPoint p, RunContext run)
    {
        if (_moving || _script.Busy || !scene.Flying || frame.CapturedMs < _turnUntil) return;
        _beforeTurn = null;
        var visual = ReadCamera(frame, scene, p, run, out _);
        var facing = _course.Observe(visual, null, null, frame.CapturedMs, stationaryFlight: true);
        Publish(frame, run, facing);
    }

    public DriveResult Advance(Frame frame, Scene scene, Waypoint target, WorldPoint p, bool canContinue,
        RunContext run, CancellationToken token, bool checkDirection = false)
    {
        long now = run.NowMs;
        var goal = target.Position;
        SprintReady = false;
        bool excluded = target.Travel == Travel.Ground && planner.Excluded(p);
        if (excluded != (_groundExit == "zone"))
        {
            Halt(run, false);
            _path = null;
            _passed = false;
            _groundExit = null;
        }
        var groundMap = planner.Layers;
        if (groundMap != null || excluded)
        {
            if (_groundExit != null && _path != null)
            {
                var exit = _path.Path[1];
                if ((_groundExit is not ("back" or "zone") && p.DistanceTo(_path.Path[0]) >= .5 && groundMap?.Rejoined(p, exit) == true) ||
                    p.DistanceTo(exit) < (excluded ? .15 : .5) || !excluded && !planner.Clear(p, exit) ||
                    Geometry.Distance(p, _path.Path[0], exit) > 1.2 ||
                    Geometry.Project(p, _path.Path[0], exit) >= 1)
                {
                    Halt(run, true);
                    _path = null;
                    _groundExit = null;
                }
                groundMap?.Observe(p);
            }
            else if (_exitSteps > 0 && _path == null) groundMap?.Observe(p);
            else groundMap?.TrackGround(p);
        }
        // A spatial pass can become a mandatory stop after a height correction.
        if (target.Kind != WaypointKind.Pass) _passed = false;
        double distance = excluded && _path != null ? p.DistanceTo(_path.Path[1]) : p.DistanceTo(goal);
        var flight = target.Travel == Travel.Air && scene.Flying
            ? _flight ??= new FlightProgress() : null;
        if (flight != null) flight.Measure(frame.CapturedMs);
        else SuspendFlight();
        var old = _previous;
        double elapsed = Math.Clamp((frame.CapturedMs - _lastAt) / 1000d, 0, 4);
        double delta = old?.DistanceTo(p) ?? 0;
        if (scene.Flying && target.Travel == Travel.Ground)
        {
            Halt(run, false);
            run.Status("nav.airborne");
            return DriveResult.Reanchor;
        }

        if (!_moving || _anchor == null || _anchor.Value.DistanceTo(p) > 1.6)
        {
            _lastAdvance = now;
            _anchor = p;
        }
        else if (!_passed && distance > target.Radius && now - _lastAdvance > 4300)
            return Recover(p, goal, target, run, token, "stationary");

        _previous = p;
        _lastAt = frame.CapturedMs;
        // A recovery rung owns the input until it has played out.
        if (_script.Busy)
        {
            _script.Tick(now, run);
            return DriveResult.Moving;
        }
        double maxStep = 2 + elapsed * Math.Max(_speed, settings.MoveMetersPerSecond) * 2;
        bool reached = _groundExit == null && planner.Reaches(target, p, old, maxStep);
        bool crossed = reached && target.Kind == WaypointKind.Pass;
        // Keep the measured segment for closely spaced pass points. Never carry it past a stop or bend.
        if (crossed && canContinue && old.HasValue)
        {
            run.Status("nav.passed");
            return DriveResult.Arrived;
        }
        _passed |= crossed;
        if (frame.CapturedMs < _brakeUntil) return DriveResult.Moving;
        if (reached || _passed)
        {
            bool needRest = _moving || (!_passed && (old == null || delta > .85));
            Halt(run, true);
            run.Status(needRest ? "nav.stopping" : "nav.arrived");
            if (needRest) return DriveResult.Moving;
            return DriveResult.Arrived;
        }
        if (now < _recoveryUntil) return DriveResult.Moving;
        bool planned = _path == null;
        if (planned) NewPath(p, target, run, token);
        if (_path == null) return DriveResult.NoPath;
        if (_bypass && _path.Segment + 2 >= _path.Path.Length) _bypass = false;
        if (flight != null && !Returning && !_bypass && now >= _scanAt && Terrain != null &&
            FlightZ is double altitude && _path.Segment + 2 == _path.Path.Length && distance > target.Radius)
        {
            _scanAt = now + 500;
            if (_flightBlock is { } block && Terrain.CellAt(p).Distance(block.Center) > 30) _flightBlock = null;
            var line = Terrain.Bypass(p, goal, altitude, _flightBlock);
            if (line != null && Enumerable.Range(1, line.Length - 1).All(i => planner.Clear(line[i-1], line[i])))
            {
                _path = new PathCursor(line);
                _bypass = true;
                _replanAt = now;
                run.Update(run.Live with { Rejoin = line, Prediction = null });
                run.Log.Add("nav.flightBypass", $"point={run.Live.GoalIndex+1} z={altitude:F1} nodes={line.Length} stallRadius={_flightBlock?.Radius}");
            }
        }
        double look = Math.Clamp(_speed * 1.7, 4, 22);
        bool walking = !scene.Mounted && !scene.Flying && target.Travel == Travel.Ground;
        bool direct = target.DirectGround && target.Travel == Travel.Ground;
        var aim = _groundExit != null ? _path.Path[1] : _path.Aim(p, look, delta, walking && !direct && planner.Layers is { } layers ? layers.CanAim :
            _bypass && Terrain != null && FlightZ.HasValue ? ClearFlightBend : null);
        bool clear = excluded ? planner.ExitSegment(p, aim) : _groundExit != null || direct ? planner.Clear(p, aim) :
            planner.Layers?.CanAim(p, aim) ?? planner.Clear(p, aim);
        // A lookahead may cut across a pillar. Keep the reachable bend before replanning.
        if (!clear && !direct && !excluded && planner.Layers is { } ground && ground.CanAim(p, _path.Path[_path.Segment + 1]))
        {
            aim = _path.Path[_path.Segment + 1];
            clear = true;
        }
        if (!clear || (_path.Deviation > Math.Max(4, look * .6) && now - _replanAt > 450))
        {
            // Do not search the same grid twice on one position sample.
            if (!planned) NewPath(p, target, run, token, clear ? "deviation" : "blocked");
            if (_path == null) return DriveResult.NoPath;
            aim = _path.Path[1];
            run.Status("nav.rejoin");
        }

        bool cloudFlight = flight != null && frame.Source == CaptureMode.Cloud;
        var action = flight?.Observe(p, _path.Remaining(p), settings.MoveMetersPerSecond, cloudFlight) ?? FlightAction.Continue;
        if (action != FlightAction.Continue)
            run.Log.Add("nav.flightProgress", $"point={run.Live.GoalIndex + 1} remaining={distance:F1}m active={flight?.ActiveMs}ms action={action}");
        if (action == FlightAction.Reanchor) return DriveResult.Reanchor;
        if (action == FlightAction.Timeout)
        {
            Halt(run, true, releaseAll: true);
            return DriveResult.TimedOut;
        }
        if (action == FlightAction.Replan)
        {
            // Reacquire the bearing after braking. Do not climb on a horizontal loop.
            Halt(run, true, releaseAll: true);
            Reset();
            _brakeUntil = now + MouseCourse.BrakeMs;
            run.Update(run.Live with { Status = "nav.flightReplan", Rejoin = null, Prediction = null });
            return DriveResult.Replanning;
        }

        if (_lastForward is { } since && _moving && since.DistanceTo(p) >= 1.4)
        {
            var drift = walking && checkDirection ? _drift.Measure(since, p) : StuckSeverity.None;
            if (drift != StuckSeverity.None)
            {
                Halt(run, true);
                Reset();
                run.Update(run.Live with { Prediction = null, Rejoin = null });
                return drift == StuckSeverity.Mild ? DriveResult.OffCourse : DriveResult.Reanchor;
            }
            double moved = since.DistanceTo(p);
            double sample = moved * 1000d / Math.Max(1, now - _lastProgress);
            if (sample is > .5 and < 60) _speed = .65 * _speed + .35 * sample;
            _travelHeading = Geometry.Bearing(since, p);
            _turnsWithoutMotion = 0;
            _lastForward = p;
            if (checkDirection) _drift.Aim(aim);
            _lastProgress = now;
            if (distance < _attemptDistance - 2)
            {
                _recovery = 0;
                _attemptDistance = distance;
            }
        }
        // The continuous watchdog restarts at every pulse. Accumulate actual motion time across stops too.
        long progressWindow = frame.Source == CaptureMode.Cloud ? CloudProgressWindowMs : 2400;
        if (_moving && now - _lastProgress > progressWindow)
            return Recover(p, aim, target, run, token, "continuous");
        if (_moving && _stuck.Update(p, true, now / 1000d, distance) != StuckSeverity.None)
            return Recover(p, aim, target, run, token, "pulses");

        double near = Math.Max(target.Radius + _speed * 1.2, 6);
        bool precise = distance <= near || aim.DistanceTo(p) < _speed;
        if (!walking && _moving && target.Kind != WaypointKind.Pass && precise && now >= _pulseUntil)
        {
            Halt(run, true);
            return DriveResult.Moving;
        }

        if (frame.CapturedMs < _turnUntil) return DriveResult.Moving;
        var visual = ReadCamera(frame, scene, p, run, out var cameraScore);
        // While holding forward, the character catches up with the camera. Braking reverses the arrow.
        double? settled = _moving && now - _forwardSince > 950 && now - _turnUntil > 500 &&
            now - _lastProgress < 420 && _travelHeading is { } travel && scene.HeadingDeg is { } arrow &&
            Math.Abs(Geometry.Turn(arrow, travel)) < 22 ? arrow : null;
        if (cloudFlight && _moving && frame.CapturedMs < _pulseUntil)
            settled ??= MouseCourse.CloudArrow(scene.HeadingDeg, _travelHeading, frame.CapturedMs - _forwardSince,
                frame.CapturedMs - _turnUntil, now - _lastProgress);
        double? facing = _course.Observe(visual, settled, scene.HeadingDeg, frame.CapturedMs);
        Publish(frame, run, facing);
        if (_beforeTurn is { } prior && _course.Visual && facing is { } measured)
        {
            bool learning = calibration.Estimate.Learned == null;
            if (calibration.Observe(_lastTurn, Geometry.Turn(prior, measured)) && learning &&
                calibration.Estimate.Learned != null)
                run.Log.Add("nav.yawCalibrated", $"ppd={calibration.PixelsPerDegree:F2}");
        }
        _beforeTurn = null;
        if (facing == null)
        {
            if (_unorientedAt == 0) _unorientedAt = now;
            if (now - _unorientedAt < 350) return DriveResult.Moving;
            Halt(run, true);
            run.Status("nav.heading");
            if (now - _unorientedAt <= 2200) return DriveResult.Moving;
            run.Log.Add("nav.cameraFusion", $"reanchor=headingTimeout waitMs={now - _unorientedAt} turns={_turnsWithoutMotion} turnCreditMs={_course.TurnCreditMs}");
            return DriveResult.Reanchor;
        }
        _unorientedAt = 0;
        bool recheck = flight != null && _course.RecheckFlight;
        if (now >= _nextBearingLog)
        {
            _nextBearingLog = now + 2000;
            string source = _course.Source;
            run.Log.Add("nav.cameraFusion", $"source={source} cell={cameraScore?.ToString() ?? "uncalibrated"} ageMs={_course.Age(frame.CapturedMs)} map={visual?.Angle:F1} prior={visual?.Prior:F2} live={visual?.Live:F2} steering={facing.Value:F1} " +
                $"arrow={scene.HeadingDeg:F1} initial={_course.InitialArrow} travel={_travelHeading:F1} turns={_turnsWithoutMotion} recheck={recheck} turnCreditMs={_course.TurnCreditMs}");
        }
        // Defer new input only. A disputed observation doesn't invalidate the current pulse or climb.
        if (recheck) return DriveResult.Moving;
        double direction = Geometry.Bearing(p, aim);
        double yaw = Geometry.Turn(facing.Value, direction);
        bool aimed = precise && aim.DistanceTo(goal) < .01 &&
            Geometry.InCorridor(distance, yaw, target.Radius);
        if (!aimed && Math.Abs(yaw) > (precise ? 6 : 12))
        {
            if (_moving && ((!walking && precise && target.Kind != WaypointKind.Pass) || Math.Abs(yaw) > 42))
            {
                if (flight != null && Math.Abs(yaw) > 42 && (run.Live.Mounted || run.Live.Flying))
                    _course.BrakeForTurn(frame.CapturedMs);
                Halt(run, true);
                return DriveResult.Moving;
            }
            _lastTurn = Geometry.TurnPixels(yaw, calibration.PixelsPerDegree);
            int turnLimit = MouseCourse.TurnLimit(calibration.PixelsPerDegree);
            if (++_turnsWithoutMotion > turnLimit)
            {
                run.Log.Add("nav.cameraFusion", $"reanchor=turnLimit turns={_turnsWithoutMotion - 1}/{turnLimit} ppd={calibration.PixelsPerDegree:F2} initial={_course.InitialArrow}");
                Halt(run, true);
                run.Status("nav.heading");
                return DriveResult.Reanchor;
            }
            _beforeTurn = _course.Visual ? facing : null;
            run.Send(new(InputKind.Turn, Value: _lastTurn));
            _course.Turn(_lastTurn, calibration.PixelsPerDegree, flight: flight != null,
                inPlaceAt: !_moving ? frame.CapturedMs : null);
            Publish(frame, run, _course.Angle);
            _turnUntil = now + (cloudFlight ? 320 : 190);
            run.Status("nav.turn");
            return DriveResult.Moving;
        }

        if (settings.TravelSprint && !planned && !precise && !Returning && !_bypass && !Recovering && _groundExit == null &&
            Cruising(now) && now - _forwardSince >= 1000 && now - _turnUntil >= 500 &&
            now - _lastProgress < 420 && _travelHeading is double heading &&
            Math.Abs(yaw) <= 6 && Math.Abs(Geometry.Turn(heading, direction)) <= 10)
        {
            double room = Math.Max(scene.Flying ? 28 : 15, Speed * 2.5);
            SprintReady = distance - target.Radius >= room && p.DistanceTo(_path.Path[_path.Segment + 1]) >= room;
        }

        // Inside the approach band, let the bounded pulse run until a measured arrival or expiry.
        if (now < _pulseUntil - (precise ? walking ? 100 : 0 : 450)) return DriveResult.Moving;
        double duration = Geometry.PulseSeconds(walking, distance, aim.DistanceTo(p), aim.DistanceTo(goal) < .01, target.Radius, _speed);
        if (_groundExit != null) duration = Math.Min(.3, duration);
        if (!_moving)
        {
            if (_stuck.Update(p, true, now / 1000d, distance) != StuckSeverity.None)
                return Recover(p, aim, target, run, token, "pulses");
            _forwardSince = _lastProgress = now;
            _lastForward = p;
            if (checkDirection) _drift.Aim(aim);
            if (_attemptDistance == 0) _attemptDistance = distance;
            // A brief lease gap during a renewal is not evidence of a stationary restart.
            _forwardCommandAt = run.NowMs;
        }
        _moving = true;
        _pulseUntil = now + (int)(duration * 1000);
        run.Send(new(InputKind.Hold, settings.Bindings["forward"], (int)(duration * 1000)));
        var prediction = Geometry.Offset(p, direction, Math.Min(duration * _speed, p.DistanceTo(aim)));
        run.Update(run.Live with { Status = "nav.forward", Prediction = [p, prediction] });
        return DriveResult.Moving;
    }

    private bool ClearFlightBend(WorldPoint from, WorldPoint to) =>
        planner.Clear(from, to) && Terrain!.ClearChord(from, to, FlightZ!.Value, block: _flightBlock);

    // The rungs come from the shared ladder. In the air the point is given up once they are used up;
    // on the ground a target that stays blocked falls back to an anchor.
    private DriveResult Recover(WorldPoint p, WorldPoint aim, Waypoint target, RunContext run, CancellationToken token, string reason)
    {
        var goal = target.Position;
        bool flying = target.Travel == Travel.Air;
        Halt(run, false);
        _drift.Reset(false);
        _stuck.RecoveryCompleted();
        if (Returning) return DriveResult.Blocked;
        if (_groundExit != null && _path != null)
        {
            _blockedExit = _path.Path[1];
            run.Log.Add("nav.stallDetected", $"exit={_groundExit} step={_exitSteps} reason={reason}");
            NewPath(p, target, run, token, "exitBlocked");
            return _path == null ? DriveResult.NoPath : DriveResult.Moving;
        }
        _recovery++;
        if (flying && MixedFlight && Terrain != null && FlightZ.HasValue && LastClimb == null)
        {
            _flightBlock = FlightBlock.Ahead(Terrain.CellAt(p), Terrain.CellAt(aim), _recovery)
                ?? FlightBlock.Ahead(Terrain.CellAt(p), Terrain.CellAt(goal), _recovery);
            _scanAt = 0;
        }
        run.Log.Add("nav.stallDetected", $"{reason} attempt={_recovery} distance={p.DistanceTo(goal):F1}m flying={flying} z={FlightZ:F1} climb={AllowClimb} stallRadius={_flightBlock?.Radius}");
        _lastAdvance = run.NowMs;
        _recoveryUntil = run.NowMs + 680;
        if (flying)
        {
            if (RecoveryLadder.SkipsWaypoint(true, StuckSeverity.Mild, _recovery)) return DriveResult.Blocked;
            run.Release();
            var routine = _recovery >= 3 && AllowClimb
                ? RecoveryLadder.Flight(1, _escapeLeft)
                : RecoveryLadder.Side(_escapeLeft, MixedFlight ? _recovery : 1);
            // Keep the shared back-off, strafe and dash sequence. Scale only the final climb.
            if (routine.Moves[^1] is { Kind: RecoveryMoveKind.Climb } climb)
            {
                LastClimb = p;
                double lead = routine.LeadSeconds + routine.Moves.Take(routine.Moves.Length - 1).Sum(move => move.Seconds);
                long at = run.NowMs + (long)Math.Round(lead * 1000);
                double hold = flightSpeed.Duration(climb.Seconds, AltitudeMode.Stop, at);
                routine.Moves[^1] = climb with { Seconds = hold };
            }
            _escapeLeft = !_escapeLeft;
            run.Status(LastClimb != null ? "nav.stuckFlight" : "nav.stuckFlightSide");
            _script.Play(routine, _keys);
            _path = null;
            return DriveResult.Moving;
        }
        // On the ground the first two rungs come from the same table as the farm engine: a running
        // double jump, then back off and jump to the side. Only then is the target re-planned around
        // the remembered obstacle, and after that left to an anchor.
        run.Status("nav.stuck");
        if (_recovery <= 2)
        {
            _script.Play(RecoveryLadder.Ground(_recovery == 1 ? StuckSeverity.Mild : StuckSeverity.Moderate), _keys,
                holdForward: true);
            _path = null;
            return DriveResult.Moving;
        }
        if (_recovery == 3)
        {
            var obstruction = Geometry.Offset(p, Geometry.Bearing(p, aim), 2.6);
            if (!_obstructions.Any(o => o.DistanceTo(obstruction) < 1.4))
            {
                if (_obstructions.Count == 8) _obstructions.RemoveAt(0);
                _obstructions.Add(obstruction);
            }
            NewPath(p, target, run, token, "escape");
            if (_path != null) return DriveResult.Moving;
        }
        return _recovery <= 4 ? DriveResult.Reanchor : DriveResult.Blocked;
    }
}
