using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia.Farm;

public sealed partial class FarmEngine
{
    private enum Stage { Round, Scan, Confirm, Centre, SecondCentre, Lock, Loop, Search, Depart }
    private readonly LockSearch _search = new();
    private readonly LockSweep _sweepLock = new();
    private bool QuickSweep => _rotate && !_bossPoint;
    private readonly BattlePlan? _normalOutput, _bossOutput;
    private BattlePlan? _outputPlan => _bossPoint ? _bossOutput : _normalOutput;
    private readonly BattleSequence _output = new();

    private Stage _fight;
    private WorldPoint _origin;
    private bool _inCombat;
    private Target? _idleReference;
    private bool _startedInCombo, _everSawCombo, _confirmed;
    private bool _rotate;
    private long? _lowMobAt;
    private int _round, _clearedRounds, _failedEngages, _hpFrames, _scanStep, _lockedStreak, _confirmTries;
    private int _absentTicks, _leashStreak;
    private bool _unlockedOnce, _hasScanYaw;
    private double _turned, _scanYaw;
    private const int DecisionMs = 115;
    private long _spotStartedAt, _fightStartedAt, _phaseAt, _loopAt, _rescanAfter;
    private long? _absentSince;
    private SkillReadiness _skills;
    private long _gapCloseAt, _skillCastAt, _lastRAt, _checkStarAt;
    private long _defenseUntil;
    private long _aimStartedAt, _aimSettleUntil;
    private int _aimTurns;
    private readonly PartyChange _opener = new();
    private bool _retryOpener;
    private double SpotSeconds => Mixed && _route.Points[_index].Station is { Seconds: > 0 } area
        ? Math.Min(area.Seconds, _settings.SpotTotalTimeoutS) : _settings.SpotTotalTimeoutS;

    private void StartFight(RunContext run, long now, long? landingAt = null)
    {
        var point = _route.Points[_index];
        if (_landNext != Next.FightHere || !_route.CombatStop(point)) throw new DataError("farm.badZone");
        if (!Mixed) _game.Farming.Enter(point, "s");
        _keys.Stop(run);
        // Each S search on a mixed sweep has its own leash. StationBoundary
        // still checks the authored centre, soft limit and hard exclusions.
        var search = Mixed ? point.Station!.SearchStep() : "rotate";
        _rotate = search == "rotate" && _game.FullSearch;
        run.Log.Add("farm.begin", $"point={_index + 1} S boss={_bossPoint} search={search} full={_game.FullSearch} output={_outputPlan?.OutputSummary ?? "builtin"}");
        _sweepLock.Reset();
        (_mode, _origin) = (Mode.Fight, _located && search == "sweep" ? _here : point.Position);
        (_round, _clearedRounds, _failedEngages) = (0, 0, 0);
        _rescanAfter = 0;
        _lowMobAt = null;
        (_spotStartedAt, _fight) = (now, Stage.Search);
        _search.Start(opening: true, landingAt: landingAt);
        _aimStartedAt = _aimSettleUntil = 0;
        _aimTurns = 0;
        _reviewStartedAt = now;
        _combatGap.Restart();
        _skillCastAt = _lastRAt = long.MinValue / 2;
        int active = _picture is { } frame ? PartyHealth.Active(frame) : 0;
        int wanted = _party[0][0] - '0';
        _opener.Cancel();
        _retryOpener = false;
        if (active != wanted)
        {
            run.Send(Slot(0));
            if (landingAt.HasValue) _opener.Request(now, active, wanted);
        }
        _script.Wait(130);
        run.Status("farmShiny.opening");
    }

    private FarmStep Fight(RunContext run, Scene scene, long now, CancellationToken cancel)
    {
        if (_opener.Pending && _picture is { } frame && _game.IsCurrent(frame))
        {
            int active = PartyHealth.Active(frame);
            var result = _opener.Observe(frame.CapturedMs, active);
            if (result != ChangeResult.Wait) _opener.Log(run, active, result);
            if (result == ChangeResult.Confirmed) run.MarkPulse();
        }
        if (_script.Tick(now, run)) return FarmStep.Running;
        return _fight switch
        {
            Stage.Round => NewRound(run, now),
            Stage.Scan => Scan(run, now),
            Stage.Confirm => Confirm(run, now),
            Stage.Centre or Stage.SecondCentre => AfterCentre(),
            Stage.Lock => Lock(run, now),
            Stage.Search => CheckLock(run, scene, now, cancel),
            Stage.Depart => SpotDone(run, now),
            _ => CombatLoop(run, now, cancel),
        };
    }

