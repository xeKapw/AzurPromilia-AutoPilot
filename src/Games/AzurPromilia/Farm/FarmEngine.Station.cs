using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia.Farm;

public sealed partial class FarmEngine
{
    private bool Mixed => _route.Purpose == RoutePurpose.Mixed;
    private FarmPreset? EncounterOptions => Mixed ? _route.FarmOptions : null;
    private long _watchFrame = -1;
    private bool _walkingEntry;
    private PatrolRotation? _arrivalRotation;
    private long _scannedAt = -1;
    private bool _bossPoint, _bossEngaged, _checkingBoss, _lockedBoss;
    public bool BossUnconfirmed { get; private set; }
    private BossReading? _bossBar;
    private readonly BossEncounter _bossEvidence = new();
    private WorldPoint _bossHit;
    private WorldPoint? _bossContact;
    private BossMapCheck? _challenges;
    private bool _probedMap;
    private WorldPoint? _bossSite;
    private int _returnTurns, _returnSteps;
    private long _returnAfter, _lostStarAt, _relockBossAt;
    public (WorldPoint Hit, WorldPoint End)? BossFinish { get; private set; }

    public void SelectShinyRoster(bool boss)
    {
        if ((boss ? _bossOutput : _normalOutput) is { } plan) _game.RecoveryRoster(plan);
    }

    // The line has already reached this point with the patrol controller. No origin,
    // mount, travel or auto-advance state belongs to a borrowed station.
    public void BeginStation(RunContext run, int index, bool fight, PatrolRotation flight, WorldPoint? bossSite = null,
        BossMapCheck? challenges = null)
    {
        if (!Mixed || fight && _route.Points[index].Station?.Combat != "s")
            throw new DataError("route.purpose");
        _index = index;
        _bossPoint = fight && _route.Points[index].Station?.Mode == "boss";
        SelectShinyRoster(_bossPoint);
        _bossSite = _bossPoint ? bossSite : null;
        _challenges = _bossSite != null ? challenges : null;
        _probedMap = false;
        _bossContact = null;
        _returnTurns = _returnSteps = 0;
        _returnAfter = 0;
        _bossEngaged = false;
        _lostStarAt = _relockBossAt = 0;
        _bossEvidence.Reset();
        _checkingBoss = _lockedBoss = BossUnconfirmed = false;
        BossFinish = null;
        _mode = Mode.Land;
        _landNext = fight ? Next.FightHere : Next.Line;
        _landingScan = null;
        // A mounted TP and a transit dismount only need one radar refresh.
        _arrivalRotation = MixedRoute.SingleLandingScan(_route, index, fight) ? flight : null;
        _arrivalRotation?.BeginLanding();
        _notFlyingStreak = 0;
        _velocity = default;
        _lastFixMs = _lastFixAt = 0;
        _lastHere = run.Live.Pose;
        _hasVelocity = _located = _slotTwo = false;
        _idleReference = _bar = null;
        _script.Clear();
        _keys.Forget();
        run.Release();
        _settle.Reset();
        _walkingEntry = fight && !run.Live.Mounted && !run.Live.Flying;
        if (run.Live.Flying)
        {
            // Arrival already stopped forward input. Verify rest before the party scan.
            long now = run.NowMs;
            var live = run.Live;
            // Reuse the controller's measured arrival, never its prediction. The
            // stop still needs a second, independently captured position.
            bool measured = live.Pose != null && live.PoseCapture != 0 && live.PoseCapture == live.PageCapture &&
                live.PoseMs == live.PageMs && FarmGuard.LaunchFix(now, live.PoseMs, 0);
            _landingScan = new(now, measured ? live.PoseMs : now, _party.Length, stopped: true);
            if (measured && live.Pose is { } fix) _landingScan.ObserveStop(fix, live.PoseMs, live.PoseCapture);
            run.Status("farmShiny.landingScan");
        }
        else run.Status("farmShiny.landing");
    }

