using Apap.Core;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia.Farm;

public enum FarmStep { Running, Done, Shiny, Review, Failed, FlightFailed, ReturnToStation, ReenterStation, RestartLine }

/// <summary>What the engine does once a mount, a landing, a fight or a recovery has finished.</summary>
internal enum Next { Line, FightHere, RecoveryClimb }

/// <summary>
/// Runs one farm line. It starts at the first point, mounts, flies the remaining points and clears
/// each combat point, and stops at a confirmed special kibo when protection is enabled. One Step handles one frame;
/// routines that used to sleep are carried across steps by a script, so nothing here blocks.
/// </summary>
public sealed partial class FarmEngine : IDisposable
{
    private enum Mode { Origin, Travel, Mount, Land, Recover, Fight, Exit }
    private enum MountPhase { Check, Verify, Settled, AfterEscape, Confirm, LongHold, LongProbe }

    private readonly GameSession _game;
    private readonly Positioning _position;
    private readonly Settings _bindings;
    private readonly string[] _party;
    private readonly FarmSettings _settings;
    private readonly FarmVision _vision;
    private readonly FarmKeys _keys;
    private readonly ActionScript _script = new();
    private readonly FarmSteering _steering;
    private readonly TurnCalibration _calibration;
    private int _turnDx;
    private int _probe;
    private bool _probed;
    private double _probeYaw;
    // The turn that measures a sensitivity nobody has measured yet: far enough for the 3 degree compass.
    private const int ProbePixels = 240;
    private double _turnFrom, _loggedPpd;
    private long _turnLastAt;
    private readonly AngleSmoother _smoother = new();
    private readonly StuckDetector _stuck = new();
    private readonly Route _route;

    private bool _hasVelocity;

    /// <summary>Speed and direction from the last two accepted fixes, smoothed. A jump beyond the
    /// craft's speeds is a teleport or a bad fix: the estimate starts over.</summary>
    private void TrackVelocity(Frame frame)
    {
        long at = frame.CapturedMs;
        if (_lastFixMs > 0 && at > _lastFixMs)
        {
            double seconds = Math.Clamp((at - _lastFixMs) / 1000.0, 0.05, 1);
            var raw = new WorldPoint((_here.X - _lastFix.X) / seconds, (_here.Y - _lastFix.Y) / seconds);
            if (raw.DistanceTo(default) <= 40)
                _velocity = _hasVelocity
                    ? new(_velocity.X + .4 * (raw.X - _velocity.X), _velocity.Y + .4 * (raw.Y - _velocity.Y))
                    : raw;
            else _velocity = default;
            _hasVelocity = true;
        }
        if (at - _lastFixMs > 1200) _hasVelocity = false;
        (_lastFix, _lastFixMs) = (_here, Math.Max(at, _lastFixMs));
    }

    private Mode _mode;
    private int _continuity;
    private (long Capture, long Sequence) _seen = (-1, -1);
    private bool _located, _flying, _combo, _plateSeen;
    private WorldPoint _here;
    /// <summary>Lead the measured position for steering only. Arrival always uses the measured fix.</summary>
    private WorldPoint _steerHere;
    private WorldPoint _velocity;
    private WorldPoint _lastFix;
    private long _lastFixMs;
    private WorldPoint? _lastHere;
    private double? _yaw;
    private Target? _bar;
    private Target[] _plates = [];
    private PixelRect _content;

    private bool _airborne, _landed;
    private int _notFlyingStreak, _lostStreak;
    private long _lostSince;
    private long _lostGraceMs, _flightDashAt, _scanSwitchAt;
    private bool _slotTwo;

    private WorldPoint? _previous;
    private double? _trusted;
    private int _glitchStreak, _appliedDx;
    private long _pointStartedAt, _lastTickAt;
    private double _pointStartDistance;
    private int _index = 1;

    private MountPhase _mountPhase;
    private Next _mountNext;
    private int _mountAttempt, _longAttempt, _probes;
    private bool _longDone, _fromLong;
    private long _mountAt, _mountStartedAt, _lostTickAt;

    private readonly LandingSettle _settle = new();
    private LandingScan? _landingScan;
    private LandingScan? _approach;
    private bool _brakedShort;
    private Next _landNext;

    private bool _lastEscape;
    private bool _remount;
    private long _recoveryStartedAt;