    private FarmStep CheckLock(RunContext run, Scene scene, long now, CancellationToken cancel)
    {
        bool exhausted = _round >= _settings.MaxTargetsPerSpot ||
            now - _spotStartedAt >= (long)(SpotSeconds * 1000);
        if (_rescanAfter != 0)
        {
            if (!exhausted && _picture?.CapturedMs < _rescanAfter) return FarmStep.Running;
            _rescanAfter = 0;
            if (!exhausted) run.Status("farmShiny.residual");
        }
        bool star = _vision.Locked;
        if (!star && (QuickSweep || exhausted || _search.Due(now) || now >= _checkStarAt) && _picture is { } picture)
        {
            _checkStarAt = now + 150;
            star = _game.ConfirmFarmLock(picture);
        }
        if (_combo || _inCombat || _bar != null || star || exhausted) _lowMobAt = null;
        if (_returnAfter != 0)
        {
            if (!star && !exhausted && _picture?.CapturedMs < _returnAfter) return FarmStep.Running;
            if (star || exhausted) run.Release();
            _returnAfter = 0;
        }
        if (!exhausted && !star && ApproachLostBoss(run, scene, now, cancel)) return FarmStep.Running;
        // Aim before Observe consumes an opening probe. Never steer against a live
        // lock, a residual search after a kill, or the normal S search rotation.
        if (!exhausted && !star && !_search.SawStar && _round == 0 && _sweepLock.Probes == 0 && _search.Due(now) &&
            Mixed && !_bossPoint && _route.Points[_index].Station is { Search: "rotate", LockYawDeg: double desired } &&
            AimBeforeLock(run, scene, now, desired)) return FarmStep.Running;
        LockAction action;
        if (QuickSweep && !exhausted && _picture is { } view)
        {
            // The quick sweep has no idle gaps between clicks. Retry a missed
            // landing switch only before the very first baseline image.
            if (_round == 0 && !star && _sweepLock.Probes == 0 && RetryOpener(run, view, now))
            {
                _script.Wait(350);
                return FarmStep.Running;
            }
            if (!_search.Due(now) && !star) return FarmStep.Running;
            cancel.ThrowIfCancellationRequested();
            var decision = _game.ProbeDirection(_sweepLock, view, scene, run, star, _bar != null || _combo,
                _clearedRounds > 0, (_route, _index));
            if (decision == SweepDecision.Frozen)
            {
                if (!CanLeaveCombat(scene)) return ReviewCombat(run);
                CombatStalled = true;
                return Failed(run, "farmShiny.searchFrozen", $"probe={_sweepLock.Probes}");
            }
            if (decision is not (SweepDecision.Empty or SweepDecision.Engage)) return FarmStep.Running;
            action = decision == SweepDecision.Empty ? LockAction.Leave : LockAction.Engage;
        }
        else
        {
            bool target = !exhausted && (star || _search.SawStar) &&
                (_bar != null || star && _bossBar.HasValue || Plates().Length > 0);
            if (star && !_search.SawStar && !exhausted) run.Log.Add("farmShiny.residualLocked");
            action = _search.Observe(now, star, target, exhausted);
        }
        switch (action)
        {
            case LockAction.Wait when _search.CanCheckOpener(now) && _picture is { } idle:
                RetryOpener(run, idle, now);
                break;
            case LockAction.Probe:
                _returnTurns = _returnSteps = 0;
                _aimStartedAt = _aimSettleUntil = 0;
                _aimTurns = 0;
                run.Send(new(InputKind.Press, "middle", 55));
                run.Log.Add("farmShiny.residualProbe", _search.Attempts.ToString());
                break;
            case LockAction.Engage:
                _round++;
                _startedInCombo = _combo;
                run.Status("farmShiny.fight");
                return BeginLoop(run, run.NowMs);
            case LockAction.UnlockThenScan:
                run.Send(new(InputKind.Press, "middle", 55));
                run.Log.Add("farmShiny.openingUnlock");
                _script.Wait(150);
                goto case LockAction.Scan;
            case LockAction.Scan:
                run.Status(_rotate ? "farmShiny.openingScan" : "farmShiny.checkFront");
                _fight = Stage.Round;
                break;
            case LockAction.Unlock:
                run.Send(new(InputKind.Press, "middle", 55));
                run.Log.Add("farmShiny.residualUnlock");
                // Let the press finish before SpotDone releases inputs or takes off.
                _script.Wait(100);
                _fight = Stage.Depart;
                break;
            case LockAction.Leave:
                if (_lowMobAt is long cleared && (QuickSweep || !_search.SawStar && _search.Attempts == 3) &&
                    _picture is { } last && BossBar.Read(last) == null)
                    _game.ConfirmMobClear(last, cleared);
                if (_clearedRounds > 0) run.Log.Add("farmShiny.residualLeave");
                return SpotDone(run, now);
        }
        return FarmStep.Running;
    }

