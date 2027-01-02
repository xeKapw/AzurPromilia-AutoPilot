using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Farm;

public sealed class Farm : IActivity
{
    public static readonly PluginSpec Spec = new("farm", "task.farm", "1.0.0", ["routeId", "rounds", "fightSeconds", "axis", "delay", "cooldown", "dwell", "soft", "smart", "collect", "deathRetryCount", "farmSettings"]);
    public static bool Accepts(Job job) => BattlePlan.Valid(job.FarmSettings) && !string.IsNullOrWhiteSpace(job.RouteId)
        && (job.Axis == null || BattleSequence.Valid(job.Axis))
        && job.Delay is >= 180 and <= 5000 && job.Cooldown is >= 0 and <= 180 && job.Dwell is >= 0 and <= 600
        && job.Soft is >= 0 and <= 500
        && job.DeathRetryCount is >= 0 and <= 2 && !job.Resume && !job.Loop && job.FightSeconds is >= 1 and <= 600;
    private readonly GameSession _game;
    private readonly Route _route, _authored;
    private readonly string _version;
    private readonly GroundTravel _travel;
    private readonly Job _job;
    private readonly FarmStation _defaults;
    private readonly WorldPoint[] _bosses;
    private readonly KiboSite[] _sites;
    private BossCamp? _camp;
    private Positioning? _healing;
    private int _heals;
    private readonly Dictionary<int, Waypoint> _circuits = new();
    private bool _logged;
    private long _until;
    private long? _returnUntil;
    private int _next, _missed, _revivals, _unverified;
    private bool _target, _continuous;
    private WorldPoint? _hint;
    private readonly bool _borrowed;
    private (Route Line, int Index)? BorrowedStation { get; init; }
    private SweepCircuit? _sweep;
    private bool Sweeping => _next == 1 && _sweep is { Returning: false } && !_returnUntil.HasValue;
    public string Label => _route.Name;
    public string MapId => _route.MapId;
    public int Count => _route.Points.Length + (_route.Loop && _route.Points.Length > 1 ? 1 : 0);

    // A mixed line lends its session and ground controller for the duration of this
    // station. Internal ring vertices never become goals in the enclosing batch.
    public static Farm AtStation(GameSession game, AtlasInfo atlas, Route route, int index, GroundTravel travel,
        KiboSite[] bosses, SweepCircuit? circuit, PartySlots? party = null)
    {
        var p = route.Points[index];
        if (p.Station is not { Combat: "normal" }) throw new DataError("farm.badZone");
        var local = p.CenterStop() with { PointId = p.PointId };
        return new(game, atlas, route with { Points = [local], Loop = false },
            MixedRoute.NormalBattle(route) with { Party = party }, bosses, travel, circuit)
            { BorrowedStation = (route, index) };
    }

    public Farm(GameSession game, AtlasInfo atlas, Route route, Job job, KiboSite[] bosses, GroundTravel? shared = null,
        SweepCircuit? circuit = null)
    {
        _authored = route;
        _version = shared == null ? route.ContentKey() : "";
        route = BattlePlan.Apply(route, job.FarmSettings);
        if (job.FarmSettings?.DeathRetryCount is { } retry) job = job with { DeathRetryCount = retry };
        _game = game;
        _borrowed = shared != null;
        _sweep = circuit;
        _revivals = game.Revivals;
        _job = job;
        _defaults = new(job.Dwell, job.Soft);
        _sites = bosses;
        _bosses = bosses.Select(s => new WorldPoint(s.X, s.Y)).ToArray();
        var path = new List<Waypoint>();
        foreach (var point in route.Points)
        {
            if (point.Station is not { } station || !station.HasCircuit())
            {
                path.Add(point);
                continue;
            }
            path.Add(point with { Station = null });
            _circuits[path.Count-1] = point;
            if (_sweep != null)
            {
                // Keep the final centre pending while the shared circuit owns the legs.
                _circuits[path.Count] = point;
                path.Add(point);
                continue;
            }
            var sweep = station.Sweep!;
            var stops = station.Circuit(point.Position).ToArray();
            for (int i = 0; i < stops.Length; i++)
            {
                var p = stops[i];
                _circuits[path.Count] = point;
                bool last = i == stops.Length - 1;
                path.Add(last || !station.ClosedSweep && (i + 1) % (sweep.Length + 1) == 0
                    ? point with { Teleport = null, Station = last ? station : null }
                    : new Waypoint(p.X, p.Y, WaypointKind.Pass, Layer: point.Layer));
            }
        }
        route = route with { Points = path.ToArray() };
        if (!job.Collect) route = route with { Points = route.Points.Select(p => p.Kind == WaypointKind.Interact
            ? p with { Kind = WaypointKind.Stop, Interaction = "" } : p).ToArray() };
        _route = route;
        _travel = shared ?? new(game, atlas, route);
        game.EnableBattleWatch(job, _bosses, _route);
    }

