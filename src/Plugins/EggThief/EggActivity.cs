using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Games.AzurPromilia.Base;

namespace Apap.Plugins.EggThief;

public sealed partial class EggActivity : IActivity
{
    public static readonly PluginSpec Spec = new("egg", "task.egg", "1.0.0",
        ["category", "targets", "rescan"], OutputField.Actions, OutputField.Skipped);

    public static bool Accepts(Job job) => GameLibrary.Supported(job.Category) && job.Rounds == 1 &&
        job is { RouteId: "", Resume: false, Loop: false, IntervalSec: 0 } && (job.Targets == null || job.Targets is { Length: > 0 and <= 128 } &&
        job.Targets.All(t => !string.IsNullOrWhiteSpace(t) && t.Length <= 100) &&
        job.Targets.Distinct().Count() == job.Targets.Length);

    private enum Stage { Depart, BetweenTargets, Travel, Center, Hover, Land, Ground, Reward, ExitMine }
    private const int MaxInteractions = 8, MaxScrolls = 5, MaxBlind = 4, BlindIntervalMs = 2400;
    private readonly GameSession _game;
    private readonly AtlasInfo _atlas;
    private volatile EggStop[] _plan;
    private Func<WorldPoint?, EggStop[]>? _rank;
    private readonly EggReader _reader;
    private readonly ConfirmTracker _walking = new(2, 2);
    private readonly StuckDetector _hoverProgress = new(checkWindowS: .22, spinStallWindowS: 0, minProgressM: .18);
    private readonly Action<EggResult, byte[]?> _record;
    private readonly DateTime _day;
    private readonly string _label;
    private int _index, _waypoint, _retries, _steps, _landings, _interactions;
    private bool _connect, _assigned, _jumped, _alternate, _closing;
    private long _until, _deadline, _lastFrame = -1, _nextRead;
    private EggRecheck _recheck;
    private int _discontinuity, _turns, _scrolls, _hoverPulseMs;
    private bool _groundChecked, _walkIn, _facingTapped, _pendingBlindStep;
    private int _pickupFallbacks, _blindAttempts, _lastBlindStep, _lastBlindTurns;
    public bool RouteBoundary => _stage == Stage.BetweenTargets;
    private Stage _stage;
    private IRouteTravel? _travel;
    private EggLeg _leg = null!;
    private FineApproach _fine = null!;
    private double? _inbound;
    private WorldPoint? _hint, _measured;
    private EggReceipt? _before;
    private long _interactedAt, _menuUntil, _nextMineRead;
    private sealed record Skip(long Run, string Id);
    private Skip? _skip;

    public IReadOnlyList<EggStop> Stops => _plan;
    public int Count => _plan.Length;
    public bool ResumeAfterTakeover => true;
    public string Label => _label;
    public string MapId => _atlas.Id;
    private Nest Current => _plan[_index].Nest;
    private bool AtMine => Current.Id == "promilia:101:egg:150215";
    private WorldPoint Aim => _stage is Stage.Center or Stage.Hover ? _leg.Route.Points[_waypoint - 1].Position : Current.At;

    public EggActivity(GameSession game, AtlasInfo atlas, EggStop[] plan, DateTime day, string label,
        string content, Action<EggResult, byte[]?> record, Func<WorldPoint?, EggStop[]> rank)
    {
        _rank = plan.Length > 1 ? rank : null;
        game.Navigation.MapKeyOnly = true;
        (_game, _atlas, _plan, _day, _label, _record) = (game, atlas, plan, day, label, record);
        _reader = new(content, game);
    }

    public void SkipCurrent(long run, string id) => Interlocked.Exchange(ref _skip, new(run, id));

    public void Reset(long releasedAt)
    {
        _game.Reset();
        _game.Spatial.Attach(null);
        _connect = false;
        _stage = Stage.Depart;
        _before = null;
        _dismiss = null;
        _walking.Reset();
        _lastFrame = -1;
        // A pause or home visit can outlast the entire world confirmation window.
        _until = Math.Max(releasedAt, Environment.TickCount64) + 240;
    }

    private void Begin(RunContext run)
    {
        var stop = _plan[_index];
        _leg = _connect ? stop.Preferred : _alternate ? stop.Alternate ?? stop.Direct : stop.Direct;
        _game.Spatial.Attach(null);
        var route = _leg.Route;
        _inbound = FineApproach.Inbound(_atlas, route.Points);
        bool direct = !_leg.SideEntry && route.Points[^1].Position == Current.At;
        _travel = RouteMovement.Depart(_game, _atlas, route, _leg.OriginZ, direct || _retries == 0
            ? (index, here) => FineApproach.BrakeForAlignment(_atlas, route.Points, index, here, direct) : null);
        _waypoint = _landings = _steps = _scrolls = 0;
        _menuUntil = _nextMineRead = 0;
        _walkIn = _leg.WalkFrom.HasValue;
        _facingTapped = false;
        _lastBlindStep = -1;
        _lastBlindTurns = 0;
        _pickupFallbacks = 0;
        _assigned = _jumped = false;
        _hint = _leg.Route.Points[0].Teleport == null ? _measured : null;
        _measured = null;
        _deadline = run.NowMs + (long)(_leg.Seconds * 2400) + 55000;
        _stage = Stage.Travel;
        run.Stage(run.Live with { ActiveLine = Current.Id, GoalIndex = _index, Status = "egg.depart",
            Pose = _hint, Target = Current.At, Prediction = null, Rejoin = null },
            $"{Current.Id} attempt={_retries + 1} via={_leg.Route.Points.Length - (_leg.LevelFinish ? 2 : 3)} " +
            $"from={_hint} narrow={_leg.Narrow} z={_leg.OriginZ:F2}->{Current.Z:F2} " +
            $"cruise={_leg.Route.Points[0].HoldTarget?.Z:F1} pass={_leg.Route.Points[1].Kind == WaypointKind.Pass}");
    }