    private bool RetryOpener(RunContext run, Frame idle, long now)
    {
        if (_retryOpener || !_opener.RetryDue(idle.CapturedMs)) return false;
        _retryOpener = true;
        if (_combo || _inCombat || _bar != null || _bossBar != null) return false;
        int wanted = _opener.Wanted;
        int active = PartyHealth.Active(idle);
        if (active != _opener.From) return false;
        var hp = PartyHealth.Read(idle);
        double health = wanted switch { 1 => hp.First, 2 => hp.Second, _ => hp.Third };
        if (!(health > .03) || !_game.IsCurrent(idle)) return false;
        run.Send(Slot(0));
        _opener.Request(now, active, wanted);
        run.Log.Add("farm.retryAction", _party[0]);
        return true;
    }

    private bool AimBeforeLock(RunContext run, Scene scene, long now, double desired)
    {
        if (_picture is not { } frame || !_game.IsCurrent(frame) || frame.CapturedMs < _aimSettleUntil)
            return true;
        if (_aimStartedAt == 0)
        {
            _aimStartedAt = now;
            run.Stage("farmRecord.aim", $"point={_index + 1} target={desired:F1}");
        }
        var measured = _game.FarmCamera(frame, scene, _located ? _here : null, run.Live.Confidence);
        double? delta = measured is double yaw ? Geometry.Turn(yaw, desired) : null;
        if (delta is >= -6 and <= 6)
        {
            run.Stage("farmRecord.aimReady", $"point={_index + 1} target={desired:F1} actual={measured:F1} turns={_aimTurns}");
            return false;
        }
        if (now - _aimStartedAt >= 5000 || _aimTurns >= MouseCourse.TurnLimit(_calibration.PixelsPerDegree))
        {
            // Without a reliable yaw, start the stationary sweep from this view.
            // A front-only station retains its visual nameplate fallback.
            run.Stage("farmRecord.aimScan", $"point={_index + 1} target={desired:F1} actual={measured:F1} turns={_aimTurns}");
            if (QuickSweep) return false;
            _fight = Stage.Round;
            return true;
        }
        if (delta == null && (!_game.FullSearch || _aimTurns != 0 || now - _aimStartedAt < 850)) return true;
        // A small change of view can reveal a cone edge hidden by terrain.
        _game.TurnToward(run, scene, delta ?? 14, 220);
        _aimSettleUntil = run.NowMs + 200;
        _aimTurns++;
        return true;
    }

    /// <summary>Initial acquisition and retries before the first confirmed kill.</summary>
    private FarmStep NewRound(RunContext run, long now)
    {
        if (_round >= _settings.MaxTargetsPerSpot || now - _spotStartedAt >= (long)(SpotSeconds * 1000))
            return SpotDone(run, now);
        _round++;
        _startedInCombo = false;
        (_scanStep, _turned, _hasScanYaw, _unlockedOnce, _lockedStreak) = (0, 0, false, false, 0);
        _fight = Stage.Scan;
        return FarmStep.Running;
    }