    // Leave the three clear-screen probes untouched during a possible kill.
    // After a genuine loss, use at most two measured steps before each probe.
    private bool ApproachLostBoss(RunContext run, Scene scene, long now, CancellationToken cancel)
    {
        if (!_bossEngaged || _bossSite is not { } site || _bossEvidence.Watching || _combo ||
            _bar != null || _bossBar != null || _search.SawStar || _search.Attempts >= 3 || !_search.Due(now) ||
            _returnSteps >= 2 || !_located || _here.DistanceTo(site) <= CombatGround.BossRadius || scene.CameraDeg == null ||
            scene.Mounted || scene.Flying || scene.Transition || _picture is not { } frame || !_game.IsCurrent(frame))
            return false;
        cancel.ThrowIfCancellationRequested();
        if (_returnTurns < 3 && !_game.FaceBoss(scene, run, _here, site, ref _returnTurns)) return true;
        _game.CombatGround.Observe(_here, frame.CapturedMs);
        int ms = _game.StepToBoss(frame, scene, run, _route.Points[_index], _route.Fences, _here, site, cancel);
        if (ms == 0) return false;
        _returnSteps++;
        _returnAfter = run.NowMs + ms + 120;
        return true;
    }

    private void ObserveBoss(Frame frame, RunContext run)
    {
        _lockedBoss = false;
        long at = frame.CapturedMs;
        if (_bar is { FixedBar: false } || !_game.IsCurrent(frame))
        {
            // A transient extra contour can be an effect on the fixed strip.
            // Do not accept a mob's lock or combo. A lasting conflict expires the contact.
            _bossEvidence.Hide(at, false);
            _checkingBoss = false;
            return;
        }
        if (_bossBar is { } reading)
        {
            if (_checkingBoss)
            {
                run.Log.Add("farm.bossResumed", $"S hp={reading.Ratio:P1}");
                run.Status("farmShiny.fight");
            }
            _checkingBoss = false;
            _lockedBoss = _game.ConfirmFarmLock(frame);
            _bossEngaged |= _inCombat || _lockedBoss;
            if (_inCombat || _lockedBoss) _bossContact = _here;
            bool opening = _fight != Stage.Loop || at - _fightStartedAt <= BossOpening.WindowMs;
            if (_bossEvidence.Read(at, reading, _inCombat, _lockedBoss, _combo, opening))
                run.Log.Add("farm.bossShift");
            if (_lockedBoss)
            {
                _bossHit = _here;
                _lostStarAt = 0;
            }
            else if (_lostStarAt == 0) _lostStarAt = at;
            return;
        }
        _lostStarAt = 0;
        if (!_bossEvidence.Watching) return;
        if (at - _lastRAt <= 4500)
        {
            _bossEvidence.Hide(at, true);
            return;
        }
        var marks = _game.BossMarks(frame);
        if (_bossEvidence.Reviewing && at >= _bossEvidence.Deadline)
            run.Log.Add("farm.bossPending", $"S {_bossEvidence.Describe()}");
        _bossEvidence.Missing(at, _inCombat, marks?.Locked == true, marks?.Combo == true, marks.HasValue);
    }

