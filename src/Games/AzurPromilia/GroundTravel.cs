using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public enum Arrival { Approaching, Confirmed, Skip, Unavailable, Review, RetryTeleport, Reapproach }

/// <summary>One destination at a time. A transport request never advances the waypoint itself.</summary>
public sealed partial class GroundTravel : IRouteTravel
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
    private Waypoint? _descentStop;
    private int _continuity;
    private long _noPromptAt;
    private long _lastInteract;
    private readonly Base.TakeoffCheck _launch = new();
    private bool RetryTeleportOnLaunchFailure { get; init; }
    private bool _departureHandled;
    private bool _reviewing;
    private readonly PatrolRotation _rotation;
    public PatrolRotation Rotation => _rotation;
    private long _missingFlightAt;
    private readonly VerticalMotion _vertical = new();
    private readonly FlightHeight? _height;
    private double? _launchGround, _departureFloor;
    // The nominal plan survives loss of the observed anchor, but never a new launch.
    private double? _plannedZ, _goalZ;
    private long? _dwellStart;
    private int _adjustments;
    private double? _movingLimit;
    private FlightDisplacement _movingAction;
    private double _ridge, _movingDelta;
    private long _movingPulseAt, _movingStart, _movingEnd, _movingUntil, _switchAfter;
    private bool _checkedLeg;
    private WorldPoint _legStart;
    private bool Spatial => _route.SpatialVersion != null;
    private bool _finishAfterVertical;
    private bool _arrived;
    private bool _lastPoint;
    private int _interactions;
    private int _reanchors;
    private double _best;
    private bool _wasControlling;
    private bool _atDestination;
    private bool _canContinue;
    private bool _localStop, _optional;

    private readonly (double TeleportLiftMeters, double GroundAdjustSeconds)? _commandLaunch;
    private readonly Func<double, double, double, double?>? _stationaryHold;
    private bool Mixed => _route.Purpose == RoutePurpose.Mixed;

    public GroundTravel(GameSession game, AtlasInfo atlas, Route route) : this(game, atlas, route, null) { }

    void IRouteTravel.Target(int index, WorldPoint? lastMeasured, bool continuous, bool lastPoint) =>
        Target(index, lastMeasured, continuous, lastPoint);

    ValueTask<Arrival> IRouteTravel.AdvanceAsync(Frame? frame, RunContext run, CancellationToken token) =>
        AdvanceAsync(frame, run, token);

    // Only generated segments carry signed, stationary hold commands.
    public static GroundTravel ForStationaryCommands(GameSession game, AtlasInfo atlas, Route segment,
        double mountedTeleportLiftMeters, double groundLaunchAdjustSeconds,
        Func<double, double, double, double?>? stationaryHold = null, bool retryTeleportOnLaunchFailure = false)
    {
        if (segment.SpatialVersion != null || segment.Points.Any(p => p.AltitudeMode != AltitudeMode.Stop))
            throw new DataError("route.flight");
        return new(game, atlas, segment, (Math.Clamp(mountedTeleportLiftMeters, 0, 12),
            double.IsFinite(groundLaunchAdjustSeconds) ? Math.Clamp(groundLaunchAdjustSeconds, -10, 10) : 0),
            stationaryHold: stationaryHold) { RetryTeleportOnLaunchFailure = retryTeleportOnLaunchFailure };
    }

    // Two movement profiles share the same measured position throughout the line. Only
    // the ground profile uses roads and walkable layers. The flight profile also handles XYZ targets on converted S lines.
    public static GroundTravel ForMixed(GameSession game, AtlasInfo atlas, Route route, Positioning position, bool air) =>
        new(game, atlas, route with { Flight = air, SpatialVersion = air && MixedRoute.SpatialFlight(route) ? 1 : null }, air ? (FlightHeight.HoverLift, 0) : null, position);

    private GroundTravel(GameSession game, AtlasInfo atlas, Route route,
        (double TeleportLiftMeters, double GroundAdjustSeconds)? commandLaunch, Positioning? position = null,
        Func<double, double, double, double?>? stationaryHold = null)
    {
        if (commandLaunch == null && route.Flight && route.SpatialVersion != 1)
            throw new DataError("route.spatialVersion");
        _commandLaunch = commandLaunch;
        _stationaryHold = stationaryHold;
        _game = game;
        _rotation = new((position != null ? route.Flight : commandLaunch == null) && game.Settings.SwitchParty,
                game.Settings.SwitchSeconds, game.Settings.PartyKeys);
        _position = position ?? new Positioning(game);
        if (route.Flight) game.Spatial.Requested |= SpatialFields.Panel;
        _route = route;
        _planner = new GroundPlanner(atlas, route, game.NavMesh, executing: position != null);
        if (game.Fights && !route.Flight)
            game.CombatGround = new(_planner.CombatLayers(), _planner.Layers);
        _movement = new Movement(game.Settings, _planner, game.Calibration, game.Speed)
            { Locator = game.Locator, Delay = game.CloudDelay, WideHud = game.WideHud };
        _movement.OnRelease = at =>
        {
            EndMovingHold(at);
            _vertical.Interrupt(at);
            _height?.Release(at);
        };
        if (route.Flight && Spatial)
            _height = FlightHeight.Attach(game.Spatial, game.Speed);
        if (route.Flight && (Spatial || Mixed) && game.FlightTerrainFor(atlas) is { } terrain)
        {
            _movement.Terrain = terrain;
            _movement.MixedFlight = Mixed;
            _return = new(game, _movement.Terrain, _movement, _planner, _position);
        }
        _anchors = Mixed ? [] : route.Points.Where(p => p.Teleport.HasValue).DistinctBy(p => p.Teleport).ToArray();
    }

    public void Target(int index, WorldPoint? lastMeasured, bool continuous, bool lastPoint, Waypoint? localStop = null,
        bool optional = false, bool passThrough = false, bool keepMotion = true)
    {
        CancelPin();
        _pinTried = false;
        _return?.NewLeg();
        _index = index;
        GroundGap = false;
        _localStop = localStop != null;
        _optional = optional && _localStop && !_route.Flight;
        var point = localStop ?? _route.Points[index];
        _target = point;
        _lowerForLanding = false;
        _legMeters = null;
        _planner.Layers?.Target(point.Teleport != null, point.Teleport != null ? point.Height : null);
        _descentStop = null;
        _dwellStart = null;
        _adjustments = 0;
        _checkedLeg = false;
        _movingLimit = null;
        _goalZ = _game.Spatial.TargetZ(point);
        if (Mixed ? point.Kind == WaypointKind.Takeoff : index == 0)
            _plannedZ = null;
        if (point.Kind == WaypointKind.Takeoff) _lastFlightFix = null;
        _lastPoint = lastPoint;
        _arrived = _finishAfterVertical = false;
        _used.Clear();
        _reanchors = 0;
        _best = double.PositiveInfinity;
        bool carry = continuous && keepMotion && _canContinue && _wasControlling;
        _canContinue = localStop == null || MovingAction && point.Kind == WaypointKind.Pass
            ? (!Mixed || point.Actions == null) && _route.CanContinueMoving(index)
            : passThrough && point.Kind == WaypointKind.Pass;
        _movement.Reset(newTarget: true, keepMotion: carry,
            keepBearing: continuous && keepMotion && _wasControlling && point.Travel == Travel.Air && point.Teleport == null);
        _interactions = 0;
        _reviewing = false;
        _missingFlightAt = 0;
        _launch.Reset();
        _departureHandled = false;
        _lastInteract = _noPromptAt = 0;
        _atDestination = false;
        _wasControlling = carry;
        if (Mixed && point.Teleport != null)
        {
            _position.Reset(point.Teleport, departure: point, requireTeleport: true, landingToleranceM: Math.Max(point.Radius, 24));
        }
        else if (!Mixed && (!continuous || point.Teleport != null))
        {
            ResetHeight();
            _game.Scanner?.Reset();
            _position.Reset(point.Teleport, lastMeasured, point, requireTeleport: (Spatial && index == 0) || (_route.Flight && point.Teleport != null));
        }
        if (point.Teleport is { } a) _used.Add(a);
        _continuity = _game.Discontinuity;
    }

    public void SeedHeading(double degrees, long capturedMs) => _movement.SeedHeading(degrees, capturedMs);

    public void Reobserve(long? releasedAt = null)
    {
        CancelPin();
        ForgetGroundLayer();
        _rotation.CancelPending();
        _game.Scanner?.Reset();
        _movement.Reset();
        bool restartOrigin = (Spatial || (_route.Flight && _target?.Teleport != null)) && _index == 0 && !_departureHandled;
        _launch.Reobserve();
        // A lost frame during a launch must not silently buy another TP and two more attempts.
        if (!Mixed && _launch.Started != 0 && !_departureHandled && _target is { } origin)
            _position.ReacquireNear(origin.Position);
        else if (!Mixed)
            _position.Reset(_wasControlling && !restartOrigin ? null : _target?.Teleport, departure: _target,
                requireTeleport: restartOrigin);
        _reviewing = false;
        _dwellStart = null;
        _missingFlightAt = 0;
        EndMovingHold(releasedAt ?? Environment.TickCount64);
        _movingLimit = null;
        ResetHeight();
        _vertical.Interrupt(releasedAt ?? Environment.TickCount64);
        _lastInteract = _noPromptAt = 0;
        _wasControlling = _atDestination = false;
        _continuity = _game.Discontinuity;
    }

    public void ForgetGroundLayer() => _planner.Layers?.Target(true, null);

    public WorldPoint? Measured { get; private set; }
    public bool GroundGap { get; private set; }

    public bool CanWalkFromStart(CancellationToken token) =>
        _planner.Layers != null && _route.Points[0] is { Teleport: not null, Height: not null } start &&
        _target is { Travel: Travel.Ground, DirectGround: false } point && _planner.Layers.StartMatches(start) &&
        _planner.Layers.Find(start.Position, point.Position, point.Radius, null, token, false, start.Height, point.Height).Length > 1;

    public bool CanWalkTo(Waypoint point, CancellationToken token) =>
        Measured is { } here && point.Travel == Travel.Ground && _planner.Layers != null &&
        _planner.Find(here, point.Position, token, liveTarget: point).Length > 1;

    public async ValueTask<Arrival> AdvanceAsync(Frame? frame, RunContext run, CancellationToken token,
        bool locateOnly = false, bool checkParty = false, bool guardWalk = false)
    {
        Measured = null;
        if (_game.ReusedTravelFrame(frame, run)) return Arrival.Approaching;
        var target = _target!;
        if (Spatial && target.Vertical != null && _goalZ == null) return Skip(run, "nav.heightUnavailable");
        var scene = await _game.ObserveAsync(frame, run, token, position: _return?.Pin == null ? _position : null,
            readingPin: _return?.Pin?.OnMap == true, waitingPin: _return?.Pin?.WaitingForHud(run.NowMs) == true,
            lookForInteraction: _atDestination && target.Kind == WaypointKind.Interact, checkParty: checkParty,
            approachingBoss: Mixed && target.Station?.Mode == "boss" && _return?.Pin == null && _return?.Point == null
                ? target.Position : null)
            .ConfigureAwait(false);
        if (guardWalk && scene != null && frame != null && _game.ReviewMixedLock(frame, scene, run, token, leaving: false))
            scene = null;
        _return?.ObserveLift(frame, scene, _vertical.PulseAt ?? (_movingUntil == 0 ? null : _movingPulseAt), run);
        if (_game.Discontinuity != _continuity)
        {
            _launchGround = null;
            _return?.Interrupt(run);
            // Never replay movement samples or a half-completed interaction after combat or capture loss.
            if (_wasControlling) Reobserve();
            _continuity = _game.Discontinuity;
        }
        if ((_game.BlockedReason ?? (guardWalk ? _game.BattleError : null)) is { } blocked)
        {
            run.Fail(blocked);
            return Arrival.Unavailable;
        }
        if (scene == null || frame == null)
        {
            _launch.LostView();
            EndMovingHold(run.NowMs, run);
            _movement.SuspendFlight();
            return Arrival.Approaching;
        }
        if (_return?.Pin != null) return await _return.ReadAltitude(frame, scene, run, token).ConfigureAwait(false);
        if (_route.Flight && (_game.Spatial.Requested & SpatialFields.Panel) != 0 && _game.IsCurrent(frame))
        {
            // Settle the preceding interval before a new HUD estimate can change its rate.
            _height?.Advance(frame.CapturedMs);
            _vertical.Advance(frame.CapturedMs);
            var (food, sample) = _game.Hud.Observe(frame, scene, token, calibrating: true,
                cruising: _movement.Cruising(run.NowMs) && !_reviewing, lightEffect: _rotation.FlightGrace(frame.CapturedMs));
            if (food is { } ratio) _game.Speed.Food(ratio);
            if (sample is { } p && _game.Speed.Observe(p.At, p.Speed, DateTimeOffset.UtcNow))
                run.Log.Add("nav.flightSpeed", $"panel={p.Speed} base={_game.Speed.Estimate?.Base} stacking={_game.Speed.Estimate?.Stacking}");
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
        if (state != LocationState.Measured || !current)
        {
            _launch.LostView();
            EndMovingHold(run.NowMs, run);
            _movement.SuspendFlight();
            if (Spatial && _vertical.Pending && !_vertical.Ascending && _atDestination)
            {
                _movement.Halt(run, scene.Page == "ap.world", releaseAll: true);
                _atDestination = false;
            }
        }
        if (!current) return Arrival.Approaching;
        if (state == LocationState.Unavailable)
            return _return?.Point != null ? _return.Review(run, "location") : Recovery(run, "nav.locationFailed");
        if (state == LocationState.Observing)
        {
            _movement.FreezePrediction(frame.CapturedMs);
            _dwellStart = null;
            // Preserve relocation's search seed and retry count across map transitions.
            if (_position.InMap) _wasControlling = false;
            if (_position.InMap || (_position.Failures >= 2 && !_rotation.FlightGrace(run.NowMs)))
            {
                _return?.LostPosition(run);
                // Invalidate before any blind nudge, even if XY returns within one second.
                // Keep the planned Z and outstanding timed budget until a new launch/teleport.
                if (_height is { Calibrated: true })
                {
                    ResetHeight();
                    LogHeight(run, "positionLost");
                }
                if (_reviewing) _game.Scanner?.Reset();
                _reviewing = false;
                // Only interrupt vertical hold when keys are actually released on map entry or sustained signal loss;
                // waiting for the next capture frame must keep tracking the active hold pulse.
                bool releaseVertical = _vertical.Pending;
                if (releaseVertical) _vertical.Interrupt(run.NowMs);
                _movement.Halt(run, scene.Page == "ap.world", releaseAll: releaseVertical);
                if (!_position.InMap && !_arrived && !_finishAfterVertical && !_localStop && _return?.Point == null &&
                    _position.RecoveryPoint is { } measured)
                    _movement.TryNudge(_game, scene, run, target, measured, _vertical, _index);
            }
            return Arrival.Approaching;
        }
        _wasControlling = true;
        var here = _position.Position;
        if (Spatial && run.Live.Height is { } observation && observation.AtMs == frame.CapturedMs)
            run.Update(run.Live with { Height = observation with { TargetZ = _return?.Point != null ? null : _goalZ } });
        Measured = here;
        if (!Mixed && !locateOnly && _game.WaitForArrivalSwitch(_rotation, frame, scene, run))
        {
            _game.Scanner?.Scan(frame, scene, here, run, duringSwitch: _rotation.DuringSwitch(frame.CapturedMs));
            return Arrival.Approaching;
        }
        if (_return != null && await RecoverFlight(frame, scene, here, run, token).ConfigureAwait(false) is { } recovery)
            return recovery;
        if (_route.Flight && _rotation.Checking)
            _rotation.ObserveFlight(run, frame.CapturedMs, PartyHealth.Active(frame));
        if (locateOnly) return Arrival.Approaching;
        double remaining = here.DistanceTo(target.Position);
        bool inRadius = remaining <= target.Radius;
        // A teleport can leave the rider hovering. The next authored action decides
        // whether to lift from there or to dismount before the first walking leg.
        if (Mixed && _index == 0 && target.Travel == Travel.Ground && scene.Flying &&
            target.Kind is WaypointKind.Stop or WaypointKind.Pass)
            return inRadius ? Arrival.Confirmed : Skip(run, "nav.originFar");
        if (Spatial && !inRadius)
        {
            _dwellStart = null;
            // OnRelease charges only the elapsed pulse. Leave the rest queued while returning.
            if (_descentStop != null && _atDestination && _vertical.Pending && !_vertical.Ascending)
                _movement.Halt(run, true, releaseAll: true);
            _atDestination = false;
        }
        if (!Mixed && !_arrived && !_finishAfterVertical &&
            _game.Scanner?.Scan(frame, scene, here, run, duringSwitch: _rotation.DuringSwitch(frame.CapturedMs)) == true)
        {
            // Brake once. Releasing again on each frame could cut the reverse tap short.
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
        if ((_vertical.Pending || _descentStop != null || target.Travel == Travel.Air || _arrived && target.Kind == WaypointKind.Takeoff)
            && !scene.Flying && !_rotation.FlightGrace(frame.CapturedMs))
        {
            _dwellStart = null;
            _movement.Halt(run, true, releaseAll: Spatial && _vertical.Pending);
            _movement.SuspendFlight();
            if (_missingFlightAt == 0)
            {
                _missingFlightAt = run.NowMs;
                ResetHeight();
            }
            run.Status("nav.checkFlight");
            return run.NowMs - _missingFlightAt < 1800 ? Arrival.Approaching : Skip(run, "nav.flightLost");
        }
        _missingFlightAt = 0;
        if (RecoverEscape(here, target, scene, run) is { } escape) return escape;
        if (Mixed && !Spatial && !_checkedLeg && scene.Flying && !scene.InCombat && !inRadius &&
            target is { Travel: Travel.Air, AltitudeSeconds: 0 } && !_vertical.Pending)
            target = PrepareTransfer(target, here, run);
        if (Spatial && _vertical.Pending && _goalZ is double goal &&
            _height?.Read(run.NowMs).Z is double z && _vertical.Reached(goal - z))
        {
            _movement.Halt(run, true, releaseAll: true);
            _vertical.Cancel();
        }
        if (_vertical.Pending && !_legMeters.HasValue && (!Spatial || _vertical.Ascending || inRadius && _atDestination))
        {
            long at = run.NowMs;
            int ms = _vertical.Pulse(at);
            if (ms > 0)
            {
                _movement.StationaryFlight(frame, scene, here, run);
                run.Send(new(InputKind.Hold, _game.Settings.Bindings[_vertical.Ascending ? "jump" : "descend"], ms));
                if (!_movement.Recovering)
                    _vertical.TrackHold(_height, at, ms);
                run.Status(_vertical.Ascending ? "nav.ascend" : "nav.descend");
                return Arrival.Approaching;
            }
            else
            {
                _height?.Release(at);
                LogHeight(run, "end");
            }
        }
        if (_vertical.Settling(run.NowMs)) return Arrival.Approaching;
        if (!_vertical.Pending && _movingUntil == 0 && _movingLimit == null && !OwesMovingHold &&
            !_rotation.Settling(run.NowMs) && _return?.VerifyLift(here, scene, ReferenceZ(run.NowMs), run) == true)
        {
            _pinNeeded = false;
            return Arrival.Approaching;
        }
        if (_finishAfterVertical) return Arrival.Confirmed;
        if (_arrived) return FinishFlight(target, run);

        if (target.Kind == WaypointKind.Takeoff && _descentStop == null)
        {
            if (!inRadius)
            {
                if (!Mixed || _index == 0) return Skip(run, "nav.originFar");
                if (_launch.RecheckingPosition(frame.CapturedMs))
                {
                    run.Status("nav.checkFlight");
                    return Arrival.Approaching;
                }
                bool walk = Base.LaunchWindow.CanWalkBack(remaining, target.Radius,
                    !scene.Mounted && !scene.Flying && !scene.InCombat, _launch.Started);
                run.Stage("farmShiny.launchCheck", $"point={_index + 1} phase=outside distance={remaining:F3} " +
                    $"radius={target.Radius:F3} mounted={scene.Mounted} flying={scene.Flying} walk={walk}");
                return walk ? Arrival.Reapproach : Skip(run, "farmShiny.launchDrift");
            }
            if (scene.Flying)
            {
                if (!_departureHandled) _launch.Log(run, frame, scene, _route, _index, _launch.Started == 0 ? "hover" : "confirmed");
                run.Status("nav.flying");
                bool compensate = !_departureHandled && _launch.Started == 0 && _position.Teleported && _index == 0;
                bool groundLaunch = !_departureHandled && _launch.Started != 0;
                double liftAtOrigin = 0;
                if (compensate && (Spatial || Mixed))
                {
                    (_plannedZ, liftAtOrigin) = FlightHeight.Begin(_height, DepartureFloor(here, target),
                        true);
                    LogHeight(run, "airTeleport");
                }
                else if (groundLaunch)
                {
                    _game.Speed.Launch(_launch.Started);
                    long age = frame.CapturedMs - _launch.Started;
                    if (age >= 0 && age <= Base.LaunchWindow.RetryUntilMs)
                    {
                        (_plannedZ, _) = FlightHeight.Begin(_height, _launchGround, false);
                    }
                    _launchGround = null;
                    LogHeight(run, "launch");
                }
                _departureHandled = true;
                if (Spatial)
                {
                    if (_plannedZ is not double origin) return Skip(run, "nav.heightUnavailable");
                    // With no explicit departure target, match a normal takeoff after an airborne teleport.
                    _goalZ = FlightHeight.DepartureGoal(_goalZ, origin, liftAtOrigin, _departureFloor);
                    _arrived = true;
                    return AdjustSpatial(run, target) ?? Arrival.Confirmed;
                }
                if (_commandLaunch is not { } launch) return Arrival.Confirmed;
                double adjustment = groundLaunch && _index == 0 && Math.Abs(launch.GroundAdjustSeconds) >= 0.05
                    ? launch.GroundAdjustSeconds : 0;
                double lift = compensate ? launch.TeleportLiftMeters : 0;
                if (adjustment != 0 || lift > 0 && target.AltitudeSeconds < 0)
                {
                    // Apply departure correction separately before an opposite command.
                    _movement.Halt(run, true);
                    _arrived = true;
                    if (!StartStationaryHold(adjustment, run, lift)) return Skip(run, "nav.heightUnavailable");
                    return Arrival.Approaching;
                }
                return FinishFlight(target, run, lift);
            }
            var step = _launch.Check(_game, run, frame, scene, Mixed, retry: true);
            if (step == Base.LaunchStep.Wait) return Arrival.Approaching;
            if (step != Base.LaunchStep.Press)
            {
                bool mounted = step == Base.LaunchStep.Mounted;
                string phase = Mixed ? (_launch.Started == 0 ? "blocked" : "failed") : (mounted ? "mounted" : "missingFlight");
                _launch.Log(run, frame, scene, _route, _index, phase);
                if (RetryTeleportOnLaunchFailure && _index == 0 && target.Teleport != null)
                    return Arrival.RetryTeleport;
                return Skip(run, mounted ? "nav.stillMounted" : "nav.launchFailed");
            }
            double? ground = Spatial || Mixed ? DepartureFloor(here, target) : null;
            if (Spatial && ground == null) return Skip(run, "nav.heightUnavailable");
            _launchGround = ground;
            await _launch.LaunchAsync(_game, run, frame, scene, _route, _index, token).ConfigureAwait(false);
            return Arrival.Approaching;
        }
        // Only overlap the part of the change that clears the sampled terrain.
        if (Spatial && !_vertical.Pending && !_movement.Recovering && _movement.LastClimb == null)
        {
            if (TryPin(here, scene, run)) return Arrival.Approaching;
            if (!_checkedLeg) CheckLeg(target, here, run.NowMs);
            if (_movingLimit != null && !OnLeg(here, target.Position))
            {
                EndMovingHold(run.NowMs, run);
                _movingLimit = null;
            }
            if (_movingLimit == null && AdjustSpatial(run, target, climbOnly: true) is { } adjusting) return adjusting;
            if (_movingLimit != null && _movingUntil == 0 && ReferenceZ(run.NowMs) is double level && level < _ridge &&
                _goalZ > level && AdjustSpatial(run, target, climbOnly: true, intermediate: _ridge) is { } preclimb)
                return preclimb;
        }
        if (remaining + 2 < _best)
        {
            if (double.IsFinite(_best)) _reanchors = 0;
            _best = remaining;
        }
        PrepareBypass(scene, run);
        bool through = _canContinue && !OwesMovingHold;
        var result = _movement.Advance(frame, scene, _descentStop ?? target, here, through, run, token,
            guardWalk || _game.CheckFarmDirection, through && !_localStop && !_lastPoint && _descentStop == null &&
            !_vertical.Pending && _movement.Delay != null ? CloudApproach.Next(_route, _index) : null);
        if (MovingAction && !FollowLeg(frame, scene, run, result, inRadius))
        {
            _movement.Halt(run, true);
            return Skip(run, "nav.heightUnavailable");
        }
        if (_movement.LastClimb != null && result != DriveResult.Moving)
            return RecoverEscape(here, target, scene, run, true) ?? Arrival.Approaching;
        if (result == DriveResult.OffCourse)
        {
            token.ThrowIfCancellationRequested();
            _game.CheckWalkingLock(frame, scene, run, remaining);
            return Arrival.Approaching;
        }
        if (_movingLimit != null)
        {
            if (result == DriveResult.Moving && !_movement.Recovering && _movement.LastClimb == null && scene.Flying && !inRadius &&
                _game.Foreground && _game.IsCurrent(frame))
                MoveVertically(run, target);
            else
            {
                EndMovingHold(run.NowMs, run);
                _movingLimit = null;
            }
        }
        if (result != DriveResult.Arrived) _dwellStart = null;
        if (_height != null && result is DriveResult.Blocked or DriveResult.Reanchor or DriveResult.Replanning or DriveResult.TimedOut)
        {
            if (_height.Calibrated && _game.Settings.CalibrateFlight) _pinNeeded = true;
            if (_height.Calibrated) LogHeight(run, "blocked");
            ResetHeight();
        }
        if (result == DriveResult.Moving && !_movement.Recovering && _game.Foreground && _game.IsCurrent(frame))
        {
            if (scene.Flying) _rotation.Tick(run, scene, target, remaining, _movement.Speed, _movement.Cruising(run.NowMs),
                _vertical.BlocksParty(frame.CapturedMs) || frame.CapturedMs < _switchAfter,
                scene.Flying ? PartyHealth.Active(frame) : 0);
            if ((_commandLaunch == null || Mixed) && !_reviewing && !MovingAction &&
                _movingLimit == null && _descentStop == null && frame.CapturedMs >= _switchAfter &&
                !_vertical.BlocksParty(frame.CapturedMs) && !_vertical.Settling(run.NowMs))
                _game.TryTravelSprint(run, scene, target, here, _movement, _rotation);
        }
        switch (result)
        {
            case DriveResult.Arrived:
                _atDestination = true;
                if (Spatial)
                {
                    // A later drift must retain the steering budget left before descent or dwell.
                    _movement.SuspendFlight();
                    if (_vertical.Pending) return Arrival.Approaching;
                    if (AdjustSpatial(run, target) is { } adjustingAtPoint) return adjustingAtPoint;
                    if (target.DwellSeconds is > 0)
                    {
                        _dwellStart ??= run.NowMs;
                        if (run.NowMs - _dwellStart < target.DwellSeconds * 1000)
                        {
                            run.Status("nav.spatialDwell");
                            return Arrival.Approaching;
                        }
                    }
                }
                if (Spatial && !Mixed && _lastPoint && !_localStop && !_route.Loop && _game.Settings.SwitchParty && target.Kind == WaypointKind.Stop &&
                    target.Travel == Travel.Air && !_vertical.Pending &&
                    _game.Scanner is { Disabled: false } scanner && scene.Page == "ap.world" &&
                    scene.Overlay == null && !scene.InCombat && (scene.Flying || _rotation.Finishing) && _game.Foreground)
                {
                    if (!_game.IsCurrent(frame) || _vertical.BlocksParty(frame.CapturedMs) || frame.CapturedMs < _switchAfter) return Arrival.Approaching;
                    int active = PartyHealth.Active(frame);
                    if (!_rotation.Finish(run.NowMs, frame.CapturedMs, scene.FrameId, here,
                            scanner.ScannedFrame == frame.Sequence, out var tap, active))
                    {
                        if (tap is { } action) _rotation.SendFlight(run, action, active);
                        run.Status("nav.switchParty");
                        return Arrival.Approaching;
                    }
                }
                if (target.Travel == Travel.Air) return FinishFlight(target, run);
                if (target.Kind != WaypointKind.Interact) return Arrival.Confirmed;
                return Interact(scene, run);
            case DriveResult.NoPath:
                return Recovery(run, "nav.gap", target.Travel == Travel.Air);
            case DriveResult.TimedOut:
                return Skip(run, "nav.flightTimeout");
            case DriveResult.Blocked:
            case DriveResult.Reanchor:
                return Recovery(run, "nav.reanchor", target.Travel == Travel.Air);
            default:
                _atDestination = false;
                return Arrival.Approaching;
        }
    }

    // One fixed-time moving action per leg. Never let a vertical key outlive forward input.
    private void MoveVertically(RunContext run, Waypoint target)
    {
        long now = run.NowMs;
        int lease = _movement.ForwardLease(now);
        if (_movingLimit is not double limit || ReferenceZ(now) is not double start) return;
        if (_movingUntil == 0)
        {
            if (lease == 0 || !_movement.Cruising(now)) return;
            _movingDelta = limit - start;
            if (Math.Abs(_movingDelta) <= target.Vertical!.Tolerance ||
                _game.Speed.DurationForDistance(_movingDelta, AltitudeMode.Smooth, now) is not double seconds)
            {
                _movingLimit = null;
                return;
            }
            _movingStart = now;
            int duration = Math.Max(1, (int)Math.Round(Math.Abs(seconds) * 1000));
            long lead = _movement.TakeLiftLead(now);
            _movingAction = new FlightDisplacement(_movingDelta, AltitudeMode.Smooth, duration)
                .AtForwardStart(_game.Speed, now, lead);
            _movingEnd = now + _movingAction.Duration;
            run.Log.Add("nav.flightHold", $"point={_index + 1} mode=Smooth precise={_height?.Calibrated == true} target={limit:F2} delta={_movingDelta:F2} hold={seconds:F3}s " +
                $"startLeadMs={lead} startMeters={_movingAction.StartMeters:F3} adjustedMs={_movingAction.Duration}");
        }
        else if (lease == 0 || now > _movingUntil || now >= _movingEnd || (_movingDelta > 0 ? start >= limit : start <= limit))
        {
            EndMovingHold(now, run);
            return;
        }
        int ms = (int)Math.Min(lease, _movingEnd - now);
        bool up = _movingDelta > 0;
        _movingPulseAt = now;
        _movingUntil = now + ms;
        _switchAfter = _movingUntil + 400;
        run.Send(new(InputKind.Hold, _game.Settings.Bindings[up ? "jump" : "descend"], ms));
        _height?.Hold(now, ms, up ? VerticalDirection.Up : VerticalDirection.Down, AltitudeMode.Smooth,
            _movingAction, (int)(now - _movingStart));
    }

    private void EndMovingHold(long now, RunContext? run = null)
    {
        if (_legMeters.HasValue)
        {
            if (run == null) _vertical.StopPulse(now);
            else _movement.FollowLift(_vertical, run, now, 0);
        }
        if (_movingUntil == 0) return;
        bool up = _movingDelta > 0;
        if (now < _movingUntil) run?.Send(new(InputKind.Release, _game.Settings.Bindings[up ? "jump" : "descend"]));
        long end = Math.Min(now, _movingUntil);
        _height?.Release(end);
        // Fast mode uses the scheduled budget, never the live altimeter. Charge only the consumed portion.
        _plannedZ += _movingDelta - _movingAction.PlannedRemaining((int)(end - _movingStart));
        _movingUntil = 0;
        _movingLimit = null;
        if (end >= _movingEnd && _target is { Kind: WaypointKind.Pass, Vertical: { } vertical } &&
            _goalZ is double goal && ReferenceZ(end) is double level && Math.Abs(goal - level) <= vertical.Tolerance)
        {
            _descentStop = null;
            _canContinue = _route.CanContinueMoving(_index);
        }
    }

    // Null means within tolerance. A timed leg advances its nominal reference only once;
    // precise mode can make bounded corrections while the predicted reference is continuous.
    private Arrival? AdjustSpatial(RunContext run, Waypoint point, bool climbOnly = false, double? intermediate = null)
    {
        long now = run.NowMs;
        double? predicted = _height?.Read(now).Z;
        if ((intermediate ?? _goalZ) is not double goal || (predicted ?? _plannedZ) is not double start)
            return Skip(run, "nav.heightUnavailable");
        double delta = goal - start;
        double tolerance = intermediate.HasValue ? .1 : point.Vertical?.Tolerance ?? .1;
        if (delta < -tolerance)
        {
            // Require a measured stop even on a straight pass. A launched origin is now approached in air.
            if (_descentStop == null)
            {
                _descentStop = point with { Kind = WaypointKind.Stop, Travel = Travel.Air };
                _canContinue = _arrived = _atDestination = false;
            }
            if (climbOnly) return null;
            if (!_atDestination || _position.Position.DistanceTo(point.Position) > point.Radius)
                return Arrival.Approaching;
        }
        if (VerticalMotion.Plan(_game.Speed, now, delta, tolerance, _adjustments, climbOnly) is not { } plan)
            return Skip(run, "nav.heightUnavailable");
        if (plan.Seconds == 0) return null;
        _movement.Halt(run, true);
        _dwellStart = null;
        _vertical.StartDistance(plan);
        _plannedZ = goal;
        _adjustments++;
        run.Log.Add("nav.flightHold", $"point={_index + 1} mode=Stop precise={predicted.HasValue} target={goal:F2} delta={delta:F2} hold={plan.Seconds:F3}s");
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
        if (_optional) run.Log.Add(reason);
        else run.Fail(reason);
        return _route.Flight ? Arrival.Unavailable : Arrival.Skip;
    }

    private Arrival Recovery(RunContext run, string reason, bool flying = false)
    {
        _movement.Halt(run, flying || reason == "nav.gap", releaseAll: true);
        string failure = reason == "nav.reanchor" ? "nav.stalled" : reason;
        if (Mixed && _target?.Teleport != null && !_position.Teleported)
            return Skip(run, failure);
        if (_target is { Travel: Travel.Air })
        {
            // Movement has already tried local avoidance. Re-register here without teleporting to the start.
            if (_reanchors == 0)
            {
                _reanchors++;
                Reobserve();
                if (Mixed) _position.Reset(null);
                run.Status("nav.relocate");
                return Arrival.Approaching;
            }
            if (flying && _descentStop == null && !_vertical.Pending && _planner.CanRejoinFlight(_route, _index, _position.Position))
            {
                _movement.Reset();
                run.Fail(failure);
                return Arrival.Skip;
            }
            return Skip(run, failure);
        }
        if (Mixed && reason == "nav.gap" && _reanchors > 0)
        {
            if (_localStop || _index == 0) return Skip(run, failure);
            GroundGap = true;
            return Arrival.Skip;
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
