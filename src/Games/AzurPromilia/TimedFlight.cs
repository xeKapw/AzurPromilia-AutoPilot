using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

/// <summary>One destination at a time. A transport request never advances the waypoint itself.</summary>
public sealed partial class TimedFlight : IRouteTravel
{
    private readonly GameSession _game;
    private readonly Positioning _position;
    private readonly Movement _movement;
    private readonly GroundPlanner _planner;
    private readonly Route _route;
    private int _index;
    private readonly Waypoint[] _anchors;
    private readonly HashSet<WorldPoint> _used = [];
    private Waypoint? _target;
    private int _continuity;
    private long _noPromptAt;
    private long _lastInteract;
    private readonly Base.TakeoffCheck _launch = new();
    private bool _departureHandled;
    private bool _reviewing;
    private readonly PatrolRotation _rotation;
    private long _missingFlightAt;
    private readonly VerticalMotion _vertical = new();
    private bool _finishAfterVertical;
    private bool _arrived;
    private bool _lastPoint;
    private long? _dwellUntil;
    private int _interactions;
    private int _reanchors;
    private double _best;
    private bool _wasControlling;
    private bool _atDestination;
    private bool _canContinue;
    private bool _localStop;
    public bool HasLayers => _planner.Layers != null;

    private readonly bool _knownDeparture;
    private WorldPoint? _localDeparture;
    internal bool PreferLocalDeparture { get; init; }
    internal Func<int, WorldPoint, bool>? ReadyForAlignment { get; init; }

    public TimedFlight(GameSession game, AtlasInfo atlas, Route route) : this(game, atlas, route, null) { }

    internal TimedFlight(GameSession game, AtlasInfo atlas, Route route, double? originZ)
    {
        _knownDeparture = originZ.HasValue;
        _game = game;
        _rotation = new(game.Settings.SwitchParty, game.Settings.SwitchSeconds, game.Settings.PartyKeys);
        _position = new Positioning(game);
        _route = route;
        _planner = new GroundPlanner(atlas, route, game.NavMesh);
        _movement = new Movement(game.Settings, _planner, game.Calibration, game.Speed) { Locator = game.Locator, Delay = game.CloudDelay };
        _movement.OnRelease = at => _vertical.StopPulse(at);
        _height = new(game.Speed);
        if (route.Flight)
        {
            game.Spatial.Requested |= SpatialFields.Panel | SpatialFields.Motion | SpatialFields.Terrain;
            _height.Publish(game.Spatial, () => _return?.Point == null &&
                _movement.LastClimb == null && (_index != 0 || _departureHandled));
        }
        if (route.Flight && route.Purpose == RoutePurpose.Patrol && game.FlightTerrainFor(atlas) is { } terrain)
        {
            _movement.Terrain = _terrain = terrain;
            _return = new(game, _terrain, _movement, _planner, _position);
            _height.Restore(_terrain.DepartureOrigin(route.Points[0]), 0);
        }
        if (originZ.HasValue) _height.Restore(originZ, 0);
        _anchors = route.Points.Where(p => p.Teleport.HasValue).DistinctBy(p => p.Teleport).ToArray();
    }

    void IRouteTravel.Target(int index, WorldPoint? lastMeasured, bool continuous, bool lastPoint) =>
        Target(index, lastMeasured, continuous, lastPoint);

    // A caller that has already stopped and refined XY can execute the last
    // absolute height hold in place, without steering back to the authored XY.
    public void TargetFinalHeight(WorldPoint measured, double? pauseZ = null)
    {
        var point = _route.Points[^1];
        if (point is not { Travel: Travel.Air, Kind: WaypointKind.Stop, HoldTarget.Z: not null } ||
            _vertical.Pending) throw new DataError("route.verticalTarget");
        if (pauseZ is double level)
        {
            // An intermediate hold is downward only. Keep the authored endpoint
            // intact so the next fresh fix can resume the remaining displacement.
            if (EstimatedZ is not double current || !(level > point.HoldTarget.Z && level < current))
                throw new DataError("route.verticalTarget");
            point = point with { HoldTarget = point.HoldTarget with { Z = level },
                AltitudeSeconds = FlightSpeed.ReferenceSeconds(level - current) };
        }
        Target(_route.Points.Length - 1, measured, true, true, point with { X = measured.X, Y = measured.Y });
        _arrived = true;
    }