    // A review belongs to the last fight. A fresh target search has its own
    // limit and must never cancel a review just because that limit has passed.
    private FarmStep? ReviewBoss(Frame frame, RunContext run, long now)
    {
        if (!_probedMap && _bossBar == null && _bar == null && _bossEvidence is
            { Reviewing: true, Fought: true, Hit: true, Multi: false } &&
            frame.CapturedMs - _bossEvidence.LastSeen >= BossOutcome.TargetGraceMs &&
            now - _lastRAt > 4500 && StartChallenges(run)) return FarmStep.Running;
        if (!_bossEvidence.Pending)
        {
            _checkingBoss = false;
            return null;
        }
        if (!_checkingBoss)
        {
            _checkingBoss = true;
            run.Release();
            _keys.Forget();
            run.Status("farm.checkBoss");
            _search.Start();
        }
        if (!_bossEvidence.CanSearch)
        {
            _search.Start();
            return FarmStep.Running;
        }
        if (!_game.IsCurrent(frame) || now >= _bossEvidence.Deadline) return FarmStep.Running;
        var action = _search.Observe(frame.CapturedMs, false, false, false);
        if (action == LockAction.Probe)
        {
            run.Send(new(InputKind.Press, "middle", 55));
            _bossEvidence.Probe(run.NowMs);
            run.Log.Add("farmShiny.residualProbe", _search.Attempts.ToString());
        }
        if (action != LockAction.Leave || _search.Attempts != 3 ||
            !_bossEvidence.Ready(frame.CapturedMs) || !_game.ClearView(frame)) return FarmStep.Running;
        BossFinish = (_bossHit, _here);
        run.Log.Add(_bossEvidence.Burst ? "farm.bossBurst" : "farm.bossVerified", $"S {_bossEvidence.Describe()}");
        _game.Defense.Report(run);
        return SpotDone(run, now);
    }

    private bool StartChallenges(RunContext run)
    {
        if (_challenges is not { HasBaseline: true } check || !_bossContact.HasValue ||
            !_located || !_game.CanCheckChallenges || _picture is not { } live || !_game.IsCurrent(live)) return false;
        run.Release();
        _keys.Forget();
        _script.Clear();
        check.Review();
        return true;
    }

    private async ValueTask<FarmStep> CheckChallenges(BossMapCheck check, Frame? frame, RunContext run, CancellationToken token)
    {
        int revivals = _game.Revivals;
        var result = await check.StepAsync(_game, frame, run, token).ConfigureAwait(false);
        if (PartyResult(run, revivals) is { } recovery) return recovery;
        if (result == ChallengeResult.Waiting) return FarmStep.Running;
        if (result == ChallengeResult.Interrupted || !_game.CanCheckChallenges) return FarmStep.Review;
        if (result == ChallengeResult.Kill && _bossContact.HasValue)
            BossFinish ??= (_bossContact.Value, _here);
        else if (result != ChallengeResult.Unreadable) BossFinish = null;
        if (BossFinish == null && !_probedMap)
        {
            _probedMap = true;
            _checkingBoss = _lockedBoss = false;
            _bossEvidence.Reset(keepPhase: true);
            _reviewStartedAt += check.DurationMs;
            _spotStartedAt += check.DurationMs;
            _fightStartedAt += check.DurationMs;
            _search.Start();
            _fight = Stage.Search;
            run.Status("farm.searchBoss");
            return FarmStep.Running;
        }
        BossUnconfirmed = !BossFinish.HasValue;
        if (BossUnconfirmed)
        {
            run.Log.Add("farm.bossUnconfirmed", $"S map={result}");
            return EndStation(run);
        }
        return SpotDone(run, run.NowMs, reviewed: true);
    }

    private FarmStep _afterUnlock;
    private FarmStep EndStation(RunContext run, FarmStep next = FarmStep.Done)
    {
        run.Release();
        _game.EndStation();
        _keys.Forget();
        _script.Clear();
        if (_mode == Mode.Fight && next is (FarmStep.Done or FarmStep.ReturnToStation))
        {
            _afterUnlock = next;
            _mode = Mode.Exit;
            run.Status("farmShiny.exitLock");
            return FarmStep.Running;
        }
        _mode = Mode.Origin;
        return next;
    }

    // A mixed S visit also watches for casualties on the walk between searches.
    public FarmStep? PartyResult(RunContext run, int previousRevivals)
    {
        if (Shiny != null) return FarmStep.Shiny;
        if ((_mode == Mode.Fight || Mixed) && _game.BattleError is { } error) return Failed(run, error);
        if (_game.Revivals == previousRevivals && _game.FallenParty == 0) return null;
        _vision.ResetConfirm();
        if (_game.Revivals > 3) return Failed(run, "farm.deathLimit");
        bool leaving = _mode == Mode.Exit;
        EndStation(run, FarmStep.RestartLine);
        if (!Mixed || _route.Points[0].Teleport != null || _game.FallenParty != 0) return FarmStep.RestartLine;
        _position.Reset(null);
        return leaving ? FarmStep.ReturnToStation : FarmStep.ReenterStation;
    }

