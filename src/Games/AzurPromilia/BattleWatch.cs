using Apap.Core;
using Apap.Games.AzurPromilia.Farm;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class GameSession
{
    private bool WaitForBossIntro(RunContext run, Scene scene, WorldPoint? boss)
    {
        bool hidden = scene.Overlay == null && !scene.Hits.ContainsKey("danger") &&
            (scene.Transition || scene.Page is "ap.unknown" or "ap.loading" || scene.Page == "ap.world" && scene.MiniMap == null);
        double? distance = boss is { } site && run.Live.Pose is { } here ? Spatial.DistanceMeters(here, site) : null;
        if (!_pageRecovery.WaitForBoss(run.NowMs, boss.HasValue, hidden, distance)) return false;
        Interrupt(run, "farmShiny.waitHud");
        _waitUntil = run.NowMs + 180;
        return true;
    }

    private (int Dots, int Band)? _previousBar;
    private WorldPoint? _watchedBoss;
    private readonly BossEncounter _boss = new();
    private long _lockMissing, _retryLockAt, _resumeSearch;
    private long _nextBossMatch;
    public bool BossUnconfirmed { get; private set; }
    private int _relockTurns;
    private long _phaseUntil;
    private long _observeBossAfter;
    private WorldPoint[] _sites = [];
    private WorldPoint? _defeated;
    public bool BossInView { get; private set; }
    public WorldPoint? TakeDefeat()
    {
        var site = _defeated;
        _defeated = null;
        return site;
    }
    private long _reviewUntil;
    private int _faceTurns;
    private Waypoint? _station;
    private (Route Line, int Index)? _stationDeparture;

    public void WatchStation(Waypoint anchor, WorldPoint? boss, long observeAfter = 0,
        (Route Line, int Index)? departure = null, KiboSite? challenge = null)
    {
        if (anchor.Station == null) throw new DataError("farm.badZone");
        SelectBattlePlan(boss.HasValue);
        ReturningFromMob = false;
        BindChallenges(anchor, boss, challenge);
        if (!ReferenceEquals(_station, anchor) || _watchedBoss != boss || observeAfter != _observeBossAfter)
        {
            ResetStationSweep();
            ClearBossEvidence();
        }
        _station = anchor;
        _stationDeparture = departure;
        _watchedBoss = boss;
        _observeBossAfter = observeAfter;
    }

    private void ClearBossEvidence()
    {
        _boss.Reset();
        _phaseUntil = _resumeSearch = _nextBossMatch = 0;
        _previousBar = null;
        BossInView = BossUnconfirmed = false;
        _lockMissing = _retryLockAt = 0;
        _relockTurns = _returnSteps = 0;
        _nextBossStep = 0;
        _defeated = null;
        _reviewUntil = 0;
        _faceTurns = 0;
    }

    internal (bool Locked, bool Combo)? BossMarks(Frame frame)
    {
        // A missing native template is not a negative observation. The shared
        // 1080p star can veto an unlock or kill without re-running the template.
        if (_vision.ReadCombat(frame) is not { } marks) return null;
        if (!FarmView.Prepare(frame)) return null;
        return (marks.Locked || FarmView.Locked, marks.Combo || FarmView.Combo);
    }

    private void SuspendBossReview(RunContext run, long at, bool ultimate)
    {
        if (!_boss.Watching) return;
        run.Release();
        ResetApproach();
        _boss.Hide(at, ultimate);
        if (!_boss.Watching) _reviewUntil = 0;
    }

    private void ReviewBoss(BossReading? current, Frame frame, Scene scene, RunContext run, bool visible,
        CancellationToken cancel)
    {
        if (!_watchedBoss.HasValue) return;
        long now = frame.CapturedMs;
        if (scene.Mounted || scene.Transition || scene.Flying)
        {
            ClearBossEvidence();
            return;
        }
        if (!visible || scene.MiniMap == null || !IsCurrent(frame))
        {
            SuspendBossReview(run, now, false);
            return;
        }
        if (current is { } bar)
        {
            if (_reviewUntil != 0) run.Log.Add("farm.bossResumed", $"hp={bar.Ratio:P1}");
            _reviewUntil = _resumeSearch = 0;
            _faceTurns = 0;
            bool opening = _battleStart == 0 || now - _battleStart <= BossOpening.WindowMs;
            bool locked = ConfirmFarmLock(frame);
            // Reuse the current frame, including its star and mob contours. A
            // floating target must not lend a one-hit combo to the fixed panel.
            bool inspect = opening || !_boss.Locked || now >= _nextBossMatch;
            bool other = inspect && FarmView.Enemy(boss: bar) is { FixedBar: false };
            if (other)
            {
                _boss.Hide(now, false);
                return;
            }
            if (inspect) _nextBossMatch = now + 350;
            bool combo = inspect && (locked || opening) && FarmView.Combo;
            double? previous = _boss.Health;
            if (_boss.Read(now, bar, scene.InCombat, locked, combo, opening))
            {
                _phaseUntil = now + 12000;
                run.Log.Add("farm.bossShift");
            }
            else if (!_boss.Multi && previous is > .50 and < .65 && _boss.Health is > .35 and <= .50)
                _phaseUntil = now + 8000;
            _sawBossContact |= _boss.Fought || _boss.Locked || _battleStart != 0 && bar.Ratio > 0;
            _lastReview = null;
            return;
        }
        if (!_boss.Watching) return;
        var marks = BossMarks(frame);
        if (marks.HasValue && FarmView.Enemy() is { FixedBar: false })
        {
            SuspendBossReview(run, now, false);
            return;
        }
        bool busy = scene.InCombat || marks is { Locked: true } or { Combo: true };
        if (busy && _boss.Probed && _boss.Pending)
        {
            run.Log.Add(marks is { Locked: true } ? "farm.stillLocked" : "farm.targetFound");
            _resumeSearch = run.NowMs;
        }
        if (marks is { Locked: true } && !_boss.SawLock)
            run.Log.Add("farm.waitUnlock", $"hp={_boss.Health:P1} dots={_boss.Dots}");
        if (now >= _boss.Deadline && _boss.Reviewing)
            SaveBossReview(run);
        if (_boss.Missing(now, scene.InCombat, marks?.Locked == true, marks?.Combo == true, marks.HasValue))
        {
            // Leave time to turn and look for a living boss after a long review.
            if (_reviewUntil != 0) _resumeSearch = run.NowMs;
            _reviewUntil = 0;
            return;
        }
        if (TryBossMapProbe(frame, scene, run, cancel)) return;
        if (!_boss.Pending)
        {
            _reviewUntil = 0;
            return;
        }
        if (_reviewUntil == 0) run.Release();
        _reviewUntil = _boss.Deadline;
        if (marks == null || busy || run.NowMs >= _reviewUntil) return;
        if (_boss.NeedsProbe)
        {
            FaceAndCheck(frame, scene, run, cancel);
            return;
        }
        if (!_boss.Ready(now) || _boss.Probed && frame.Sequence == _afterFrame || !ClearView(frame) ||
            _watchedBoss is not { } site || _station is not { Station: { } area } anchor) return;
        // Ambiguous fixes and uncertain party health can recover within the same window.
        if (!MeasureFence(frame, scene, site, run, cancel).HasValue ||
            run.Live.Pose is not { } here || !area.AtBoss(here, site, _sites) ||
            area.Limit(anchor.Position, here, _battleFences) != StationLimit.Inside || run.NowMs >= _reviewUntil) return;
        run.Log.Add(_boss.Burst ? "farm.bossBurst" : "farm.bossVerified", _boss.Describe());
        ClearBossEvidence();
        _defeated = site;
    }

    private DiscoveryVision? _watch;
    private long _battleStart, _lastWatch = -1;
    private readonly BattleSequence _sequence = new();
    private long _lastTarget, _nextBarAt, _lastDecision = -1, _probeAfter, _lookAt;
    private int _lookStep;
    private int _delay;
    public bool InStationBattle => _station != null && (_battleStart != 0 || _pullUntil != 0 || _rescanUntil != 0 || _reviewUntil != 0);
    public bool WatchingStation => _station != null;
    public bool EngagedOrdinary => _sawMobBar || _rescanUntil != 0;
    public bool Patrolling { private get; set; }
    public bool SpecialSeen { get; private set; }
    public string? BattleError { get; private set; }

    public void EndStation(bool returning = false)
    {
        _stationTeam.Reset();
        _pendingClearAt = null;
        ReturningFromMob = returning && OrdinaryStation;
        if (!ReturningFromMob) ResetWalkingLock();
        ResetApproach();
        _party.CancelPartial();
        Patrolling = false;
        _battleStart = _nextBarAt = _lastTarget = _lookAt = 0;
        _probeAfter = _releaseUntil;
        _relock.Reset(clearCooldown: true);
        _lookStep = 0;
        ResetStationSweep();
        _sequence.Restart();
        _station = null;
        StationCheck = null;
        _stationDeparture = null;
        _watchedBoss = null;
        SelectBattlePlan(false);
        ClearBossEvidence();
    }

    private readonly LockSweep _stationSweep = new();
    private bool FourWayStation => FullSearch && !Patrolling && _station?.Station?.TurnsWhileWaiting() == true;
    public bool StationSweepEmpty { get; private set; }
    public bool ProbingStation => _stationSweep.Probes != 0 && !StationSweepEmpty && (!InStationBattle || _rescanUntil != 0);

    private void ResetStationSweep()
    {
        _stationSweep.Reset();
        _sweepMisses = 0;
        StationSweepEmpty = false;
    }

    internal SweepDecision ProbeDirection(LockSweep sweep, Frame frame, Scene scene, RunContext run,
        bool locked, bool target, bool rescan, (Route Line, int Index)? departure)
    {
        if (!IsCurrent(frame) || scene.Transition || scene.Mounted || scene.Flying ||
            scene is not { Page: "ap.world", Overlay: null, MiniMap: not null }) return SweepDecision.Wait;
        double scale = Calibration.PixelsPerDegree;
        // Camera cone only. A stationary player's arrow can face the opposite way.
        double? camera = scene.CameraDeg ?? FarmCamera(frame, scene, run.Live.Pose, run.Live.Confidence);
        double? exitYaw = rescan && sweep.Probes == 0 && !locked && departure is { } leg &&
            run.Live.Pose is { } here && run.Live.PoseCapture == frame.CaptureId &&
            FarmGuard.LaunchFix(frame.CapturedMs, run.Live.PoseMs, 0)
            ? LockSweep.DepartureYaw(leg.Line, leg.Index, here) : null;
        var action = sweep.Observe(frame, run.NowMs, locked, target, camera, scale, CloudDelay?.FeedbackMs ?? 0, exitYaw, rescan);
        if (action == SweepDecision.Probe)
        {
            Act(run, scene, new(InputKind.Press, "middle", 55), 0);
            run.Log.Add("farmShiny.direction", $"{sweep.Probes}/4");
        }
        else if (action == SweepDecision.Engage && sweep.ByDifference)
            run.Log.Add("farmShiny.lockMotion", $"{sweep.Probes}/4");
        else if (action == SweepDecision.Engage && sweep.ByTurn)
            run.Log.Add("farmShiny.lockPinned", $"{sweep.Probes}/4");
        else if (action == SweepDecision.Turn)
        {
            CloudDelay?.Turn(run.NowMs, sweep.Pixels / scale);
            foreach (int part in sweep.TurnParts()) Act(run, scene, new(InputKind.Turn, Value: part), 0);
        }
        return action;
    }

    // While patrolling only a positive lock takes control from movement.
    public bool ProbeOrdinary(Frame frame, Scene scene, RunContext run, CancellationToken cancel,
        bool stationarySearch = false)
    {
        if (_station?.Station is not { Mode: not "boss" } || _watchedBoss.HasValue || scene.Mounted ||
            scene.MiniMap == null || !BossBar.SkillHudVisible(frame)) return false;
        long now = run.NowMs;
        if (now < _lookAt || now < _probeAfter) return _rescanUntil != 0 || !Patrolling && _lookStep != 0;
        if (frame.Sequence == _lastDecision || _rescanUntil == 0 && BossBar.Read(frame) != null) return false;
        _lastDecision = frame.Sequence;
        bool locked = ConfirmFarmLock(frame);
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return true;
        var sweep = FourWayStation && (_rescanUntil != 0 || stationarySearch && !InStationBattle);
        if (sweep)
        {
            if (StationSweepEmpty) return false;
            var decision = ProbeDirection(_stationSweep, frame, scene, run, locked, scene.InCombat,
                _rescanUntil != 0, _stationDeparture);
            // A four-direction sweep can take longer than the old three-probe window.
            if (_rescanUntil != 0 && decision == SweepDecision.Probe)
                _rescanUntil = now + RescanTimeoutMs;
            if (decision == SweepDecision.Frozen)
            {
                run.Release();
                if (FarmScan != null && !FarmEngine.CanLeaveCombat(scene))
                {
                    run.Status("farmShiny.reviewHud");
                    run.RequestReview();
                    return true;
                }
                BattleError = FarmScan != null ? "farmShiny.searchFrozen" : "farmShiny.reviewHud";
                return true;
            }
            if (decision == SweepDecision.Empty)
            {
                StationSweepEmpty = true;
                Farming.Searched();
                return false;
            }
            if (decision != SweepDecision.Engage) return true;
            locked = true;
        }
        if (locked)
        {
            _lookStep = 0;
            _probeAfter = now + 1350;
            var pending = sweep ? (_stationSweep.Current, _rescanUntil != 0, _sweepMisses) : default;
            BeginPull(run);
            if (sweep) _pullSweep = pending;
            return true;
        }
        if (_lookStep == 0)
        {
            _lookStep = 1;
            _lookAt = now + 150;
            Act(run, scene, new(InputKind.Press, "middle", 55), 0);
            return _rescanUntil != 0 || !Patrolling;
        }
        if (_lookStep == 1)
        {
            _lookStep = 2;
            _lookAt += 180;
            return _rescanUntil != 0 || !Patrolling;
        }
        _lookStep = 0;
        if (_rescanUntil != 0 && ++_rescanAttempt < 3)
        {
            TurnForRescan();
            return true;
        }
        Farming.Searched();
        _probeAfter = _lookAt + 1020;
        return false;
    }

    public double? MeasureFence(Frame frame, Scene scene, WorldPoint center, RunContext run, CancellationToken cancel)
    {
        var fix = Locator?.LocateMini(frame, scene, InStationBattle ? run.Live.Pose ?? center : center, false, cancel);
        if (fix?.Position is not { } pos || fix.Ambiguous || !IsCurrent(frame)) return null;
        run.Measure(pos, fix.Score);
        return pos.DistanceTo(center);
    }

    private bool WatchFind(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        bool world = scene is { Page: "ap.world", Overlay: null };
        if (_watch != null && (!world || !scene.MiniMap.HasValue)) FarmView.ResetVotes();
        if (_watch != null && world && scene.MiniMap is { } mini && _lastWatch != frame.Sequence && FarmView.Prepare(frame))
        {
            _lastWatch = frame.Sequence;
            var pins = _watch.Observe(frame, mini, specialOnly: true);
            if (mini.Width > 1 && mini.Height > 1 && mini.Intersect(frame.Content) == mini && IsCurrent(frame))
                Farming.Scanned();
            IconHit? pin = pins.Length == 0 ? null : pins.MaxBy(h => h.Score);
            if (FarmView.Watch(pin, frame.CapturedMs) is { Detected: true } hit)
            {
                RecordBattleFind(frame, scene, mini, pin, hit, run, cancel);
                return true;
            }
        }
        return false;
    }

    private bool WatchBattle(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        if (_watch == null && FarmScan == null) return false;
        if (WatchFind(frame, scene, run, cancel)) return true;
        bool world = scene is { Page: "ap.world", Overlay: null };
        var hp = world && _watchedBoss.HasValue && frame.CapturedMs >= _observeBossAfter ? BossBar.Read(frame, bossSite: true) : null;
        bool visible = world && scene.MiniMap != null && !scene.Mounted && BossBar.SkillHudVisible(frame);
        SkillReadiness? observed = null;
        if (visible && _battleStart != 0 && _sequence.WatchingHud && FarmView.Prepare(frame) && FarmView.Frame1080 is { } hudImage)
        {
            observed = SkillIcons.Read(hudImage);
            visible = observed.Value.HudVisible;
        }
        if (_battleStart != 0 && _sequence.WatchingHud)
        {
            visible = _sequence.ConfirmHud(visible && observed.HasValue, frame.CapturedMs);
            if (visible && _sequence.HudVisible(frame.CapturedMs, run.NowMs))
            {
                _absentBars = 0;
                _lastTarget = run.NowMs;
            }
        }
        if (!visible || scene.Transition)
        {
            _farmView?.ResetRing();
            _lowMobAt = null;
            _farmView?.ForgetSliver();
        }
        if (WatchParty(frame, scene, run, cancel, visible, hp.HasValue)) return true;
        if (ReturningFromMob || OrdinaryStation && (run.NowMs < _releaseUntil || _walkingLock.Pending))
        {
            if (!world || scene.Transition) return false;
            return ReviewWalkingLock(frame, scene, run, cancel, visible);
        }
        // Party recovery and rare sightings stay live en route. Only a confirmed
        // station owns the lock, boss evidence and attack sequence.
        if (_station == null || _plan == null) return false;
        if (!visible && _battleStart != 0 && !scene.Mounted && !scene.Transition &&
            scene is { Page: "ap.world" or "ap.unknown", Overlay: null or "ap.unknown" } &&
            !scene.Hits.ContainsKey("danger") && _sequence.AwaitingHud(frame.CapturedMs, run.NowMs))
        {
            if (_watchedBoss.HasValue) SuspendBossReview(run, frame.CapturedMs, true);
            _lastTarget = run.NowMs;
            run.Status("farmShiny.waitHud");
            return true;
        }
        // During a brief unknown overlay keep navigation idle and release
        // inputs. Real dialogs, loading, recovery and long gaps use the
        // regular interruption path and discard the contact.
        if ((!world || scene.MiniMap == null) && _watchedBoss.HasValue && _battleStart != 0 &&
            scene is { Page: "ap.world" or "ap.unknown", Overlay: null or "ap.unknown" } &&
            !scene.Mounted && !scene.Hits.ContainsKey("danger") && _wipeUntil == 0 &&
            !scene.Transition && _boss.Watching)
        {
            _lastTarget = run.NowMs;
            SuspendBossReview(run, frame.CapturedMs, false);
            run.Status("farm.checkBoss");
            return true;
        }
        if (!world)
        {
            StopStep(run);
            ResetApproach();
            ClearBossEvidence();
            return false;
        }
        if (_wipeUntil == 0) ReviewBoss(hp, frame, scene, run, visible, cancel);
        if (StationCheck is { Reviewing: true }) return true;
        BossInView = hp.HasValue && visible && !scene.Transition;
        if (_defeated.HasValue)
        {
            CheckBattleCandidate(run);
            Defense.Report(run);
            _battleStart = 0;
            ResetApproach();
            run.Release();
            return true;
        }
        if (hp is { } reading)
        {
            int band = reading.Ratio switch { null => 0, < .03 => 1, _ => 2 };
            if (_previousBar != (reading.Dots, band))
            {
                string logKey = band switch { 0 => "farm.barUnknown", 1 => "farm.barLow", _ => "farm.bossBar" };
                string detail = reading.Ratio is double ratio ? $"{reading.Dots} · {ratio:P1}" : reading.Dots.ToString();
                run.Log.Add(logKey, detail);
                _previousBar = (reading.Dots, band);
            }
        }
        if (!scene.InCombat && !hp.HasValue) _previousBar = null;
        // A cracked bar or a short last segment can drop the generic enemy contour mid-fight.
        bool continuing = visible && !scene.Transition && hp.HasValue &&
            (_boss.Fought || _battleStart != 0 && (_boss.Locked || hp.Value.Ratio > 0));
        // The fast scene check misses short bars. Reuse S's trough/gradient test inside
        // ordinary camps only. A boss camp retains its own death and re-lock rules.
        long now = run.NowMs;
        bool ordinary = OrdinaryStation;
        bool otherBoss = ordinary && visible && (scene.InCombat || InStationBattle) && BossBar.Read(frame) != null;
        if (otherBoss || scene.InCombat) FarmView.ForgetSliver();
        if (otherBoss) _lowMobAt = null;
        // Observe the lock even between position and residual-bar samples.
        if (ordinary && _battleStart != 0 && now < _timing.StepUntil && _lastDecision != frame.Sequence)
        {
            if (!visible || otherBoss || !ConfirmFarmLock(frame) || TargetAboveView)
                LostStep(run, visible && !otherBoss && TargetAboveView ? "high" : "lost");
            else CheckStrafe(run);
        }
        // A red contour in the fixed slot alone cannot start a boss fight.
        // During combat keep the conservative veto against an early kill.
        bool combat = _watchedBoss.HasValue && _battleStart == 0 && !hp.HasValue
            ? OtherCombat(frame, scene) : scene.InCombat;
        bool bar = !otherBoss && (combat || continuing);
        if (_watchedBoss.HasValue && !hp.HasValue && _reviewUntil > now)
        {
            run.Status("farm.checkBoss");
            _waitUntil = Math.Max(_waitUntil, now + 140);
            return true;
        }
        bool inspectMob = !bar && visible && ordinary && !otherBoss;
        bool betweenSamples = inspectMob && _pullUntil == 0 && now < _nextBarAt &&
            !(_lowMobAt.HasValue && _lookStep == 2 && now >= _lookAt);
        if (inspectMob && !betweenSamples)
        {
            _nextBarAt = now + 140;
            var observedBar = FarmView.VisibleEnemy(frame, _vision);
            bar = observedBar is { FixedBar: false };
            if (observedBar is { RequiresLock: true } slot && !_slotLogged)
            {
                run.Log.Add("farm.slotVisible", $"x={slot.CenterX:F0} y={slot.CenterY:F0} hp={slot.FillText} star={FarmView.Star}");
                _slotLogged = true;
            }
        }
        // A stationary guard can use the frames between map fixes and bar samples.
        // Party recovery, sightings and leaving the battle still take precedence.
        if (_watchedBoss.HasValue && _plan.Defense != RingAction.Off && _battleStart != 0 && visible && !otherBoss && !scene.Transition && _pullUntil == 0)
        {
            // Accept the next wind-up during the short gap after releasing guard.
            if (now >= _defenseUntil - GuardReleaseGapMs && bar &&
                _lastDecision != frame.Sequence && !_sequence.WatchingHud &&
                CheckDefense(frame, scene, run, cancel)) return true;
            if (now < _defenseUntil)
            {
                if (_lastDecision != frame.Sequence) ObserveBoundary(frame, scene, run, cancel);
                _lastDecision = frame.Sequence;
                return true;
            }
        }
        // The cooperative strike can replace the last sliver of a target bar.
        // Its own icon authorizes only the interaction, never an attack or a kill.
        if (visible && !otherBoss && _plan.AutoBreak && _lastDecision != frame.Sequence &&
            FarmView.BreakVisible(frame, now) && _sequence.TryBreak(now))
        {
            StopStep(run);
            _lastDecision = frame.Sequence;
            if (!ObserveBoundary(frame, scene, run, cancel)) return true;
            cancel.ThrowIfCancellationRequested();
            if (!IsCurrent(frame)) return true;
            run.Release();
            Key(run, scene, "combo", 260);
            return true;
        }
        // A skipped residual-bar check says nothing about the target. Do not cancel a
        // short step or begin the lost-target grace period until a fresh observation.
        if (betweenSamples && _battleStart != 0) return true;
        if (_rescanUntil != 0)
        {
            if (ordinary && visible && !otherBoss && !bar)
                return ContinueRescan(frame, scene, run, cancel);
            ClearRescan();
        }
        int? targetWidth = null;
        if (ordinary && visible && bar && (_pullUntil != 0 || _battleStart == 0))
        {
            bool locked = ConfirmFarmLock(frame);
            var any = FarmView.Enemy();
            var match = locked ? FarmView.Enemy(matchStar: true) : null;
            // The broad scene contour has no full-slot measurement. Never
            // borrow another mob's bar when we can see a different lock.
            targetWidth = FarmGuard.OpeningWidth(locked, any.HasValue, match?.TotalWidth);
            if (_leftDistant && FarmGuard.IgnoreReleasedBar(locked, targetWidth, any?.TotalWidth, now < _probeAfter))
                return Patrolling && ProbeOrdinary(frame, scene, run, cancel);
            if (_pullUntil == 0 && !locked && any is { FixedBar: false } && now < _probeAfter && _battleStart == 0)
                return false;
            if (_pullUntil == 0 && (locked && targetWidth == null || _plan.PullSlot != 0 &&
                (targetWidth is > 0 and < FarmGuard.CloseWidth || !locked && any is { FixedBar: false })))
                BeginPull(run);
        }
        bool opening = _pullUntil != 0;
        if (opening)
        {
            if (!visible && !otherBoss && !scene.Mounted && now < _pullUntil)
            {
                StopStep(run);
                return true;
            }
            if (!otherBoss && visible && Pull(frame, scene, run, targetWidth, cancel)) return true;
            StopStep(run);
            run.Release();
            ResetApproach(keepOrigin: visible && bar && !otherBoss);
            if (!visible || otherBoss) { _battleStart = 0; return false; }
        }
        if (!bar)
        {
            if (_battleStart != 0 && ordinary && _sawMobBar && visible && !otherBoss && now - _lastTarget < 5000)
                return ReviewOrdinary(frame, scene, run, cancel);
            long searchFrom = Math.Max(_lastTarget, _resumeSearch - BossOutcome.TargetGraceMs);
            if (_battleStart != 0 && _watchedBoss.HasValue && _wipeUntil == 0 &&
                BossOutcome.SearchAgain(now - searchFrom, _plan.FightLimitMs(true) - (now - _battleStart)))
            {
                if (run.Live.Status != "farm.searchBoss")
                {
                    run.Release();
                    run.Status("farm.searchBoss");
                    run.Log.Add("farm.searchBoss", $"pips={hp?.Dots} fought={_boss.Fought}");
                }
                if (visible && !scene.Transition && !_sequence.WatchingHud && _lastDecision != frame.Sequence && IsCurrent(frame))
                {
                    _lastDecision = frame.Sequence;
                    if (ObserveBoundary(frame, scene, run, cancel) && BattleLimit == StationLimit.Inside)
                        AcquireInBattle(frame, scene, run, cancel, searching: true);
                }
                return true;
            }
            if (_battleStart != 0 && now - _lastTarget < BossOutcome.TargetGraceMs)
            {
                StopStep(run);
                if (visible && _lastDecision != frame.Sequence)
                {
                    _lastDecision = frame.Sequence;
                    ObserveBoundary(frame, scene, run, cancel);
                }
                return true;
            }
            if (_battleStart != 0)
            {
                run.Release();
                Defense.Report(run);
                if (_watchedBoss.HasValue)
                {
                    bool timedOut = now - _battleStart >= _plan.FightLimitMs(true);
                    bool safe = !timedOut && !hp.HasValue && visible && !scene.Transition &&
                        !scene.Mounted && !scene.Flying && !_sequence.WatchingHud && _wipeUntil == 0 && ClearView(frame) &&
                        BossMarks(frame) is { Locked: false, Combo: false };
                    if (safe)
                    {
                        // Do not reuse an earlier stationary fix after a knockback.
                        // Let the route owner handle a measured boundary crossing.
                        _boundaryAfter = 0;
                        if (!ObserveBoundary(frame, scene, run, cancel) && BattleLimit != StationLimit.Inside)
                            return true;
                    }
                    BossUnconfirmed = safe && _positionFrame == frame.Sequence && IsCurrent(frame);
                    FinishMissingBoss(run, visible, now - _lastTarget);
                    if (!BossUnconfirmed) BattleError = timedOut ? "farm.timeout" : "farm.bossLost";
                }
                else run.Log.Add("farm.leave");
                ResetApproach();
                _probeAfter = now;
            }
            _battleStart = 0;
            return Patrolling && visible && ProbeOrdinary(frame, scene, run, cancel);
        }
        if (run.Live.Status == "farm.searchBoss") run.Log.Add("farm.targetFound");
        _lastTarget = now;
        if (ordinary && visible) _sawMobBar = true;
        _absentBars = 0;
        if (!_disengaged)
        {
            Interrupt(run, "farm.fighting");
            if (ordinary) _timing.Released(run.NowMs);
        }
        else if (_watchedBoss.HasValue && run.Live.Status is "farm.checkBoss" or "farmShiny.waitHud" or "farm.searchBoss")
            run.Status("farm.fighting");
        _recovering = true;
        int fightLimit = _plan.FightLimitMs(_watchedBoss.HasValue);
        if (_battleStart == 0 || opening)
        {
            _walkingLock.Reset();
            ResetStationSweep();
            _leftDistant = false;
            if (_battleStart == 0)
            {
                _farmView?.ResetRing();
                Defense.Begin(_watchedBoss.HasValue ? _plan.Defense : RingAction.Off, run.NowMs);
            }
            run.Log.Add("farm.enter", $"boss={_watchedBoss.HasValue} limit={fightLimit / 1000}s defense={_plan.Defense} output={_plan.OutputSummary}");
            _lookStep = 0;
            if (!opening) _sequence.Restart();
            if (_battleStart == 0) _battleStart = run.NowMs;
            _checkEntry = ordinary && _plan.AfterPull != 0;
            _logNextHit = ordinary;
            _probeAfter = now;
        }
        if (run.NowMs - _battleStart >= fightLimit)
        {
            run.Release();
            Defense.Report(run);
            BattleError = "farm.timeout";
            return true;
        }
        if (!visible) { StopStep(run); return true; }
        if (_lastDecision == frame.Sequence || !IsCurrent(frame)) return true;
        _lastDecision = frame.Sequence;
        if (!ObserveBoundary(frame, scene, run, cancel)) return true;
        if (AcquireInBattle(frame, scene, run, cancel)) return true;
        if (!FarmView.Prepare(frame) || FarmView.Frame1080 is not { } image) return true;
        var skills = observed ?? SkillIcons.Read(image);
        if (!skills.HudVisible) { _lowMobAt = null; StopStep(run); return true; }
        if (ordinary && _positionFrame == frame.Sequence)
        {
            if (FarmView.Combo) _comboUntil = frame.CapturedMs + BossReviewClock.ComboHoldMs;
            _lowMobAt = !scene.Transition && LowLockedMob(frame) ? now : null;
        }
        var hud = new BattleReading(skills.Q, skills.E, skills.R, skills.Brightness,
            _health.First, _health.Second, _health.Third, _plan.UltSwitch ? PartyHealth.UltMask(frame) : 0,
            PartyHealth.Active(frame), frame.CapturedMs);
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return true;
        now = run.NowMs;
        if (ordinary && _sequence.FreeToLock(now))
        {
            if (now < _entryUntil) return true;
            if (Reacquire(frame, scene, run, ConfirmFarmLock(frame))) return true;
            if (PrepareAttack(frame, scene, hud, run, now, cancel)) return true;
        }
        cancel.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return true;
        if (ordinary && !_timing.CanAttack(frame.CapturedMs, run.NowMs)) return true;
        if (NextOutput(_sequence, _plan, hud, run, run.NowMs) is { } step)
        {
            string key = step.Key;
            Act(run, scene, OutputAction(step), 0);
            if (key is "1" or "2" or "3" or "4")
            {
                _damage.Reset();
                _entryUntil = run.NowMs + 800;
            }
            else if (key is "attack" or "hold" or "E" or "Q" or "R")
            {
                if (ordinary) _timing.Attack(run.NowMs, step);
                _damage.Attack(run.NowMs);
                if (ordinary && (_logNextHit || key != "attack"))
                    run.Log.Add("farm.rotationHit", $"key={key} active={hud.Active} frame={frame.Sequence} age={run.NowMs - frame.CapturedMs}ms");
                _logNextHit = false;
            }
        }
        return true;
    }

    // Restricted rotation for callers without a party or skill HUD. Use the
    // same bindings, pulse durations and cast protection as the farm rotation.
    public InputAction BasicCombatAction(BattleSequence sequence, string key, long now)
    {
        if (key is not ("R" or "E" or "attack")) throw new ArgumentOutOfRangeException(nameof(key));
        if (sequence.Recovering(now)) key = "attack";
        var action = OutputAction(new BattleStep(key, key == "attack" ? 45 : 55));
        if (key != "attack") sequence.ProtectCast(null, 0, key, now);
        return action;
    }

    internal InputAction OutputAction(BattleStep step) => step.Key is "attack" or "hold"
        ? Settings.Bindings.CombatPress("attack", step.Duration)
        : new(InputKind.Tap, step.Key switch
        {
            "E" or "Q" or "R" => Settings.Bindings["skill" + step.Key],
            "Shift" => Settings.Bindings["sprint"], "F" => Settings.Bindings["combo"], _ => step.Key
        }, step.Duration);

    internal static BattleStep? NextOutput(BattleSequence sequence, BattlePlan plan, BattleReading hud,
        RunContext run, long now)
    {
        var requested = sequence.PendingSlot;
        var next = sequence.Next(plan, hud, now);
        if (requested is int wanted && sequence.PendingSlot != wanted)
            LogSlot(run, wanted, hud.Active);
        if (next is { Retry: true } retry) run.Log.Add("farm.retryAction", retry.Key);
        if (next is { Key: "1" or "2" or "3" or "4" } change)
        {
            run.Log.Add("farm.rotationSwitch", $"wanted={change.Key} active={hud.Active}");
            run.MarkPulse();
        }
        return next;
    }

    internal bool ConfirmFarmLock(Frame frame)
    {
        if (!FarmView.ConfirmLock(frame, _vision)) return false;
        if (OrdinaryStation || ReturningFromMob) _mobLockAt = frame.CapturedMs;
        return true;
    }
    internal bool CanChase(Frame frame, bool combo) => FarmView.CanChase(frame, _vision, combo);
    internal Target? VisibleEnemy(Frame frame, BossReading? boss) => FarmView.VisibleEnemy(frame, _vision, boss);

    private static void LogSlot(RunContext run, int wanted, int active) =>
        run.Log.Add(active == 0 ? "farm.slotUnknown" : active == wanted ? "farm.slotConfirmed" : "farm.slotMiss",
            $"wanted={wanted} active={active}");

    private bool Reacquire(Frame frame, Scene scene, RunContext run, bool locked)
    {
        if (!locked) LostStep(run);
        if (locked && !_relock.Awaiting)
        {
            _relock.Reset();
            return false;
        }
        var bar = locked ? null : FarmView.Enemy();
        int turn = bar is { FixedBar: false } target ? FarmGuard.CentreTurn(target.CenterX, Calibration.PixelsPerDegree) : 0;
        if (!IsCurrent(frame)) return true;
        if (locked && _relock.Awaiting) run.Log.Add("farm.lockRestored");
        var correction = _relock.Observe(frame.CapturedMs, run.NowMs, locked, bar is { FixedBar: false }, turn != 0);
        switch (correction)
        {
            case LockCorrection.Turn:
                Act(run, scene, new(InputKind.Turn, Value: turn), 100);
                return true;
            case LockCorrection.Press:
                Act(run, scene, new(InputKind.Press, "middle", 55), 115);
                run.Log.Add("farm.reacquire", $"x={bar?.CenterX:F0}");
                return true;
            case LockCorrection.Miss:
                run.Log.Add("farm.lockMiss");
                return false;
            default:
                return correction == LockCorrection.Wait;
        }
    }
}