    public bool InterruptFinalHeight(long at)
    {
        if (!_lastPoint || !_localStop || _return?.Point != null || _return?.Pin != null ||
            !_arrived && !_finishAfterVertical) return false;
        _vertical.StopPulse(at);
        _vertical.Clear();
        _arrived = _finishAfterVertical = false;
        return true;
    }

    void IRouteTravel.Resume(long releasedAt, WorldPoint? checkpoint, bool targetSet)
    {
        if (targetSet && _game.Settings.RejoinFlight && _return != null &&
            (_target?.Travel == Travel.Air || _finishAfterVertical || _arrived))
        {
            _vertical.StopPulse(releasedAt);
            _return.Begin(_lastFlightFix ?? checkpoint ?? _route.Points[Math.Max(0, _index - 1)].Position, EstimatedZ);
        }
        Reobserve(releasedAt);
    }

    public void Target(int index, WorldPoint? lastMeasured, bool continuous, bool lastPoint, Waypoint? localStop = null)
    {
        // Only a cold checkpoint has no executed actions to replay. A skipped point adds no lift.
        if (_target == null && index > 0)
            _height.Restore(_height.Origin, Altitude.Planned(0, _route, index, false));
        _return?.NewLeg();
        _index = index;
        _localStop = localStop != null;
        var point = localStop ?? _route.Points[index];
        _target = point;
        _planner.Layers?.Target(!continuous || point.Teleport != null,
            point.Teleport != null ? point.Height : continuous && index > 0 ? _route.Points[index - 1].Height : null);
        _lastPoint = lastPoint;
        _dwellUntil = null;
        _arrived = _finishAfterVertical = false;
        _used.Clear();
        _reanchors = 0;
        _best = double.PositiveInfinity;
        bool carry = continuous && _canContinue && _wasControlling;
        _canContinue = localStop == null && _route.CanContinueMoving(index);
        _movement.Reset(newTarget: true, keepMotion: carry,
            keepBearing: continuous && _wasControlling && point.Travel == Travel.Air && point.Teleport == null);
        _interactions = 0;
        _launch.Reset();
        _reviewing = false;
        _missingFlightAt = 0;
        _departureHandled = false;
        _lastInteract = _noPromptAt = 0;
        _atDestination = false;
        _wasControlling = carry;
        // The previous fix only seeds the minimap search. Require fresh stable
        // frames before launch, with the usual map fallback on loss of position.
        _localDeparture = PreferLocalDeparture && index == 0 && !continuous &&
            point is { Kind: WaypointKind.Takeoff, Teleport: null } ? lastMeasured : null;
        if (!continuous || point.Teleport != null)
        {
            _game.Scanner?.Reset();
            if (_localDeparture is { } near) _position.ReacquireNear(near);
            else _position.Reset(point.Teleport, lastMeasured, point, requireTeleport: _knownDeparture && point.Teleport.HasValue);
        }
        if (point.Teleport is { } a) _used.Add(a);
        _continuity = _game.Discontinuity;
    }

    public void Reobserve(long? releasedAt = null)
    {
        _return?.Interrupt(null);
        _planner.Layers?.Target(true, null);
        _game.Scanner?.Reset();
        _movement.Reset();
        if (_return?.Point is { } point) _position.ReacquireNear(point);
        else if (_localDeparture is { } near) _position.ReacquireNear(near);
        else _position.Reset(_wasControlling ? null : _target?.Teleport, departure: _target);
        _reviewing = false;
        _launch.Reobserve();
        _missingFlightAt = 0;
        _vertical.StopPulse(releasedAt ?? Environment.TickCount64);
        _lastInteract = _noPromptAt = 0;
        _wasControlling = _atDestination = false;
        _continuity = _game.Discontinuity;
    }