    public void Reset(long releasedAt)
    {
        _game.Reset();
        _travel.Reobserve(releasedAt);
        _sweep?.Delay(Environment.TickCount64 - releasedAt);
        if (_borrowed && _until != 0 && _camp?.Waiting != true)
            _until += Math.Max(0, Environment.TickCount64 - releasedAt);
        else if (!_borrowed) _until = 0;
        if (_until == 0 && !_circuits.ContainsKey(_next) && !_returnUntil.HasValue) _game.EndStation();
        _continuous = _target = false;
        if (_camp != null) _camp.Turns = 0;
        if (_healing != null) _game.ResumeHealing(releasedAt);
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!_logged)
        {
            if (!_borrowed) _game.Farming.Start(run, _authored, _version);
            run.Stage("farm.begin", $"{_route.Name} · smart={(_job.FarmSettings?.Smart != null ? _route.FarmOptions?.Smart : _job.Smart)} · soft={_job.Soft} · dwell={_job.Dwell} · collect={_job.Collect}");
            if (_job.DeathRetryCount > 0 && _route.HealingPin(null) == null) run.Stage("farm.noHealingPin");
            _logged = true;
        }
        if (_healing != null) return await HealAsync(frame, run, cancel).ConfigureAwait(false);
        if (_game.StationCheck is { Pending: true } map && _camp is { } bound)
        {
            var check = await _game.CheckStationAsync(frame, run, cancel).ConfigureAwait(false);
            if (check != ChallengeResult.Waiting && _until != 0 && !bound.Waiting) _until += map.DurationMs;
            if (_game.SpecialSeen) return StepResult.Review;
            if (_game.Revivals != _revivals || _game.FallenParty != 0 || _game.BattleError != null)
                return BattleResult(run) ?? StepResult.Continue;
            if (check == ChallengeResult.Interrupted) return StepResult.Review;
            if (check == ChallengeResult.Exhausted)
            {
                run.Stage("farm.dailyFull", bound.Subject);
                return FinishCamp(run);
            }
            return check == ChallengeResult.Waiting ? StepResult.Continue : BattleResult(run) ?? StepResult.Continue;
        }
        int index = _next % _route.Points.Length;
        var point = _route.Points[index];
        var anchor = _circuits.GetValueOrDefault(index) ?? point;
        bool returning = _returnUntil.HasValue || _sweep?.Returning == true;
        if (!_target)
        {
            if (!Sweeping && !returning) BindStation(run, anchor, index);
            var previous = _next == 0 ? null : _route.Points[(_next - 1) % _route.Points.Length];
            int layer = _route.Points[0].Layer;
            if (!Route.GroundLeg(previous, point, layer) && !Route.LevelFlightLeg(previous, point, layer))
                return run.Unavailable("nav.gap");
            var local = returning ? anchor.CenterStop()
                : _camp is { Reached: true, Waiting: true } ? _camp.ReturnPoint() : null;
            if (_sweep != null && _next == 0 && local == null) local = anchor;
            bool extra = Sweeping && _sweep!.Extra;
            if (Sweeping)
            {
                _sweep!.BeginLeg(run.NowMs);
                local = _sweep.Destination();
                if (extra) run.Stage("farm.sweepCheck", $"({local.X:F1}, {local.Y:F1})");
            }
            run.Update(run.Live with { Target = local?.Position ?? point.Position, WaitUntilMs = 0,
                Status = returning ? "farm.returnCenter" : extra ? "farm.sweepCheck" :
                    local != null && _camp != null ? "farm.returnSite" : "farm.travel" });
            _travel.Target(index, _hint, _continuous, _next + 1 == Count, local ?? (_borrowed ? point : null),
                optional: extra, passThrough: Sweeping);
            _target = true;
        }
        var area = anchor.Station ?? _defaults;
        int soft = area.Soft;
        int dwell = area.StationarySeconds(_borrowed, _camp != null) * 1000;
        _game.Patrolling = _until == 0 && _camp == null && !returning && _circuits.ContainsKey(index);
        Arrival arrival;
        if (_until != 0)
        {
            int before = _game.Discontinuity;
            var scene = await _game.ObserveAsync(frame, run, cancel, stationaryProbe: _game.ProbingStation).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (BattleResult(run) is { } result) return result;
            if (_game.BlockedReason is { } blocked) return run.Unavailable(blocked);
            // Starting a fight releases movement too. Keep this station and its timeout
            // active until the battle actually ends.
            if (_game.Discontinuity != before && !_game.InStationBattle && _camp == null && !_borrowed)
            {
                _travel.Reobserve();
                _game.EndStation();
                _target = false;
                _continuous = false;
                _until = 0;
                return StepResult.Continue;
            }
            if (scene is not { Page: "ap.world", Overlay: null } || frame == null) return StepResult.Continue;
            // Keep the special-target and party checks above active between stationary position samples.
            if (_camp is { Waiting: true } idle && !_game.BossInView && run.NowMs < idle.NextProbe &&
                !idle.Expired(run.NowMs)) return StepResult.Continue;
            if (_camp != null || soft > 0 || area.Inner != null || _route.Fences?.Length > 0)
            {
                var distance = _game.MeasureFence(frame, scene, anchor.Position, run, cancel);
                if (distance != null && run.Live.Pose is { } pos)
                {
                    var limit = area.Limit(anchor.Position, pos, _route.Fences);
                    if (limit != StationLimit.Inside) return Outside(run, anchor, limit);
                }
                if (_camp is { } camp && camp.Expired(run.NowMs) && !_game.BossInView)
                {
                    run.Stage("farm.noRespawn", camp.Subject);
                    return FinishCamp(run);
                }
                if (_camp is { } visit)
                {
                    if (visit.Waiting && _game.BossInView)
                    {
                        visit.Due = 0;
                        visit.Turns = 0;
                        _until = run.NowMs + dwell;
                        run.Update(run.Live with { WaitUntilMs = 0 });
                        _game.Farming.Enter(visit.Anchor, "normal", visit.Subject);
                        run.Stage("farm.respawned", visit.Subject);
                    }
                    if (!visit.Waiting && run.NowMs >= _until) return FinishCamp(run);
                    run.Status(visit.Waiting ? run.NowMs < visit.Due ? "farm.respawn" : "farm.probe" : "farm.waiting");
                    if (run.NowMs >= visit.NextProbe)
                    {
                        bool probe = visit.Waiting ? run.NowMs >= visit.Due : _game.BossInView;
                        if ((visit.Waiting || probe) && distance.HasValue && run.Live.Pose is { } measured &&
                            visit.Area.AtBoss(measured, visit.Site, _bosses))
                            _game.ProbeBoss(frame, scene, run, anchor, _route.Fences, measured, visit.Site,
                                ref visit.Turns, probe, cancel);
                        visit.NextProbe = run.NowMs + (probe ? 1200 : 450);
                    }
                    if (visit.Waiting) return StepResult.Continue;
                }
            }
            if (run.NowMs < _until)
            {
                if (run.Live.Status != "farm.waiting" || run.Live.WaitUntilMs != _until)
                    run.Update(run.Live with { Status = "farm.waiting", WaitUntilMs = _until });
                if (_camp != null || _game.ProbeOrdinary(frame, scene, run, cancel, stationarySearch: true) ||
                    !_game.StationSweepEmpty) return StepResult.Continue;
            }
            arrival = Arrival.Confirmed;
            _until = 0;
        }
        else
        {
            bool locating = Sweeping && (_sweep!.NeedsJoin || _sweep.Expired(run.NowMs));
            arrival = await _travel.AdvanceAsync(frame, run, cancel, locateOnly: locating,
                checkParty: _borrowed && returning).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (BattleResult(run) is { } result) return result;
            if (arrival == Arrival.Review) return StepResult.Review;
            if (_borrowed && _next == 0 && arrival is Arrival.Skip or Arrival.Unavailable)
                return StepResult.Unavailable;
            if (_returnUntil is { } resume && arrival == Arrival.Confirmed)
            {
                _returnUntil = null;
                _hint = run.Live.Pose;
                _until = resume;
                _target = resume != 0;
                if (anchor.Station != null) _game.WatchStation(anchor, _camp?.Site, _camp?.ObserveAfter ?? 0,
                    BorrowedStation ?? (_route, _next), _camp == null ? null : Entry(_camp.Site));
                run.Status(resume == 0 ? "farm.travel" : "farm.waiting");
                return StepResult.Continue;
            }
            if (returning && arrival is Arrival.Skip or Arrival.Unavailable)
            {
                _returnUntil = null;
                // Returning uses a mandatory local stop. GroundTravel has recorded the cause for both outcomes.
                return StepResult.Unavailable;
            }
            if (_game.WatchingStation && (arrival == Arrival.Approaching || Sweeping) && _travel.Measured is {} location)
            {
                var limit = area.Limit(anchor.Position, location, _route.Fences);
                if (limit != StationLimit.Inside) return Outside(run, anchor, limit);
            }
            if (Sweeping && _sweep is { } sweep)
            {
                if (arrival == Arrival.Unavailable) return StepResult.Unavailable;
                if (arrival == Arrival.Skip)
                {
                    if (!sweep.Extra) return StepResult.Unavailable;
                    run.Stage("farm.sweepSkipped");
                    sweep.Returning = true;
                }
                else if (!_game.InStationBattle && _travel.Measured.HasValue && sweep.Expired(run.NowMs))
                {
                    run.Release();
                    _travel.Reobserve();
                    sweep.Returning = true;
                    run.Stage(sweep.VisitElapsed(run.NowMs) ? "farm.visitElapsed" : "farm.sweepElapsed");
                }
                else if (sweep.NeedsJoin && !_game.InStationBattle && _travel.Measured is { } fix)
                {
                    sweep.Rejoin(fix);
                    run.Stage("farm.sweepJoin", $"({fix.X:F1}, {fix.Y:F1}) → ({sweep.Target.X:F1}, {sweep.Target.Y:F1})");
                }
                else if (arrival == Arrival.Confirmed)
                {
                    sweep.Reached();
                    sweep.Returning = sweep.Complete;
                }
                else
                {
                    if (_travel.Measured is { } measured) sweep.Observe(measured);
                    return StepResult.Continue;
                }
                if (sweep.Returning && arrival != Arrival.Skip && sweep.CanFinishAt(_travel.Measured, run.NowMs))
                {
                    run.Stage("farm.sweepFinish");
                    return AdvancePoint(run, Arrival.Confirmed);
                }
                if (sweep.Returning) _game.EndStation(returning: true);
                _hint = run.Live.Pose;
                _continuous = !sweep.Returning && arrival == Arrival.Confirmed;
                _target = false;
                return StepResult.Continue;
            }
            if (_sweep?.Returning == true && arrival == Arrival.Confirmed)
            {
                _sweep.Returning = false;
                _sweep = null;
                return AdvancePoint(run, arrival);
            }
            if (arrival == Arrival.Confirmed && anchor.Station != null && !returning &&
                _camp?.Waiting != true && (_camp == null || !_camp.Done(Today(run, _camp))))
                _game.Farming.Enter(anchor, "normal", _camp?.Subject);
            if (arrival == Arrival.Confirmed && anchor.Station != null &&
                (point.Kind == WaypointKind.Stop || _camp is { Reached: true, Waiting: true }))
            {
                if (_camp is { } visit)
                {
                    visit.Reached = true;
                    if (visit.Done(Today(run, visit))) return FinishCamp(run);
                    _game.WatchStation(anchor, visit.Site, visit.ObserveAfter, challenge: Entry(visit.Site));
                    if (visit.Waiting) return WaitForBoss(run, visit);
                }
                else _game.WatchStation(anchor, null, departure: BorrowedStation ?? (_route, _next));
            }
            if (arrival == Arrival.Confirmed && (!_circuits.ContainsKey(index) || point.Station != null) && dwell > 0 && point.Kind == WaypointKind.Stop && point.Travel == Travel.Ground)
            {
                run.Release();
                _until = run.NowMs + dwell;
                int number = (_borrowed ? run.Live.GoalIndex : index) + 1;
                run.Stage(run.Live with { Status = "farm.waiting", WaitUntilMs = _until },
                    $"#{number} · {dwell/1000}s · {soft}m");
                return StepResult.Continue;
            }
        }
        cancel.ThrowIfCancellationRequested();
        return AdvancePoint(run, arrival);
    }

    private StepResult AdvancePoint(RunContext run, Arrival arrival, bool finishCamp = false)
    {
        if (arrival == Arrival.Approaching) return StepResult.Continue;
        if (arrival == Arrival.Unavailable) return StepResult.Unavailable;
        _continuous = arrival == Arrival.Confirmed && !finishCamp;
        if (!finishCamp && !_borrowed) run.Stage(_continuous ? "farm.point" : "patrol.skipped", (_next+1).ToString());
        _hint = arrival == Arrival.Confirmed ? run.Live.Pose : null;
        if (arrival == Arrival.Skip) _missed++;
        if (_camp != null && _next >= _camp.End) _camp = null;
        // Keep combat enabled only across vertices of this station's own circuit.
        if (finishCamp || !_circuits.TryGetValue(_next, out var anchor) ||
            !ReferenceEquals(anchor, _circuits.GetValueOrDefault(_next + 1)))
        {
            if (!_borrowed) _game.Farming.Leave(arrival == Arrival.Confirmed);
            _game.EndStation();
        }
        _target = false;
        _next++;
        run.Update(run.Live with { GoalIndex = _borrowed ? run.Live.GoalIndex : _next, Target = null, Prediction = null, Rejoin = null, WaitUntilMs = 0 });
        if (_next < Count) return StepResult.Continue;
        if (_missed == Count) return StepResult.Unavailable;
        if (_unverified > 0)
        {
            run.Fail("farm.bossUnconfirmed", $"count={_unverified}");
            return StepResult.Partial;
        }
        return _missed > 0 ? StepResult.Partial : StepResult.Done;
    }

    private StepResult Outside(RunContext run, Waypoint anchor, StationLimit limit)
    {
        if (_game.BattleLimit == StationLimit.Inside) run.Release();
        string offset = run.Live.Pose?.DistanceTo(anchor.Position).ToString("F1") ?? "";
        run.Stage(limit == StationLimit.Excluded ? "farm.exitZone" : "farm.back", offset);
        if (Sweeping) _sweep!.Interrupted();
        _game.EndStation(returning: true);
        _hint = run.Live.Pose;
        _returnUntil = _until;
        _until = 0;
        _target = _continuous = false;
        // The borrowed ground controller keeps its measured floor and escape trail.
        // Its next Target resets motion without registering a new departure.
        if (!_borrowed) _travel.Reobserve();
        return StepResult.Continue;
    }

    private StepResult? BattleResult(RunContext run)
    {
        if (_game.SpecialSeen) return StepResult.Review;
        if (_game.BattleError is { } failure) return run.Unavailable(failure);
        _sweep?.Combat(run.NowMs, _game.InStationBattle);
        if (_game.InStationBattle && Sweeping && _game.EngagedOrdinary) _sweep!.Interrupted();
        if (_game.BattleLimit != StationLimit.Inside)
        {
            int index = _next % _route.Points.Length;
            return Outside(run, _circuits.GetValueOrDefault(index) ?? _route.Points[index], _game.BattleLimit);
        }
        if (_game.Revivals == _revivals)
        {
            if (!_borrowed && _game.FallenParty != 0 && _healing == null && _route.HealingPin(run.Live.Pose ?? _hint) is { } pin)
            {
                if (_revivals + _heals >= 3) return run.Unavailable("farm.deathLimit");
                _healing = new(_game);
                _game.StartHealing(_healing, pin, _game.FallenParty, run);
                return StepResult.Continue;
            }
            if (_game.StationCheck is { Pending: true }) return StepResult.Continue;
            if (_game.BossUnconfirmed && _camp != null)
            {
                run.Release();
                _game.Farming.UnverifiedBoss(_camp.Anchor, _camp.Subject, "normal");
                if (_borrowed) return StepResult.Partial;
                _unverified++;
                return FinishCamp(run);
            }
            if (_game.TakeDefeat() is { } site && _camp is { } camp && camp.Site == site)
                return RecordKill(run, camp);
            return null;
        }
        _revivals = _game.Revivals;
        if (_revivals + _heals > 3) return run.Unavailable("farm.deathLimit");
        // The borrowed route is a single point without the real departure.
        // Its owner chooses between teleporting and re-entering this station.
        return _borrowed ? StepResult.Continue : RetryRoute(run);
    }

    private async ValueTask<StepResult> HealAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        var step = await _game.HealAsync(_healing!, frame, run, cancel).ConfigureAwait(false);
        if (_game.Revivals != _revivals) return BattleResult(run) ?? step;
        if (step != StepResult.Done) return step;
        _heals++;
        return RetryRoute(run);
    }

    private StepResult RetryRoute(RunContext run)
    {
        _game.EndStation();
        _returnUntil = null;
        _healing = null;
        bool restart = _route.Points[0].Teleport.HasValue;
        if (restart)
        {
            _next = _missed = _unverified = 0;
            _camp = null;
        }
        else if (_camp != null) _camp.Turns = 0;
        _hint = null;
        _until = 0;
        _continuous = _target = false;
        _travel.Reobserve();
        run.Update(run.Live with { GoalIndex = _borrowed ? run.Live.GoalIndex : _next, Target = null, Prediction = null, Rejoin = null });
        run.Stage(restart ? "farm.retryStart" : "farm.retryPoint", $"{_revivals + _heals}/3 · #{_next + 1}");
        return StepResult.Continue;
    }

    private static int Today(RunContext run, BossCamp camp) =>
        run.Journal.Completions(camp.Subject, GameDay.Today).Count;

    private KiboSite Entry(WorldPoint site) => _sites[Array.IndexOf(_bosses, site)];

    private void BindStation(RunContext run, Waypoint anchor, int index)
    {
        if (!ReferenceEquals(_camp?.Anchor, anchor) && anchor.Station is { } area)
        {
            if (area.ResolveBoss(anchor.Position, _bosses) is { } site)
            {
                var entry = Entry(site);
                int end = index;
                while (_next < _route.Points.Length && _circuits.TryGetValue(end + 1, out var next) &&
                       ReferenceEquals(anchor, next)) end++;
                _camp = new(anchor, site, FarmStation.BossSubject(MapId, entry.Id), _next == index ? end : _next);
                if (_borrowed) _camp.Kills = run.CompletedHere(run.Live.GoalIndex, _camp.Subject);
                var now = DateTimeOffset.Now;
                var prior = run.Journal.Completions(_camp.Subject, GameDay.Of(now));
                _camp.ResumeWait(run.NowMs, now.ToUnixTimeMilliseconds() - prior.LastMs);
                run.Stage("farm.boundBoss", $"#{index + 1} · {entry.Label} · {site.DistanceTo(anchor.Position):F1} m · {prior.Count} target={area.BossCampKills}");
            }
            else run.Stage(area.Mode == "boss" ? "farm.noBoss" : "farm.ordinary", $"#{index + 1}");
        }
    }

    private StepResult RecordKill(RunContext run, BossCamp camp)
    {
        var now = DateTimeOffset.Now;
        int today = run.CompleteAction(_borrowed ? run.Live.GoalIndex : _next, camp.Subject, now);
        _game.Farming.Boss(camp.Anchor, camp.Subject, now, "normal", camp.Interval);
        camp.Kills++;
        run.Stage("farm.bossKill", $"{camp.Subject} · {camp.Kills}/{camp.Area.BossCampKills} · {today}");
        if (_game.StationCheck is { Exhausted: true })
        {
            run.Stage("farm.dailyFull", camp.Subject);
            return FinishCamp(run);
        }
        camp.ResumeWait(run.NowMs, 0);
        _game.WatchStation(camp.Anchor, camp.Done(today) ? null : camp.Site, camp.ObserveAfter);
        if (!camp.Reached) return StepResult.Continue;
        if (camp.Done(today)) return FinishCamp(run);
        if (run.Live.Pose is { } here && (here.DistanceTo(camp.Site) > 8 || camp.OutsideSoft(here)))
        {
            _game.EndStation();
            _until = 0;
            _hint = here;
            _continuous = _target = false;
            return StepResult.Continue;
        }
        return WaitForBoss(run, camp);
    }

    private StepResult WaitForBoss(RunContext run, BossCamp camp)
    {
        run.Release();
        _until = camp.Due + 10000;
        run.Stage(run.Live with { Status = "farm.respawn", WaitUntilMs = camp.Due, Target = camp.Site,
            Prediction = null, Rejoin = null }, $"{camp.Subject} · {Math.Max(0, camp.Due - run.NowMs) / 1000d:F1} s");
        return StepResult.Continue;
    }

    private StepResult FinishCamp(RunContext run)
    {
        var camp = _camp!;
        run.Release();
        int today = Today(run, camp);
        if (camp.Done(today))
            run.Stage(camp.DailyFull(today) ? "farm.dailyFull" : "farm.campDone", $"{camp.Subject} · {today}");
        _until = 0;
        _next = camp.End;
        _travel.Reobserve();
        return AdvancePoint(run, Arrival.Confirmed, finishCamp: true);
    }

    public void Dispose()
    {
        if (_borrowed) _game.EndStation();
        else _game.Dispose();
    }
}
