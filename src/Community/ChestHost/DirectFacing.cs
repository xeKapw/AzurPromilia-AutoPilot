using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    private SteeringView? _inbound;
    private (WorldPoint At, double? Arrow, double? Error, int Pulse, int Direction, long Start, double View)? _facingFrom;
    private (int Direction, double View)? _rearTap;
    private double? _stalledView;
    private (int Fan, int Depth, bool Other, string Reason)? _lastSkip;
    private int _turnsHere, _lastFacingFan;
    private bool _unverifiedPress, _triedOtherSide;
    private int _facingMs, _noTurnProgress, _spaces, _directDepth;
    // null is a discrete tap, zero holds the target axis, +/-1 rolls to adjacent keys.
    private int? _turnSign;
    private double _sweptDegrees;
    private double? _tapSpeed;
    private long _nextPromptRead, _promptAt;
    private double? _promptArrow;
    private int _returnMs;
    private bool _cloudView;
    private bool _returned;
    private bool UseAxes => tour.Limit("turnBudgetMs", 0) > 0;
    private bool VerifyFacing => UseAxes || tour.Limit("faceRetryMs", 0) > 0;
    private double? ArrowError { get; set; }
    private bool FacingConfirmed => ArrowError <= (UseAxes ? 25 : 20);

    private void ObserveInbound(Frame frame, ProgressView live)
    {
        if (live.Spatial is not { Flying: true, CourseDeg: double course, HeadingDeg: double arrow } fix ||
            fix.CapturedMs != frame.CapturedMs) return;
        _inbound = live.Steering is { Degrees: double view } steering && steering.CaptureId == frame.CaptureId &&
            fix.CapturedMs - steering.CapturedMs is >= 0 and <= 420 &&
            ChestRequest.InboundAgrees(view, course, arrow) ? steering : null;
    }

    // No mouse turn between braking and descent. Keep a verified flight view
    // through a false rear-facing cone, but never through a change of controls.
    private CameraBearing? ArrivalCone(Frame frame, Scene scene, CameraBearing? cone)
    {
        if (_inbound is not { Degrees: double view } prior) return cone;
        if (!_approachConfirmed || !scene.Mounted || _ground || prior.CaptureId != frame.CaptureId ||
            !ChestFlightMath.CanHoldStationaryHeading(prior.CapturedMs, frame.CapturedMs, options.StationaryHeadingHoldMs) ||
            _orientations == 0 && (ArrowError == null || scene.HeadingDeg is not double arrow ||
                Math.Abs(Geometry.Turn(view, arrow)) >= 22))
        {
            _inbound = null;
            return cone;
        }
        if (_course.Angle == null || _course.Age(frame.CapturedMs) > options.ConfirmedBearingTtlMs)
            _course.Seed(view, frame.CapturedMs);
        return cone is { } measured && Math.Abs(Geometry.Turn(view, measured.Angle)) > 90 ? null : cone;
    }

    private void ResetFacing()
    {
        _facingFrom = null;
        _rearTap = null;
        _stalledView = null;
        _lastSkip = null;
        _turnsHere = 0;
        _facingMs = _noTurnProgress = _spaces = 0;
        _turnSign = null;
        _directDepth = -1;
        _sweptDegrees = 0;
        _tapSpeed = ArrowError = _promptArrow = null;
        _returnMs = 0;
        _returned = false;
        _lastFacingFan = -1;
        _unverifiedPress = _triedOtherSide = false;
    }

    // While a short tap settles, read only the chest text and pickup rows.
    // A single passing hint can guide a short return but cannot authorize F.
    private void WatchPrompt(Frame frame, Scene scene, bool? visible = null)
    {
        if (!UseAxes || _facingFrom is not { Pulse: > 0 } from || _fan != 0 ||
            frame.CapturedMs < from.Start || frame.CapturedMs - from.Start > from.Pulse + 500 || _fighting || scene.InCombat) return;
        if (visible != true)
        {
            if (frame.CapturedMs < _nextPromptRead) return;
            _nextPromptRead = frame.CapturedMs + 40;
            if (_signals.Menu(frame, false, .78).Target.Rows == 0) return;
        }
        _sawChest = true;
        _promptAt = frame.CapturedMs;
        _promptArrow = scene.HeadingDeg;
    }

    // Only renew the current short hold from live feedback. No future keys
    // are queued, so loss of capture or a slow frame lets the hold expire.
    private void ContinueTurn(Frame frame, Scene scene, RunContext run, CancellationToken cancel, int sign)
    {
        if (_facingFrom is not { } start) { _turnSign = null; return; }
        long until = start.Start + start.Pulse;
        var prior = ApproachWindow.Keys(start.Direction);
        void Stop(string reason)
        {
            foreach (string key in prior) run.Send(new(InputKind.Release, game.Settings.Bindings[key]));
            int actual = (int)Math.Clamp(run.NowMs - start.Start, 1, start.Pulse);
            _facingMs -= start.Pulse - actual;
            _facingFrom = start with { Pulse = actual };
            _ready = start.Start + actual + 70;
            _turnSign = null;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} {(sign == 0 ? "point" : "roll")}=stop reason={reason} arrow={scene.HeadingDeg:F1} ms={actual} usedMs={_facingMs}");
        }

        WatchPrompt(frame, scene);
        if (_promptAt != 0) { Stop("prompt"); return; }
        if (run.NowMs >= until || !scene.Flying || scene.InCombat || scene.HeadingDeg is not double arrow)
        { Stop("feedback"); return; }
        if (frame.CapturedMs <= start.Start) return;
        int axis = sign == 0 ? start.Direction : ChestRequest.RollingAxis(start.View, arrow, sign, start.Direction);
        if (axis == start.Direction && until - run.NowMs > 80) return;
        var fix = game.Locator?.LocatePrecise(frame, scene, start.At, cancel);
        cancel.ThrowIfCancellationRequested();
        if (fix is not { Ambiguous: false, Position: { } at } || !game.IsCurrent(frame))
        { Stop("fix"); return; }
        double moved = atlas.DistanceMeters(start.At, at);
        double range = atlas.DistanceMeters(at, Target);
        double bearing = Geometry.Bearing(at, Target);
        double drift = Math.Abs(Geometry.Turn(Geometry.Bearing(start.At, Target), bearing));
        if (!ChestRequest.AcceptFix(fix.Score, moved, range) || moved > .45 || drift + _sweptDegrees >= 30)
        { Stop("drift"); return; }
        double delta = Geometry.Turn(arrow, bearing);
        double left = sign == 0 ? Math.Abs(delta) : sign * delta;
        if (left < -135 && start.Error >= 135) left += 360;
        int elapsed = (int)(run.NowMs - start.Start);
        if (left <= 30) { Stop("target"); return; }
        if (elapsed >= 220 && start.Error - left < 6 &&
            !(sign != 0 && _triedOtherSide && start.Arrow is double before && sign * Geometry.Turn(before, arrow) > 6))
        { Stop("stalled"); return; }
        int remaining = tour.Limit("turnBudgetMs", 0) - (_facingMs - start.Pulse) - elapsed;
        double direction = start.View + axis * 45;
        if (sign == 0 && Math.Abs(Geometry.Turn(direction, bearing)) > 25) { Stop("bearing"); return; }
        var tap = ChestRequest.AxisPulse(range, AxisSpeed(run.NowMs, axis), Math.Min(left, 180),
            1000 * moved / Math.Max(1, elapsed), tour.Limit("faceRetryMs", 120), remaining,
            false, true, axisError: Geometry.Turn(direction, bearing));
        bool air = tour.Routine?.DirectFacing == true || tour.AirTurnClear(stops[_index], at);
        if (!air && !Supported(tour.DropSupport(stops[_index], at))) { Stop("surface"); return; }
        int ms = TurnClearance(tap, at, direction, arrow, air);
        if (ms == 0 || run.NowMs >= until)
        { Stop("clearance"); return; }
        if (elapsed + ms == start.Pulse && axis == start.Direction) return;
        if (elapsed + ms < start.Pulse && axis == start.Direction) { Stop("clearance"); return; }
        var keys = ApproachWindow.Keys(axis);
        if (axis != start.Direction)
        {
            run.Send(new(InputKind.Release, game.Settings.Bindings[prior[0]]));
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} roll=switch from={prior[0]} to={keys[0]} arrow={arrow:F1} bearing={bearing:F1} moved={moved:F2} elapsed={elapsed}");
        }
        foreach (string key in keys) run.Send(new(InputKind.Hold, game.Settings.Bindings[key], ms));
        _facingMs += elapsed + ms - start.Pulse;
        _facingFrom = start with { Pulse = elapsed + ms, Direction = axis };
        _ready = start.Start + elapsed + ms + 70;
    }

    // Bound diagonal travel even on mounts that do not normalize the two axes.
    private double AxisSpeed(long now, int axis) =>
        game.ForwardFlightRate(now) * (axis % 2 == 0 ? 1 : Math.Sqrt(2));

    private int TurnClearance((int Ms, double Travel) tap, WorldPoint at, double axis, double? heading, bool open)
        => ChestRequest.SupportedTurn(tap, at, Target, atlas.UnitsPerMeter, axis, heading,
            p => open && tour.Routine?.DirectFacing == true || SafeSurface(p) || open && tour.AirTurnClear(stops[_index], p));

    // Called after a new three-fix window, before any menu action or subsequent descent.
    private void ObserveFacing(RunContext run, Scene scene)
    {
        double bearing = Geometry.Bearing(_position, Target);
        ArrowError = _distance > .25
            ? ChestRequest.FacingError(bearing, _fixes.ElementAt(1).Heading, scene.HeadingDeg) : null;
        _returnMs = 0;
        if (_facingFrom is not { } from) return;
        _facingFrom = null;
        _rearTap = null;
        double moved = atlas.DistanceMeters(from.At, _position);
        double? error = ArrowError;
        if (UseAxes)
        {
            _sweptDegrees += Math.Abs(Geometry.Turn(Geometry.Bearing(from.At, Target), bearing));
            _tapSpeed = from.Pulse > 0 ? 1000 * moved / from.Pulse : null;
            if (from.Pulse > 0)
            {
                _noTurnProgress = ChestRequest.TurnProgress(from.Error, error) ? 0 : _noTurnProgress + 1;
                if (_noTurnProgress == 1 && from.Arrow is double start && error.HasValue &&
                    scene.HeadingDeg is double end && ChestRequest.CrossedRear(start, end, Geometry.Bearing(from.At, Target), bearing))
                    _rearTap = (from.Direction, from.View);
                if (_noTurnProgress == 2) _stalledView = from.View;
            }
            if (!_returned && FacingConfirmed && moved <= .20 && from.Arrow is double before &&
                _promptArrow is double seen && scene.HeadingDeg is double after && run.NowMs - from.Start <= 850)
                _returnMs = ChestRequest.PromptReturn(before, seen, after, bearing, from.Pulse);
        }
        double? delta = from.Arrow is double a && scene.HeadingDeg is double b && error.HasValue
            ? Geometry.Turn(a, b) : null;
        int ms = Math.Abs(from.Pulse);
        long? promptMs = _promptAt == 0 ? null : _promptAt - from.Start;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} orient=check arrow={scene.HeadingDeg:F1} bearing={bearing:F1} error={error:F1} aligned={FacingConfirmed} moved={moved:F2} dist={_distance:F2} fan={_fan} descent={_descents} arc={_sweptDegrees:F1} stalled={_noTurnProgress} usedMs={_facingMs} keys={string.Join('+', ApproachWindow.Keys(from.Direction))} ms={ms} before={from.Arrow:F1} deltaDeg={delta:F1} degPerSec={delta * 1000 / ms:F0} promptMs={promptMs} promptArrow={_promptArrow:F1} checkMs={run.NowMs - from.Start}");
    }

    private HandoffStepResult? OrientMount(Scene scene, RunContext run, double camera, bool arrival = false)
    {
        if (!scene.Mounted || !_stablePosition || !_approachConfirmed || _ground || _fighting ||
            scene.InCombat || _interacting || _dismount != 0 || _fixes.Count != 3 ||
            _distance is < .85 or > 2.4 || !double.IsFinite(camera)) return null;
        double bearing = Geometry.Bearing(_position, Target);
        double? error = ArrowError;
        bool freeTurn = scene.Mounted && tour.Routine?.DirectFacing == true;
        bool alternate = freeTurn && !_triedOtherSide && _noTurnProgress > 0 && error > 25 &&
            scene.HeadingDeg.HasValue && _returnMs == 0;
        bool direct = arrival && UseAxes && !alternate;
        if (arrival && !alternate && (_directDepth == _descents || error == null ||
            (direct ? _noTurnProgress > 0 : _descents != 0))) return null;
        // Packages without faceRetryMs only request a brief W at the centre of the scan.
        if (!VerifyFacing && (!scene.Flying || _otherRows || _fan is not (0 or 3) ||
            _orientations >= (_fan == 0 ? 1 : 2) || Math.Abs(Geometry.Turn(camera, bearing)) > 10 ||
            error == null && !_turned)) return null;
        HandoffStepResult? Skip(string reason)
        {
            if (!VerifyFacing || _lastSkip == (_fan, _descents, _otherRows, reason)) return null;
            _lastSkip = (_fan, _descents, _otherRows, reason);
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} orient=skip reason={reason} arrow={scene.HeadingDeg:F1} camera={camera:F1} bearing={bearing:F1} error={error:F1} dist={_distance:F2} other={_otherRows} fan={_fan} descent={_descents}");
            return null;
        }
        if (FacingConfirmed && _returnMs == 0) return Skip("aligned");
        if (!freeTurn && !ChestRequest.WithinTurnHeight(_z, _spec.ChestPosition.Z,
                VerifyFacing ? tour.Ground(stops[_index], _position) : null)) return Skip("height");
        if (UseAxes && _sweptDegrees >= 35) return Skip("orbit");
        bool newView = _fan == 3 && _noTurnProgress == 2 && _stalledView is double prior &&
            Math.Abs(Geometry.Turn(prior, camera)) >= 22.5 && error.HasValue;
        if (UseAxes && _noTurnProgress >= 2 && !newView && !alternate) return Skip("no_progress");
        if (UseAxes && (_orientations >= 10 || _facingMs + 25 > tour.Limit("turnBudgetMs", 0))) return Skip("limit");
        if (VerifyFacing && !UseAxes && (_orientations >= 4 || _fan == 0 && _turnsHere >= 2 ||
            _fan != 0 && _lastFacingFan == _fan)) return Skip("limit");
        double? heading = UseAxes && error.HasValue ? scene.HeadingDeg : null;
        bool air = freeTurn || scene.Flying && heading.HasValue && tour.AirTurnClear(stops[_index], _position);
        if (!air && !Supported(tour.DropSupport(stops[_index], _position))) return Skip("support");
        bool live = _fan == 0 && _pressedAt == 0 && !_cloudView && scene.Flying && heading.HasValue;
        bool reverseRoll = alternate && live && error >= 135;
        bool roll = reverseRoll || !arrival && !alternate && live && (_noTurnProgress == 0 || _noTurnProgress == 1 && _directDepth >= 0) &&
            error >= 75 && Math.Abs(Geometry.Turn(camera, bearing)) <= 12;
        int sign = roll ? Math.Sign(Geometry.Turn(heading!.Value, bearing)) * (reverseRoll ? -1 : 1) : 0;
        int eighth = _returnMs != 0 && heading is double arrow
            ? ApproachWindow.Eighth(camera, arrow + Math.Sign(_returnMs) * 45)
            : roll ? ChestRequest.RollingAxis(camera, heading!.Value, sign)
            : alternate ? ChestRequest.AlternateAxis(camera, heading!.Value, bearing)
            : direct ? ApproachWindow.Eighth(camera, bearing)
            : ChestRequest.TurnAxis(camera, bearing, _boxOffset, heading, _rearTap);
        bool follow = _rearTap?.Direction == eighth;
        double axis = camera + 45 * eighth;
        double speed = AxisSpeed(run.NowMs, eighth);
        bool canBack = !arrival && _spaces < (UseAxes ? 2 : 1) && _fan == 0;
        int pulse;
        if (UseAxes)
        {
            var tap = ChestRequest.AxisPulse(_distance, speed, error, _tapSpeed, tour.Limit("faceRetryMs", 120),
                tour.Limit("turnBudgetMs", 0) - _facingMs, canBack, _turnsHere > 0, Math.Abs(_returnMs),
                Geometry.Turn(axis, bearing));
            if (tap.Ms < 0)
            {
                // Space is radial even when the next turning key is tangential.
                eighth = ApproachWindow.Eighth(camera, bearing);
                axis = camera + 45 * eighth;
                double radialSpeed = AxisSpeed(run.NowMs, eighth);
                tap.Ms = -Math.Min(-tap.Ms, (int)(1000 * tap.Travel / radialSpeed));
                if (tap.Ms > -25) return Skip("clearance");
            }
            if (tap.Ms == 0) return Skip(error == null ? "arrow" : "clearance");
            pulse = TurnClearance(tap, _position, axis, error >= 65 ? scene.HeadingDeg : null, air);
            if (pulse == 0) return Skip(freeTurn ? "clearance" : "surface");
        }
        else
        {
            bool Safe(double direction, double meters)
            {
                var to = Geometry.Offset(_position, direction, meters * atlas.UnitsPerMeter);
                return atlas.DistanceMeters(to, Target) is >= .85 and <= 2.4 &&
                    Geometry.Distance(Target, _position, to) >= .85 * atlas.UnitsPerMeter && SafeSurface(to);
            }
            int LegacyTap(bool back) => ChestRequest.TurnPulse(_distance, speed, error,
                tour.Limit("faceRetryMs", 0), _turnsHere > 0, back);
            pulse = LegacyTap(canBack);
            if (pulse < 0 && !Safe(axis + 180, -pulse * speed / 1000)) pulse = LegacyTap(false);
            if (pulse == 0) return Skip("clearance");
            if (pulse > 0 && !Safe(axis, pulse * speed / 1000)) return Skip("surface");
        }
        bool back = pulse < 0;
        if (back) _spaces++;
        else
        {
            if (alternate) _triedOtherSide = true;
            else if (arrival) _directDepth = _descents;
            _turned = false;
            _orientations++;
            _turnsHere++;
            _lastFacingFan = _fan;
            if (_blindAttempts > 0) _retryProbe = true;
        }
        int direction = eighth + (back ? 4 : 0);
        var keys = ApproachWindow.Keys(direction);
        int ms = Math.Abs(pulse);
        _lastSkip = null;
        if (_returnMs != 0)
        {
            _returned = true;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} orient=return promptArrow={_promptArrow:F1} arrow={heading:F1} requested={_returnMs} ms={ms}");
        }
        _promptArrow = null;
        _nextPromptRead = _promptAt = 0;
        _turnSign = !back && (roll || direct && live && error >= 65) ? sign : null;
        if (VerifyFacing) _facingFrom = (_position, heading, error, pulse, direction, run.NowMs, camera);
        _facingMs += ms;
        _checkFacing = true;
        _probe = false;
        _fixes.Clear();
        _stablePosition = false;
        string action = back ? "space" : alternate ? "alternate" : direct ? "direct" : "face";
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} orient={action} arrow={scene.HeadingDeg:F1} camera={camera:F1} bearing={bearing:F1} error={error:F1} dist={_distance:F2} ms={ms} keys={string.Join('+', keys)} other={_otherRows} fan={_fan} descent={_descents} arrival={arrival} box={_boxOffset != null} usedMs={_facingMs} inbound={_inbound?.Degrees:F1} follow={follow} stalled={_noTurnProgress}");
        foreach (var key in keys)
            run.Send(new(VerifyFacing && _turnSign == null ? InputKind.Tap : InputKind.Hold, game.Settings.Bindings[key], ms));
        _ready = run.NowMs + ms + (!UseAxes ? 180 : _cloudView ? 120 : 70);
        return Pending;
    }
}