    public async ValueTask<Arrival> AdvanceAsync(Frame? frame, RunContext run, CancellationToken token)
    {
        if (_game.ReusedTravelFrame(frame, run)) return Arrival.Approaching;
        var target = _target!;
        var scene = await _game.ObserveAsync(frame, run, token, position: _return?.Pin == null ? _position : null,
            readingPin: _return?.Pin?.OnMap == true,
            waitingPin: _return?.Pin?.WaitingForHud(run.NowMs) == true,
            lookForInteraction: _atDestination && target.Kind == WaypointKind.Interact)
            .ConfigureAwait(false);
        _return?.ObserveLift(frame, scene, _vertical.PulseAt, run);
        long observed = run.NowMs;
        if (_game.Discontinuity != _continuity)
        {
            _vertical.StopPulse(observed);
            _return?.Interrupt(run);
            // Never replay movement samples or a half-completed interaction after combat or capture loss.
            if (_wasControlling) Reobserve();
            _continuity = _game.Discontinuity;
        }
        if (frame == null || scene != null && (scene.Page != "ap.world" ||
            !scene.Flying && !_rotation.FlightGrace(frame.CapturedMs)))
            _vertical.StopPulse(observed);
        if (_game.BlockedReason is { } blocked)
        {
            run.Fail(blocked);
            return Arrival.Unavailable;
        }
        if (scene == null || frame == null)
        {
            _launch.LostView();
            return Arrival.Approaching;
        }
        if (_route.Flight)
        {
            _vertical.Advance(frame.CapturedMs);
            bool climbing = _vertical.SustainedClimb || _return?.Climbing == true;
            bool sample = _return?.Pin == null && !_reviewing &&
                (climbing || _movement.SustainedFlight(frame.CapturedMs));
            var (food, reading) = _game.Hud.Observe(frame, scene, token, true, sample, _rotation.FlightGrace(frame.CapturedMs));
            if (food is { } ratio) _game.Speed.Food(ratio);
            if (reading is { } panel && _game.Speed.Observe(panel.At, panel.Speed, DateTimeOffset.UtcNow))
                run.Log.Add("nav.flightSpeed", $"panel={panel.Speed}");
        }
        if (_return?.Pin is { } pin)
        {
            var reading = await _return.ReadAltitude(frame, scene, run, token).ConfigureAwait(false);
            if (pin.Deferred && !VerifyDepartureHeight) _initialTried = false;
            return reading;
        }

        if (_lastInteract != 0 && _atDestination && scene.Page == "ap.world" &&
            !scene.Hits.ContainsKey("interact") && run.NowMs - _lastInteract < 4500)
        {
            run.Status("nav.interacted");
            return Arrival.Confirmed;
        }
        if (scene.Page != "ap.world" && _wasControlling)
        {
            _movement.Halt(run, false);
            Reobserve();
        }
        var state = _position.Observe(frame, scene, run, token, _rotation.MapGrace(run.NowMs), panelHandled: _route.Flight);
        bool current = _game.IsCurrent(frame);
        if (!current || state != LocationState.Measured) _launch.LostView();
        if (!current) return Arrival.Approaching;
        if (state == LocationState.Unavailable)
            return _return?.Point != null ? _return.Review(run, "location") : Recovery(run, "nav.locationFailed");
        if (state == LocationState.Observing)
        {
            _movement.FreezePrediction(frame.CapturedMs);
            // Relocation owns the map round trip. Its transition frames must not reset the
            // search seed and retry count through Reobserve on the next discontinuity.
            if (_position.InMap) _wasControlling = false;
            if (_position.InMap || (_position.Failures >= 2 && !_rotation.FlightGrace(run.NowMs)))
            {
                _return?.LostPosition(run);
                if (_reviewing) _game.Scanner?.Reset();
                _reviewing = false;
                bool releaseLift = _vertical.StopPulse(run.NowMs);
                _movement.Halt(run, scene.Page == "ap.world", releaseAll: releaseLift);
                if (!_position.InMap && !_arrived && !_finishAfterVertical && !_localStop && _return?.Point == null &&
                    _position.RecoveryPoint is { } measured)
                    _movement.TryNudge(_game, scene, run, target, measured, _vertical, _index);
            }
            return Arrival.Approaching;
        }
        _wasControlling = true;
        var here = _position.Position;
        if (_game.WaitForArrivalSwitch(_rotation, frame, scene, run))
        {
            _game.Scanner?.Scan(frame, scene, here, run, duringSwitch: _rotation.DuringSwitch(frame.CapturedMs));
            return Arrival.Approaching;
        }
        if (run.Live.Height is { Model: "timed", Z: double z } observation && observation.AtMs == frame.CapturedMs &&
            _vertical.Pending && _vertical.HasDisplacement)
            run.Update(run.Live with { Height = observation with { TargetZ = z + RemainingLift } });
        if (_terrain != null && await RecoverHeight(frame, scene, here, run, token).ConfigureAwait(false) is { } recovery)
            return recovery;
        if (!_arrived && !_finishAfterVertical &&
            _game.Scanner?.Scan(frame, scene, here, run, duringSwitch: _rotation.DuringSwitch(frame.CapturedMs)) == true)
        {
            // Brake once. Releasing again on each frame could cancel the forward tap.
            if (!_reviewing)
            {
                _movement.Halt(run, true, releaseAll: true);
                _reviewing = true;
            }
            run.Status("discovery.review");
            return Arrival.Approaching;
        }
        if (_reviewing)
        {
            _reviewing = false;
            _movement.Reset();
        }
        double remaining = here.DistanceTo(target.Position);
        if ((_vertical.Pending || target.Travel == Travel.Air || _arrived && target.Kind == WaypointKind.Takeoff)
            && !scene.Flying && !_rotation.FlightGrace(frame.CapturedMs))
        {
            _movement.Halt(run, true);
            if (_missingFlightAt == 0) _missingFlightAt = run.NowMs;
            run.Status("nav.checkFlight");
            return run.NowMs - _missingFlightAt < 1800 ? Arrival.Approaching : Skip(run, "nav.flightLost");
        }
        _missingFlightAt = 0;
        bool movingHold = _vertical.Pending && _actionMode == AltitudeMode.Smooth;
        if (_vertical.Pending && !movingHold)
        {
            int ms = _vertical.Pulse(run.NowMs);
            if (ms > 0)
            {
                _movement.StationaryFlight(frame, scene, here, run);
                run.Send(new(InputKind.Hold, _game.Settings.Bindings[_vertical.Ascending ? "jump" : "descend"], ms));
                run.Status(_vertical.Ascending ? "nav.ascend" : "nav.descend");
                if (_arrived || _finishAfterVertical) return Arrival.Approaching;
            }
        }
        if (_vertical.Settling(run.NowMs)) return Arrival.Approaching;
        if (!_vertical.Pending && !_rotation.Settling(run.NowMs) &&
            _return?.VerifyLift(here, scene, EstimatedZ, run) == true) return Arrival.Approaching;
        if (_finishAfterVertical) return Arrival.Confirmed;
        if (_arrived) return FinishFlight(target, run);

        if (target.Kind == WaypointKind.Takeoff)
        {
            if (remaining > target.Radius)
            {
                return Skip(run, "nav.originFar");
            }
            if (scene.Flying)
            {
                if (!_departureHandled) _launch.Log(run, frame, scene, _route, _index, _launch.Started == 0 ? "hover" : "confirmed");
                run.Status("nav.flying");
                bool compensate = !_departureHandled && _launch.Started == 0 && _position.Teleported && _index == 0;
                if (!_departureHandled && _index == 0)
                {
                    _height.Restore(_height.Origin, Altitude.TakeoffHeight - (compensate ? Altitude.HoverCompensation : 0));
                    run.Log.Add("nav.flightHeight", $"line={_route.Id} point=1 event=departure mode=timed hover={compensate} origin={_height.Origin:F2} z={EstimatedZ:F2}");
                }
                if (!_departureHandled && _launch.Started != 0) _game.Speed.Launch(_launch.Started);
                _departureHandled = true;
                if (compensate && (target.HoldTarget != null || target.HoldMeters != null ||
                    target.AltitudeMode == AltitudeMode.Smooth || target.AltitudeSeconds < 0))
                {
                    // Establish the ground-launch height at rest before starting a moving segment.
                    _movement.Halt(run, true);
                    _arrived = true;
                    StartVertical(0, AltitudeMode.Stop, run, Altitude.HoverCompensation);
                    return Arrival.Approaching;
                }
                return FinishFlight(target, run, compensate ? Altitude.HoverCompensation : 0);
            }
            var step = _launch.Check(_game, run, frame, scene, mixed: false, retry: !_knownDeparture);
            if (step == Base.LaunchStep.Wait) return Arrival.Approaching;
            if (step != Base.LaunchStep.Press)
            {
                bool mounted = step == Base.LaunchStep.Mounted;
                _launch.Log(run, frame, scene, _route, _index, mounted ? "mounted" : "missingFlight");
                return Skip(run, mounted ? "nav.stillMounted" : "nav.launchFailed");
            }
            await Launch(frame, scene, run, token).ConfigureAwait(false);
            return Arrival.Approaching;
        }
        if (remaining + 2 < _best)
        {
            if (double.IsFinite(_best)) _reanchors = 0;
            _best = remaining;
        }
        _movement.FlightZ = !_vertical.Pending && _movement.LastClimb == null ? EstimatedZ : null;
        _movement.AllowClimb = _movement.FlightZ.HasValue && _game.Settings.CalibrateFlight &&
            _game.Pin != null && _return is { Retained: false } && _game.Foreground &&
            _game.Locator != null && !scene.InCombat;
        bool through = _canContinue && !movingHold;
        // A plugin may take over precise XY alignment after the ordinary brake and rest checks.
        // Only this measurement can qualify. Keep the planned point, steering and lift unchanged.
        var driveTarget = target;
        if (ReadyForAlignment != null && !_localStop && !_vertical.Pending &&
            target is { Kind: WaypointKind.Stop, Travel: Travel.Air, AltitudeSeconds: 0 })
        {
            bool early = remaining > target.Radius && ReadyForAlignment(_index, here);
            if (early) driveTarget = target with { Radius = remaining };
            if (remaining <= driveTarget.Radius && _movement.Cruising(frame.CapturedMs))
                run.Stage("nav.stopping", $"line={_route.Id} point={_index + 1} alignment={early} " +
                    $"remaining={remaining:F2} radius={target.Radius:F2} frameAgeMs={run.NowMs - frame.CapturedMs}");
        }
        var result = _movement.Advance(frame, scene, driveTarget, here, through, run, token,
            nextPass: through && !_localStop && !_lastPoint && !_vertical.Pending && _movement.Delay != null
                ? CloudApproach.Next(_route, _index) : null);
        if (movingHold)
        {
            long now = run.NowMs;
            int lease = _movement.FlightLease(_game, frame, scene, result, remaining <= target.Radius, now);
            _movement.FollowLift(_vertical, run, now, lease);
            if (result == DriveResult.Arrived && _vertical.Pending)
            {
                _movement.Halt(run, true);
                double left = RemainingLift;
                _vertical.Cancel();
                run.Log.Add("nav.flightHeight", $"line={_route.Id} point={_index + 1} event=handoff mode=timed z={EstimatedZ:F2} executed={_height.ExecutedMeters:F3} remaining={left:F3}");
                if (CanSkipTail(here, left))
                    run.Log.Add("nav.flightTailSkipped", $"point={_index + 1} remaining={left:F4}m Z={EstimatedZ:F2}");
                else if (left != 0)
                {
                    if (!_game.Speed.FitsHold(left, AltitudeMode.Stop, run.NowMs))
                        return Skip(run, "nav.heightUnavailable");
                    StartVertical(0, AltitudeMode.Stop, run, 0, residual: left);
                    _arrived = true;
                    return Arrival.Approaching;
                }
            }
        }
        if (_movement.LastClimb != null && result != DriveResult.Moving) return Remeasure(here, run);
        if (result == DriveResult.Moving && _game.Foreground && _game.IsCurrent(frame))
        {
            int active = _game.Settings.TravelSprint && _game.Settings.SwitchParty && scene.Flying
                ? PartyHealth.Active(frame) : 0;
            if (_game.Settings.TravelSprint && _rotation.Checking)
                _rotation.ObserveFlight(run, frame.CapturedMs, active);
            _rotation.Tick(run, scene, target, remaining, _movement.Speed, _movement.Cruising(run.NowMs),
                _vertical.BlocksParty(frame.CapturedMs), active);
            if (!movingHold && !_reviewing && _return?.Point == null && _movement.LastClimb == null &&
                !_vertical.BlocksParty(frame.CapturedMs) && !_vertical.Settling(run.NowMs))
                _game.TryTravelSprint(run, scene, target, here, _movement, _rotation);
        }
        switch (result)
        {
            case DriveResult.Arrived:
                _atDestination = true;
                if (target.Travel == Travel.Air) return FinishFlight(target, run);
                if (target.Kind != WaypointKind.Interact) return Arrival.Confirmed;
                return Interact(scene, run);
            case DriveResult.NoPath:
                return Recovery(run, "nav.gap", target.Travel == Travel.Air);
            case DriveResult.Blocked:
            case DriveResult.TimedOut:
            case DriveResult.OffCourse:
            case DriveResult.Reanchor:
                return Recovery(run, "nav.reanchor", target.Travel == Travel.Air);
            default:
                _atDestination = false;
                return Arrival.Approaching;
        }
    }