    private CombatTiming _combatTiming;

    private FarmStep? CloseGap(RunContext run, long now, Target bar, CancellationToken cancel)
    {
        if (Mixed) _game.CombatGround.Health(bar.Width, bar.TotalWidth);
        if (now - _gapCloseAt < 1800 || _picture is not { } frame ||
            !_game.CanChase(frame, _combo) || !_game.IsCurrent(frame)) return null;
        if (Mixed && (!_located || !_yaw.HasValue || !_vision.Locked)) return null;
        if (!_combatTiming.CanMove(now)) return FarmStep.Running;
        _gapCloseAt = now;
        CombatMove move = new(0, 280);
        if (Mixed)
        {
            var ground = _game.CombatGround;
            if (ground.Stalled)
            {
                run.Log.Add("farm.pathBlocked");
                return LeaveFight(run, FightExit.Leashed);
            }
            var area = new CombatArea(_route.Points[_index], _route.Fences, _origin, _settings.MaxLeashM);
            var plan = ground.Plan(area, _here, _yaw!.Value, move, cancel);
            cancel.ThrowIfCancellationRequested();
            if (!_game.IsCurrent(frame)) return FarmStep.Running;
            if (plan == null)
            {
                ground.Blocked();
                return null;
            }
            move = plan.Value;
        }
        run.Send(Hold(move.Binding, move.Ms));
        _combatTiming.Step(run.NowMs + move.Ms, move.Side);
        if (Mixed) _game.CombatGround.Sent(_here, _yaw!.Value, move, _combatTiming.StepUntil);
        if (move.Detour) run.Log.Add("farm.combatStep", $"S key={move.Binding} ms={move.Ms} detour=True");
        return FarmStep.Running;
    }

    private FarmStep? StationBoundary(RunContext run)
    {
        var point = _route.Points[_index];
        var area = point.Station!;
        var limit = area.Limit(point.Position, _here, _route.Fences);
        if (limit != StationLimit.Inside && (_mode != Mode.Exit || _afterUnlock != FarmStep.ReturnToStation))
        {
            run.Log.Add(limit == StationLimit.Excluded ? "farm.exitZone" : "farm.back", _here.DistanceTo(point.Position).ToString("F1"));
            return EndStation(run, FarmStep.ReturnToStation);
        }
        return null;
    }

    // S normally scans after positioning. While verifying a casualty, scan first
    // so a confirmed special on the deciding frame takes precedence over healing.
    private bool WatchMixed(Frame frame, Scene scene, RunContext run)
    {
        // Keep the callback installed so ordinary stations still use the shared combat watch.
        if (_route.FindAction == "off") return false;
        if (_mode is not (Mode.Origin or Mode.Exit) && !_game.CheckingPartial && _challenges?.Reviewing != true)
            return false;
        if (frame.Sequence == _watchFrame) return false;
        _watchFrame = frame.Sequence;
        if (_position.InMap || scene is not { Page: "ap.world", Overlay: null } || !_vision.Prepare(frame))
        {
            _vision.ResetConfirm();
            return false;
        }
        var live = run.Live;
        var here = live.PoseCapture == frame.CaptureId && frame.CapturedMs - live.PoseMs is >= 0 and <= 500
            ? live.Pose : null;
        var scan = _game.Scanner is { } scanner ? scanner.ScanFarm(frame, scene, here, run, _game.Farming) : default;
        if (scan.Reused)
        {
            _vision.ResetVotes();
            return false;
        }
        if (_vision.Watch(scan.Candidate, frame.CapturedMs, EncounterOptions) is not { Detected: true } hit) return false;
        _picture = frame;
        Found(run, hit, scan.Fix ?? here);
        return true;
    }
}