    /// <exception cref="DataError">A line needs its start and at least one point to fly to.</exception>
    public FarmEngine(GameSession game, Route route, Positioning? shared = null)
    {
        if (route.Points.Length < (shared == null ? 2 : 1)) throw new DataError("farmShiny.lineTooShort");
        if ((shared != null) != (route.Purpose == RoutePurpose.Mixed)) throw new DataError("route.purpose");
        _game = game;
        _vision = game.FarmView;
        _bindings = game.Settings;
        _party = _bindings.PartyKeys.Split(',');
        _settings = new FarmSettings();
        _keys = new FarmKeys(_bindings.Bindings);
        _steering = new FarmSteering(_settings);
        // The estimate is the one the host keeps for this game and input channel. Every line, and the patrol
        // before it, learn into the same one, and the next launch starts from it.
        _calibration = game.Calibration;
        _route = route;
        _normalOutput = BattlePlan.ShinyOutput(route);
        _bossOutput = route.BossAxis == null ? _normalOutput : BattlePlan.ShinyOutput(route, true);
        if (shared != null)
        {
            _position = shared;
            _game.FarmScan = WatchMixed;
            return;
        }
        ConfigureFlight();
        _position = new Positioning(game);
        // Every line opens with its teleport, wherever the player stands: the teleport is what puts the line at
        // its start, and the previous line often ends right beside it. The start is where the teleport lands,
        // which a boss node puts 41 to 69 m from its pin.
        var departure = route.Points[0];
        _position.Reset(departure.Teleport, departure: departure, requireTeleport: true, landingToleranceM: departure.Radius);
    }

    /// <summary>Points already dealt with. The first point is the start, so the count begins with the first flight.</summary>
    public int Index => _index - 1;
    /// <summary>Whether the line has left its start. One that gives up before that has done nothing.</summary>
    public bool Departed => _mode != Mode.Origin;
    // Where this line's goals start counting when it is one of several run one after another.
    public int GoalOffset { get; init; }
    public int SkipStations { get; init; }
    public int Count => Math.Max(0, _route.Points.Length - 1);
    public int SpotsCleared { get; private set; }
    public int SpotsSkipped { get; private set; }
    public bool CombatStalled { get; private set; }

    /// <summary>Set when the line stopped on a confirmed special kibo, with the last measured position.</summary>
    public SpecialHit? Shiny { get; private set; }
    public WorldPoint? ShinyAt { get; private set; }

    /// <summary>A confirmed special kibo: the frame it was seen on, the hit and the measured position.</summary>
    public event Action<Frame, SpecialHit, WorldPoint?>? SpecialFound;
    /// <summary>A mount that was given up, with the frame the failure was seen on.</summary>
    public event Action<Frame>? MountFailure;
    /// <summary>The position of a combat point that has been cleared of mobs.</summary>
    public event Action<WorldPoint>? SpotCleared;
    private readonly CombatGap _combatGap = new();
    private long _lastStepAt, _reviewStartedAt, _lastFixAt, _unsafeUntil;
    private bool _advancingBeforeLoss;
    private Frame? _picture;