    // Keep the integrated Z: an omitted tail is never credited as executed movement.
    private bool CanSkipTail(WorldPoint here, double left) =>
        _route.Purpose == RoutePurpose.Patrol && !_localStop && !_lastPoint &&
        _index > 0 && _index + 1 < _route.Points.Length &&
        VerticalMotion.SmallTimedTail(_route.Points[_index - 1], _height.ExecutedMeters, left) &&
        _route.Points[_index + 1] is { Travel: Travel.Air } next &&
        EstimatedZ is double z && _terrain?.ClearChord(here, next.Position, z, includeNeighbors: false) == true;

    private void StartVertical(double seconds, AltitudeMode mode, RunContext run, double extra, double? residual = null, bool final = false)
    {
        long at = run.NowMs;
        var action = _vertical.StartRoute(_game.Speed, at, seconds, mode, extra, residual, final, _height);
        _actionMode = action.Mode;
        run.Log.Add("nav.flightHold", $"point={_index + 1} mode={_actionMode} speed={_game.Speed.Effective(at):F0} ref={seconds:F3}s hold={action.Hold:F3}s extra={extra:F1}m " +
            $"estimate={action.Meters:F3} line={_route.Id} startZ={EstimatedZ:F2} targetZ={EstimatedZ + action.Meters:F2} residual={residual:F3} " +
            $"panel={_game.Speed.Estimate?.Panel.ToString() ?? "fallback"} tp={_position.Teleported} launched={_launch.Started != 0}");
    }