    private StepResult Finish(RunContext run)
    {
        int completed = run.Live.CompletedActions;
        run.Submit(Spec, OutputField.Actions, completed);
        run.Submit(Spec, OutputField.Skipped, Count - completed);
        if (completed == Count)
        {
            if (Count == 0) run.Describe("egg.empty");
            return StepResult.Done;
        }
        run.Warn("egg.incomplete");
        if (run.FailureReason.Length == 0) run.Fail("egg.incomplete");
        return completed == 0 ? StepResult.Unavailable : StepResult.Partial;
    }

    private StepResult Miss(RunContext run, string reason)
    {
        run.Release();
        return AdvanceTarget(run, Record(run, reason, DateTimeOffset.UtcNow));
    }

    private EggResult Record(RunContext run, string reason, DateTimeOffset time, string? eggName = null)
    {
        double? error = _measured is { } point ? _atlas.DistanceMeters(point, Current.At) : null;
        var result = new EggResult(time, MapId, Current.Id, Current.Name, reason,
            _measured, error, _retries + 1, EggName: eggName, AttemptId: run.Id, Interactions: _interactions);
        // Commit before the optional re-read. Pause and day rollover must preserve this receipt.
        if (reason == "egg.taken") run.Update(run.Live with { CompletedActions = run.Live.CompletedActions + 1 });
        _record(result, null);
        run.Stage(reason, $"{Current.Id} d={error:F2}m tries={result.Attempts} egg={eggName} interactions={_interactions}");
        return result;
    }

    private StepResult AdvanceTarget(RunContext run, EggResult result)
    {
        bool success = result.Reason == "egg.taken";
        _index++;
        _retries = _interactions = _blindAttempts = 0;
        _alternate = false;
        Reset(run.NowMs);
        _connect = success && result.Error <= 1.5;
        _until = run.NowMs + (success ? 900 : 350);
        run.Update(run.Live with { Status = success ? "egg.advance" : result.Reason, GoalIndex = _index,
            Target = null, ActiveLine = null, Prediction = null });
        return _closing ? StepResult.Continue : BetweenTargets(run);
    }

    private StepResult BetweenTargets(RunContext run)
    {
        if (_index >= Count) return Finish(run);
        _stage = Stage.BetweenTargets;
        return StepResult.Continue;
    }