    public async ValueTask<FarmStep> Step(Frame? frame, RunContext run, CancellationToken token)
    {
        _lastStepAt = run.NowMs;
        token.ThrowIfCancellationRequested();
        if (_mode == Mode.Fight && _challenges is { Reviewing: true } check)
            return await CheckChallenges(check, frame, run, token).ConfigureAwait(false);
        if (_team.Pending) return AwaitTeam(frame, run, _lastStepAt);
        // The teleport panel of the line's start is expected here: without accepting it the session would close it.
        int revivals = _game.Revivals;
        var scene = await _game.ObserveAsync(frame, run, token, position: _position, fighting: _mode == Mode.Fight,
            checkParty: Mixed && _mode is (Mode.Land or Mode.Exit),
            stationaryProbe: _mode == Mode.Fight && QuickSweep && _fight == Stage.Search,
            approachingBoss: Mixed && _mode == Mode.Land && _route.Points[_index].Station?.Mode == "boss"
                ? _route.Points[_index].Position : null).ConfigureAwait(false);
        if (_continuity != _game.Discontinuity)
        {
            _continuity = _game.Discontinuity;
            _sweepLock.Reset();
            if (!_game.CombatViewMissing) _bossEvidence.Reset(keepPhase: true);
            BreakMotion();
        }
        if (PartyResult(run, revivals) is { } recovery) return recovery;
        bool skipLine = false;
        if (_mode == Mode.Fight)
        {
            long delay = _combatGap.FocusDelay(_lastStepAt, _game.WaitingForFocus);
            if (delay > 0)
            {
                _reviewStartedAt += delay;
                _spotStartedAt += delay;
                _fightStartedAt += delay;
                if (_fight == Stage.Search) _search.Delay(delay);
            }
            bool timedOut = _lastStepAt - _reviewStartedAt >= _settings.ReviewAfterS * 1000;
            var decision = _combatGap.Decide(_lastStepAt, timedOut, timedOut && CanLeaveCombat(scene));
            if (decision == CombatDecision.Review) return ReviewCombat(run);
            skipLine = decision == CombatDecision.SkipLine;
        }
        if (_game.CombatViewMissing) return WaitForCombatView(run, run.Live.Page);
        if (frame is null || scene is null)
        {
            if (_game.BlockedReason != null) _bossEvidence.Reset(keepPhase: true);
            else _bossEvidence.Hide(frame?.CapturedMs ?? run.NowMs, run.NowMs - _lastRAt <= 4500);
            _lowMobAt = null;
            if (_mode == Mode.Land) _settle.LoseView();
            if (_mode == Mode.Fight && _game.BlockedReason == "session.blocked")
            {
                run.Log.Add("farmShiny.reviewHud", run.Live.Overlay);
                return FarmStep.Review;
            }
            if (_game.BlockedReason is { } blocked) return Failed(run, blocked);
            // The session is handling a menu, a popup, a lost window or a loading screen, and has released the keys.
            InterruptHeight(run.NowMs);
            _script.Clear();
            _keys.Forget();
            _vision.ResetConfirm();
            return FarmStep.Running;
        }
        _picture = frame;
        long now = run.NowMs;
        var picture = (frame.CaptureId, frame.Sequence);
        if (picture == _seen && _mode is Mode.Fight or Mode.Travel or Mode.Land or Mode.Exit)
            return skipLine ? CombatTimeout(run) : FarmStep.Running;
        if (_mode == Mode.Exit)
        {
            _seen = picture;
            if (_game.ReviewMixedLock(frame, scene, run, token, leaving: true))
                return _game.BattleError is { } error ? Failed(run, error) : FarmStep.Running;
            // A knockback while unlocking can change the boundary decision. The
            // final ring stop also needs a fix from this frame to finish in place.
            if (_position.Observe(frame, scene, run, token, tolerateMissing: true, panelHandled: true) == LocationState.Measured)
            {
                _here = _position.Position;
                if (StationBoundary(run) is { } boundaryAtExit) return boundaryAtExit;
            }
            _mode = Mode.Origin;
            return _afterUnlock;
        }
        _content = frame.Content;
        bool watch = false;
        if (picture != _seen)
        {
            _seen = picture;
            _plateSeen = false;
            if (!Departed || scene.Page != "ap.world" || scene.Overlay != null || !_vision.Prepare(frame))
            {
                _bossEvidence.Reset(keepPhase: true);
                _lowMobAt = null;
                _vision.ResetConfirm();
                if (_mode == Mode.Fight && _fight == Stage.Search) return WaitForCombatView(run, "lock");
            }
            else watch = !Mixed || _watchFrame != frame.Sequence;
        }
        _flying = scene.Flying;
        _yaw = scene.CameraDeg ?? scene.HeadingDeg;
        bool decisionDue = _mode != Mode.Fight || _fight != Stage.Loop || now - _loopAt >= DecisionMs;
        bool openingSample = _mode == Mode.Fight && _bossPoint && _fight == Stage.Loop &&
            frame.CapturedMs - _fightStartedAt <= BossOpening.WindowMs;
        if ((decisionDue || openingSample) && _mode == Mode.Fight)
        {
            _combo = _vision.Combo;
            _bossBar = _bossPoint ? BossBar.Read(frame, bossSite: true) : null;
            _bar = _vision.Frame1080 == null ? null : _game.VisibleEnemy(frame, _bossBar);
            if (_bossPoint && !_bossBar.HasValue && _bar is { } candidate &&
                (candidate.FixedBar || BossReading.AtSlot(candidate.CenterX - candidate.TotalWidth * .5, candidate.CenterY)))
                _bar = null;
        }
        _inCombat = scene.InCombat;
        if (_inCombat || _mode == Mode.Fight) _unsafeUntil = now + 2500;
        if (!Mixed && _game.IsCurrent(frame)) ObserveSpeed(frame, scene, run, token);
        var state = _position.Observe(frame, scene, run, token, tolerateMissing: _mode == Mode.Fight || _landingScan != null, panelHandled: true);
        if (watch && _route.FindAction == "off")
        {
            // Landing rotation still needs a fresh minimap observation.
            if (scene.MiniMap != null) _scannedAt = frame.Sequence;
        }
        else if (watch)
        {
            if (Mixed) _watchFrame = frame.Sequence;
            var scan = _game.Scanner is { } scanner
                ? scanner.ScanFarm(frame, scene, state == LocationState.Measured ? _position.Position : null, run, _game.Farming) : default;
            if (scan.Reused) _vision.ResetVotes();
            else if (_vision.Watch(scan.Candidate, frame.CapturedMs, EncounterOptions) is { Detected: true } hit)
                return Found(run, hit, scan.Fix ?? (state == LocationState.Measured ? _position.Position : _lastHere));
            if (!scan.Reused && scene.MiniMap != null) _scannedAt = frame.Sequence;
        }
        if (_mode == Mode.Fight)
        {
            // A confirmed find on the deciding frame takes priority over leaving the line.
            if (skipLine) return CombatTimeout(run);
            if (state != LocationState.Measured) return WaitForCombatView(run, "position");
            if (_fight is Stage.Loop or Stage.Search)
            {
                _skills = _vision.Frame1080 is { } view ? SkillIcons.Read(view, decisionDue) : default;
                if (!_skills.HudVisible) return WaitForCombatView(run, "skills");
            }
            if (_combatGap.Active)
            {
                long gap = _combatGap.Reset(now);
                _spotStartedAt += gap;
                if (_fight == Stage.Search) _search.Delay(gap);
                _fightStartedAt += gap;
                (_absentTicks, _absentSince, _leashStreak, _hpFrames) = (0, null, 0, 0);
                run.Log.Add("farmShiny.hudBack", $"gap={gap}ms total={_combatGap.MissingMs(now)}ms");
            }
        }
        if (state == LocationState.Unavailable) return Failed(run, "nav.locationFailed", _position.AnchorAttempts);
        _located = state == LocationState.Measured;
        if (_located)
        {
            _lastHere = _here = _position.Position;
            if (Mixed && _mode == Mode.Fight && _fight == Stage.Loop)
                _game.CombatGround.Observe(_here, frame.CapturedMs);
            _lastFixAt = frame.CapturedMs;
            TrackVelocity(frame);
        }
        _steerHere = _hasVelocity && _located
            ? FarmPath.Lead(_here, _velocity.X, _velocity.Y, run.NowMs - frame.CapturedMs, 30)
            : _here;
        if (Mixed && _located && _mode == Mode.Fight && StationBoundary(run) is { } boundary) return boundary;
        if (_mode == Mode.Fight && _bossPoint && _fight == Stage.Loop && (openingSample || decisionDue))
        {
            if (scene.Transition || scene.Mounted || scene.Flying)
            {
                _bossEvidence.Reset(keepPhase: true);
                _checkingBoss = _lockedBoss = false;
                return WaitForCombatView(run, "boss");
            }
            ObserveBoss(frame, run);
            if (_combo || _bossEvidence.Hit) (_everSawCombo, _confirmed) = (true, true);
        }
        if (_mode == Mode.Fight && _bossPoint && _fight != Stage.Loop &&
            _bossBar is { } seen && _bar is not { FixedBar: false } && !scene.Transition && !scene.Mounted)
            _bossEvidence.ObservePhase(frame.CapturedMs, seen);
        if (_mode == Mode.Fight && _fight == Stage.Loop && _confirmed && !scene.Transition && !scene.Mounted &&
            !_output.WatchingHud &&
            _bossPoint && !_bossEvidence.Pending && _outputPlan is { Defense: not RingAction.Off } &&
            CheckDefense(frame, scene, run, token)) return FarmStep.Running;
        if (!Mixed) run.Update(run.Live with { GoalIndex = GoalOffset + Math.Min(Index, Count),
            Target = _index < _route.Points.Length ? _route.Points[_index].Position : null });
        return _mode switch
        {
            Mode.Origin => Origin(run, scene, now),
            Mode.Travel => Travel(run, now),
            Mode.Mount => Mount(run, now),
            Mode.Land => Land(run, now, scene, frame.CapturedMs),
            Mode.Recover => Recover(run, now),
            Mode.Fight => Fight(run, scene, now, token),
            _ => throw new InvalidOperationException(),
        };
    }