    private double? TargetLift(Waypoint point, int index, double? current)
    {
        int at = Altitude.ReferenceIndex(point, index);
        double? floor = point.HoldTarget?.AboveGround == null ? null :
            at == 0 ? _height.Origin : _game.Spatial.Surface(_route.Points[at].Position);
        return Altitude.Adjustment(point, current, floor);
    }

    private Arrival FinishFlight(Waypoint point, RunContext run, double extra = 0)
    {
        // A previous smooth action may outlast a short segment. Never overlap opposite inputs.
        if (!_vertical.Pending && point.DwellSeconds is > 0)
        {
            _dwellUntil ??= run.NowMs + (long)Math.Round(point.DwellSeconds.Value * 1000);
            if (run.NowMs < _dwellUntil)
            {
                _movement.Halt(run, true);
                run.Status("nav.spatialDwell");
                return Arrival.Approaching;
            }
        }
        if (_vertical.Pending)
        {
            if (point.HoldTarget == null && point.AltitudeSeconds == 0 && !_lastPoint && point.Kind == WaypointKind.Pass)
                return Arrival.Confirmed;
            _movement.Halt(run, true);
            _arrived = true;
            return Arrival.Approaching;
        }
        double? delta = null;
        if (point.HoldTarget != null || point.HoldMeters != null)
        {
            delta = TargetLift(point, _index, EstimatedZ);
            if (delta is double meters)
            {
                if (!_game.Speed.FitsHold(meters, _lastPoint ? AltitudeMode.Stop : point.AltitudeMode, run.NowMs))
                    return Skip(run, "nav.heightUnavailable");
            }
            else run.Log.Add("nav.targetFallback", $"point={_index + 1}");
        }
        if (delta == 0 || delta == null && point.AltitudeSeconds == 0 && extra == 0) return Arrival.Confirmed;
        StartVertical(point.AltitudeSeconds, point.AltitudeMode, run, extra, residual: delta, final: _lastPoint);
        if (point.AltitudeMode == AltitudeMode.Smooth && !_lastPoint) return Arrival.Confirmed;
        _movement.Halt(run, true);
        _finishAfterVertical = true;
        return Arrival.Approaching;
    }