    private StepResult Retry(RunContext run, string reason)
    {
        if (_retries >= 1 || _interactions >= MaxInteractions) return Miss(run, reason);
        run.Release();
        double? error = (run.Live.Pose ?? _hint) is { } location ? _atlas.DistanceMeters(location, Current.At) : null;
        int point = _stage == Stage.Travel ? _waypoint + 1 : _waypoint;
        run.Stage("egg.retry", $"{Current.Id} {reason} stage={_stage} point={point} " +
            $"lastNestDistance={error:F2} steps={_steps} interactions={_interactions} landings={_landings}");
        _alternate = _leg.Route.Points[0].Teleport.HasValue && _stage == Stage.Travel;
        _retries++;
        Reset(run.NowMs);
        return StepResult.Continue;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        // The scheduler checks RouteBoundary once before this step, even during the departure delay.
        if (_stage == Stage.BetweenTargets) _stage = Stage.Depart;
        if (_closing || _stage == Stage.ExitMine)
        {
            // Keep generic recovery out of the card or facility fade-out.
            if (run.NowMs >= _until + 5500)
            {
                if (_stage == Stage.ExitMine) return Retry(run, "egg.interrupted");
                if (_dismiss is { } pending)
                    run.Stage("egg.check", $"{pending.Id} closeTimeout=True requests={pending.Requests} labelReads={pending.Reads}");
                run.Status("egg.waitWorld");
                return StepResult.Review;
            }
            if (frame == null || frame.Sequence == _lastFrame || frame.CapturedMs < _until ||
                frame.CapturedMs < _nextRead || !Usable(frame, run)) return StepResult.Continue;
            _lastFrame = frame.Sequence;
            _nextRead = frame.CapturedMs + 160;
            var visible = await _game.ReadWorldAsync(frame, cancel).ConfigureAwait(false) != null;
            if (visible) _dismiss = null;
            else if (_closing && _dismiss is { } pendingClose)
                await RecheckCard(pendingClose, frame, run, cancel).ConfigureAwait(false);
            if (!_walking.ConfirmCurrent(visible, frame.CapturedMs, 140)) return StepResult.Continue;
            _walking.Reset();
            if (_stage == Stage.ExitMine)
            {
                run.Stage("egg.worldReady", $"{Current.Id} afterMine=true");
                Settle(Stage.Ground, run, 12000);
                return StepResult.Continue;
            }
            _closing = false;
            run.Stage("egg.worldReady");
            return BetweenTargets(run);
        }
        if (_index >= Count) return Finish(run);
        // A confirmed pickup survives a pause and can no longer time out into another interaction.
        if (_card is { } card) return await CaptureCard(card, frame, run, cancel).ConfigureAwait(false);
        if (DiscoverySnapshot.ScanDay(DateTimeOffset.UtcNow) != _day)
        {
            run.Release();
            run.Warn("egg.newDay");
            return Finish(run);
        }
        if (Interlocked.Exchange(ref _skip, null) is { } skip && skip.Run == run.Id && skip.Id == Current.Id)
            return Miss(run, "egg.skipped");
        if (run.NowMs < _until) return StepResult.Continue;
        if (_stage == Stage.Depart)
        {
            if (_rank is { } rank && frame != null && Usable(frame, run) &&
                await _game.ReadWorldAsync(frame, cancel).ConfigureAwait(false) is { InCombat: false } sceneAtStart &&
                _game.Locator?.LocateMini(frame, sceneAtStart, null, true, cancel) is
                    { Ambiguous: false, Score: >= .60, Position: { } start } && Usable(frame, run))
            {
                _plan = rank(start);
                run.Stage("egg.depart", $"origin={start} first={Current.Id}");
            }
            _rank = null;
            Begin(run);
        }
        if (_stage == Stage.Travel) return await Travel(frame, run, cancel).ConfigureAwait(false);
        if (_stage == Stage.Reward && run.NowMs > _deadline)
        {
            run.Stage("egg.check", $"{Current.Id} attempt={_interactions} noRewardMs={run.NowMs - _interactedAt}");
            if (_interactions >= MaxInteractions) return Miss(run, "egg.unverified");
            // Keep the search budget and facing history. A missed pickup isn't a new landing.
            _stage = Stage.Ground;
            _fine.Clear();
            _deadline = run.NowMs + 12000;
            run.Status("egg.search");
        }
        if (run.NowMs > _deadline) return Retry(run, _stage == Stage.Ground ? "egg.noPrompt" : "egg.unstable");
        if (frame == null || frame.Sequence == _lastFrame || frame.CapturedMs < _until ||
            frame.CapturedMs < _nextRead || !Usable(frame, run)) return StepResult.Continue;
        _lastFrame = frame.Sequence;
        // The facility hides the entire HUD. Check its title before world recognition or
        // reward processing, then wait passively for the world without sending another Esc.
        bool checkMine = AtMine && _stage is Stage.Land or Stage.Ground or Stage.Reward;
        if (checkMine && frame.CapturedMs >= _nextMineRead)
        {
            _nextMineRead = frame.CapturedMs + 1000;
            bool opened = await _reader.MineOpen(frame, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            if (!Usable(frame, run)) return StepResult.Continue;
            if (opened)
            {
                run.Release();
                run.Send(new(InputKind.Tap, _game.Settings.Bindings["menu"], 55));
                _stage = Stage.ExitMine;
                _walking.Reset();
                _before = null;
                _until = run.NowMs + 500;
                run.Stage(run.Live with { Status = "egg.exitMine" }, $"{Current.Id} frame={frame.Sequence}");
                return StepResult.Continue;
            }
        }
        if (_stage == Stage.Reward) return await CheckReward(frame, run, cancel).ConfigureAwait(false);
        var scene = await _game.ObserveAsync(frame, run, cancel, identifyingBuilding: checkMine).ConfigureAwait(false);
        if (_game.BlockedReason is { } blocked) return run.Unavailable(blocked);
        if (_game.Discontinuity != _discontinuity)
        {
            // The reason can change without a second input release.
            var reason = _game.InterruptionReason;
            // Mine identification returns safe unknown frames directly. Keep recovery passive here.
            if (checkMine && _recheck.SawBattle && scene is { Page: "ap.unknown", Overlay: null } && !scene.Hits.ContainsKey("danger"))
            {
                reason = GameSession.UnknownReason(frame);
                scene = null;
            }
            bool airborne = _stage is Stage.Center or Stage.Hover;
            bool first = _recheck.Started == null;
            if (reason == "session.battle" && !_recheck.SawBattle) _hint = _measured = null;
            if (!_recheck.Accept(reason, airborne, _game.Discontinuity - _discontinuity, run.NowMs, scene?.Page == "ap.world"))
                return Retry(run, "egg.interrupted");
            if (first)
            {
                _fine = new(_atlas, airborne);
                _hoverProgress.Reset();
                _walking.Reset();
                run.Stage("egg.align", $"{Current.Id} {_stage} recheck={reason} steps={_steps}");
            }
            if (scene != null && scene is not { Page: "ap.world", Overlay: null, InCombat: false, Transition: false })
                return Retry(run, "egg.interrupted");
            if (scene?.MiniMap == null || !Usable(frame, run) ||
                (airborne ? !scene.Flying : scene.Mounted || scene.Flying))
            {
                _walking.Reset();
                return StepResult.Continue;
            }
            // Keep the interruption active until Position confirms both unmounted samples.
            if (_stage == Stage.Land) return await Position(frame, scene, run, cancel).ConfigureAwait(false);
            _discontinuity = _game.Discontinuity;
            run.Stage("egg.align", $"{Current.Id} {_stage} recheck=world waitMs={run.NowMs - _recheck.Started}");
            _recheck = default;
            run.Status(airborne ? "egg.align" : "egg.search");
        }
        if (scene is not { Page: "ap.world", Overlay: null, InCombat: false } || !Usable(frame, run))
        {
            _fine.Clear();
            return StepResult.Continue;
        }
        return await Position(frame, scene, run, cancel).ConfigureAwait(false);
    }

    private bool Usable(Frame frame, RunContext run) => _game.IsCurrent(frame) &&
        (_game.Foreground || _game.Settings.Device.Input?.Keyboard == InputChannel.PostMessage) &&
        run.NowMs - frame.CapturedMs is >= 0 and < 1300;

    private async ValueTask<StepResult> Travel(Frame? frame, RunContext run, CancellationToken token)
    {
        if (run.NowMs > _deadline) return Retry(run, "egg.flightTimeout");
        var points = _leg.Route.Points;
        if (!_assigned)
        {
            _travel!.Target(_waypoint, _hint, _waypoint > 0, _waypoint == points.Length - 1);
            _assigned = true;
            run.Update(run.Live with { Target = points[_waypoint].Position, Status = "egg.fly" });
        }
        var arrival = await _travel!.AdvanceAsync(frame, run, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (arrival == Arrival.Approaching) return StepResult.Continue;
        if (arrival == Arrival.Review) return StepResult.Review;
        if (_game.BlockedReason is { } blocked) return run.Unavailable(blocked);
        // The mount may touch down during the final vertical hold. Recheck on site before another TP.
        if (arrival == Arrival.Unavailable && run.FailureReason == "nav.flightLost" &&
            _waypoint == points.Length - 1 &&
            run.Live.Spatial is { Flying: false } fix && fix.CapturedMs == frame?.CapturedMs)
        {
            double error = _atlas.DistanceMeters(fix.Position, points[^1].Position);
            bool direct = !_leg.SideEntry && points[^1].Position == Current.At;
            if (error <= .65 || direct && error <= FineApproach.FootRange(_leg.Narrow))
            {
                _hint = fix.Position;
                _waypoint++;
                Settle(fix.Mounted ? Stage.Hover : Stage.Ground, run, fix.Mounted ? 18000 : 20500);
                run.Stage("egg.align", $"{Current.Id} touchdown={_stage} d={_atlas.DistanceMeters(fix.Position, Current.At):F2}");
                return StepResult.Continue;
            }
        }
        if (arrival != Arrival.Confirmed) return Retry(run, run.FailureReason.Length > 0 ? run.FailureReason : "egg.flightFailed");
        _hint = run.Live.Pose;
        _assigned = false;
        _waypoint++;
        if (_waypoint > 1 && _waypoint < points.Length && points[_waypoint - 1].Position == points[_waypoint].Position)
            Settle(Stage.Center, run, 16000);
        if (_waypoint == points.Length) Settle(Stage.Hover, run, 18000);
        return StepResult.Continue;
    }

    private void Settle(Stage stage, RunContext run, int timeout)
    {
        run.Release();
        _fine = new(_atlas, stage != Stage.Ground, justLanded: stage == Stage.Ground);
        _hoverProgress.Reset();
        _hoverPulseMs = 0;
        _recheck = default;
        _discontinuity = _game.Discontinuity;
        _stage = stage;
        _steps = _turns = 0;
        _groundChecked = false;
        _until = run.NowMs + 320;
        _deadline = run.NowMs + timeout;
        if (stage == Stage.Ground) run.Update(run.Live with { Target = Current.At, Status = "egg.search" });
        else run.Status("egg.align");
    }

    private async ValueTask<StepResult> Position(Frame frame, Scene scene, RunContext run, CancellationToken token)
    {
        if (_stage == Stage.Land && scene.Mounted)
        {
            _walking.Reset();
            if (_landings >= 2) return Retry(run, "egg.mount");
            Dismount(scene, run);
            return StepResult.Continue;
        }
        bool justLanded = _stage == Stage.Land && !scene.Mounted;
        if (justLanded)
        {
            if (!_walking.ConfirmCurrent(true, frame.CapturedMs, 95)) return StepResult.Continue;
            Settle(Stage.Ground, run, 20500);
            // The confirmation frame may already show a selected egg. All other
            // actions still wait for ground settling and three new fixes.
            if (AtMine || scene.Flying) return StepResult.Continue;
        }
        bool ground = _stage == Stage.Ground;
        // A slightly low estimate can leave the mount standing on a ledge.
        bool perched = _stage == Stage.Hover && scene.Mounted && !scene.Flying && run.NowMs - _until >= 1000;
        if (ground ? scene.Mounted : !scene.Flying && !perched)
        {
            _fine.Clear();
            return StepResult.Continue;
        }
        _nextRead = frame.CapturedMs + (ground && _turns > 0 && _steps == 0 && !_facingTapped ? 50 : 80);
        if (_game.Locator!.LocatePrecise(frame, scene, _hint ?? Aim, token) is not { Position: { } p } fix ||
            _atlas.DistanceMeters(p, Aim) > 9 || _leg.Narrow && fix.Score < .45)
        {
            _fine.Clear();
            return StepResult.Continue;
        }
        run.Measure(p, fix.Score, run.Live with { CameraDeg = scene.CameraDeg, HeadingDeg = scene.HeadingDeg });
        _hint = p;
        bool offset = _stage == Stage.Hover && Aim != Current.At;
        bool offsetDescent = _stage == Stage.Center && _waypoint == _leg.Route.Points.Length - 1 && Aim != Current.At;
        bool precise = _leg.Narrow || offset || offsetDescent;
        var stable = _fine.Stable(p, frame.CapturedMs, precise ? .22 : .35, scene.HeadingDeg);
        // An already selected pickup can be used while the position window fills.
        // Keep scrolling, blind input and walking behind the three-fix check.
        if (justLanded || stable is not { } here)
        {
            if (ground && !AtMine && !fix.Ambiguous && fix.Score >= .60 && _atlas.DistanceMeters(p, Aim) <= 1.5 &&
                _interactions < MaxInteractions && frame.CapturedMs >= _menuUntil &&
                _reader.Prompt(frame) is { Selected: true } selected && Usable(frame, run))
            {
                _measured = p;
                if (!_groundChecked && _steps == 0 && _interactions == 0)
                    run.Log.Add("egg.search", $"{Current.Id} quick=True d={_atlas.DistanceMeters(p, Aim):F2} " +
                        $"bearing={Geometry.Bearing(p, Aim):F0} camera={scene.CameraDeg:F0} heading={scene.HeadingDeg:F0} score={fix.Score:F2}");
                await StartPickup(frame, scene, run, selected, token).ConfigureAwait(false);
            }
            if (justLanded) _fine.Clear();
            return StepResult.Continue;
        }
        if (_stage == Stage.Hover && _steps == 0 && _turns == 0 && !_leg.SideEntry && Aim == Current.At &&
            _measured is { } beforeDescent)
            run.Log.Add("egg.align", $"{Current.Id} descentDrift={_atlas.DistanceMeters(beforeDescent, here):F3} " +
                $"score={fix.Score:F2} ambiguous={fix.Ambiguous}");
        _measured = here;
        double distance = _atlas.DistanceMeters(here, Aim);
        int limit = ground && !_leg.WalkFrom.HasValue ? 10 : _stage == Stage.Hover && precise && distance <= .65 ? 18 : 14;
        if (ground && _interactions >= MaxInteractions) return Miss(run, "egg.unverified");
        if (ground && distance <= .75) _walkIn = false;
        bool walkingIn = ground && _walkIn && _fine.WalkingIn(here, Current.At, _leg.WalkFrom);
        EggPrompt prompt = default;
        if (ground && distance <= 6)
        {
            if (AtMine && frame.CapturedMs < _menuUntil) return StepResult.Continue;
            prompt = AtMine ? await _reader.MinePrompt(frame, token).ConfigureAwait(false) : _reader.Prompt(frame);
        }
        var cone = _game.Locator.ReadCamera(frame, scene, p, fix.Score);
        bool reliableView = cone is { Reliable: true } || scene.CameraDeg.HasValue;
        double? camera = cone is { Reliable: true } seen ? seen.Angle : scene.CameraDeg;
        var (direction, source) = ground ? _fine.GroundView(camera, frame.CapturedMs) :
            (camera ?? cone?.Angle, reliableView ? ViewSource.Camera : ViewSource.Weak);
        bool canFace = source is ViewSource.Camera or ViewSource.Arrow or ViewSource.Mouse;
        double bearing = Geometry.Bearing(here, offset ? Current.At : Aim);
        double? yaw = direction is { } facing ? Geometry.Turn(facing, bearing) : null;
        if (ground && !_groundChecked)
        {
            _groundChecked = true;
            run.Stage("egg.search", $"{Current.Id} d={distance:F2} bearing={bearing:F0} camera={camera:F0} " +
                $"heading={scene.HeadingDeg:F0} source={source} yaw={yaw:F0} walkIn={walkingIn} rows={prompt.Rows} selected={prompt.Selected}");
            // The prompt can appear a few frames after the mount icon disappears.
            if (prompt.Rows == 0 && distance <= 1.5)
            {
                _nextRead = frame.CapturedMs + 240;
                return StepResult.Continue;
            }
        }
        if (!Usable(frame, run)) return StepResult.Continue;
        bool direct = !ground && !_leg.SideEntry && Aim == Current.At;
        if (!ground && _steps == 0 && _turns == 0 && _waypoint >= 2)
        {
            var from = _leg.Route.Points[_waypoint - 2].Position;
            double? course = direct ? _inbound : from != Aim ? Geometry.Bearing(from, Aim) : null;
            if (course is double inbound)
            {
                var (ahead, side) = _fine.Project(here, Aim, inbound);
                run.Log.Add("egg.align", $"{Current.Id} {_stage} inbound={inbound:F0} ahead={ahead:F2} " +
                    $"side={side:F2} heading={scene.HeadingDeg:F0} attempt={_retries + 1}");
            }
        }
        bool noPrompt = ground && prompt.Rows == 0 && !fix.Ambiguous && fix.Score >= .45 &&
            frame.CapturedMs >= _menuUntil;
        // On a rear landing let the normal camera turn run before choosing a movement key.
        if (noPrompt && !_facingTapped && _steps == 0 && !walkingIn &&
            FineApproach.ReadyForLandingTap(yaw, _turns, run.NowMs + 1600 < _deadline) &&
            FineApproach.LandingKeys(distance, bearing, Geometry.Bearing(p, Aim), camera, scene.HeadingDeg) is { } keys)
        {
            token.ThrowIfCancellationRequested();
            FaceOnFoot(scene, run, keys, distance, bearing, camera);
            return StepResult.Continue;
        }
        bool blind = !AtMine && noPrompt && _blindAttempts < MaxBlind &&
            (_interactions == 0 || frame.CapturedMs - _interactedAt >= BlindIntervalMs) &&
            FineApproach.BlindOpportunity(_steps, _lastBlindStep,
                _turns > _lastBlindTurns && yaw is >= -30 and <= 30, _steps >= limit) &&
            FineApproach.CanReachNest(distance, bearing, scene.HeadingDeg);
        if (blind || (AtMine ? prompt.Selected : prompt.TryPickup(_pickupFallbacks, _scrolls)))
        {
            await StartPickup(frame, scene, run, prompt, token).ConfigureAwait(false);
            return StepResult.Continue;
        }
        if (prompt.Wheel != 0)
        {
            if (_scrolls >= MaxScrolls) return Retry(run, "egg.noPrompt");
            token.ThrowIfCancellationRequested();
            Scroll(frame, scene, run, prompt);
            return StepResult.Continue;
        }
        // Keep still while the list animates after a wheel notch.
        if (ground && frame.CapturedMs < _menuUntil)
        {
            _nextRead = frame.CapturedMs + 200;
            return StepResult.Continue;
        }
        bool outerTurn = _stage == Stage.Center && _leg.LevelFinish && _waypoint == _leg.Route.Points.Length - 2;
        bool readyOutside = outerTurn && _steps >= 4 && !fix.Ambiguous && fix.Score >= .60 &&
            Math.Max(distance, _atlas.DistanceMeters(p, Aim)) <= .95;
        bool facingIn = direct && FineApproach.FacingIn(_inbound, scene.HeadingDeg);
        double error = Math.Max(distance, _atlas.DistanceMeters(p, Aim));
        bool inZone = direct && _fine.InZone(here, p, Aim, _inbound);
        bool ending = _steps >= limit || run.NowMs + 1600 >= _deadline;
        bool reliable = !fix.Ambiguous && fix.Score >= .55;
        if (_stage == Stage.Center)
        {
            if (direct ? FineApproach.CanDescend(error, _leg.Narrow, inZone) ||
                FineApproach.FinishDescent(error, _leg.Narrow, _steps, ending, reliable)
                : readyOutside || distance <= (offsetDescent ? .4 : .65))
            {
                if (outerTurn)
                    run.Stage("egg.align", $"{Current.Id} entryError={distance:F2} steps={_steps} " +
                        $"dropTo={_leg.Route.Points[_waypoint].HoldTarget?.Z:F2} levelFinish=True");
                if (direct)
                    run.Stage("egg.align", $"{Current.Id} descent=True d={distance:F2} inbound={_inbound:F0} " +
                        $"heading={scene.HeadingDeg:F0} steps={_steps}");
                _stage = Stage.Travel;
                _deadline = run.NowMs + 85000;
                return StepResult.Continue;
            }
        }
        bool hover = _stage == Stage.Hover;
        bool exhausted = hover && ending;
        bool stalled = false;
        if (hover && !perched && !fix.Ambiguous && fix.Score >= .45)
        {
            // Count only commanded motion. Waiting for a stable fix or rotating in place
            // must not make a slow capture session look like a blocked mount.
            double u = _atlas.UnitsPerMeter;
            stalled = _hoverProgress.Update(new(here.X / u, here.Y / u), true, _hoverPulseMs / 1000d,
                distance) != StuckSeverity.None;
        }
        bool nearby = hover && !fix.Ambiguous && fix.Score >= .45 &&
            (!direct || _fine.InZone(here, p, Aim, facingIn ? _inbound : null, core: .40, reach: .80)) &&
            FineApproach.CanDropNearby(error, offset, _steps, stalled, exhausted, perched);
        bool onFoot = hover && direct && !nearby && FineApproach.TryOnFoot(error, _leg.Narrow,
            exhausted || perched || stalled && _steps >= 5 && error <= .65,
            reliable || error <= .65 && !fix.Ambiguous && fix.Score >= .45);
        // Re-read the camera after each bounded turn. Neither turn nor walk on a visible prompt.
        bool atCore = direct && hover && FineApproach.AtCore(error, !fix.Ambiguous && fix.Score >= .45);
        bool faceNest = walkingIn || !atCore && (hover || direct || ground && _steps == 0) &&
            (offset ? distance <= .32 : distance is >= .18 and <= 1.6);
        if (faceNest && !perched && !nearby && !onFoot && _turns < (walkingIn ? 6 : 4) &&
            yaw is { } angle && Math.Abs(angle) > 30 &&
            canFace && run.NowMs + 1600 < _deadline)
        {
            _turns++;
            _game.TurnToward(run, scene, angle, 180, ground ? _fine.GroundCourse : null);
            _until = run.NowMs + 180;
            _fine.AfterTurn();
            run.Stage("egg.align", $"{Current.Id} {_stage} d={distance:F2} yaw={angle:F0} turn={_turns} " +
                $"source={source} heading={scene.HeadingDeg:F0} expected={_fine.GroundCourse.Angle:F0}");
            return StepResult.Continue;
        }
        // Offset waypoints already account for dismount drift. Do not shorten this approach a second time.
        bool aligned = hover && !offset &&
            (!direct || inZone && facingIn && _fine.AlignedLanding(_atlas.DistanceMeters(p, Aim),
                Geometry.Bearing(p, Aim), direction, scene.HeadingDeg, true)) &&
            _fine.AlignedLanding(distance, bearing, direction, scene.HeadingDeg, direct || _leg.Narrow);
        bool normalDrop = aligned || (direct ? atCore : distance <= (precise ? .32 : .62) ||
            perched && offset && distance <= .4 || !precise && _steps >= 9 && distance <= 1.4);
        double? arrow = hover && !offset && !normalDrop && !nearby && (_retries == 0 || direct) &&
            !perched && !stalled && !exhausted && !fix.Ambiguous && fix.Score >= .60 &&
            reliableView && yaw is >= -30 and <= 30 && distance <= 1.6
            ? _fine.HoverArrow(here, Aim) : null;
        bool forwardDrop = direct && arrow is double stableHeading &&
            _fine.ForwardLanding(here, p, Aim, stableHeading, _leg.Narrow);
        bool nearDrop = direct && !forwardDrop && arrow is double headingNow &&
            _fine.ForwardLanding(here, p, Aim, headingNow, _leg.Narrow, allowNear: true);
        bool close = (!direct || inZone && facingIn) && arrow is double forward && _fine.CloseLanding(here, p, Aim, forward);
        // With a reliable near view, turn the camera first and advance along it.
        // Never steer toward a lateral offset just to improve the last few centimetres.
        var aim = direct && distance > 1.6 ? _fine.LineUp(here, Aim, _inbound) :
            direct && _stage == Stage.Center ? _fine.DescentAim(here, Aim) :
            hover && !offset && yaw is >= -30 and <= 30 && _steps < 8
                ? _fine.Approach(here, Aim, _leg.Narrow) : Aim;
        var pulse = _fine.Plan(here, aim, direction, _steps, precise && !walkingIn,
            canFace && (ground || direct || hover && !offset && distance <= 1.6),
            scaleShort: direct && reliableView && reliable && distance > .75);
        bool stopShort = direct && !close && _fine.HoldBeforeCrossing(here, p, Aim, _inbound, arrow, pulse);
        if (hover && (normalDrop || forwardDrop || nearDrop || nearby || onFoot || close || stopShort))
        {
            string reason = normalDrop ? "normal" : forwardDrop ? "forward" : nearDrop ? "near" :
                onFoot ? "onFoot" : close ? "close" : stopShort ? "hold" :
                perched ? "perched" : exhausted ? "limit" : "stalled";
            double toNest = _atlas.DistanceMeters(here, Current.At);
            string forecast = "";
            if (scene.HeadingDeg is double heading)
            {
                var predicted = FineApproach.Landing(toNest, bearing, heading);
                forecast = $" ahead={predicted.Ahead:F2} side={predicted.Side:F2}";
            }
            run.Stage("egg.land", $"{Current.Id} d={toNest:F2} releaseError={distance:F2} bearing={bearing:F0} camera={direction:F0} " +
                $"heading={scene.HeadingDeg:F0} yaw={yaw:F0} aligned={aligned} reason={reason} steps={_steps} pulseMs={_hoverPulseMs} " +
                $"inbound={_inbound:F0} inZone={inZone}{forecast}");
            Dismount(scene, run);
            return StepResult.Continue;
        }
        if (perched) return Retry(run, "egg.unstable");
        if (_steps >= limit || ground && !walkingIn && distance > (_leg.Narrow ? 2 : 4.5))
            return Retry(run, ground ? "egg.noPrompt" : "egg.unstable");
        // One short W aligns the arrow. Do not infer camera or walking speed from that tiny displacement.
        if (ground && !_facingTapped && _steps == 0 && canFace && direction is double view &&
            FineApproach.NeedsFacingTap(distance, yaw, view, scene.HeadingDeg, _turns > 0, !reliableView))
        {
            token.ThrowIfCancellationRequested();
            int ms = _leg.Narrow ? 30 : 40;
            _game.Act(run, scene, new(InputKind.Tap, _game.Settings.Bindings["forward"], ms), ms + 320);
            _facingTapped = true;
            _until = run.NowMs + ms + 320;
            _fine.AfterFacingTap(scene.HeadingDeg);
            run.Stage("egg.align", $"{Current.Id} Ground face={ms}ms d={distance:F2} camera={camera:F0} " +
                $"heading={scene.HeadingDeg:F0} source={source} view={view:F0}");
            return StepResult.Continue;
        }
        if (ground && !_leg.Narrow && _steps >= 6 && !_jumped && distance > .8)
        {
            _jumped = true;
            _game.Key(run, scene, "jump", 720);
            _until = run.NowMs + 820;
            _fine.Clear();
            return StepResult.Continue;
        }
        var step = _fine.Apply(here, pulse);
        _steps++;
        foreach (var key in step.Keys)
            run.Send(new(InputKind.Tap, _game.Settings.Bindings[key], step.Ms));
        if (hover) _hoverPulseMs += step.Ms;
        _until = run.NowMs + step.Ms + (ground ? 295 : 410);
        run.Stage("egg.adjust", $"{Current.Id} {_stage} d={distance:F2} score={fix.Score:F2} " +
            $"camera={camera:F0} heading={scene.HeadingDeg:F0} source={source} yaw={yaw:F0} " +
            $"{string.Join('+', step.Keys)} {step.Ms}ms");
        return StepResult.Continue;
    }

    private void FaceOnFoot(Scene scene, RunContext run, string[] keys, double distance, double bearing, double? camera)
    {
        int ms = _leg.Narrow || distance <= .38 ? 30 : 40;
        foreach (var key in keys) run.Send(new(InputKind.Tap, _game.Settings.Bindings[key], ms));
        _steps++;
        _facingTapped = true;
        // Only forward motion can realign the character with the camera.
        if (keys is ["forward"]) _fine.AfterFacingTap(scene.HeadingDeg);
        else _fine.AfterTurn();
        if (_stage == Stage.Ground) _until = run.NowMs + ms + 320;
        run.Stage("egg.align", $"{Current.Id} {_stage} face={ms}ms keys={string.Join('+', keys)} d={distance:F2} " +
            $"bearing={bearing:F0} camera={camera:F0} heading={scene.HeadingDeg:F0}");
    }

    private async ValueTask StartPickup(Frame frame, Scene scene, RunContext run, EggPrompt prompt, CancellationToken token)
    {
        _before = await _reader.Reward(frame, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (Usable(frame, run)) Interact(scene, run, prompt);
    }

    private void Dismount(Scene scene, RunContext run)
    {
        _landings++;
        _game.Key(run, scene, "mount", 1150);
        _stage = Stage.Land;
        _until = run.NowMs + 1250;
        _deadline = run.NowMs + 6000;
        run.Status("egg.land");
    }

    private void Scroll(Frame frame, Scene scene, RunContext run, EggPrompt prompt)
    {
        _game.Act(run, scene, new(InputKind.Scroll, From: frame.Content.Center, Value: prompt.Wheel), 350);
        _until = run.NowMs + 350;
        _menuUntil = _until + 900;
        _scrolls++;
        run.Stage("egg.search", $"{Current.Id} rows={prompt.Rows} offset={prompt.Offset} wheel={prompt.Wheel} scroll={_scrolls} " +
            $"icon={prompt.IconX},{prompt.IconY} score={prompt.Score:F2}");
    }

    private void Interact(Scene scene, RunContext run, EggPrompt prompt)
    {
        _interactions++;
        bool blind = prompt.Rows == 0;
        _pendingBlindStep = blind && !_walkIn && _steps < (_leg.WalkFrom.HasValue ? 14 : 10) &&
            _measured is { } here && _atlas.DistanceMeters(here, Current.At) > .38;
        if (blind)
        {
            _blindAttempts++;
            _lastBlindStep = _steps;
            _lastBlindTurns = _turns;
        }
        else if (!prompt.Selected) _pickupFallbacks++;
        _game.Act(run, scene, new(InputKind.Tap, _game.Settings.Bindings["interact"], 800), 850);
        _stage = Stage.Reward;
        _interactedAt = run.NowMs;
        _until = _interactedAt + 850;
        // Real cards can take 3.4–3.9 s. A disappearing prompt must get the full reward window.
        _deadline = _interactedAt + 4700;
        run.Status("egg.check");
        run.Stage("egg.check", $"{Current.Id} interact={_interactions} rows={prompt.Rows} scrolls={_scrolls} " +
            $"icon={prompt.IconX},{prompt.IconY} score={prompt.Score:F2} " +
            $"mode={(blind ? "blind" : prompt.Selected ? "selected" : "fallback")} blind={_blindAttempts} steps={_steps}");
    }

    private void AdjustWhileWaiting(Frame frame, Scene scene, RunContext run, CancellationToken token)
    {
        if (_measured is not { } here || _game.Locator!.LocatePrecise(frame, scene, here, token) is not
            { Position: { } p, Score: >= .60, Ambiguous: false } fix || _atlas.DistanceMeters(here, p) > .22) return;
        var cone = _game.Locator.ReadCamera(frame, scene, p, fix.Score);
        double? camera = cone is { Reliable: true } seen ? seen.Angle : scene.CameraDeg;
        double distance = _atlas.DistanceMeters(here, Current.At), bearing = Geometry.Bearing(here, Current.At);
        var keys = FineApproach.LandingKeys(distance, bearing, Geometry.Bearing(p, Current.At), camera,
            scene.HeadingDeg, afterBlind: true);
        token.ThrowIfCancellationRequested();
        if (keys != null && Usable(frame, run)) FaceOnFoot(scene, run, keys, distance, bearing, camera);
    }

    private async ValueTask<StepResult> CheckReward(Frame frame, RunContext run, CancellationToken token)
    {
        _nextRead = frame.CapturedMs + 250;
        var receipt = await _reader.Reward(frame, token, _before).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!Usable(frame, run)) return StepResult.Continue;
        if (receipt.ChangedFrom(_before!) is not { } area)
        {
            // At the mine the next highlighted row can already be the facility.
            if (AtMine || _interactions >= MaxInteractions || frame.CapturedMs - _interactedAt < 1050) return StepResult.Continue;
            // Herbs share the pickup icon. Keep the original reward baseline across the whole list.
            var prompt = _reader.Prompt(frame);
            bool pickup = prompt.TryPickup(_pickupFallbacks, _scrolls);
            // Keep checking the original receipt. A missed blind interaction may overlap
            // one short ground adjustment, never a camera turn, menu key or second blind F.
            bool adjust = prompt.Rows == 0 && _pendingBlindStep && frame.CapturedMs - _interactedAt <= 2500;
            _pendingBlindStep = false;
            if (!adjust && (prompt.Rows == 0 || !pickup && _scrolls >= MaxScrolls)) return StepResult.Continue;
            if (await _game.ReadWorldAsync(frame, token).ConfigureAwait(false) is not
                { InCombat: false, Mounted: false } scene || !Usable(frame, run)) return StepResult.Continue;
            token.ThrowIfCancellationRequested();
            if (adjust) AdjustWhileWaiting(frame, scene, run, token);
            else if (pickup) Interact(scene, run, prompt);
            else Scroll(frame, scene, run, prompt);
            return StepResult.Continue;
        }
        var confirmed = DateTimeOffset.UtcNow;
        run.Stage("egg.check", $"{Current.Id} attempt={_interactions} rewardMs={frame.CapturedMs - _interactedAt} " +
            $"center={area == receipt.Center}");
        if (area != receipt.Center)
        {
            run.Release();
            var result = Record(run, "egg.taken", confirmed, _reader.Name(receipt.Loot));
            if (EggReader.Evidence(frame, area) is { } jpeg) _record(result, jpeg);
            return AdvanceTarget(run, result);
        }

        _nextRead = frame.CapturedMs + 300;
        _card = new(frame.CapturedMs, Record(run, "egg.taken", confirmed, _reader.Name(receipt.Card)));
        return StepResult.Continue;
    }

    public void Dispose()
    {
        _reader.Dispose();
        _game.Dispose();
    }
}