    private FarmStep ReviewCombat(RunContext run)
    {
        run.Release();
        run.Log.Add("farmShiny.reviewHud", $"elapsed={_lastStepAt - _reviewStartedAt}ms missing={_combatGap.MissingMs(_lastStepAt)}ms");
        return FarmStep.Review;
    }

    internal static bool CanLeaveCombat(Scene? scene) =>
        scene is { Page: "ap.world", Overlay: null, MiniMap: not null } && !scene.Hits.ContainsKey("danger");

    private FarmStep CombatTimeout(RunContext run)
    {
        CombatStalled = true;
        return Failed(run, "farmShiny.combatStalled", $"elapsed={_lastStepAt - _reviewStartedAt}ms");
    }

    private FarmStep WaitForCombatView(RunContext run, string reason)
    {
        _vision.ForgetSliver();
        _bossEvidence.Hide(run.NowMs, run.NowMs - _lastRAt <= 4500);
        _checkingBoss = false;
        _lowMobAt = null;
        if (!_combatGap.Active)
        {
            _vision.ResetRing();
            _defenseUntil = 0;
            run.Release();
            run.Log.Add("farmShiny.waitHud", reason);
        }
        _script.Clear();
        _keys.Forget();
        // Keep special detection alive when only the locator or skill strip is missing.
        if (_game.CombatViewMissing) _vision.ResetConfirm();
        if (!_combatGap.Expired(run.NowMs)) return FarmStep.Running;
        run.Log.Add("farmShiny.reviewHud", reason);
        return FarmStep.Review;
    }