    private Arrival Interact(Scene scene, RunContext run)
    {
        if (_lastInteract > 0 && run.NowMs - _lastInteract < 1600) return Arrival.Approaching;
        if (scene.Hits.ContainsKey("interact") && _interactions < 3)
        {
            _game.Key(run, scene, "interact", 350);
            _lastInteract = run.NowMs;
            _interactions++;
            run.Status("nav.interacting");
            return Arrival.Approaching;
        }
        _noPromptAt = _noPromptAt == 0 ? run.NowMs : _noPromptAt;
        if (run.NowMs - _noPromptAt < 3000) return Arrival.Approaching;
        return Skip(run, "nav.noInteraction");
    }

    private Arrival Skip(RunContext run, string reason)
    {
        run.Fail(reason);
        return _route.Flight ? Arrival.Unavailable : Arrival.Skip;
    }

    private Arrival Recovery(RunContext run, string reason, bool flying = false)
    {
        _movement.Halt(run, flying || reason == "nav.gap", releaseAll: true);
        string failure = reason == "nav.reanchor" ? "nav.stalled" : reason;
        if (_target is { Travel: Travel.Air })
        {
            // Movement has already tried local avoidance. Re-register here without teleporting to the start.
            if (_reanchors == 0)
            {
                _reanchors++;
                Reobserve();
                run.Status("nav.relocate");
                return Arrival.Approaching;
            }
            if (flying && !_vertical.Pending && _planner.CanRejoinFlight(_route, _index, _position.Position))
            {
                _movement.Reset();
                run.Fail(failure);
                return Arrival.Skip;
            }
            return Skip(run, failure);
        }
        if (_target is { Kind: WaypointKind.Takeoff } || _reanchors >= 2) return Skip(run, failure);
        run.Log.Add(reason);
        _reanchors++;
        var nearest = _localStop ? null : _anchors.Where(p => !_used.Contains(p.Teleport!.Value))
            .MinBy(p => p.Teleport!.Value.DistanceTo(_target!.Position));
        if (nearest?.Teleport is { } anchor) _used.Add(anchor);
        _position.Reset(nearest?.Teleport, departure: nearest);
        _planner.Layers?.Target(true, nearest?.Height);
        _movement.Reset();
        _wasControlling = false;
        return Arrival.Approaching;
    }
}