    /// <summary>Twelve steps of 60 degrees. The camera turns until a target shows or a full circle is covered.</summary>
    private FarmStep Scan(RunContext run, long now)
    {
        if (_combo && _bar != null) return EngageOrLoop(run, now, _bar, true);
        if (_yaw is { } yaw)
        {
            if (_hasScanYaw)
            {
                double delta = Geometry.Turn(_scanYaw, yaw);
                if (delta > 0 && delta <= 135) _turned += delta;
                // A pinned camera may already be tracking a live target. Only
                // release an unsupported lock, never toggle off a matching bar.
                _lockedStreak = !_unlockedOnce && Math.Abs(delta) < 5 ? _lockedStreak + 1 : 0;
                if (_lockedStreak >= 2 && _vision.Locked)
                {
                    if (_bossPoint ? _bossBar.HasValue : _vision.Enemy(matchStar: true).HasValue)
                        return BeginLoop(run, now);
                    (_lockedStreak, _unlockedOnce) = (0, true);
                    run.Send(new(InputKind.Press, "middle", 55));
                    _script.Wait(90);
                }
            }
            (_scanYaw, _hasScanYaw) = (yaw, true);
        }
        if (_script.Busy) return FarmStep.Running;
        Target[] plates = Plates();
        var idle = plates.Length > 0 ? plates[0] : (Target?)null;
        // A large, clear nameplate is engaged at once. Anything weaker is re-checked on a later frame.
        if (idle is { Score: >= 0.72, Scale: >= 0.68 }) return EngageOrLoop(run, now, idle, false);
        if (_bar is not null || idle is not null)
        {
            (_idleReference, _confirmTries, _phaseAt, _fight) = (idle, 0, now + 65, Stage.Confirm);
            return FarmStep.Running;
        }
        return TurnOrFinish(run, now);
    }

    private FarmStep Confirm(RunContext run, long now)
    {
        if (now < _phaseAt) return FarmStep.Running;
        Target[] plates = Plates();
        var again = _bar is { } bar ? bar : plates.Length > 0 ? plates[0] : (Target?)null;
        // The second hit counts when the combo counter shows, or when it lies near the first one.
        bool near = again is { } second && (_idleReference is not { } first ||
            Math.Abs(second.CenterX - first.CenterX) <= 380 && Math.Abs(second.CenterY - first.CenterY) <= 210);
        if (_combo && again != null) return EngageOrLoop(run, now, again, true);
        if (near && again is not null) return EngageOrLoop(run, now, again, false);
        if (++_confirmTries < 2)
        {
            _phaseAt = now + 65;
            return FarmStep.Running;
        }
        _fight = Stage.Scan;
        return TurnOrFinish(run, now);
    }

    /// <summary>Turns to the next step, or ends the scan once a full circle or all twelve steps are used up.</summary>
    private FarmStep TurnOrFinish(RunContext run, long now)
    {
        // Six turns cover a full circle. The twelfth step is the last either way.
        if (!_rotate || _scanStep >= 5 && _turned >= 360 || _scanStep >= 11) return SpotDone(run, now);
        _scanStep++;
        // 60 degrees, sent as six smaller moves so the camera keeps up.
        _game.QueueSearchTurn(_script);
        return FarmStep.Running;
    }

    private FarmStep EngageOrLoop(RunContext run, long now, Target? target, bool inCombo)
    {
        _startedInCombo = inCombo;
        // Every nameplate scale is at or above the closeness threshold, so a target never has to be walked up to.
        if (inCombo || target is null) return BeginLoop(run, now);
        return Centre(target.Value.CenterX, Stage.Centre);
    }

    /// <summary>Turns the camera towards a screen column. Corrections under 14 px are skipped.</summary>
    private FarmStep Centre(double columnX, Stage next)
    {
        _fight = next;
        int dx = FarmGuard.CentreTurn(columnX, _calibration.PixelsPerDegree);
        if (dx == 0) return FarmStep.Running;
        for (int i = 0; i < 4; i++) _script.Add(new(InputKind.Turn, Value: dx / 4 + (i == 3 ? dx - dx / 4 * 4 : 0)), 7);
        _script.Wait(40);
        return FarmStep.Running;
    }