    public void Interrupt(long releasedAt)
    {
        _challenges = null;
        _bossContact = null;
        if (_mode == Mode.Fight) BossFinish = null;
        _team.Reset();
        _aimStartedAt = _aimSettleUntil = 0;
        _aimTurns = 0;
        _defenseUntil = 0;
        _returnTurns = _returnSteps = 0;
        _returnAfter = 0;
        _output.Restart();
        if (Mixed && _mode == Mode.Fight) _game.CombatGround.Reset(_route.Points[_index].Height);
        _opener.Cancel();
        _retryOpener = false;
        _arrivalRotation?.CancelPending();
        _bossEvidence.Reset(keepPhase: true);
        _checkingBoss = _lockedBoss = false;
        _lowMobAt = null;
        // Reset is called on resumption. Never carry a paused observation window into the next decision.
        long now = Environment.TickCount64;
        InterruptHeight(releasedAt);
        if (_verticalAt != 0) _verticalAt += Math.Max(0, now - releasedAt);
        _sweepLock.Reset();
        _landingScan?.Resume(now);
        _approach?.Resume(now);
        if (_mode == Mode.Land) _settle.Reset();
        if (_mode == Mode.Fight)
        {
            long credit = Math.Max(0, now - _lastStepAt) + _combatGap.Reset(_lastStepAt);
            _spotStartedAt += credit;
            if (_fight == Stage.Search) _search.Delay(credit);
            _fightStartedAt += credit;
            _reviewStartedAt = now;
            _combatGap.Restart();
            (_absentTicks, _absentSince, _leashStreak, _hpFrames) = (0, null, 0, 0);
        }
        if (_mode == Mode.Travel && _lastStepAt != 0)
        {
            _pointStartedAt += Math.Max(0, now - _lastStepAt);
            _lastTickAt = _lostTickAt = now;
            _stuck.RecoveryCompleted();
        }
        BreakMotion();
        _script.Clear();
        _keys.Forget();
        _vision.ResetConfirm();
    }

    private void BreakMotion()
    {
        _advancingBeforeLoss = _hasVelocity = _located = false;
        _lastFixAt = _lastFixMs = 0;
        _velocity = _lastFix = default;
        _probe = 0;
        _yaw = null;
        ResetSteering();
    }

