using Apap.Core;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

// Owns the detour only. The caller keeps the authored waypoint, hold and action cursor.
internal sealed class FlightReturn(GameSession _game, FlightTerrain _terrain, Movement _movement,
    GroundPlanner _planner, Positioning _position)
{
    private readonly LiftWatch _watch = new();
    internal bool LiftUnverified => _watch.Pending;

    internal void NewLeg() => _watch.Clear();

    internal void ObserveLift(Frame? frame, Scene? scene, long? pulse, RunContext run)
    {
        if (!_game.Settings.CalibrateFlight || _game.Pin == null || Point != null || Pin != null || Retained) return;
        bool visible = frame != null && scene is { Page: "ap.world" } && _game.IsCurrent(frame);
        if (_watch.Observe(run.NowMs, pulse, visible, frame?.Source == CaptureMode.Cloud))
            run.Log.Add("nav.flightHeight", $"event=liftGap point={run.Live.GoalIndex + 1}");
    }

    internal bool VerifyLift(WorldPoint here, Scene scene, double? level, RunContext run)
    {
        if (!_watch.Pending || level is not double z || !double.IsFinite(z) || !_game.Foreground ||
            !scene.Flying || scene.InCombat || scene.Overlay != null || scene.Hits.ContainsKey("danger") ||
            scene.Hits.ContainsKey("transportCost") || _movement.Recovering || _movement.LastClimb != null ||
            Pin != null || Point != null || Retained || _game.Locator == null || _game.Pin == null ||
            !_game.Settings.CalibrateFlight || !_watch.CheckSite(run.NowMs) ||
            !_terrain.PinCandidates(here, z).Any()) return false;
        _movement.Halt(run, true, releaseAll: true);
        _movement.Reset();
        Begin(here, z);
        run.Log.Add("nav.flightRemeasure", $"point={run.Live.GoalIndex + 1} target={z:F1} reason=liftGap");
        return true;
    }

    internal FlightPin? Pin { get; private set; }
    internal bool Retained { get; private set; }
    internal WorldPoint? Point { get; private set; }
    internal double? TargetZ { get; private set; }
    internal double? Actual { get; private set; }
    internal bool Climbing => _correction.SustainedClimb;
    private bool _manual;
    private double? _returnZ;
    private FlightTerrain.Pad? _launch;
    private bool _verifyWater;
    private WorldPoint? _liftPoint, _correctionPoint;
    private long _stableSince, _relaunchAt, _settleUntil, _dismountAt;
    private readonly VerticalMotion _correction = new();
    private double? _correctedZ;
    private bool _missedReading;
    private FlightPin? _sample;
    private long _padSince;
    private WorldPoint? _padFix;

    internal void LostPosition(RunContext run)
    {
        if (_correctedZ == null) return;
        _movement.Halt(run, false, releaseAll: true);
        Interrupt(run);
    }

    internal void Begin(WorldPoint point, double? target)
    {
        if (Point == null)
        {
            Point = point;
            TargetZ = target;
        }
        _watch.Clear();
        _movement.LastClimb = null;
        _movement.Returning = true;
    }

    internal void Interrupt(RunContext? run)
    {
        if (Pin is { Outstanding: true })
        {
            Retained = true;
            run?.Log.Add("nav.pinRetained", Pin.Progress);
        }
        if (Pin != null && run != null)
        {
            run.Log.Add("nav.pinMiss", $"interrupted={run.Live.Status} page={run.Live.Page} overlay={run.Live.Overlay} {Pin.Progress}");
        }
        Pin = null;
        _sample = null;
        _relaunchAt = _stableSince = _settleUntil = _padSince = _dismountAt = 0;
        _padFix = null;
        _launch = null;
        _verifyWater = false;
        _returnZ = _correctedZ = null;
        _liftPoint = _correctionPoint = null;
        _missedReading = false;
        _correction.Clear();
    }

    internal bool Measure(WorldPoint here, RunContext run, double? expected = null, bool waitForClear = false,
        bool initial = false)
    {
        if (_game.Pin is not { } vision || Retained || _terrain.Floor(here) == null)
        {
            run.Log.Add(Retained ? "nav.pinRetained" : "nav.pinMissing",
                $"vision={_game.Pin != null} XY={here.X:F1},{here.Y:F1} target={TargetZ ?? expected:F2}");
            return false;
        }
        _movement.Halt(run, true, releaseAll: true);
        _movement.Reset();
        _game.Scanner?.Reset();
        _game.Navigation.Reset();
        Pin = new(_game, _terrain, here, TargetZ ?? expected, run.NowMs, vision, waitForClear || Point != null, initial);
        run.Log.Add("nav.pinMeasure", $"point={run.Live.GoalIndex + 1} return={Point != null} XY={here.X:F1},{here.Y:F1} target={TargetZ ?? expected:F2}");
        return true;
    }

    internal async ValueTask<Arrival> ReadAltitude(Frame frame, Scene scene, RunContext run, CancellationToken token)
    {
        var pin = Pin!;
        bool error = false;
        try
        {
            if (!await pin.Advance(frame, scene, run, token).ConfigureAwait(false)) return Arrival.Approaching;
        }
        catch (Exception e) when (e is OpenCvSharp.OpenCVException or IOException or TimeoutException)
        {
            error = true;
            run.Log.Add("nav.pinError", $"{RecentLog.ExceptionDetail(e)} page={scene.Page} {pin.Progress}");
        }
        if (pin.Outstanding)
        {
            run.Log.Add("nav.pinRetained", pin.Progress);
            Retained = true;
        }
        Pin = null;
        _game.Navigation.Reset();
        if (pin.Measured != null) _sample = pin;
        else
        {
            if (!error && !pin.Deferred) run.Log.Add(pin.Busy ? "nav.pinBusy" : "nav.pinMiss", pin.Progress);
            _missedReading = Point != null;
        }
        if (scene.Page != "ap.world") _position.Reset(null);
        return Arrival.Approaching;
    }

    internal Arrival Review(RunContext run, string reason)
    {
        _movement.Halt(run, false, releaseAll: true);
        _manual = true;
        var areas = Point is { } anchor && TargetZ is { } z && reason is not ("location" or "tooFar")
            ? LaunchAt(anchor, z, run.NowMs).Areas() : null;
        run.Update(run.Live with
        {
            Status = reason switch
            {
                "tooFar" => "nav.returnManual.distance",
                "noDatum" => "nav.returnManual.height",
                "pinMiss" or "pinUnavailable" or "sampleMoved" => "nav.returnManual.flag",
                "noPad" => "nav.returnManual.launch",
                "padBlocked" => "nav.returnManual.walk",
                "launchHeight" => "nav.returnManual.high",
                "liftBudget" => "nav.returnManual.lift",
                "mounted" => "nav.returnManual.mounted",
                "launchTimeout" or "launchDrift" => "nav.returnManual.takeoff",
                "fence" or "approach" or "verticalClearance" => "nav.returnManual.clearance",
                "location" => "nav.returnManual.location",
                _ => "nav.returnManual"
            },
            Prediction = null,
            RejoinHeight = TargetZ,
            RejoinAreas = areas,
            Rejoin = Point is { } q ? run.Live.Pose is { } p ? [p, q] : [q] : null
        });
        double? distance = Point is { } point && run.Live.Pose is { } here ? _terrain.Distance(here, point) : null;
        run.Log.Add("nav.returnManual", $"reason={reason} XY={Point?.X:F1},{Point?.Y:F1} " +
            $"Z={TargetZ:F1} d={distance:F1} here={run.Live.Pose?.X:F1},{run.Live.Pose?.Y:F1} areas={areas?.Length / 2}");
        return Arrival.Review;
    }

    private ReturnLaunch LaunchAt(WorldPoint point, double target, long now) =>
        new(_terrain, _planner, _game.Speed, point, target, now);

    private Arrival Correct(WorldPoint here, double measured, double target, RunContext run, bool fine = false)
    {
        double hold = Altitude.Hold(_game.Speed, target - measured, run.NowMs, fine);
        if (!double.IsFinite(hold) || Math.Abs(hold) > 15) return Review(run, "liftBudget");
        if (hold != 0 && !_terrain.CanAdjust(here, measured, target) &&
            (Point is not { } anchor || _terrain.Distance(here, anchor) > 4 ||
                !_terrain.Approach(here, anchor, target, measured)))
            return Review(run, "verticalClearance");
        run.Log.Add("nav.correctZ", $"Z={measured:F1} -> {target:F1} hold={hold:F2}s speed={_game.Speed.Effective(run.NowMs):F0} " +
            $"panel={_game.Speed.Estimate?.Panel.ToString() ?? "fallback"}");
        _correctionPoint = here;
        _correctedZ = hold == 0 ? measured : target;
        if (hold != 0) _correction.Start(hold);
        _settleUntil = 0;
        return Arrival.Approaching;
    }

    // Consume a stationary measurement once, only at the location where it was taken.
    internal double? TakeSample(WorldPoint here, Scene scene, RunContext run)
    {
        if (_sample is not { } pin) return null;
        _sample = null;
        bool valid = scene.Flying && _game.Foreground && _terrain.Distance(here, pin.Player) <= 2.5;
        long at = run.NowMs;
        run.Log.Add(valid ? "nav.pinMeasured" : "nav.pinMiss",
            $"valid={valid} air={scene.Flying} XY={here.X:F1},{here.Y:F1} sample={pin.Player.X:F1},{pin.Player.Y:F1} Z={pin.Measured:F2} inPlace={pin.InPlace} lastRangeMs={pin.RangeMs} decisionMs={at}");
        if (valid)
        {
            var observation = run.Live.Height ?? new HeightObservation("flight", at);
            run.Update(run.Live with { Height = observation with { MeasuredZ = pin.Measured, MeasuredMs = at } });
        }
        return valid ? pin.Measured : null;
    }

    internal async ValueTask<Arrival> Advance(Frame frame, Scene scene, WorldPoint here,
        RunContext run, CancellationToken token)
    {
        long now = run.NowMs;
        if (!_game.Foreground || scene.InCombat)
        {
            // Background input and combat observations can still reach this path on a mixed line.
            // Never resume a timed correction against an old position or an interrupted pulse.
            _movement.Halt(run, false, releaseAll: _correctedZ.HasValue);
            Interrupt(run);
            run.Status(scene.InCombat ? "session.battle" : "device.focus");
            return Arrival.Approaching;
        }
        if (_correctedZ is { } corrected)
        {
            if (!scene.Flying || _terrain.Distance(here, _correctionPoint!.Value) > 3)
            {
                run.Release();
                Interrupt(run);
                return Review(run, "correctionInterrupted");
            }
            if (_correction.Pending)
            {
                int ms = _correction.Pulse(now);
                if (ms > 0)
                {
                    run.Send(new(InputKind.Hold, _game.Settings.Bindings[_correction.Ascending ? "jump" : "descend"], ms));
                    run.Status("nav.correctZ");
                    return Arrival.Approaching;
                }
                _settleUntil = now + 400;
            }
            if (now < _settleUntil || frame.CapturedMs < _settleUntil) return Arrival.Approaching;
            _correctedZ = null;
            // The jump from water can be short. Never consume the estimated lift
            // as a measured return or repeat the check after the final correction.
            if (_verifyWater)
            {
                _verifyWater = false;
                return Measure(here, run) ? Arrival.Approaching : Review(run, "pinUnavailable");
            }
            _returnZ = corrected;
        }
        if (_sample is { } sample)
        {
            if (TakeSample(here, scene, run) is not double measured) return Review(run, "sampleMoved");
            return TargetZ is double z ? Correct(here, measured, z, run, _launch is { Water: true } && sample.InPlace)
                : Review(run, "noDatum");
        }
        var point = Point!.Value;
        if (_stableSince == 0)
        {
            _stableSince = now;
            run.Update(run.Live with { Rejoin = [here, point], RejoinHeight = TargetZ, RejoinAreas = null, Status = "nav.returnPoint" });
            run.Log.Add("nav.returnPoint", $"air={scene.Flying} distance={_terrain.Distance(here, point):F1}m Z={TargetZ:F1} pin={_game.Pin != null}");
        }
        if (now - _stableSince < 550)
        {
            run.Status("nav.checkFlight");
            return Arrival.Approaching;
        }
        double distance = _terrain.Distance(here, point);
        if (_manual && scene.Flying && distance <= 4 && _planner.Clear(here, point)) return Joined(run);
        _manual = false;
        if (_missedReading) return Review(run, "pinMiss");
        if (distance > ReturnLaunch.MaxDistance) return Review(run, "tooFar");
        if ((scene.Flying || _relaunchAt != 0 || _returnZ != null) && !_planner.Clear(here, point)) return Review(run, "fence");
        if (TargetZ is not { } target) return Review(run, "noDatum");
        if (_returnZ is { } height)
        {
            if (!scene.Flying) return Review(run, "flightLost");
            if (distance <= 3) return Joined(run);
            if (!_terrain.Approach(here, point, height)) return Review(run, "approach");
            var back = new Waypoint(point.X, point.Y, Radius: 3 * _terrain.UnitsPerMeter, Travel: Travel.Air);
            var drive = _movement.Advance(frame, scene, back, here, false, run, token);
            return drive is DriveResult.Moving or DriveResult.Arrived ? Arrival.Approaching : Review(run, drive.ToString());
        }
        if (_relaunchAt != 0)
        {
            if (!scene.Flying) return now - _relaunchAt < 3500 ? Arrival.Approaching : Review(run, "launchTimeout");
            if (_terrain.Distance(here, _liftPoint!.Value) > 3) return Review(run, "launchDrift");
            _game.Speed.Launch(_relaunchAt);
            _relaunchAt = 0;
            _verifyWater = _launch!.Water;
            return Correct(here, _launch.Height + Altitude.TakeoffHeight, target, run);
        }
        if (scene.Flying)
        {
            if (distance > 3 && !_terrain.Approach(here, point, target)) return Review(run, "approach");
            return Measure(here, run) ? Arrival.Approaching : Review(run, "pinUnavailable");
        }
        if (now - _stableSince < 1800) return Arrival.Approaching;
        if (scene.Mounted)
        {
            if (_dismountAt == 0)
            {
                _movement.Halt(run, true, releaseAll: true);
                _game.Key(run, scene, "mount", 650);
                _dismountAt = now;
                run.Status("nav.returnDismount");
            }
            return now - _dismountAt < 2500 ? Arrival.Approaching : Review(run, "mounted");
        }

        var terrain = _terrain;
        var launch = LaunchAt(point, target, now);
        if (_liftPoint == null && launch.Check(here, out _) is { } reason)
        {
            _liftPoint = launch.Nearby(here, token);
            if (_liftPoint == null) return Review(run, reason);
            run.Log.Add("nav.returnWalk", $"reason={reason} pad={_liftPoint.Value.X:F1},{_liftPoint.Value.Y:F1}");
        }
        if (_liftPoint is { } pad && terrain.Distance(here, pad) > 1)
        {
            _padFix = null;
            if (!terrain.Walk(here, pad) || !_planner.Clear(here, pad)) return Review(run, "padBlocked");
            var walk = _movement.Advance(frame, scene, new(pad.X, pad.Y, Radius: terrain.UnitsPerMeter), here, false, run, token);
            run.Status("nav.returnWalk");
            return walk == DriveResult.Moving ? Arrival.Approaching : Review(run, "padBlocked");
        }
        _movement.Halt(run, true);
        _movement.Reset();
        if (!StablePosition(here, frame.CapturedMs)) return Arrival.Approaching;
        if (launch.Check(here, out var surface) is { } failure) return Review(run, failure);
        _liftPoint = here;
        _launch = surface!;
        run.Log.Add("nav.returnLaunch", $"XY={here.X:F1},{here.Y:F1} ground={_launch.Height:F1} water={_launch.Water} target={target:F1}");
        run.Status("nav.returnLaunch");
        _relaunchAt = now;
        await TakeoffTiming.LaunchAsync(_game, frame, scene, run, token).ConfigureAwait(false);
        return Arrival.Approaching;
    }

    private bool StablePosition(WorldPoint here, long capturedMs)
    {
        if (_padFix == null || _terrain.Distance(_padFix.Value, here) > .8)
        {
            _padFix = here;
            _padSince = capturedMs;
        }
        return capturedMs - _padSince >= 400;
    }

    private Arrival Joined(RunContext run)
    {
        _movement.Halt(run, true);
        _movement.Reset(newTarget: true);
        _movement.Returning = false;
        Actual = _manual ? null : _returnZ;
        string mode = _manual ? "manual" : _launch == null ? "air" : _launch.Water ? "water" : "ground";
        run.Log.Add("nav.returned", $"point={run.Live.GoalIndex+1} mode={mode} Z={Actual:F1} target={TargetZ:F1}");
        _manual = false;
        Point = null;
        TargetZ = null;
        Interrupt(null);
        run.Update(run.Live with { Rejoin = null, RejoinHeight = null, RejoinAreas = null, Prediction = null, Status = "nav.returned" });
        return Arrival.Confirmed;
    }
}
