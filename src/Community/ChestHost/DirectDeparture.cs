using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    // The visit has already been recorded. Keep the old reference for locating,
    // while _index points to the next chest, including during a launch retry.
    private sealed class LaunchShift(WorldPoint origin, WorldPoint goal, string? failure, long until)
    {
        public readonly WorldPoint Origin = origin;
        public WorldPoint Goal = goal;
        public readonly string? Failure = failure;
        public readonly long Until = until;
        public WorldPoint? Last;
        public bool Changed;
        public int Steps, Turns;
    }

    private LaunchShift? _shift;
    private bool _shiftRetried, _shiftMoved;

    private bool BeginShift(RunContext run, string? failure)
    {
        if (!_canLink || _index <= 0 || _index >= Count || _hint is not { } from ||
            stops[_index].Cave || stops[_index - 1] is not { Cave: false, Walk: null } prior) return false;
        if (tour.NearbyLaunch(prior, from, failure != null) is not { } goal) return false;
        if (failure != null)
        {
            _shiftRetried = true;
            game.Reset();
        }
        game.Spatial.Attach(null);
        _travel = null;
        bridge.SetHandoffActive(true);
        _position = from;
        ResetApproach();
        _ready = _nextFix = run.NowMs;
        _deadline = _ready + 150000;
        _shift = new(from, goal, failure, _ready + 6000);
        run.Stage("dailyChests.transit", $"direct id={prior.Id} launchShift={failure ?? "clearance"} from={from} goal={goal} room={tour.LaunchRoom(prior, from)}");
        return true;
    }

    private StepResult ShiftLaunch(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        var shift = _shift!;
        var prior = stops[_index - 1];
        if (scene.Page != "ap.world" || scene.Overlay != null || scene.InCombat ||
            frame.CapturedMs < _ready || run.NowMs < _ready ||
            ChestPerceptionEngine.DetectBossHpBar(frame, vision.BossBar).Hit) return StepResult.Continue;
        if (frame.CaptureId != _source)
        {
            _source = frame.CaptureId;
            _sequence = _stamp = -1;
            _course.Reset(false);
            _fixes.Clear();
            _nextFix = 0;
        }
        if (frame.CapturedMs <= _stamp || frame.Sequence > 0 && frame.Sequence <= _sequence)
            return StepResult.Continue;
        _sequence = frame.Sequence;
        _stamp = frame.CapturedMs;
        if (!Locate(frame, scene, run, cancel)) return StepResult.Continue;
        if (atlas.DistanceMeters(_position, shift.Origin) > 4.5 || _distance > 7 ||
            tour.Ground(prior, _position) is not double floor) return EndShift(run, "drift", null);
        if (scene.Flying && !_airborne)
        {
            // A delayed launch confirmation wins over the proposed walk.
            _knownZ = floor + FlightSpeed.GroundRise;
            return EndShift(run, "airborne", scene);
        }
        double gap = atlas.DistanceMeters(_position, shift.Goal);
        int room = tour.LaunchRoom(prior, _position);
        if (gap <= .45 && room >= 12 || room >= 30 && atlas.DistanceMeters(_position, shift.Origin) >= .85)
            return EndShift(run, "ready", scene);
        if (shift.Steps >= 4 || shift.Turns >= 6) return EndShift(run, "limit", scene);
        if (gap < .35 || shift.Last is { } last && atlas.DistanceMeters(last, _position) < .18 ||
            !tour.CanStepOut(prior, _position, shift.Goal))
        {
            if (shift.Changed || tour.NearbyLaunch(prior, _position, true, shift.Goal) is not { } alternative ||
                atlas.DistanceMeters(alternative, shift.Origin) > 4)
                return EndShift(run, "blocked", scene);
            shift.Goal = alternative;
            shift.Changed = true;
            shift.Last = null;
            gap = atlas.DistanceMeters(_position, alternative);
        }
        var cone = game.Locator?.ReadCamera(frame, scene, _position, run.Live.Confidence);
        var camera = _course.Observe(cone, null, null, frame.CapturedMs, scene.Flying)
            ?? scene.CameraDeg ?? game.FarmCamera(frame, scene, _position, run.Live.Confidence);
        cancel.ThrowIfCancellationRequested();
        if (camera == null || !game.IsCurrent(frame)) return StepResult.Continue;
        if (_course.Angle == null) _course.Seed(camera.Value, frame.CapturedMs);
        double turn = Geometry.Turn(camera.Value, Geometry.Bearing(_position, shift.Goal));
        if (Math.Abs(turn) > 10)
        {
            shift.Turns++;
            game.TurnToward(run, scene, turn, options.TurnSettleMs, _course);
            _ready = run.NowMs + options.TurnSettleMs;
            return StepResult.Continue;
        }
        double speed = scene.Mounted || scene.Flying ? game.ForwardFlightRate(run.NowMs) : options.WalkMetersPerSecond;
        int ms = Math.Clamp((int)Math.Round(850 * gap / speed), 40, scene.Mounted || scene.Flying ? 110 : 235);
        var to = Geometry.Offset(_position, camera.Value, speed * ms * atlas.UnitsPerMeter / 1000);
        if (!tour.CanStepOut(prior, _position, to)) return EndShift(run, "edge", scene);
        shift.Last = _position;
        run.Log.Add("dailyChests.transit", $"direct id={prior.Id} exitStep={++shift.Steps} gap={gap:F2} ms={ms} room={room}");
        Key(run, "forward", ms, 210);
        return StepResult.Continue;
    }

    private StepResult EndShift(RunContext run, string result, Scene? scene)
    {
        var shift = _shift!;
        var prior = stops[_index - 1];
        _shift = null;
        bridge.SetHandoffActive(false);
        run.Release();
        double moved = atlas.DistanceMeters(_position, shift.Origin);
        bool measured = scene != null && _stablePosition;
        run.Log.Add("dailyChests.transit", $"direct id={prior.Id} launchShiftEnd={result} moved={moved:F2} measured={measured} xy={_position}");
        if (shift.Failure != null && (!measured || !scene!.Flying &&
            (moved < .65 || tour.LaunchRoom(prior, _position) < 0))) return Blocked(run, shift.Failure);
        if (measured)
        {
            _hint = _position;
            _airborne = scene!.Flying;
            if (!_airborne) _knownZ = tour.Ground(prior, _position)!.Value;
            _shiftMoved |= moved >= .65;
        }
        else if (shift.Steps > 0 || result == "drift")
        {
            _canLink = false;
            _hint = null;
        }
        return StepResult.Continue;
    }
}
