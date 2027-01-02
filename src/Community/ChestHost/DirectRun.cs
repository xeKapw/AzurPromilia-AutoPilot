using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    private ChestLeg _leg = null!;
    private IRouteTravel? _travel;
    private Positioning? _walk;
    private WorldPoint? _hint;
    private WorldPoint? _failedPad;
    private Task? _record;
    private int _index, _wp, _inboundIndex, _missed, _walkIndex, _walkDrops;
    private long _deadline, _walkReady;
    private bool _assigned, _onSite, _retry, _canLink, _airborne;
    private double _knownZ;
    private bool _verifyDeparture;
    private bool _approachConfirmed;
    private TimedFlight? FinalDrop => tour.Routine?.DirectDescent == true && _travel is TimedFlight flight &&
        !stops[_index].Cave && _wp == _leg.Route.Points.Length - 1 ? flight : null;
    private readonly BossEscapeGuard _transitBoss = new();

    public Action<ChestVisit[]>? Recorded { get; init; }
    public string Label => "task.dailyChests";
    public int Count => stops.Length;
    public string MapId => atlas.Id;
    public bool RouteBoundary => _record == null && _travel == null && _walk == null && !_onSite && _shift == null;
    public bool ResumeAfterTakeover => true;

    public void Reset(long releasedAt)
    {
        game.Reset();
        game.Spatial.Attach(null);
        bridge.SetHandoffActive(false);
        _travel = null;
        _walk = null;
        _onSite = _canLink = false;
        _shift = null;
        _shiftRetried = _shiftMoved = false;
        _hint = null;
    }

    public void Resume(long releasedAt)
    {
        _inbound = null;
        _dropView = null;
        if (_travel == null || _onSite) { Reset(releasedAt); return; }
        if (FinalDrop is { } drop)
        {
            if (_assigned && drop.InterruptFinalHeight(releasedAt)) _assigned = false;
            _fixes.Clear();
            _overLidAt = null;
            _start = _ready = releasedAt;
            _z = drop.EstimatedZ ?? _z;
        }
        _travel.Resume(releasedAt, _hint, _assigned);
        _deadline = releasedAt + 150000;
    }

    private void Depart(RunContext run, ChestStop stop)
    {
        _inbound = null;
        _dropView = null;
        game.Spatial.Attach(null);
        _wp = _walkIndex = _walkDrops = 0;
        _walkReady = 0;
        _assigned = _approachConfirmed = false;
        _transitBoss.Reset();
        _leg = !_retry && stop.Leg.Connected && _canLink && _hint is { } from
            ? tour.Continue(stop, from, _knownZ, _airborne,
                tour.DepartureExit(stops[_index - 1], from, _knownZ, _airborne, _shiftMoved)) : stop.Rescue;
        if (!_leg.Connected) _hint = null;
        var first = _leg.Route.Points[0];
        bool local = _leg.Connected && _hint.HasValue && first.Teleport == null && stop.Walk == null;
        _deadline = run.NowMs + 150000;
        if (stop.Walk == null)
        {
            var points = _leg.Route.Points;
            int approach = _inboundIndex = ChestRequest.InboundIndex(points);
            int lead = tour.Limit("brakeLeadCm", 0);
            bool align = lead > 0 && !stop.Cave &&
                approach > 0 && points[approach] is { Kind: WaypointKind.Stop, Travel: Travel.Air, AltitudeSeconds: 0 } &&
                tour.LandingSurface(stop, points[approach].Position);
            _travel = RouteMovement.Depart(game, atlas, _leg.Route, _leg.Origin, align
                ? (index, here) => index == approach && ChestRequest.InboundBrake(points[index - 1].Position,
                    points[index].Position, here, points[index].Radius, atlas.UnitsPerMeter, lead) : null,
                verifyDepartureHeight: _leg.Connected && _airborne && _verifyDeparture,
                preferLocalDeparture: local);
        }
        else
        {
            _walk = new(game);
            _walk.Reset(first.Teleport, departure: first, requireTeleport: true);
        }
        run.Stage(run.Live with { ActiveLine = stop.Id, Status = "dailyChests.transit", GoalIndex = _index,
            Target = first.Position, Pose = _hint, Prediction = null, Rejoin = null },
            $"direct id={stop.Id} link={_leg.Connected} retry={_retry} from={first.Position} via={_leg.Route.Points.Length} approach={_leg.ApproachFrom ?? "auto"} positioning={(local ? "mini" : "map")}");
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (_record is { } save)
        {
            if (!save.IsCompleted) return StepResult.Continue;
            _record = null;
            await save.ConfigureAwait(false);
            Recorded?.Invoke(tour.History);
        }
        if (_index >= Count)
        {
            run.Submit(DailyChestsActivity.Spec, OutputField.Skipped, _missed);
            return _missed == 0 ? StepResult.Done : _missed == Count ? StepResult.Unavailable : StepResult.Partial;
        }
        if (!tour.Current) { run.Release(); return run.Unavailable("community.expired"); }
        var stop = stops[_index];
        if (_shift is { } pending && run.NowMs >= pending.Until)
            return EndShift(run, "timeout", null);
        if (RouteBoundary) Depart(run, stop);
        if (run.NowMs >= _deadline)
            return _onSite ? Complete(run, new(ChestOutcomeStatus.Review, RecoveryHint.NearPointMounted,
                "direct_timeout") { Detected = _presses > _blindAttempts }, null) : Blocked(run, "direct_travel_timeout");
        if (!_onSite && _travel != null)
        {
            if (_wp > 0 && frame != null && game.IsCurrent(frame) &&
                _transitBoss.Observe(frame.CaptureId, frame.Sequence,
                    ChestPerceptionEngine.DetectBossHpBar(frame, vision.BossBar).Hit, vision.BossBar))
                return Complete(run, BossEscapeGuard.Escape(0).Outcome!, null);
            var points = _leg.Route.Points;
            if (!_assigned)
            {
                if (FinalDrop is { } drop)
                    return await PrepareDrop(frame, run, drop, points[^1], cancel).ConfigureAwait(false);
                _travel.Target(_wp, _hint, _wp > 0, _wp == points.Length - 1);
                _assigned = true;
                run.Update(run.Live with { Target = points[_wp].Position });
            }
            var arrival = await _travel.AdvanceAsync(frame, run, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (game.BlockedReason is { } problem) return run.Unavailable(problem);
            if (_wp >= _inboundIndex && frame != null && UseAxes)
                ObserveInbound(frame, run.Live);
            if (arrival == Arrival.Approaching)
            {
                if (!_partialDrop && FinalDrop is { } descent) CheckDropDrift(frame, run, descent);
                return StepResult.Continue;
            }
            if (arrival == Arrival.Review) return StepResult.Review;
            if (arrival != Arrival.Confirmed)
            {
                if (_wp == points.Length - 1 && run.FailureReason == "nav.flightLost" &&
                    run.Live.Spatial is { Flying: false } fix && fix.CapturedMs == frame?.CapturedMs &&
                    atlas.DistanceMeters(fix.Position, stop.At) <= 3.2) return Arrive(run, fix.Position);
                return Blocked(run, run.FailureReason);
            }
            _hint = run.Live.Pose;
            _assigned = false;
            if (_partialDrop && FinalDrop is { } stage)
            {
                // This stop is still above the lid. Keep the waypoint and all
                // correction counts until precise XY authorizes the actual drop.
                RecheckDrop(stage, run.NowMs);
                return StepResult.Continue;
            }
            if (++_wp < points.Length)
            {
                if (FinalDrop != null)
                {
                    Begin(stop.Spec, _hint ?? points[^2].Position, run.NowMs);
                    _ready += 120;
                }
                return StepResult.Continue;
            }
            _approachConfirmed = true;
            return Arrive(run, _hint ?? points[^1].Position);
        }
        if (frame == null) return StepResult.Continue;
        if (_onSite && _measuringAt is long started && _travel is TimedFlight flight)
        {
            if (await flight.ReadHandoffHeight(frame, run, cancel).ConfigureAwait(false))
            {
                _measureMs = run.NowMs - started;
                _measuringAt = null;
                _samplePending = true;
                _fixes.Clear();
                _inbound = null;
                _course.Reset(false);
                _stablePosition = false;
            }
            if (game.BlockedReason is { } problem) return run.Unavailable(problem);
            return StepResult.Continue;
        }
        bridge.Clear();
        var scene = await game.ObserveAsync(frame, run, cancel, position: _walkReady == 0 ? _walk : null).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (game.BlockedReason is { } blocked) return run.Unavailable(blocked);
        if (scene == null) bridge.TryConsume(frame, out scene);
        if (scene == null || scene.FrameId != frame.Sequence || !game.IsCurrent(frame)) return StepResult.Continue;
        if (_shift != null) return ShiftLaunch(frame, scene, run, cancel);
        if (!_onSite) return Walk(frame, scene, run, cancel);
        var result = await Interact(frame, scene, run, cancel).ConfigureAwait(false);
        run.Status(result.StatusKey);
        if (!result.Finished) return StepResult.Continue;
        return Complete(run, result.Outcome!, scene);
    }

    private StepResult Walk(Frame frame, Scene scene, RunContext run, CancellationToken token)
    {
        var walk = stops[_index].Walk!;
        if (_walkReady == 0)
        {
            var state = _walk!.Observe(frame, scene, run, token);
            if (state == LocationState.Unavailable) return Blocked(run, "nav.unavailable");
            if (state == LocationState.Measured) _walkReady = run.NowMs + walk.SettleAfterTeleportMs;
            return StepResult.Continue;
        }
        if (frame.CapturedMs < _walkReady || scene.Page != "ap.world" || scene.Overlay != null) return StepResult.Continue;
        if (scene.Flying || scene.Mounted)
        {
            if (++_walkDrops > 2) return Blocked(run, "direct_dismount_failed");
            run.Send(new(InputKind.Tap, options.DismountKey, options.TapMs));
            _walkReady = run.NowMs + 1600;
        }
        else if (_walkIndex < walk.Steps.Length)
        {
            var step = walk.Steps[_walkIndex++];
            run.Send(new(InputKind.Hold, game.Settings.Bindings[step.Binding], step.DurationMs));
            _walkReady = run.NowMs + step.DurationMs + (_walkIndex == walk.Steps.Length ? walk.FinalSettleMs : 100);
        }
        else return Arrive(run, stops[_index].Spec.ViewpointPosition);
        return StepResult.Continue;
    }

    private StepResult Arrive(RunContext run, WorldPoint here)
    {
        run.Release();
        game.Spatial.Attach(null);
        bridge.SetHandoffActive(true);
        Begin(stops[_index].Spec, here, run.NowMs);
        _deadline = run.NowMs + 65000;
        _failedPad = null;
        _onSite = true;
        _ready += 180;
        return StepResult.Continue;
    }

    private StepResult Blocked(RunContext run, string reason)
    {
        run.Release();
        // A precise fix at the final drop proves the teleport departure worked.
        // Failure to step off the lid must not blacklist a shared starting pad.
        if (FinalDrop != null && reason is "direct_drop_alignment" or "direct_camera_lost")
            _failedPad = null;
        else if (_leg.Route.Points[0].Teleport is { } pad)
        {
            // A failed departure says nothing about the chest. Never advance through
            // the remaining list by repeatedly teleporting to the same broken start.
            if (_wp == 0 || _failedPad == pad)
                return run.Unavailable(reason.Length == 0 ? "nav.unavailable" : reason,
                    $"direct id={stops[_index].Id} halt=departure wp={_wp} pad={pad} expected={_leg.Route.Points[0].Position} measured={run.Live.Pose} radius={_leg.Route.Points[0].Radius}");
            _failedPad = pad;
        }
        bool launch = _wp == 0 && reason is ("nav.launchFailed" or "nav.stillMounted");
        var choices = tour.Routine?.Choices("blocked", _leg.Connected ? "connected" : "",
            _retry || _shiftRetried ? "retried" : "", launch ? "launch" : "") ?? ["rescue"];
        var action = "review";
        foreach (var choice in choices)
        {
            if (choice != "reposition") { action = choice; break; }
            if (launch && _leg.Connected && !_shiftRetried && !_retry && BeginShift(run, reason))
                return StepResult.Continue;
        }
        if (action == "stop") return run.Unavailable(reason.Length == 0 ? "nav.unavailable" : reason);
        if (!_retry && _leg.Connected && action == "rescue")
        {
            run.Log.Add("dailyChests.review", $"direct id={stops[_index].Id} rescue={reason}");
            _retry = true;
            Reset(run.NowMs);
            return StepResult.Continue;
        }
        return Complete(run, new(ChestOutcomeStatus.Review, RecoveryHint.NearPointMounted,
            reason.Length > 0 ? reason : "direct_blocked"), null);
    }

    private StepResult Complete(RunContext run, ChestOutcome outcome, Scene? scene)
    {
        run.Release();
        // Departure positioning and deadlines cannot revoke a verified pickup.
        if (_onSite && _earned is { } reward && !outcome.IsCollected)
        {
            outcome = ConfirmedReward(run.NowMs, reward);
            scene = null;
        }
        var stop = stops[_index];
        // One durable point at a time. No frame or run context crosses into the writer.
        // A stop must still persist an already confirmed reward.
        var loot = _onSite && _useLoot && _firstPress > 0 ? _loot : null;
        var materials = loot?.Items.Where(x => x.Kind != LootKind.Currency).ToArray();
        if (loot != null)
            run.Log.Add("dailyChests.interact", $"direct id={stop.Id} lootMs={run.NowMs - _firstPress} samples={loot.Samples} bursts={loot.Bursts} ocr={loot.Reads} limit={loot.Limit} totalOcrMs={loot.TotalReadMs} maxOcrMs={loot.MaxReadMs} items={loot.Items.Count} yuni={outcome.Reward?.YuniAmount}");
        _record = Task.Run(() => tour.Record(stop, outcome, materials));
        run.Stage(outcome.IsCollected ? "dailyChests.result" : "dailyChests.review",
            $"direct id={stop.Id} status={outcome.Status} reason={outcome.Reason}");
        bridge.SetHandoffActive(false);
        var ground = scene is { Flying: false } ? tour.Ground(stop, _position) : null;
        bool clearLaunch = ground is { } h && tour.ClearLaunch(_position, h);
        var next = tour.Routine?.Decide("after", outcome.IsCollected ? "confirmed" : "",
            _fighting ? "battle" : "", outcome.Status == ChestOutcomeStatus.Empty ? "empty" : "",
            outcome.Status == ChestOutcomeStatus.Review ? "review" : "");
        var following = _index + 1 < Count ? stops[_index + 1] : null;
        _canLink = following?.Leg.Connected == true && _stablePosition && next != "teleport" &&
            scene != null && outcome.Reason != BossEscapeGuard.Reason &&
            (!stop.ReverseEntry || clearLaunch || _approachConfirmed &&
                atlas.DistanceMeters(_position, _leg.Route.Points[^1].Position) <= 2.5) &&
            (ground.HasValue || scene.Flying && !_ground && _dismount == 0) &&
            atlas.DistanceMeters(_position, stop.At) < (_fighting && clearLaunch ? 7 : 4) &&
            (!_fighting || _combatFix && !scene.InCombat);
        _airborne = scene?.Flying == true;
        // A collected chest gives a local datum, not a new player XY. A blind
        // key, an empty site or a reward earned after moving in combat cannot.
        _knownZ = ground ?? _z;
        string source = ground.HasValue ? "ground" : "estimate";
        _verifyDeparture = false;
        if (_canLink && _airborne && !_fighting && !stop.Cave && tour.Routine is { DirectDescent: true } routine)
        {
            (_knownZ, source, bool uncertain) = ChestRequest.DepartureHeight(_z, stop.Spec.ChestPosition.Z,
                tour.Ground(stop, _position), outcome.IsCollected, _descents > 0 && _depthTried,
                _travel is TimedFlight { HandoffLiftGap: true });
            _verifyDeparture = uncertain && routine.VerifyDeparture && game.Settings.CalibrateFlight;
        }
        run.Log.Add("dailyChests.transit", $"direct id={stop.Id} continue={_canLink} ground={ground:F2} combatFix={_combatFix} distance={atlas.DistanceMeters(_position, stop.At):F2} next={following?.Id} exit={stop.Spec.ExitPolicy} departureZ={_knownZ:F2} source={source} verify={_verifyDeparture}");
        _hint = _canLink ? _position : null;
        _walk = null;
        _travel = null;
        _onSite = _retry = false;
        _shiftRetried = _shiftMoved = false;
        _index++;
        if (_canLink && next == "clearLaunch" && scene is { InCombat: false } &&
            (!_airborne || stop.Exit == null && !tour.ClearLaunch(_position, stop.Spec.ChestPosition.Z)))
            BeginShift(run, null);
        if (outcome.Status == ChestOutcomeStatus.Review) _missed++;
        run.Update(run.Live with { GoalIndex = _index, Target = null, ActiveLine = "",
            CompletedActions = run.Live.CompletedActions + (outcome.IsCollected ? 1 : 0) });
        return StepResult.Continue;
    }
}