    private FarmStep Origin(RunContext run, Scene scene, long now)
    {
        if (!_located || scene.Page != "ap.world" || _position.InMap || _position.InTransit) return FarmStep.Running;
        var origin = _route.Points[0];
        if (_here.DistanceTo(origin.Position) > origin.Radius) return Failed(run, "nav.originFar");
        if (_probe > 0) return Probe(run);
        // The sensitivity is a guess until it is measured, and a guess that is too small turns too little to be
        // measured on the way: the first stretch of the line is flown in a curve. It is measured here, on the
        // spot, once: a turn that never takes effect must not loop here.
        if (!_probed && _calibration.Estimate.Learned is null && _yaw is { } yaw)
        {
            _probed = true;
            (_probe, _probeYaw) = (1, yaw);
            _game.CloudDelay?.Turn(run.NowMs, ProbePixels / _calibration.PixelsPerDegree);
            run.Send(new(InputKind.Turn, Value: ProbePixels));
            _script.Wait(320);
            run.Status("farmShiny.turnProbe");
            return FarmStep.Running;
        }
        // The line opens on the first party slot.
        _departure = true;
        ResetPoint(now);
        _script.Add(Slot(0), 150);
        StartMount(run, now, Next.Line);
        return FarmStep.Running;
    }

    /// <summary>A turn away and back. Each half is one measurement; two that agree are a saved calibration.</summary>
    private FarmStep Probe(RunContext run)
    {
        if (_script.Tick(run.NowMs, run)) return FarmStep.Running;
        if (_yaw is { } yaw)
        {
            _calibration.Observe(_probe == 1 ? ProbePixels : -ProbePixels, Geometry.Turn(_probeYaw, yaw));
            if (_probe == 1)
            {
                (_probe, _probeYaw) = (2, yaw);
                _game.CloudDelay?.Turn(run.NowMs, -ProbePixels / _calibration.PixelsPerDegree);
                run.Send(new(InputKind.Turn, Value: -ProbePixels));
                _script.Wait(320);
                return FarmStep.Running;
            }
            if (Math.Abs(_calibration.PixelsPerDegree - _loggedPpd) >= 0.5)
                run.Log.Add("farmShiny.yawCalibrated", (_loggedPpd = _calibration.PixelsPerDegree).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
        }
        _probe = 0;
        return FarmStep.Running;
    }

    private FarmStep Travel(RunContext run, long now)
    {
        if (!_located) return Lost(run, now);
        _lostStreak = 0;
        _lostTickAt = now;
        if (_script.Tick(now, run)) return FarmStep.Running;
        if (!_landed && !_airborne)
        {
            StartMount(run, now, Next.Line);
            return FarmStep.Running;
        }
        var point = _route.Points[_index];
        if (_airborne && !_flying && ++_notFlyingStreak >= 4)
        {
            run.Log.Add("farmShiny.mountLost");
            return Failed(run, "nav.flightLost");
        }
        else if (_flying) _notFlyingStreak = 0;
        bool combat = _index > SkipStations && _route.CombatStop(point);
        var target = point.Position;
        // Lead steering, but confirm arrival on the measured position.
        double distance = _steerHere.DistanceTo(target);

        double arrival = point.Radius;
        bool transit = !combat && _index + 1 < _route.Points.Length;
        bool combatStop = combat && _airborne;
        bool reached = _here.DistanceTo(target) <= arrival;
        if (combatStop && _flying && !_departure &&
            ApproachStop(run, target, arrival, reached) is { } stopping) return stopping;
        if (AdjustHeight(run, reached) is { } adjusting) return adjusting;
        if (reached)
        {
            if (!combat)
            {
                if (transit) run.Status("farmShiny.pass");
                return Advance(run, now);
            }
            StartLand(run, now);
            return FarmStep.Running;
        }
        double timeout = FarmPath.EffectiveTimeout(_settings.WaypointTimeoutS, Math.Max(_pointStartDistance, distance));
        if (now - _pointStartedAt > timeout * 1000)
        {
            if (combat) SpotsSkipped++;
            run.Log.Add("farmShiny.pointTimeout", $"{distance:F0}");
            run.Status("farmShiny.pointTimeout");
            return Advance(run, now, false);
        }

        double dt = Math.Max(0.02, (now - _lastTickAt) / 1000.0);
        _lastTickAt = now;
        bool holdingForward = true;
        double yawError = 0;
        double? fused = FarmPath.FuseYaw(_yaw, _trusted, _previous, _here, _keys.Forward, _airborne, _appliedDx,
            _glitchStreak, out bool glitch);
        _glitchStreak = glitch ? _glitchStreak + 1 : 0;
        if (fused is { } trusted) _trusted = trusted;
        _previous = _here;
        // Pixels per degree are not assumed. Turns of one direction are summed until they pause, then
        // compared with the rotation the compass shows for them, once the camera has had time to follow.
        bool pending = _game.CloudDelay?.Pending(run.Live.PageMs) == true;
        if (_turnDx != 0 && !pending && now - _turnLastAt >= 200)
        {
            if (!glitch && _yaw is { } turned && now - _turnLastAt <= 600 &&
                _calibration.Observe(_turnDx, Geometry.Turn(_turnFrom, turned)) &&
                Math.Abs(_calibration.PixelsPerDegree - _loggedPpd) >= 0.5)
                run.Log.Add("farmShiny.yawCalibrated", (_loggedPpd = _calibration.PixelsPerDegree).ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            _turnDx = 0;
        }
        _appliedDx = 0;
        if (fused is { } smooth)
        {
            var command = _airborne
                ? _steering.Fly(_steerHere, target, smooth, glitch ? null : _yaw, now, _calibration.PixelsPerDegree, pending)
                : _steering.Compute(_steerHere, target, _smoother.Update(smooth), dt, _calibration.PixelsPerDegree);
            yawError = command.YawErrorDeg;
            if (!pending && command.MouseDx != 0)
            {
                _appliedDx = Math.Clamp(command.MouseDx, -420, 420);
                _game.CloudDelay?.Turn(run.NowMs, glitch ? 0 : _appliedDx / _calibration.PixelsPerDegree);
                run.Send(new(InputKind.Turn, Value: _appliedDx));
                if (glitch || _yaw is null || (_turnDx != 0 && Math.Sign(_turnDx) != Math.Sign(_appliedDx)))
                    _turnDx = 0;
                else
                {
                    if (_turnDx == 0) _turnFrom = _yaw.Value;
                    _turnDx += _appliedDx;
                    _turnLastAt = now;
                }
            }
            holdingForward = command.Forward;
        }
        _keys.Move(run, holdingForward, !_airborne && !_landed && _settings.AlwaysSprint);

        // Far from the flight target the party slot alternates to trigger the mount radar.
        if (_airborne && !BlocksParty(_lastFixAt) && now - _scanSwitchAt >= (long)(_settings.FlightScanSwitchIntervalS * 1000))
        {
            double toTarget = Math.Max(distance, _steerHere.DistanceTo(_route.Points[FarmPath.ChainEnd(_route, _index)].Position));
            switch (FarmPath.FlightScanSlot(_slotTwo, toTarget, _settings.FlightScanStopDistanceM))
            {
                case 1:
                    run.Send(Slot(0));
                    run.MarkPulse();
                    _slotTwo = false;
                    _scanSwitchAt = now;
                    break;
                case 2:
                    run.Send(Slot(1));
                    run.MarkPulse();
                    _slotTwo = true;
                    _scanSwitchAt = now;
                    break;
            }
        }
        // A dash is spent once the turn is settled and the flight has lasted over a second.
        if (_airborne && holdingForward && Math.Abs(yawError) <= 18 && distance > arrival + 28 &&
            _stuck.ConsecutiveRecoveries == 0 && _keys.ForwardHeldMs(run) >= 1200 &&
            now - _flightDashAt >= (long)(_settings.FlightDashCooldownS * 1000))
        {
            run.Send(Tap("sprint", 65));
            _game.Hud.BlockSprintSamples(now);
            _flightDashAt = now;
        }
        var severity = _stuck.Update(_here, holdingForward, now / 1000.0, distance);
        if (severity != StuckSeverity.None)
        {
            // A completed escape is not evidence of failure. Give even the last side
            // a full measured progress window before abandoning the waypoint.
            if (_lastEscape && _stuck.ConsecutiveRecoveries > 1)
            {
                _keys.Stop(run);
                SpotsSkipped++;
                run.Log.Add("farmShiny.stuckSkip", (_index + 1).ToString());
                return Advance(run, now, false);
            }
            StartRecovery(run, now, severity, holdingForward);
            return FarmStep.Running;
        }
        run.Status(_airborne ? "farmShiny.fly" : "farmShiny.run");
        return FarmStep.Running;
    }

    private FarmStep Lost(RunContext run, long now)
    {
        _lostStreak++;
        if (_lostStreak == 1)
        {
            InterruptHeight(now, run);
            _advancingBeforeLoss = _keys.Forward && _airborne == _flying;
            _lostSince = now;
            _stuck.RecoveryCompleted(); // re-anchor on the next measurement; preserve escalation
        }
        if (_lostStreak == 12)
            run.Log.Add("farmShiny.locationLost", _lostStreak.ToString());
        _keys.Stop(run);
        // Eight frames may clear by themselves; after that a short step forward brings the minimap back.
        if (FarmGuard.Nudge(_lostStreak, now - _lostSince, _position.InMap, now < _unsafeUntil,
            _advancingBeforeLoss && _airborne == _flying && _lastFixAt != 0, now - _lastFixAt))
        {
            run.Status("farmShiny.locationNudge");
            run.Send(Hold("forward", 340));
            _script.Wait(340);
        }
        // The first twelve seconds of a loss do not count against the point's time limit.
        if (_lostGraceMs < 12000)
        {
            long credit = Math.Min(Math.Max(0, now - _lostTickAt), 12000 - _lostGraceMs);
            _pointStartedAt += credit;
            _lostGraceMs += credit;
        }
        _lostTickAt = now;
        return FarmStep.Running;
    }

    private FarmStep Advance(RunContext run, long now, bool passed = true)
    {
        if (!passed && _verticalAt != 0) return Failed(run, "nav.heightUnavailable");
        _launchClearance = null;
        _index++;
        if (_index >= _route.Points.Length)
        {
            run.Release();
            _keys.Forget();
            run.Update(run.Live with { GoalIndex = GoalOffset + Count, Target = null });
            run.Status("farmShiny.lineDone");
            return FarmStep.Done;
        }
        ResetPoint(now);
        return FarmStep.Running;
    }

    private void ResetPoint(long now)
    {
        _approach = null;
        _brakedShort = false;
        _adjustments = 0;
        _pointStartedAt = now;
        _pointStartDistance = _lastHere is { } here ? here.DistanceTo(_route.Points[_index].Position) : 0;
        _stuck.Reset();
        _landed = false;
        ResetSteering();
        _lostGraceMs = 0;
        _lostStreak = 0;
        _lostTickAt = now;
    }

    private void ResetSteering()
    {
        _steering.Reset();
        _turnDx = 0;
        _smoother.Reset();
        _glitchStreak = 0;
        _appliedDx = 0;
        _previous = null;
        _trusted = null;
    }

    // ---- Shared ----

    /// <summary>The nameplates of the current frame, the one nearest to the screen centre first.</summary>
    private Target[] Plates()
    {
        if (!_plateSeen)
        {
            _plateSeen = true;
            var picture = _vision.Frame1080;
            _plates = picture is null || !_vision.NameplatesAvailable ? [] : Nameplates.Detect(picture, _vision.Templates);
        }
        return _plates;
    }

    private FarmStep Found(RunContext run, SpecialHit hit, WorldPoint? at)
    {
        run.Release();
        _script.Clear();
        _keys.Forget();
        // A return teleport can still see the same icon before the map opens.
        if (Mixed) _game.FarmScan = null;
        Shiny = hit;
        ShinyAt = at;
        var source = hit.Bounds1080 is { } box
            ? $"template={box.X},{box.Y},{box.Width}x{box.Height}"
            : $"profile dx={hit.OffsetX:F1} dy={hit.OffsetY:F1}";
        run.Log.Add(hit.Channel, FormattableString.Invariant($"{hit.Confidence:F4} {source} proof={hit.Evidence} frame={_picture?.Sequence}"));
        run.Status(hit.Channel);
        if (_picture is { } picture) SpecialFound?.Invoke(picture, hit, at);
        return FarmStep.Shiny;
    }

    private FarmStep Failed(RunContext run, string key, string detail = "")
    {
        run.Release();
        _script.Clear();
        _keys.Forget();
        run.Fail(key, detail);
        return key is "farmShiny.dismountFailed" or "farmShiny.landingTimeout" or "farmShiny.mountFailed"
            or "farmShiny.stopFailed" or "nav.stillMounted" or "nav.flightLost" ? FarmStep.FlightFailed : FarmStep.Failed;
    }

    /// <summary>A tap on a party slot. Its keys are key names of their own, not entries of the binding table.</summary>
    private InputAction Slot(int index) => new(InputKind.Tap, _party[Math.Min(index, _party.Length - 1)], 45);
    private InputAction Tap(string key, int holdMs) => new(InputKind.Tap, _bindings.Bindings[key], holdMs);
    private InputAction Hold(string key, int holdMs) => new(InputKind.Hold, _bindings.Bindings[key], holdMs);
    private InputAction Drop(string key) => new(InputKind.Release, _bindings.Bindings[key]);

    public void Dispose()
    {
        if (Mixed) _game.FarmScan = null;
        _vision.ResetConfirm();
    }
}