    private FarmStep AfterCentre()
    {
        // A second correction needs a new observation, not the offset before the first turn.
        if (_fight == Stage.Centre && (_bar ?? Plates().FirstOrDefault()) is { CenterX: > 0 } current &&
            Math.Abs(current.CenterX - 960) > 95) return Centre(current.CenterX, Stage.SecondCentre);
        _fight = Stage.Lock;
        return FarmStep.Running;
    }

    private FarmStep Lock(RunContext run, long now)
    {
        if (_combo && _bar != null) return EngageOrLoop(run, now, _bar, true);
        if (_picture is { } picture && _game.ConfirmFarmLock(picture)) return BeginLoop(run, now);
        run.Send(new(InputKind.Press, "middle", 55));
        _script.Wait(75);
        return BeginLoop(run, now + 75);
    }

    private FarmStep BeginLoop(RunContext run, long now)
    {
        _defenseUntil = 0;
        _vision.ResetRing();
        _game.Defense.Begin(_bossPoint ? _outputPlan?.Defense ?? RingAction.Off : RingAction.Off, run.NowMs);
        if (_bossPoint) run.Log.Add("farm.ringMode", $"S defense={_outputPlan?.Defense ?? RingAction.Off}");
        _output.Restart();
        _vision.ForgetSliver();
        _bossEvidence.Reset(keepPhase: true);
        _checkingBoss = _lockedBoss = false;
        _lostStarAt = _relockBossAt = 0;
        // The acquisition frame can be the only locked boss frame before a one-hit kill.
        if (_bossPoint && _bossBar.HasValue && _picture is { } opening)
            ObserveBoss(opening, run);
        _fight = Stage.Loop;
        (_fightStartedAt, _loopAt) = (now, 0);
        _teamTried = false;
        _everSawCombo = _confirmed = _startedInCombo || _bossEvidence.Burst;
        _lowMobAt = null;
        _hpFrames = _absentTicks = _leashStreak = 0;
        _absentSince = null;
        _gapCloseAt = now;
        if (Mixed) _game.CombatGround.Reset(_route.Points[_index].Height);
        return FarmStep.Running;
    }

    private bool CheckDefense(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        if (run.NowMs < _defenseUntil - GameSession.GuardReleaseGapMs) return true;
        var color = _game.Defense.Read(_vision, frame, run);
        if (color == RingColor.None) return run.NowMs < _defenseUntil;
        string? side = null;
        string reason = "";
        if (color != RingColor.Gold)
        {
            if (!_located) reason = "position";
            else if (_yaw is not { } yaw) reason = "heading";
            else
            {
                var area = new CombatArea(_route.Points[_index], _route.Fences, _origin, _settings.MaxLeashM);
                side = _game.CombatGround.DodgeSide(area, _here, yaw, _vision.Star?.X, out reason);
            }
        }
        cancel.ThrowIfCancellationRequested();
        _defenseUntil = _game.Defend(frame, scene, run, side, color, reason);
        if (_defenseUntil == 0) return false;
        _keys.Forget();
        _combatTiming.Released(run.NowMs);
        return true;
    }

