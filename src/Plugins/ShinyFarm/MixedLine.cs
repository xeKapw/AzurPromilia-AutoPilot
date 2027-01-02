using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Farm;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.ShinyFarm;

// One session, one positioning history, one current input owner. A vertex on a search
// circuit is local to the station and never changes the authored line's goal counter.
internal sealed class MixedLine(GameSession game, Route route, AtlasInfo atlas, Positioning position,
    FarmEngine engine, Func<GameSession, Route, int, GroundTravel, SweepCircuit?, IActivity> station,
    StationCooldowns cooldowns, Action<WorldPoint, long> onCleared, (WorldPoint Pin, int Slots)? healing,
    bool lastLine) : IDisposable
{
    private readonly GroundTravel _ground = GroundTravel.ForMixed(game, atlas, route, position, air: false);
    private readonly GroundTravel _flight = GroundTravel.ForMixed(game, atlas, route, position, air: true);
    private (FarmAction Action, Waypoint Target)[] _commands = [];
    private GroundTravel? _moving;
    private SweepCircuit? _sweep;
    private (Waypoint Target, bool Scan)[] _stops = [];
    private int _nextStop;
    private IActivity? _normal;
    private int _cursor;
    private enum HomeLeg { None, Retry, Finish }
    private HomeLeg _home;
    private bool _started, _landing;
    private bool _returningToStart;
    private int _retriedIndex = -1, _realignedIndex = -1;
    public int UnverifiedBosses { get; private set; }
    public int Skipped { get; private set; }
    private bool _hadReady;
    private long? _refreshAt;
    private long? _resumeAt;
    private KiboSite? _boss;
    private BossMapCheck? _challenges;
    private WorldPoint? BossSite => _boss == null ? null : new(_boss.X, _boss.Y);
    private long _bossDue, _probeAt;
    private readonly RespawnView _respawnView = new();
    private bool _campLanding;
    private int _faceTurns;
    private bool _begun, _healing;
    private long _waitLeft, _waitFrom, _finishedFrame = -1;
    public int Reached { get; private set; }
    // A station can finish before a departure on the same point fails.
    public int VisitedThrough { get; private set; } = engine.SkipStations;
    public bool Departed { get; private set; }

    private bool SkipBoss(RunContext run, Waypoint point)
    {
        _boss = cooldowns.ShinyBoss(point);
        _challenges = _boss == null ? null : new(_boss);
        if (_boss == null)
        {
            if (point.Station is { Mode: "boss", Combat: "s" }) run.Stage("farm.noBoss", $"#{Reached + 1}");
            return false;
        }
        string subject = FarmStation.BossSubject(route.MapId, _boss.Id);
        var now = DateTimeOffset.Now;
        var prior = run.Journal.Completions(subject, GameDay.Of(now));
        int today = prior.Count;
        run.Stage("farm.boundBoss", $"#{Reached + 1} · {_boss.Label} · {today}");
        bool full = point.Station!.DailyFull(today);
        if (!full && run.CompletedHere(run.Live.GoalIndex, subject) < point.Station.BossCampKills)
        {
            long left = prior.LastMs + (long)(point.Station.BossRespawnS * 1000) - now.ToUnixTimeMilliseconds();
            if (left > 0) _bossDue = run.NowMs + left;
            return false;
        }
        run.Stage(full ? "farm.dailyFull" : "farm.campDone", $"{subject} · {today}");
        return true;
    }

    private bool RecordBoss(RunContext run)
    {
        if (_boss == null) return false;
        if (!engine.BossUnconfirmed && engine.BossFinish == null) return false;
        var point = route.Points[Reached];
        string subject = FarmStation.BossSubject(route.MapId, _boss.Id);
        if (engine.BossFinish is not { } fix ||
            !cooldowns.AtBoss(point, _boss, fix.Hit) || !cooldowns.AtBoss(point, _boss, fix.End))
        {
            UnverifiedBosses++;
            _refreshAt = null;
            game.Farming.UnverifiedBoss(point, subject, "s");
            if (!engine.BossUnconfirmed) run.Stage("farm.bossUnconfirmed", $"#{Reached + 1} position");
            return true;
        }
        if (run.CompletedHere(run.Live.GoalIndex, subject) >= point.Station!.BossCampKills) return true;
        var time = DateTimeOffset.Now;
        int today = run.CompleteAction(run.Live.GoalIndex, subject, time);
        game.Farming.Boss(point, subject, time, "s", (long)(point.Station.BossRespawnS * 1000));
        run.Journal.NoteCleared(FarmBatch.Id, route.Id, point.Position, run.Id);
        if (_challenges?.Exhausted != true && !point.Station.DailyFull(today) &&
            run.CompletedHere(run.Live.GoalIndex, subject) < point.Station.BossCampKills)
            _bossDue = run.NowMs + (long)(point.Station.BossRespawnS * 1000);
        run.Stage("farmShiny.bossKill", $"#{Reached + 1} · {_boss.Label} · {today}");
        return true;
    }

    private void RecordRefresh(RunContext run, long at)
    {
        var anchor = route.Points[Reached];
        long now = run.NowMs;
        if (cooldowns.Ordinary(anchor)) game.Farming.Cleared();
        long until = cooldowns.Start(route, anchor, run.Id, at, now);
        if (until == 0) return;
        if (anchor.Station!.Combat == "s") run.Journal.NoteCleared(FarmBatch.Id, route.Id, anchor.Position, run.Id);
        game.Farming.Leave(true, until - now);
        var key = anchor.Station.Combat == "normal" ? "farm.normalCooldown" : "farm.sCooldown";
        run.Stage(key, $"#{Reached + 1} {anchor.PointId} · {(until - now + 999) / 1000}s");
        run.Journal.NoteCooldown(FarmBatch.Id, route.Id, anchor.Position, key);
        onCleared(anchor.Position, until);
    }

    public async ValueTask<FarmStep> Step(Frame? frame, RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (frame != null && frame.Sequence == _finishedFrame) return FarmStep.Running;
        if (!_begun)
        {
            _begun = true;
            game.ConfigureMixedRecovery(route, run);
            if (healing is { } trip)
            {
                _healing = true;
                var start = route.Points[0];
                game.StartHealing(position, trip.Pin, trip.Slots, run,
                    trip.Pin == start.Teleport && string.IsNullOrWhiteSpace(start.BossName) ? start : null);
            }
        }
        if (_healing)
        {
            int revivals = game.Revivals;
            var step = await game.HealAsync(position, frame, run, cancel).ConfigureAwait(false);
            if (engine.Shiny != null) return FarmStep.Shiny;
            if (game.Revivals != revivals) return FarmStep.RestartLine;
            if (step == StepResult.Review) return FarmStep.Review;
            if (step == StepResult.Continue) return FarmStep.Running;
            if (step != StepResult.Done) return FarmStep.Failed;
            _healing = false;
            _finishedFrame = frame?.Sequence ?? -1;
            return FarmStep.Running;
        }
        if (_commands.Length == 0)
        {
            if (Reached == 0) _hadReady = cooldowns.HasReady(route, run.NowMs);
            bool replay = Reached < VisitedThrough;
            _sweep = replay ? null : NewCircuit();
            _commands = [.. MixedRoute.Commands(route, Reached, skipStation: replay, healedAt: healing?.Pin, circuit: _sweep)];
            _cursor = 0;
        }
        var (action, point) = _commands[_cursor];
        if (!_started && action.Kind == "s" && _challenges is { Pending: true, Reviewing: false } baseline)
        {
            int revivals = game.Revivals;
            var check = await baseline.StepAsync(game, frame, run, cancel).ConfigureAwait(false);
            if (Recovery(run, revivals, action.Kind) is { } recovery) return recovery;
            if (check == ChallengeResult.Interrupted) return FarmStep.Review;
            if (check == ChallengeResult.Exhausted)
            {
                _bossDue = 0;
                run.Stage("farm.dailyFull", _boss!.Label);
                return FinishCommand(frame, run, cancel);
            }
            return FarmStep.Running;
        }
        if (!_started && action.Kind == "s" && _bossDue != 0)
        {
            if (_campLanding)
            {
                var landing = await engine.Step(frame, run, cancel).ConfigureAwait(false);
                if (landing is not (FarmStep.Done or FarmStep.ReenterStation)) return landing;
                _campLanding = false;
                _finishedFrame = frame?.Sequence ?? -1;
                _probeAt = 0;
                run.Update(run.Live with { Status = "farm.respawn", WaitUntilMs = _bossDue });
                return FarmStep.Running;
            }
            long now = run.NowMs;
            if (run.Live.WaitUntilMs != _bossDue)
            {
                run.Release();
                _faceTurns = 0;
                _probeAt = 0;
                run.Update(run.Live with { Status = "farm.respawn", WaitUntilMs = _bossDue });
            }
            if (now < _probeAt || _boss == null) return FarmStep.Running;
            _probeAt = now + (now < _bossDue - 2000 ? 650 : 300);
            engine.SelectShinyRoster(true);
            int revivals = game.Revivals;
            var scene = await game.ObserveAsync(frame, run, cancel, checkParty: true).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (Recovery(run, revivals, action.Kind) is { } recovery) return recovery;
            if (game.BlockedReason is { } blocked) { run.Fail(blocked); return FarmStep.Failed; }
            if (frame == null || scene is not { Page: "ap.world", Overlay: null, Transition: false } || !game.IsCurrent(frame))
            {
                _respawnView.Interrupt();
                return FarmStep.Running;
            }
            switch (_respawnView.Observe(frame.CapturedMs, _bossDue, scene.MiniMap != null, scene.Mounted || scene.Flying))
            {
                case CampView.Wait:
                    return FarmStep.Running;
                case CampView.Land:
                    _campLanding = true;
                    _finishedFrame = frame.Sequence;
                    run.Stage("farmShiny.landing", $"point={Reached + 1} phase=respawn mounted={scene.Mounted} flying={scene.Flying}");
                    run.Update(run.Live with { WaitUntilMs = 0 });
                    engine.BeginStation(run, Reached, false, _flight.Rotation);
                    return FarmStep.Running;
                case CampView.StillMounted:
                    run.Release();
                    run.Fail("farmShiny.dismountFailed", $"point={Reached + 1} phase=respawn");
                    return FarmStep.FlightFailed;
                case CampView.MissingMap:
                    run.Release();
                    run.Fail("nav.locationFailed", $"point={Reached + 1} phase=respawn minimap=false");
                    return FarmStep.Failed;
            }
            bool seen = game.SpawnVisible(frame);
            if (!seen && !game.OtherCombat(frame, scene))
            {
                if (now >= _bossDue) run.Status("farm.probe");
                if (now < _bossDue + 10000)
                {
                    var anchor = route.Points[Reached];
                    if (game.Foreground && BossSite is { } site && game.MeasureFence(frame, scene, site, run, cancel).HasValue &&
                        run.Live.Pose is { } here && cooldowns.AtBoss(anchor, _boss, here))
                        game.ProbeBoss(frame, scene, run, anchor, route.Fences, here, site, ref _faceTurns,
                            probe: false, cancel);
                    return FarmStep.Running;
                }
                run.Stage("farm.noRespawn", _boss.Label);
                engine.SelectShinyRoster(false);
                run.Update(run.Live with { WaitUntilMs = 0 });
                _respawnView.Reset();
                _bossDue = 0;
                return FinishCommand(frame, run, cancel);
            }
            // An unrelated fight also needs attention, but proves no respawn.
            if (seen) run.Stage("farm.respawned", _boss.Label);
            _respawnView.Reset();
            _bossDue = 0;
        }
        if (!_started)
        {
            _started = true;
            run.Stage("farmShiny.mixedStep", $"#{Reached + 1} {route.Points[Reached].PointId} {action.Kind}");
            run.Update(run.Live with { Target = point.Position, WaitUntilMs = 0 });
            switch (action.Kind)
            {
                case "ground" or "air" or "takeoff" or "ascend" or "descend":
                    // The first walk after landing can be a local station leg.
                    if (action.Kind is "takeoff" or "air") _ground.ForgetGroundLayer();
                    _moving = action.Kind == "ground" ? _ground : _flight;
                    bool main = _cursor == 0;
                    _moving.Target(Reached, run.Live.Pose, main && Reached > 0, Reached + 1 == route.Points.Length,
                        main && ReferenceEquals(point, route.Points[Reached]) ? null : point);
                    if (_resumeAt is long releasedAt && point.Travel == Travel.Air)
                        _moving.Resume(releasedAt, run.Live.Pose);
                    break;
                case "normal":
                    game.Farming.Enter(route.Points[Reached], "normal");
                    _normal = station(game, route, Reached, _ground, _sweep);
                    break;
                case "s" or "land" or "dismount":
                    if (action.Kind == "s")
                    {
                        game.Farming.Enter(route.Points[Reached], "s", _boss == null ? null : FarmStation.BossSubject(route.MapId, _boss.Id));
                        _stops = [.. MixedRoute.ShinyStops(route.Points[Reached])];
                        _nextStop = 0;
                    }
                    engine.BeginStation(run, Reached, action.Kind == "s", _flight.Rotation, BossSite, _challenges);
                    break;
                case "wait":
                    run.Release();
                    _waitLeft = (long)Math.Round(action.Seconds!.Value * 1000);
                    break;
                default:
                    run.Fail("route.mixedPreview");
                    return FarmStep.Failed;
            }
            _resumeAt = null;
        }

        if (_moving != null)
        {
            bool onRing = action.Kind == "s" && _home == HomeLeg.None && _nextStop < _stops.Length;
            int revivals = game.Revivals;
            bool walkingBack = _moving == _ground && action.Kind == "takeoff";
            var arrival = await _moving.AdvanceAsync(frame, run, cancel,
                checkParty: action.Kind == "s", guardWalk: !_returningToStart && (walkingBack || action.GuardWalk(point))).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (engine.Shiny != null) return FarmStep.Shiny;
            if (arrival == Arrival.Review) return FarmStep.Review;
            if (Recovery(run, revivals, action.Kind) is { } recovery) return recovery;
            if (action.Kind == "s" && _ground.Measured is { } measured)
            {
                var anchor = route.Points[Reached];
                var limit = anchor.Station!.Limit(anchor.Position, measured, route.Fences);
                if (onRing && limit != StationLimit.Inside)
                {
                    _refreshAt = null;
                    _stops = [];
                    run.Stage(limit == StationLimit.Excluded ? "farm.exitZone" : "farm.back", measured.DistanceTo(anchor.Position).ToString("F1"));
                    ReturnToCenter(run);
                    return FarmStep.Running;
                }
            }
            if (!Departed && Reached > 0 && run.Live.Pose is { } here && here.DistanceTo(route.Points[0].Position) > route.Points[0].Radius)
                Departed = true;
            if (arrival == Arrival.Approaching) return FarmStep.Running;
            if (arrival == Arrival.Reapproach && _realignedIndex != Reached)
            {
                // Keep the takeoff command pending. Do not replay the station or its actions.
                _realignedIndex = Reached;
                run.Release();
                _moving = _ground;
                _ground.Target(Reached, run.Live.Pose, false, false, point with { Kind = WaypointKind.Stop });
                run.Stage(run.Live with { Status = "farmShiny.launchReturn", Rejoin = null }, $"point={Reached + 1}");
                return FarmStep.Running;
            }
            if (walkingBack && arrival == Arrival.Confirmed)
            {
                _moving = null;
                _started = false;
                _finishedFrame = frame?.Sequence ?? -1;
                return FarmStep.Running;
            }
            if (arrival == Arrival.Skip && _moving.GroundGap && _cursor == 0 && action.Kind == "ground")
                return RecoverGround(frame, run, cancel);
            if (arrival != Arrival.Confirmed)
            {
                if (arrival == Arrival.Reapproach) run.Fail("farmShiny.launchDrift", $"point={Reached + 1}");
                bool retry = walkingBack ? run.FailureReason is "nav.gap" or "nav.stalled" or "nav.flightTimeout" :
                    _moving == _flight && run.FailureReason is "nav.launchFailed" or "nav.stillMounted" or "nav.flightLost" or "farmShiny.launchDrift";
                if (!retry) return FarmStep.Failed;
                if (Reached < VisitedThrough && _refreshAt is long cleared) RecordRefresh(run, cleared);
                return FarmStep.FlightFailed;
            }
            _moving = null;
            if (_returningToStart)
            {
                _landing = true;
                engine.BeginStation(run, 0, false, _flight.Rotation);
                return FarmStep.Running;
            }
            if (_home != HomeLeg.None)
            {
                bool finished = _home == HomeLeg.Finish;
                _home = HomeLeg.None;
                if (finished) return FinishCommand(frame, run, cancel);
                engine.BeginStation(run, Reached, action.Kind == "s", _flight.Rotation, BossSite, _challenges);
                return FarmStep.Running;
            }
            if (onRing)
            {
                if (_stops[_nextStop++].Scan)
                {
                    engine.BeginStation(run, Reached, true, _flight.Rotation, BossSite, _challenges);
                    return FarmStep.Running;
                }
                if (NextStop(run, _ground.Measured)) return FarmStep.Running;
            }
            // Decide only at the measured centre, before dismounting. Never skip
            // the ongoing visit midway through a circuit after its first fight.
            if (_cursor == 0 && Reached >= VisitedThrough && point.Station != null)
            {
                long remaining = cooldowns.SkipMs(route, point, run.Id, run.NowMs, _hadReady);
                if (SkipBoss(run, point) || remaining > 0)
                {
                    run.Release();
                    _sweep = null;
                    if (remaining > 0)
                        run.Stage("farm.skipCooldown", $"#{Reached + 1} {point.PointId} · {(remaining + 999) / 1000}s");
                    _commands = [.. MixedRoute.Commands(route, Reached, skipStation: true, healedAt: healing?.Pin)];
                }
            }
            // A mounted TP needs one dismount before a walking leg or ordinary station.
            // A launch directly from hover retains the existing mount and its speed.
            if (_cursor == 0 && Reached == 0 && (run.Live.Flying || run.Live.Mounted) &&
                (_commands.Length == 1 || _commands[1].Action.Kind is "normal" or "wait"))
            {
                _landing = true;
                engine.BeginStation(run, Reached, false, _flight.Rotation);
                return FarmStep.Running;
            }
        }
        else if (_normal != null)
        {
            Departed = true;
            int revivals = game.Revivals;
            var result = await _normal.AdvanceAsync(frame, run, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (engine.Shiny != null) return FarmStep.Shiny;
            if (game.FallenParty != 0) return FarmStep.RestartLine;
            if (game.Revivals != revivals && result == StepResult.Continue)
            {
                run.Release();
                _refreshAt = null;
                if (route.Points[0].Teleport.HasValue) return FarmStep.RestartLine;
                position.Reset(null);
                _started = false;
                _normal.Dispose();
                _normal = null;
                _sweep = NewCircuit();
                run.Stage("farm.retryPoint", $"#{Reached + 1}");
                return FarmStep.Running;
            }
            if (result == StepResult.Review) return FarmStep.Review;
            var clear = game.TakeMobClear();
            if (result == StepResult.Continue && !game.WatchingStation && _sweep?.Returning != true) _refreshAt = null;
            else if (clear is long at) _refreshAt = cooldowns.FirstInWindow(_refreshAt, at);
            if (result == StepResult.Continue) return FarmStep.Running;
            if (result == StepResult.Partial && game.BossUnconfirmed)
            {
                UnverifiedBosses++;
                _refreshAt = null;
                result = StepResult.Done;
            }
            _normal.Dispose();
            _normal = null;
            _sweep = null;
            if (result != StepResult.Done) return FarmStep.Failed;
            run.Release();
        }
        else if (_landing || action.Kind is "s" or "land" or "dismount")
        {
            var result = await engine.Step(frame, run, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (action.Kind == "s") Departed = true;
            if (result == FarmStep.ReenterStation)
            {
                Reenter(run);
                return FarmStep.Running;
            }
            if (result == FarmStep.ReturnToStation)
            {
                _refreshAt = null;
                _stops = [];
                ReturnToCenter(run);
                return FarmStep.Running;
            }
            if (result != FarmStep.Done) return result;
            if (action.Kind == "s" && game.TakeMobClear() is long at) _refreshAt = cooldowns.FirstInWindow(_refreshAt, at);
            _landing = false;
            if (_returningToStart)
            {
                _returningToStart = _started = false;
                _finishedFrame = frame?.Sequence ?? -1;
                return FarmStep.Running;
            }
            if (action.Kind == "s" && RecordBoss(run))
            {
                _nextStop = _stops.Length;
                if (_bossDue != 0)
                {
                    _started = false;
                    _finishedFrame = frame?.Sequence ?? -1;
                    run.Release();
                    return FarmStep.Running;
                }
            }
            if (action.Kind == "s" && _stops.Length > 0)
            {
                WorldPoint? measured = frame != null && game.IsCurrent(frame) && run.Live.PoseMs == frame.CapturedMs &&
                    run.Live.PoseCapture == frame.CaptureId ? run.Live.Pose : null;
                if (NextStop(run, measured)) return FarmStep.Running;
            }
        }
        else
        {
            int revivals = game.Revivals;
            var scene = await game.ObserveAsync(frame, run, cancel, position: position).ConfigureAwait(false);
            if (Recovery(run, revivals, action.Kind) is { } recovery) return recovery;
            if (game.BlockedReason is { } reason)
            {
                run.Fail(reason);
                return FarmStep.Failed;
            }
            if (scene == null || frame == null) { _waitFrom = 0; return FarmStep.Running; }
            var state = position.Observe(frame, scene, run, cancel);
            if (state == LocationState.Unavailable)
            {
                run.Fail("nav.locationFailed");
                return FarmStep.Failed;
            }
            if (state != LocationState.Measured) { _waitFrom = 0; return FarmStep.Running; }
            if (_waitFrom != 0) _waitLeft -= Math.Max(0, run.NowMs - _waitFrom);
            _waitFrom = run.NowMs;
            long due = _waitFrom + _waitLeft;
            if (run.Live.Status != "farm.routeWait" || run.Live.WaitUntilMs != due)
                run.Update(run.Live with { Status = "farm.routeWait", WaitUntilMs = due });
            if (_waitLeft > 0) return FarmStep.Running;
            _waitFrom = 0;
        }
        return FinishCommand(frame, run, cancel);
    }

    private FarmStep RecoverGround(Frame? frame, RunContext run, CancellationToken cancel)
    {
        run.Release();
        if (_retriedIndex != Reached && _ground.CanWalkFromStart(cancel))
        {
            _retriedIndex = Reached;
            _returningToStart = true;
            var start = route.Points[0];
            _ground.Target(0, null, false, false, start with { Kind = WaypointKind.Stop, Station = null });
            run.Stage(run.Live with { Status = "farmShiny.rejoinStart", Target = start.Position, Rejoin = null },
                $"#{Reached + 1}");
            return FarmStep.Running;
        }
        int next = Reached;
        while (next - Reached < 3 && MixedRoute.CanBypassGround(route, next))
        {
            if (!_ground.CanWalkTo(route.Points[++next], cancel)) continue;
            Skipped += next - Reached;
            run.Stage("farmShiny.skipGround", $"#{Reached + 1}..{next}");
            Reached = next;
            _moving = null;
            _commands = [];
            _started = false;
            _finishedFrame = frame?.Sequence ?? -1;
            run.Update(run.Live with { GoalIndex = engine.GoalOffset + Reached, Target = null, Rejoin = null, Prediction = null });
            return FarmStep.Running;
        }
        run.Fail("nav.gap");
        return FarmStep.Failed;
    }

    private FarmStep FinishCommand(Frame? frame, RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        _finishedFrame = frame?.Sequence ?? -1;
        _started = false;
        if (_commands[_cursor].Action.Kind is "s" or "normal") VisitedThrough = Reached + 1;
        if (++_cursor < _commands.Length) return FarmStep.Running;
        // Keep the first eligible time, but publish only after the whole station
        // succeeds. A later special sighting or failed sweep must win.
        if (_refreshAt is long observed) RecordRefresh(run, observed);
        game.Farming.Leave(true);
        _refreshAt = null;
        _commands = [];
        Reached++;
        Departed |= Reached > 1;
        run.Stage("farm.point", Reached.ToString());
        run.Update(run.Live with { GoalIndex = engine.GoalOffset + Reached, Target = null, Prediction = null,
            Rejoin = null, WaitUntilMs = 0 });
        if (Reached < route.Points.Length) return FarmStep.Running;
        run.Release();
        return FarmStep.Done;
    }

    private SweepCircuit? NewCircuit() =>
        route.Points[Reached].Station is { Combat: "normal", Search: "sweep", ClosedSweep: true }
            ? SweepCircuit.Create(route, Reached, lastLine, cooldowns.Ordinary(route.Points[Reached])) : null;

    private FarmStep? Recovery(RunContext run, int revivals, string kind)
    {
        var result = engine.PartyResult(run, revivals);
        if (result != FarmStep.ReenterStation) return result;
        // A manual start keeps the current command. Only an active S search has a ring to re-enter.
        if (kind == "s" && _started) Reenter(run);
        else
        {
            _moving = null;
            _started = false;
            _waitFrom = 0;
            _refreshAt = null;
        }
        return FarmStep.Running;
    }

    private void Reenter(RunContext run)
    {
        _refreshAt = null;
        // Recovery on the way out must not reopen a completed or abandoned search.
        if (_home == HomeLeg.Finish)
        {
            ReturnToCenter(run);
            return;
        }
        _nextStop = 0;
        run.Stage("farm.retryPoint", $"#{Reached + 1}");
        ReturnToCenter(run, HomeLeg.Retry);
    }

    private void ReturnToCenter(RunContext run, HomeLeg leg = HomeLeg.Finish)
    {
        _home = leg;
        var center = route.Points[Reached];
        run.Release();
        _moving = _ground;
        _moving.Target(Reached, run.Live.Pose, false, false, center.CenterStop());
        run.Update(run.Live with { Target = center.Position, Status = "farm.returnCenter", Rejoin = null });
    }

    // S always advances to the next authored stop. A fight cannot create a new leg.
    private bool NextStop(RunContext run, WorldPoint? measured)
    {
        if (_nextStop == _stops.Length)
        {
            var anchor = route.Points[Reached];
            _stops = [];
            if (measured is { } fix && anchor.Station!.Limit(anchor.Position, fix, route.Fences) == StationLimit.Inside &&
                MixedRoute.EndsAtStation(route, Reached, lastLine))
            {
                run.Release();
                run.Stage("farm.sweepFinish");
                return false;
            }
            ReturnToCenter(run);
            return true;
        }
        var target = _stops[_nextStop].Target;
        _moving = _ground;
        _moving.Target(Reached, run.Live.Pose, false, false, target);
        run.Update(run.Live with { Target = target.Position, Status = "farm.travel" });
        return true;
    }

    public void Reset(long releasedAt, bool resume)
    {
        _challenges = !_started && _boss != null ? new(_boss) : null;
        _respawnView.Interrupt();
        _refreshAt = null;
        if (_healing) game.ResumeHealing(releasedAt);
        if (_normal != null) _normal.Reset(releasedAt);
        else
        {
            _sweep?.Delay(Environment.TickCount64 - releasedAt);
            game.Reset();
        }
        if (resume) _moving?.Resume(releasedAt);
        else _moving?.Reobserve(releasedAt);
        if (resume && !_started && !_healing && game.Settings.RejoinFlight) _resumeAt ??= releasedAt;
        _waitFrom = 0;
        _finishedFrame = -1;
    }

    public void Dispose() => _normal?.Dispose();
}
