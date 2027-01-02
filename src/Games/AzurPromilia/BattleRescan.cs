using Apap.Core;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Farm;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class GameSession
{
    private void FaceAndCheck(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        if (_watchedBoss is not { } boss || _station is not { Station: { } area } anchor) return;
        var fix = Locator?.LocateMini(frame, scene, boss, false, cancel);
        if (fix?.Position is not { } position || fix.Ambiguous || !IsCurrent(frame) || run.NowMs >= _reviewUntil) return;
        if (!area.AtBoss(position, boss, _sites) ||
            area.Limit(anchor.Position, position, _battleFences) != StationLimit.Inside) return;
        cancel.ThrowIfCancellationRequested();
        if (!FaceBoss(scene, run, position, boss, ref _faceTurns)) return;
        Act(run, scene, new(InputKind.Click, "middle", 60, frame.Content.Center), 330);
        _boss.Probe(run.NowMs);
        run.Log.Add("farm.relock");
    }

    internal bool FaceBoss(Scene scene, RunContext run, WorldPoint position, WorldPoint boss, ref int turns)
    {
        if (position.DistanceTo(boss) >= 1.5)
        {
            if (scene.CameraDeg is not { } camera) return false;
            double yaw = Geometry.Turn(camera, Geometry.Bearing(position, boss));
            if (Math.Abs(yaw) > 10)
            {
                if (turns >= 3) return false;
                turns++;
                Act(run, scene, new(InputKind.Turn, Value: Geometry.TurnPixels(yaw, Calibration.PixelsPerDegree)), 190);
                return false;
            }
        }
        return true;
    }

    private int _returnSteps;
    private long _nextBossStep;

    // Call only after a fresh position and a negative lock check. Never delay
    // the next capture for the duration of a step: defense may interrupt it.
    internal int StepToBoss(Frame frame, Scene scene, RunContext run, Waypoint anchor, WorldPoint[][]? fences,
        WorldPoint here, WorldPoint site, CancellationToken cancel)
    {
        if (scene is not { Page: "ap.world", Overlay: null, MiniMap: not null, Transition: false,
                Mounted: false, Flying: false, CameraDeg: { } yaw } || !IsCurrent(frame)) return 0;
        if (CombatGround.TowardBoss(anchor, fences, here, site, yaw, cancel) is not { } move) return 0;
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame) || run.NowMs - frame.CapturedMs > 500) return 0;
        string key = Settings.Bindings[move.Binding];
        Act(run, scene, new(InputKind.Hold, key, move.Ms), 0);
        long until = run.NowMs + move.Ms;
        _nextBossStep = until + 120;
        CombatGround.Sent(here, yaw, move, until);
        run.Log.Add("farm.returnSite", $"distance={here.DistanceTo(site):F1}m key={key} ms={move.Ms} detour={move.Detour}");
        return move.Ms;
    }

    public bool SpawnVisible(Frame frame) => IsCurrent(frame) && BossBar.Read(frame, bossSite: true).HasValue;

    // Consult this only when the boss panel is missing. A separate floating
    // bar can still signal danger. A red patch in the slot needs corroboration.
    public bool OtherCombat(Frame frame, Scene scene)
    {
        if (!scene.Hits.TryGetValue("combat", out var contour)) return false;
        var rect = frame.Content;
        if (!BossReading.AtSlot((contour.X - rect.X) * 1920d / rect.Width,
            (contour.Center.Y - rect.Y) * 1080d / rect.Height)) return true;
        return BossMarks(frame) is { Locked: true } or { Combo: true };
    }

    public void ProbeBoss(Frame frame, Scene scene, RunContext run, Waypoint anchor, WorldPoint[][]? fences,
        WorldPoint position, WorldPoint boss, ref int turns, bool probe, CancellationToken cancel)
    {
        if (scene.Mounted || scene.Flying || scene.Transition || scene.MiniMap == null || !IsCurrent(frame)) return;
        cancel.ThrowIfCancellationRequested();
        if (frame.CapturedMs < _nextBossStep || !FaceBoss(scene, run, position, boss, ref turns)) return;
        turns = 0;
        // The normal camp reserves every due probe for a real lock attempt.
        if (!probe && (scene.InCombat || position.DistanceTo(boss) <= CombatGround.BossRadius)) return;
        if (!BossBar.SkillHudVisible(frame) || BossMarks(frame) is not { Combo: false } marks) return;
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return;
        if (!probe)
        {
            if (marks.Locked) return;
            CombatGround.Observe(position, frame.CapturedMs);
            if (!CombatGround.Stalled) StepToBoss(frame, scene, run, anchor, fences, position, boss, cancel);
            return;
        }
        if (marks.Locked)
        {
            if (!BossInView) return;
            Act(run, scene, Settings.Bindings.CombatPress("attack", 80), _delay);
            run.Log.Add("farm.engage");
            return;
        }
        LockTarget(frame, scene, run);
    }

    private void LockTarget(Frame frame, Scene scene, RunContext run)
    {
        Act(run, scene, new(InputKind.Click, "middle", 60, frame.Content.Center), 330);
        run.Log.Add("farm.acquire");
    }

    private bool AcquireInBattle(Frame frame, Scene scene, RunContext run, CancellationToken cancel, bool searching = false)
    {
        if (!searching && (!BossInView || !_boss.Fought && !(_battleStart != 0 && _boss.Health > 0)) ||
            _watchedBoss is not { } site ||
            _station is not { Station: { } area } anchor) return false;
        (bool Locked, bool Combo)? evidence = FarmView.Prepare(frame) && FarmView.Locked
            ? (true, false) : BossMarks(frame);
        if (evidence is not { } marks) return false;
        // Search-only stars never supply a boss lock for the kill review.
        long now = frame.CapturedMs;
        if (marks.Locked || marks.Combo)
        {
            _lockMissing = _retryLockAt = 0;
            if (_returnSteps > 0) run.Release();
            _relockTurns = _returnSteps = 0;
            return false;
        }
        if (_lockMissing == 0) _lockMissing = now;
        if (now - _lockMissing < 220 || !searching && !_sequence.FreeToLock(run.NowMs)) return false;
        if (!searching && now - _lockMissing < 650 && now >= _retryLockAt && !_vision.Fury(frame) && now > _phaseUntil)
            return false;
        if (now < _retryLockAt) return _returnSteps > 0 || _relockTurns > 0 || _retryLockAt - now > 1250;
        _retryLockAt = now + 1800;
        if ((_positionFrame != frame.Sequence && !MeasureFence(frame, scene, site, run, cancel).HasValue) ||
            run.Live.Pose is not { } here ||
            !area.AtBoss(here, site, _sites)) return false;
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return true;
        run.Release();
        if (scene.CameraDeg.HasValue && _relockTurns < 3 &&
            !FaceBoss(scene, run, here, site, ref _relockTurns))
        {
            _retryLockAt = now + 220;
            run.Log.Add("farm.faceAgain", $"turn={_relockTurns}");
            return true;
        }
        _relockTurns = 0;
        // Keep probing between pairs of steps, even if the path is blocked.
        bool returning = searching || now < _phaseUntil || now - _lockMissing >= 1800;
        if (returning && _returnSteps < 2 && !_sequence.WatchingHud)
        {
            if (_positionFrame != frame.Sequence) CombatGround.Observe(here, frame.CapturedMs);
            int ms = StepToBoss(frame, scene, run, anchor, _battleFences, here, site, cancel);
            if (ms > 0)
            {
                _returnSteps++;
                _retryLockAt = _nextBossStep;
                return true;
            }
        }
        if (_returnSteps > 0) _retryLockAt = run.NowMs + 700;
        _returnSteps = 0;
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return true;
        LockTarget(frame, scene, run);
        return true;
    }

    private bool ReturningFromMob { get; set; }
    private bool OrdinaryStation => _watchedBoss == null && _station?.Station is { Mode: not "boss" };
    internal bool CheckFarmDirection => ReturningFromMob || Patrolling && OrdinaryStation;
    private long _releaseUntil, _mobLockAt;
    private readonly WalkingLock _walkingLock = new();

    private void ResetWalkingLock()
    {
        _releaseUntil = _mobLockAt = 0;
        _walkingLock.Reset();
    }

    private bool RecentlyLocked(Frame frame) => _mobLockAt != 0 && frame.CapturedMs - _mobLockAt is >= 0 and <= 8000;

    // A soft return owns no station. It can release a lock, never start a fight.
    // A missing star by itself is not a reason to toggle the middle button.
    internal void CheckWalkingLock(Frame frame, Scene scene, RunContext run, double remaining)
    {
        run.Log.Add("farm.offCourse", $"return={ReturningFromMob} distance={remaining:F1}m recentLock={RecentlyLocked(frame)}");
        // Mixed transit already reviews every visible star. Drift alone must never toggle a lock.
        if (!CheckFarmDirection || scene.Transition || _walkingLock.Pending || !BossBar.SkillHudVisible(frame)) return;
        bool star = ConfirmFarmLock(frame);
        if (!IsCurrent(frame) || !star && !RecentlyLocked(frame)) return;
        _lookStep = 0;
        _probeAfter = _releaseUntil = run.NowMs + 4000;
        if (!star) _mobLockAt = 0;
        UnlockForWalk(scene, run, star ? "visible" : "drift");
    }

    private void UnlockForWalk(Scene scene, RunContext run, string reason)
    {
        _walkingLock.Pressed(run.NowMs);
        Act(run, scene, new(InputKind.Press, "middle", 55), 180);
        run.Log.Add("farm.unlock", $"reason={reason} attempt={_walkingLock.Attempts} star={FarmView.Star}");
    }

    // S exits and mixed walks can release a lock without owning a combat station.
    internal bool ReviewMixedLock(Frame frame, Scene scene, RunContext run, CancellationToken cancel, bool leaving)
    {
        if (leaving && !_walkingLock.Pending) _walkingLock.Begin(run.NowMs);
        bool visible = scene is { Page: "ap.world", Overlay: null, Transition: false, MiniMap: not null, Mounted: false, Flying: false }
            && BossBar.SkillHudVisible(frame);
        return ReviewWalkingLock(frame, scene, run, cancel, visible, FarmSettings.UnlockTimeoutMs);
    }

    private bool ReviewWalkingLock(Frame frame, Scene scene, RunContext run, CancellationToken cancel, bool visible,
        int? limit = null)
    {
        int timeout = limit ?? _plan?.FightLimitMs(false) ?? FarmSettings.UnlockTimeoutMs;
        if (!visible || !_walkingLock.Due(frame.CapturedMs))
        {
            if (run.NowMs - _walkingLock.Since >= timeout) BattleError = "farm.lockTimeout";
            return _walkingLock.Pending;
        }
        bool star = ConfirmFarmLock(frame);
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return true;
        long? since = _walkingLock.Since;
        var decision = _walkingLock.Observe(frame.CapturedMs, run.NowMs, star, timeout);
        if (since == null && _walkingLock.Pending)
        {
            run.Release();
            if (CheckFarmDirection || limit.HasValue) BreakContinuity();
        }
        switch (decision)
        {
            case WalkDecision.Walk:
                return false;
            case WalkDecision.Clear:
                run.Log.Add("farm.starClear", $"elapsed={run.NowMs - since}ms");
                return false;
            case WalkDecision.Unlock:
                UnlockForWalk(scene, run, "residual");
                break;
            case WalkDecision.Backoff:
                run.Log.Add("farm.lockPersists", $"attempt={_walkingLock.Attempts} star={FarmView.Star}");
                break;
            case WalkDecision.Timeout:
                run.Release();
                BattleError = "farm.lockTimeout";
                break;
        }
        return true;
    }

    private readonly ActionScript _rescanTurn = new();
    private readonly FormationCheck _stationTeam = new();
    private long? _pendingClearAt;

    private void CheckStationExit(Frame? frame, RunContext run)
    {
        var result = _stationTeam.Observe(this, frame, run, run.NowMs);
        if (result == FormationResult.Waiting) return;
        if (result == FormationResult.Confirmed && frame != null && _pendingClearAt is long at)
            ConfirmMobClear(frame, at);
        _pendingClearAt = null;
        if (result == FormationResult.NoPage) ResetStationSweep();
        if (result == FormationResult.Review) run.RequestReview();
        else _probeAfter = run.NowMs + (result == FormationResult.NoPage ? 0 : 1020);
    }
    private bool _sawMobBar, _wideStar, _wideScan;
    private const int RescanTimeoutMs = 5000;
    private int _absentBars, _rescanAttempt;
    private long _rescanUntil, _comboUntil;
    private long? _lowMobAt, _mobClearedAt;

    internal bool LowLockedMob(Frame frame) => FarmView.LowLockedMob(frame, _vision);
    internal bool FinishSliver(Frame frame) => FarmView.FinishSliver(frame, _vision);

    // A local respawn estimate, deliberately separate from the boss kill ledger.
    public long? TakeMobClear()
    {
        var at = _mobClearedAt;
        _mobClearedAt = null;
        return at;
    }

    internal bool ClearView(Frame frame) =>
        _party.Alive && !CheckingPartial && _wipeUntil == 0 && _reviveUntil == 0 && FallenParty == 0 &&
        FarmView.Prepare(frame) && FarmView.Enemy() == null && !FarmView.Combo &&
        !ConfirmFarmLock(frame) && IsCurrent(frame);

    internal void ConfirmMobClear(Frame frame, long at)
    {
        if (!ClearView(frame)) return;
        _mobClearedAt = at;
        if (_watch != null) Farming.Cleared();
    }

    private void ClearRescan()
    {
        // Only a completed sweep can also finish the station's waiting phase.
        if (_rescanUntil != 0 && !StationSweepEmpty) ResetStationSweep();
        _farmView?.ForgetSliver();
        _rescanTurn.Clear();
        _sawMobBar = _wideStar = _wideScan = false;
        _lowMobAt = null;
        _absentBars = _rescanAttempt = 0;
        _rescanUntil = _comboUntil = 0;
        _lookStep = 0;
        _lookAt = 0;
    }

    // Only fresh negative bar samples count. A prompt alone never reaches this path.
    private bool ReviewOrdinary(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        StopStep(run);
        if (_lastDecision == frame.Sequence) return true;
        _lastDecision = frame.Sequence;
        if (!ObserveBoundary(frame, scene, run, cancel)) return true;
        long now = run.NowMs;
        long absent = now - _lastTarget;
        if (FarmView.Star is { } star && FarmGuard.StarRadiusSquared(star.X, star.Y) > 1)
        {
            _wideStar = true;
            _lowMobAt = null;
        }
        if (FarmView.Combo) _comboUntil = frame.CapturedMs + BossReviewClock.ComboHoldMs;
        var state = FarmGuard.Target(false, frame.CapturedMs < _comboUntil, ++_absentBars, absent);
        // Keep the disappearance clock running. An unmeasurable cap cannot
        // restart the rotation or supply evidence for a station cooldown.
        if (!_wideStar && !scene.Transition && _positionFrame == frame.Sequence &&
            _sequence.FreeToLock(now) && !_sequence.WatchingHud && now >= Math.Max(_defenseUntil, _entryUntil) &&
            _timing.CanAttack(frame.CapturedMs, now) &&
            FinishSliver(frame))
        {
            _lowMobAt = null;
            cancel.ThrowIfCancellationRequested();
            if (!IsCurrent(frame)) return true;
            run.Log.Add("farm.sliverProbe", $"frame={frame.Sequence} star={FarmView.Star}");
            BasicHit(scene, run);
            return true;
        }
        // A star without its bar can be the game's next target. A brief occlusion
        // of a healthy enemy still gets the normal grace period.
        if ((state != TargetState.Wait || FarmGuard.CanFollowLock(_absentBars, _lowMobAt, _lastTarget, _wideStar)) &&
            ConfirmFarmLock(frame) && IsCurrent(frame))
        {
            cancel.ThrowIfCancellationRequested();
            run.Log.Add("farm.followLock");
            BeginPull(run);
            return true;
        }
        if (state == TargetState.Wait) return true;
        bool lost = state == TargetState.Rescan || _wideStar;
        long? candidate = FarmScan != null && !_wideStar && _lowMobAt >= _lastTarget - 140 ? _lowMobAt : null;
        long comboUntil = _comboUntil;
        run.Release();
        Defense.Report(run);
        run.Log.Add("farm.leave");
        _battleStart = 0;
        ResetApproach();
        _lowMobAt = candidate;
        _comboUntil = comboUntil;
        _probeAfter = lost ? now : now + FarmGuard.RescanDelayMs;
        _wideScan = lost;
        ResetStationSweep();
        _rescanUntil = _probeAfter + RescanTimeoutMs;
        string message = lost ? "farm.lostScan" : "farm.rescan";
        run.Status(message);
        run.Log.Add(message);
        TurnForRescan();
        return true;
    }

    private void TurnForRescan()
    {
        if (!FullSearch || FourWayStation) return;
        int dx = FarmGuard.ProbeOffset(_wideScan, _rescanAttempt, Calibration.PixelsPerDegree);
        if (dx != 0) QueueTurn(_rescanTurn, dx, _wideScan ? Math.Max(3, (Math.Abs(dx) + 459) / 460) : 2, 100);
    }

    private bool ContinueRescan(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        long now = run.NowMs;
        if (now < _rescanUntil)
        {
            if (frame.Sequence == _lastDecision || frame.CapturedMs < _probeAfter) return true;
            if (!ObserveBoundary(frame, scene, run, cancel)) return true;
            if (_lowMobAt.HasValue && _positionFrame == frame.Sequence && FarmView.Prepare(frame) && FarmView.Combo)
                _comboUntil = frame.CapturedMs + BossReviewClock.ComboHoldMs;
            // The game can transfer the lock to a new enemy without any input.
            // Stop the pending turn before a middle click could unlock that target.
            if (_rescanTurn.Busy && !ConfirmFarmLock(frame))
            {
                cancel.ThrowIfCancellationRequested();
                if (!IsCurrent(frame)) return true;
                if (_rescanTurn.Tick(now, run))
                {
                    _lastDecision = frame.Sequence;
                    return true;
                }
            }
            if (ProbeOrdinary(frame, scene, run, cancel)) return true;
            bool complete = FourWayStation ? StationSweepEmpty : _rescanAttempt == 3;
            if (complete && frame.CapturedMs >= _comboUntil && !scene.InCombat && !scene.Transition)
            {
                // The last camera check can fall between scheduled position fixes.
                if (_lowMobAt.HasValue && _positionFrame != frame.Sequence)
                {
                    _boundaryAfter = 0;
                    if (!ObserveBoundary(frame, scene, run, cancel)) return true;
                }
                long? cleared = _positionFrame == frame.Sequence ? _lowMobAt : null;
                if (VerifyTeam && !_watchedBoss.HasValue && FarmView.Prepare(frame) && !FarmView.Combo &&
                    _stationTeam.Begin(this, frame, run, now, run.Live.GoalIndex + 1))
                {
                    _pendingClearAt = cleared;
                    ClearRescan();
                    return true;
                }
                if (cleared is long at) ConfirmMobClear(frame, at);
            }
        }
        ClearRescan();
        _probeAfter = now + 1020;
        run.Log.Add("farm.resumeSearch");
        return false;
    }
}