    /// <summary>The fight itself, one decision per 115 ms: a skill when one is ready, attacks in between.</summary>
    private FarmStep CombatLoop(RunContext run, long now, CancellationToken cancel)
    {
        if (now - _loopAt < DecisionMs) return FarmStep.Running;
        _loopAt = now;
        // A finishing ultimate can leave only a brief combo label. It still
        // confirms combat, even while a missing bar cannot establish a kill.
        if (_combo) (_everSawCombo, _confirmed) = (true, true);
        if (_picture is not { } live) return FarmStep.Running;
        if (_bossPoint && ReviewBoss(live, run, now) is { } review) return review;
        // The whole spot has a time budget. A target that never fought back has a shorter one.
        bool budget = now - _spotStartedAt >= (long)(_settings.EngagementLimitS * 1000);
        if (budget || !_everSawCombo && now - _fightStartedAt >= (long)(_settings.SingleTargetTimeoutS * 1000))
        {
            run.Log.Add("farmShiny.combatTimeout", $"spot={now - _spotStartedAt}ms target={now - _fightStartedAt}ms");
            return LeaveFight(run, FightExit.TimedOut);
        }
        bool recentR = now - _lastRAt <= 4500;
        // A fixed bar never supplies a movement target. In an explicit boss area
        // it can confirm a visible lock even without a floating health bar.
        bool lockedBoss = _bar == null && !_bossPoint && _confirmed && _vision.Locked &&
            _picture is { } current && BossBar.Read(current) is { Dots: > 0, Ratio: > 0 };
        if (_bossPoint)
        {
            // A visible fixed panel survives a lost star. Reacquire without
            // counting this as a vanished target or chasing a floating contour.
            lockedBoss = _bossBar.HasValue && _bar == null && (_lockedBoss || _bossEngaged);
            if (lockedBoss && !_lockedBoss && !_combo && !recentR && _lostStarAt != 0 &&
                live.CapturedMs - _lostStarAt >= 650 && now >= _relockBossAt &&
                _output.FreeToLock(now) && _game.IsCurrent(live))
            {
                _relockBossAt = now + 1800;
                run.Send(new(InputKind.Press, "middle", 55));
                run.Log.Add("farm.acquire");
                return FarmStep.Running;
            }
        }
        if (!_combatTiming.CanAttack(live.CapturedMs, now)) return FarmStep.Running;
        // The minimap can return before the target bar and combo counter. Absence during
        // this window is not evidence of a kill, even when positioning already works.
        if (recentR && _bar is null && !lockedBoss)
        {
            _vision.ForgetSliver();
            _lowMobAt = null;
            (_absentTicks, _absentSince, _leashStreak) = (0, null, 0);
            return FarmStep.Running;
        }
        // Three frames outside the leash without fighting: the target is given up.
        bool outside = !recentR && !_combo && _located && _here.DistanceTo(_origin) > _settings.MaxLeashM;
        _leashStreak = outside ? _leashStreak + 1 : 0;
        if (_leashStreak >= 3)
        {
            run.Status("farmShiny.leashed");
            run.Log.Add("farmShiny.leashed", _here.DistanceTo(_origin).ToString("F1"));
            return LeaveFight(run, FightExit.Leashed);
        }
        if (_bossPoint || outside || lockedBoss || recentR || _inCombat) _vision.ForgetSliver();
        if (!_bossPoint && (_bar != null || lockedBoss))
        {
            bool low = !lockedBoss && !outside && _picture is { } picture && _game.LowLockedMob(picture) &&
                BossBar.Read(picture) == null;
            if (!low) _vision.ForgetSliver();
            _lowMobAt = Mixed && low ? now : null;
        }
        else if (_lowMobAt.HasValue && _vision.Star is { } star && FarmGuard.StarRadiusSquared(star.X, star.Y) > 1)
            _lowMobAt = null;
        _hpFrames = _bar is null && !lockedBoss ? 0 : _hpFrames + 1;
        if (_hpFrames >= 3) _confirmed = true;
        if (_confirmed)
        {
            if (_bar == null && !lockedBoss)
            {
                _absentSince ??= now;
                _absentTicks++;
            }
            var state = FarmGuard.Target(_bar != null || lockedBoss, _combo || _inCombat, _absentTicks, now - (_absentSince ?? now));
            // A surviving star can be a transferred lock. Recheck it once
            // before counting the round, without extending S's time budget.
            if (state == TargetState.Clear && !_bossPoint && _picture is { } last &&
                _game.ConfirmFarmLock(last)) state = TargetState.Rescan;
            if (state is TargetState.Clear or TargetState.Rescan && ProbeTeam(run, now)) return FarmStep.Running;
            switch (state)
            {
                case TargetState.Rescan:
                    run.Log.Add("farmShiny.disengaged");
                    run.Status("farmShiny.disengaged");
                    return LeaveFight(run, FightExit.LostTarget);
                case TargetState.Clear:
                    run.Status("farmShiny.roundDone");
                    return LeaveFight(run, _everSawCombo ? FightExit.Cleared : FightExit.NoTarget);
                case TargetState.Wait:
                    if (!_bossPoint && !outside && !_inCombat && now - _skillCastAt >= 650 &&
                        _picture is { } sample && _game.FinishSliver(sample))
                    {
                        _lowMobAt = null;
                        if (!_game.IsCurrent(sample)) return FarmStep.Running;
                        run.Log.Add("farm.sliverProbe", $"frame={sample.Sequence} star={_vision.Star}");
                        SendHit(run, "attack");
                    }
                    return FarmStep.Running;
            }
            _absentTicks = 0;
            _absentSince = null;
            if (!_everSawCombo && now - _fightStartedAt >= 3000)
            {
                run.Status("farmShiny.noHit");
                return LeaveFight(run, FightExit.NoTarget);
            }
            if (!lockedBoss && _bar is { FixedBar: false } target &&
                CloseGap(run, now, target, cancel) is { } movement) return movement;
            if (_outputPlan != null)
            {
                if (_picture is not { } frame || !_game.IsCurrent(frame)) return FarmStep.Running;
                var hp = PartyHealth.Read(frame);
                var hud = new BattleReading(_skills.Q, _skills.E, _skills.R, _skills.Brightness,
                    hp.First, hp.Second, hp.Third, _outputPlan.UltSwitch ? PartyHealth.UltMask(frame) : 0,
                    PartyHealth.Active(frame), frame.CapturedMs);
                if (GameSession.NextOutput(_output, _outputPlan, hud, run, now) is { } step)
                {
                    run.Send(_game.OutputAction(step));
                    _combatTiming.Attack(run.NowMs, step);
                    if (step.Key is "Q" or "E" or "R") _skillCastAt = now;
                    if (step.Key == "R") _lastRAt = now;
                }
                return FarmStep.Running;
            }
            string key = FarmGuard.Skill(_skills.E, _skills.R, _output.Recovering(now));
            if (key == "R") run.Log.Add("farmShiny.requestR");
            SendHit(run, key);
        }
        else
        {
            // A matching bar can first appear on the timeout frame. Let the
            // existing three-frame check finish without firing another shot.
            if (now - _fightStartedAt >= 5000)
            {
                if (!_bossPoint && _vision.Locked &&
                    FarmGuard.FinishLockCheck(now - _fightStartedAt, _hpFrames, _vision.Enemy(matchStar: true)))
                    return FarmStep.Running;
                if (!QuickSweep && _clearedRounds == 0 && _vision.Locked)
                    run.Send(new(InputKind.Press, "middle", 55));
                return LeaveFight(run, FightExit.NoTarget);
            }
            if (_output.OpeningHit(_outputPlan, _skills.E, now) is { } hit) SendHit(run, hit);
        }
        return FarmStep.Running;
    }

