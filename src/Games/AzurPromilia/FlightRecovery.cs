using Apap.Core;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class GroundTravel
{
    private readonly FlightReturn? _return;
    private WorldPoint? _lastFlightFix;
    private bool _pinNeeded, _pinTried;

    private double? DepartureFloor(WorldPoint here, Waypoint target)
    {
        // Mixed commands remove the pin from the local takeoff to avoid a second teleport.
        var departure = Mixed && _index == 0 ? _route.Points[0] : target;
        return _departureFloor = _game.LaunchGround(here, _position.Teleported ? departure : null);
    }

    private void ResetHeight()
    {
        _launchGround = null;
        _height?.Reset();
    }

    private void LogHeight(RunContext run, string reason)
    {
        if (_height == null) return;
        var h = _height.Read(run.NowMs);
        string source = _game.Speed.Estimate == null ? "reference" : "estimate";
        run.Log.Add("nav.flightHeight", $"line={_route.Id} point={_index + 1} event={reason} mode={h.Mode} z={h.Z:F2} targetZ={_goalZ:F2} delta={h.DeltaZ:F2} speed={_game.Speed.Effective(run.NowMs):F0} speedSource={source} referenceSpeed={FlightSpeed.ReferencePanel}");
    }

    private void CancelPin()
    {
        _return?.Interrupt(null);
        _pinNeeded = false;
    }

    // The last measured XY and the altitude at key release belong to the interrupted
    // leg. Never replace them with the position reached during a second pause.
    public void Resume(long releasedAt, WorldPoint? checkpoint = null, bool targetSet = true)
    {
        if (targetSet && _return != null && _game.Settings.RejoinFlight &&
            (_target?.Travel == Travel.Air || _arrived || _finishAfterVertical || _descentStop != null) &&
            (_lastFlightFix ?? checkpoint) is { } point)
        {
            EndMovingHold(releasedAt);
            _vertical.Interrupt(releasedAt);
            double? level = _height?.Read(releasedAt).Z ??
                _plannedZ - _vertical.RemainingMeters;
            _return.Begin(point, level);
        }
        var ground = Mixed && !_route.Flight && _target?.Teleport == null ? Measured : null;
        Reobserve(releasedAt);
        if (_return?.Point is { } anchor) _position.ReacquireNear(anchor);
        else if (ground is { } measured) _position.ReacquireNear(measured);
    }

    private void PrepareBypass(Scene scene, RunContext run)
    {
        _movement.FlightZ = _movingUntil == 0 && _movingLimit == null && !OwesMovingHold &&
            !_vertical.Pending && _movement.LastClimb == null
            ? ReferenceZ(run.NowMs) : null;
        _movement.AllowClimb = _movement.FlightZ.HasValue && _return is { Retained: false } &&
            _game.Pin != null && _game.Settings.CalibrateFlight && _game.Foreground &&
            _game.Locator != null && !scene.InCombat;
    }

    private Arrival? RecoverEscape(WorldPoint here, Waypoint target, Scene scene, RunContext run, bool force = false)
    {
        if (_movement.LastClimb is not { } obstacle || _movement.Recovering) return null;
        if (!_game.Foreground || scene.InCombat) return Arrival.Approaching;
        var z = ReferenceZ(run.NowMs);
        if (!force && here.DistanceTo(target.Position) > target.Radius + _movement.Speed && z is double height &&
            _movement.Terrain!.SeekingPad(obstacle, here, height)) return null;
        _movement.Halt(run, true, releaseAll: true);
        _movement.Reset();
        _return!.Begin(here, z);
        run.Log.Add("nav.flightRemeasure", $"point={_index+1} target={z:F1}");
        return Arrival.Approaching;
    }

    private bool TryPin(WorldPoint here, Scene scene, RunContext run)
    {
        if (!_pinNeeded || _pinTried || _return is not { Retained: false } || !scene.Flying || scene.InCombat ||
            _movingUntil != 0 || !_game.Foreground || _game.Locator == null ||
            _game.Pin == null || _movement.Terrain!.Floor(here) == null) return false;
        _pinTried = true;
        if (!_return.Measure(here, run, _plannedZ, waitForClear: true)) return false;
        _wasControlling = false;
        return true;
    }

    private async ValueTask<Arrival?> RecoverFlight(Frame frame, Scene scene, WorldPoint here,
        RunContext run, CancellationToken token)
    {
        var recovery = _return!;
        if (recovery.Point == null)
        {
            if (scene.Flying) _lastFlightFix = here;
            if (recovery.TakeSample(here, scene, run) is not double z) return null;
            _height?.Launch(z, 0);
            _plannedZ = z;
            _checkedLeg = false;
            _movingLimit = null;
            LogHeight(run, "pin");
            return Arrival.Approaching;
        }
        var result = await recovery.Advance(frame, scene, here, run, token).ConfigureAwait(false);
        if (recovery.Pin != null) _wasControlling = false;
        if (result != Arrival.Confirmed) return result;
        _lastFlightFix = here;
        _checkedLeg = false;
        _movingLimit = null;
        if (Spatial && recovery.Actual is double level)
        {
            _height?.Launch(level, 0);
            if (!_vertical.Pending) _plannedZ = level;
        }
        return Arrival.Approaching;
    }
}