    private void SendHit(RunContext run, string key)
    {
        var hit = new BattleStep(key, key == "attack" ? 45 : 55);
        run.Send(_game.OutputAction(hit));
        if (key is "E" or "R")
        {
            _skillCastAt = run.NowMs;
            if (key == "R") _lastRAt = _skillCastAt;
            int slot = _outputPlan != null && _picture is { } frame ? PartyHealth.Active(frame) : 0;
            _output.ProtectCast(_outputPlan, slot, key, _skillCastAt);
        }
        _combatTiming.Attack(run.NowMs, hit);
    }

    private FarmStep LeaveFight(RunContext run, FightExit exit)
    {
        _game.Defense.Report(run);
        _vision.ForgetSliver();
        run.Release();
        _keys.Forget();
        if (exit == FightExit.Cleared && !_bossPoint)
        {
            _clearedRounds++;
            _failedEngages = 0;
        }
        else
        {
            if (_bossEvidence.Watching && _bossEngaged)
                run.Log.Add("farm.bossPending", $"S exit={exit} {_bossEvidence.Describe()}");
            _bossEvidence.Reset(keepPhase: true);
            _checkingBoss = _lockedBoss = false;
            _lowMobAt = null;
        }
        if (exit == FightExit.NoTarget)
        {
            if (QuickSweep && !_confirmed) _round--;
            _failedEngages++;
            run.Log.Add("farmShiny.noHit", $"point={_index + 1} attempt={_failedEngages} star={_vision.Star} " +
                $"hp={_bar?.FillText ?? "-"} confirmed={_confirmed} combo={_everSawCombo}");
        }
        var next = FarmGuard.AfterFight(exit, _clearedRounds, _failedEngages);
        if (exit == FightExit.NoTarget && QuickSweep && next != FollowUp.Leave)
        {
            if (!_sweepLock.ResumeAfterMiss(_sweepLock.Current)) return SpotDone(run, run.NowMs, exit);
            _search.Start();
            _fight = Stage.Search;
            if (_vision.Locked && _picture is { } live && _game.IsCurrent(live))
            {
                run.Send(new(InputKind.Press, "middle", 55));
                _script.Wait(150);
            }
            run.Status(_clearedRounds > 0 ? "farmShiny.residual" : "farmShiny.openingScan");
            return FarmStep.Running;
        }
        switch (next)
        {
            case FollowUp.Residual:
                _returnTurns = _returnSteps = 0;
                _search.Start();
                if (QuickSweep) _sweepLock.Reset();
                _fight = Stage.Search;
                if (exit == FightExit.Cleared)
                {
                    _rescanAfter = run.NowMs + FarmGuard.RescanDelayMs;
                    return FarmStep.Running;
                }
                if (!QuickSweep) _script.Wait(170);
                run.Status("farmShiny.residual");
                return FarmStep.Running;
            case FollowUp.Retry:
                _script.Wait(100);
                if (QuickSweep)
                {
                    _sweepLock.Reset();
                    _search.Start(opening: true);
                }
                _fight = QuickSweep ? Stage.Search : Stage.Round;
                return FarmStep.Running;
            default:
                return SpotDone(run, run.NowMs, exit);
        }
    }

    private FarmStep SpotDone(RunContext run, long now, FightExit? exit = null, bool reviewed = false)
    {
        if (!reviewed && _bossPoint && _bossBar == null && _picture is { } frame &&
            (BossFinish.HasValue || _bossEngaged && exit is not (FightExit.TimedOut or FightExit.Leashed)
                && _game.ClearView(frame)) && StartChallenges(run)) return FarmStep.Running;
        if (_bossPoint && _challenges is { Conflicting: true }) BossFinish = null;
        if (_bossPoint && BossFinish.HasValue) _clearedRounds++;
        if (_bossPoint && BossFinish == null && (_bossEngaged || exit == FightExit.TimedOut))
        {
            BossUnconfirmed = exit is not (FightExit.TimedOut or FightExit.Leashed) && _bossSite.HasValue &&
                !_inCombat && _bossBar == null && _picture is { } end && _game.ClearView(end) &&
                _game.BossMarks(end) is { Locked: false, Combo: false };
            string detail = $"line={_route.Id} point={_index + 1} id={_route.Points[_index].PointId} exit={exit} engaged={_bossEngaged} pending={_bossEvidence.Pending} dots={_bossBar?.Dots} hp={_bossBar?.Ratio:F3}";
            if (exit == FightExit.TimedOut)
            {
                CombatStalled = true;
                run.Fail("farm.timeout", detail);
            }
            else run.Log.Add(BossUnconfirmed ? "farm.bossUnconfirmed" : "farm.bossLost", detail);
            return EndStation(run, BossUnconfirmed ? FarmStep.Done : FarmStep.Failed);
        }
        if (exit == null) _game.Farming.Searched();
        if (_clearedRounds > 0)
        {
            if (!Mixed && exit is null or FightExit.Cleared) _game.Farming.Cleared();
            SpotsCleared++;
            run.Log.Add("farmShiny.spotCleared", _clearedRounds.ToString());
            SpotCleared?.Invoke(_route.Points[_index].Position);
        }
        else
        {
            SpotsSkipped++;
            if (exit == null) run.Log.Add("farmShiny.spotEmpty");
        }
        if (Mixed) return EndStation(run);
        _game.Farming.Leave(exit is null or FightExit.Cleared);
        ResetSteering();
        // The next point is flown to: on the ground, the travel mounts again by itself.
        _mode = Mode.Travel;
        return Advance(run, now);
    }
}
