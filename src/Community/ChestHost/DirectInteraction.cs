using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    private int _corrections, _presses, _scrolls, _blindAttempts, _fallbacks, _landMoves, _combatDrops, _landingMs;
    private long _pressedAt, _lastBlind, _firstPress, _menuUntil, _combatLanding, _attackLog, _skillAt, _lastTarget, _fightAt;
    private long _beforeReward, _turnAt, _rewardAt, _quietAt;
    private long _ultimateAt;
    private readonly BattleSequence _output = new();
    private int _scan, _blindAtLanding, _movesBeforeFight;
    private RewardEvidence? _earned, _reported;
    private bool _combatFix;
    private WorldPoint? _landingTarget, _missingAt;
    private (WorldPoint From, double Camera)? _landingPulse;
    private ChestRequest.LandingDrift _drift;
    private WorldPoint? _blindFrom;
    private bool _shiftProbed;
    private double _landingGap;
    private bool _probe, _pendingBoxProbe, _probing, _otherRows, _fighting;
    private ChestDetectionBox[] _baseline = [];

    private void ResetInteraction()
    {
        _corrections = _presses = _scrolls = _blindAttempts = _fallbacks = _landMoves = _combatDrops = 0;
        _pressedAt = _lastBlind = _firstPress = _menuUntil = _combatLanding = _attackLog = _skillAt = _lastTarget = _fightAt = 0;
        _beforeReward = _turnAt = _rewardAt = _quietAt = 0;
        _scan = _blindAtLanding = 0;
        _earned = _reported = null;
        _loot = new();
        _combatFix = false;
        _blindFrom = null;
        _shiftProbed = false;
        _probe = _pendingBoxProbe = _probing = _otherRows = _fighting = false;
        _baseline = [];
    }

    private HandoffStepResult? TryMenu(Frame frame, Scene scene, ChestPerceptionSnapshot snap,
        RunContext run, CancellationToken cancel)
    {
        var (row, other) = _signals.Menu(frame, snap.InteractPromptVisible, .78);
        bool pickup = row.Selected || row.Rows == 1 && row.TryPickup(_fallbacks, _scrolls);
        bool general = scene.Hits.ContainsKey("interact");
        bool occupied = other || general || row.Rows > 0;
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return Pending;
        if (VerifyFacing && occupied != _otherRows)
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} other={occupied} icons={other} interact={general} rows={row.Rows} selected={row.Selected} prompt={snap.InteractPromptVisible}");
        _otherRows = occupied;
        if (!row.Selected && row.Wheel != 0 && _scrolls < 5 && !pickup)
        {
            _probe = false;
            game.Act(run, scene, new(InputKind.Scroll, From: frame.Content.Center, Value: row.Wheel), 350);
            _ready = run.NowMs + 350;
            _menuUntil = _ready + 900;
            _scrolls++;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} wheel={row.Wheel} rows={row.Rows} offset={row.Offset}");
            return Pending;
        }
        if (!pickup && !snap.InteractPromptVisible && frame.CapturedMs < _menuUntil) return Pending;
        bool prompt = pickup || snap.InteractPromptVisible && !other && row.Rows == 0;
        bool blind = _probe && !prompt && !_otherRows && _distance <= 2.65;
        if (blind && tour.Routine?.DirectDescent == true && scene.Flying &&
            !ChestRequest.ClearOfLid(_distance, false)) blind = false;
        if (blind && VerifyFacing && !_ground && (UseAxes || _fan != 3) && !FacingConfirmed) blind = false;
        _probe = false;
        if (!prompt && !blind) return null;
        if (_presses >= tour.Limit("maxPress", 5)) return Review(run, "direct_f_limit");
        if (_pressedAt != 0 && run.NowMs - _pressedAt < 900) return Pending;
        if (prompt && _interacting && !_fighting && scene.Flying && _presses >= 2 && _dismount == 0)
        {
            var choices = tour.Routine?.Choices("hover", "persistent", other ? "other" : "",
                _spec.AllowWalkDismount == false ? "mountedOnly" : "") ?? ["land"];
            foreach (string action in choices)
            {
                if (action == "descend" && !other && DescendMounted(scene, run, persistent: true) is { } lower)
                    return lower;
                if (action != "land") continue;
                var support = tour.DropSupport(stops[_index], _position);
                if (!SafeDrop(support)) continue;
                _interacting = false;
                return Dismount(run, support);
            }
        }
        if (!blind && !row.Selected && row.Rows > 0) _fallbacks++;
        var bars = ReadBars(frame, snap, out string source);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return Pending;
        if (_firstPress == 0)
        {
            _baseline = bars;
            _beforeReward = snap.Reward.ConfirmedAtMs ?? 0;
            _firstPress = frame.CapturedMs;
            if (_useLoot) _loot.Baseline(frame);
        }
        _probing = blind;
        if (blind && VerifyFacing && !_ground && !FacingConfirmed) _unverifiedPress = true;
        _interacting = true;
        if (blind)
        {
            _boxProbe |= _pendingBoxProbe;
            _blindAttempts++;
            _lastBlind = run.NowMs;
            _blindFrom = _position;
        }
        _retryProbe = _pendingBoxProbe = false;
        _pressedAt = run.NowMs;
        _presses++;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} press=F fly={scene.Flying} dist={_distance:F2} rows={row.Rows} selected={row.Selected} probe={blind} beforeBars={bars.Length} barSource={source} error={ArrowError:F1} seenBox={_sawChest}");
        return Key(run, "interact", scene.Flying ? options.TapMs : options.WalkInteractTapMs, 45);
    }

    private ChestDetectionBox[] ReadBars(Frame frame, ChestPerceptionSnapshot snap, out string source)
    {
        var farm = _signals.Bars(frame);
        source = farm.Length > 0 ? "EnemyBars" : snap.EnemyHpBars.Length > 0 ? "ChestHealthBars" : "none";
        if (farm.Length == 0) return snap.EnemyHpBars;
        return farm.Select(b => new ChestDetectionBox(b.X, b.Y, b.Width, b.Height, 1)).ToArray();
    }

    private void ReadReward(RewardEvidence reward, RunContext run)
    {
        if (reward.ConfirmedAtMs is not { } at || at <= Math.Max(_firstPress, _beforeReward) ||
            !WantsAmount(at)) return;
        if (_reported != reward)
        {
            _reported = reward;
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} evidence={reward.Kind} yuni={reward.YuniAmount} essence={reward.EssenceCount} source={reward.EvidenceSource}");
        }
        var merged = ChestRewardTracker.Merge(_earned, reward, options.RewardMinYuni);
        if (merged == null) return;
        if (_earned == null)
        {
            _rewardAt = run.NowMs;
            run.Release();
            _turnSign = null;
        }
        _earned = merged;
    }

    private ChestOutcome ConfirmedReward(long now, RewardEvidence reward) =>
        new(_fighting ? ChestOutcomeStatus.CollectedMimic : ChestOutcomeStatus.CollectedNormal,
            _ground ? RecoveryHint.OffMountDrifted : RecoveryHint.InPlaceMounted,
            "reward_confirmed", reward, (now - _start) / 1000.0, _fighting, options.RewardMinYuni) { Detected = true };

    private bool CombatSettled(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        _combatFix = false;
        if (scene.InCombat || scene.Flying) { _quietAt = 0; return false; }
        if (_quietAt == 0) _quietAt = run.NowMs;
        if (run.NowMs - _quietAt < 450 || !Locate(frame, scene, run, cancel)) return false;
        _combatFix = tour.Ground(stops[_index], _position).HasValue;
        return _combatFix;
    }

    private HandoffStepResult? ObserveInteraction(Frame frame, Scene scene, ChestPerceptionSnapshot snap,
        RunContext run, CancellationToken cancel)
    {
        long now = run.NowMs;
        var reward = snap.Reward;
        if (_earned != null) return FinishReward(frame, scene, run, cancel, _earned);
        long elapsed = now - _pressedAt;
        if (!_interacting && elapsed > 2400) return null;
        var bars = ReadBars(frame, snap, out string source);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return Pending;
        var bar = bars.Where(b => b.IsValid && !_baseline.Any(prior =>
            Math.Abs(prior.CenterX - b.CenterX) < .065 && Math.Abs(prior.CenterY - b.CenterY) < .09))
            .OrderBy(b => Math.Abs(b.CenterX - .5)).FirstOrDefault();
        var mimic = snap.BestMimic ?? (snap.CombatMimic is { Confidence: >= .5 } m ? m : null);
        string? decision = !_fighting && (mimic != null || bar != null && elapsed <= 2400)
            ? tour.Routine?.Decide("enemy", mimic != null ? "mimic" : "", bar != null ? "newBar" : "",
                _probing ? "blind" : "") ?? "fight" : null;
        if (decision == "review") return Review(run, "direct_combat_lost");
        if (decision == "fight")
        {
            _fighting = _interacting = true;
            _movesBeforeFight = _landMoves;
            _landingTarget = _missingAt = null;
            _landingPulse = null;
            _drift = default;
            _dismount = 0;
            _fightAt = _lastTarget = now;
            _turns = 0;
            run.Stage("dailyChests.combat", $"direct id={_spec.ChestId} newBar={bar != null} mimic={mimic != null} fly={scene.Flying} barSource={source}");
        }
        if (_fighting) return Fight(frame, scene, snap, mimic ?? bar, run, cancel);
        if (!_interacting) return null;
        if (_probing && elapsed >= tour.Limit("probeMs", 1050) && !snap.InteractPromptVisible && !reward.HasEvidence())
        {
            _interacting = false;
            return null;
        }
        if (snap.InteractPromptVisible && elapsed > 900 && !reward.HasEvidence())
        {
            bool located = Locate(frame, scene, run, cancel);
            if (_presses < tour.Limit("maxPress", 5) && located && _distance <= 3.2 &&
                TryMenu(frame, scene, snap, run, cancel) is { } retry) return retry;
        }
        return elapsed >= tour.Limit("rewardMs", 8000) ? Review(run, "await_reward_timeout") : Pending;
    }

    private HandoffStepResult Fight(Frame frame, Scene scene, ChestPerceptionSnapshot snap, ChestDetectionBox? target,
        RunContext run, CancellationToken cancel)
    {
        long now = run.NowMs;
        if (now - _fightAt > tour.Limit("battleMs", 35000)) return Review(run, "direct_combat_timeout");
        if (target != null)
        {
            _lastTarget = now;
            _scan = 0;
            _quietAt = 0;
            _combatFix = false;
        }
        if (scene.Flying || snap.MountHudVisible != false)
        {
            if (_ground && !scene.Flying && snap.MountHudVisible == null) return Pending;
            if (now - _fightAt > 8500) return Review(run, "direct_combat_no_landing");
            if (_combatLanding != 0 && now - _combatLanding < 1800) return Pending;
            if (snap.MountHudVisible != true && !scene.Flying) return Pending;
            return LandForCombat(frame, scene, run, cancel);
        }
        _ground = true;
        _combatLanding = 0;
        // Keep the reward window open after the bar vanishes. Never reinterpret
        // a disappearance as a kill or continue attacking empty space.
        if (target == null && (now - _lastTarget <= 550 || _output.Recovering(now))) return Pending;
        if (target == null)
        {
            long lost = now - _lastTarget;
            bool settled = CombatSettled(frame, scene, run, cancel);
            bool expired = lost >= tour.Limit("lostMs", 6500);
            var actions = tour.Routine?.Choices("lost", settled ? "quiet" : "",
                snap.InteractPromptVisible ? "prompt" : "", scene.InCombat ? "combat" : "",
                _attackLog > 0 ? "attacked" : "", expired ? "expired" : "")
                ?? ["pickup", "review", "search", "wait"];
            foreach (var action in actions)
            {
                if (action == "pickup" && settled && snap.InteractPromptVisible && _distance <= 3.2 &&
                    _presses < tour.Limit("maxPress", 5) && TryMenu(frame, scene, snap, run, cancel) is { } pickup)
                    return pickup;
                if (action == "review" && expired && !scene.InCombat) return Review(run, "direct_combat_lost");
                if (action == "wait") return Pending;
                if (action != "search" || _scan >= 3 || now - _turnAt < 750 ||
                    tour.Routine == null && !scene.InCombat && _attackLog != 0) continue;
                _turnAt = now;
                double yaw = _scan++ switch { 0 => 40, 1 => -80, _ => 40 };
                game.TurnToward(run, scene, yaw, options.CombatTurnSettleMs);
                _ready = run.NowMs + options.CombatTurnSettleMs;
                return Pending;
            }
            return Pending;
        }
        bool free = !_output.Recovering(now);
        bool turn = free && Math.Abs(target.CenterX - .5) > .16 && now - _turnAt > 850;
        bool skill = free && (_skillAt == 0 || now - _skillAt >= tour.Limit("skillMs", 8000));
        bool ultimate = free && (_ultimateAt == 0 || now - _ultimateAt >= tour.Limit("ultimateMs", 15000));
        var commands = tour.Routine?.Choices("attack", turn ? "offCenter" : "", skill ? "skillReady" : "",
            ultimate ? "ultimateReady" : "")
            ?? ["turn", "skill", "attack"];
        var command = commands.FirstOrDefault(x => x == "attack" || x == "turn" && turn ||
            x == "skill" && skill || x == "ultimate" && ultimate);
        if (command == null) return Pending;
        if (command == "turn")
        {
            _turnAt = now;
            game.TurnToward(run, scene, Math.Clamp((target.CenterX - .5) * 75, -35, 35), options.CombatTurnSettleMs);
            _ready = run.NowMs + options.CombatTurnSettleMs;
            return Pending;
        }
        string key = command switch { "ultimate" => "R", "skill" => "E", _ => "attack" };
        if (key == "R") _ultimateAt = now;
        if (key == "E") _skillAt = now;
        if (key != "attack" || _attackLog == 0 || now - _attackLog >= 1500)
        {
            _attackLog = now;
            run.Log.Add("dailyChests.combat", $"direct id={_spec.ChestId} ground_attack target={target.CenterX:F2} key={key}");
        }
        return Send(run, game.BasicCombatAction(_output, key, now),
            key == "attack" ? options.ClickHoverMs + options.AttackCooldownMs : options.SkillESettleMs);
    }

    private HandoffStepResult LandForCombat(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        // Re-acquire instead of leaving on the first missing fix. Combat may
        // interrupt flight or push the character past the normal stop distance.
        if (!Locate(frame, scene, run, cancel)) return Pending;
        if (_distance > 6 || _combatDrops >= 2 || _spec.AllowWalkDismount == false) return Pending;
        if (scene.Flying && Math.Abs(_z - _spec.ChestPosition.Z) > 2 && _distance <= 3.6 &&
            Adjust(run, _spec.ChestPosition.Z + 1)) return Pending;
        var support = tour.DropSupport(stops[_index], _position);
        if (SafeDrop(support, combat: true))
        {
            _combatDrops++;
            _combatLanding = run.NowMs;
            run.Log.Add("dailyChests.combat", $"direct id={_spec.ChestId} drop={_combatDrops} dist={_distance:F2}");
            return Send(run, new(InputKind.Tap, options.DismountKey, options.TapMs), options.DismountSettleMs);
        }
        if (_landMoves - _movesBeforeFight >= 5 || _missingAt is { } last && atlas.DistanceMeters(last, _position) < .5) return Pending;
        var cone = game.Locator?.ReadCamera(frame, scene, _position, run.Live.Confidence);
        if (!game.IsCurrent(frame)) return Pending;
        var facing = _course.Observe(cone, null, scene.HeadingDeg, frame.CapturedMs, scene.Flying) ?? scene.CameraDeg;
        if (facing is not { } camera) return Pending;
        return MoveToLanding(scene, run, camera, support) ?? Pending;
    }

    private HandoffStepResult? ProbeAfterMove(Scene scene, RunContext run, LandingSupport support)
    {
        if (_shiftProbed || _landMoves == 0 || _blindFrom is not { } from || !scene.Flying ||
            _otherRows || scene.InCombat || _distance is < .95 or > 2.4 || _spec.AllowWalkDismount == false ||
            _presses >= tour.Limit("maxPress", 5) || atlas.DistanceMeters(from, _position) < .35 ||
            tour.Routine?.Decide("hover", "shifted", "probed") != "probe") return null;
        if (!Supported(support) && !tour.HoverSurface(stops[_index], _position)) return null;
        if (LowerToBox(run)) return Pending;
        if (scene.CameraDeg is double camera)
        {
            double turn = Geometry.Turn(camera, Geometry.Bearing(_position, Target));
            if (Math.Abs(turn) > 12 && _turns < 5) return Aim(run, scene, turn);
        }
        _pendingBoxProbe = false;
        _shiftProbed = _probe = true;
        _turns = 0;
        run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} shiftedProbe dist={_distance:F2} support={support}");
        return Pending;
    }

    private HandoffStepResult? MoveToLanding(Scene scene, RunContext run, double camera, LandingSupport support)
    {
        // Lock one measured destination throughout a correction, including turns and height changes.
        _landingTarget ??= request.NearbyLanding(Target, _position, atlas.UnitsPerMeter, SafeSurface);
        if (_landingTarget is not { } destination)
        {
            _missingAt = _position;
            run.Log.Add(_fighting ? "dailyChests.combat" : "dailyChests.interact", $"direct id={_spec.ChestId} landing=none support={support}");
            return null;
        }
        double gap = atlas.DistanceMeters(_position, destination);
        int budget = tour.Limit("landingMoves", 4);
        int extra = tour.Limit("landingExtraMoves", tour.Routine == null ? 3 : 0);
        if (!_fighting && !ChestRequest.CanReposition(_landMoves, budget, extra, _landingGap, gap))
        {
            run.Log.Add("dailyChests.interact", $"direct id={_spec.ChestId} landing=limit support={support} gap={gap:F2} prior={_landingGap:F2}");
            return null;
        }
        var next = ChestRequest.LandingHop(Target, _position, destination, atlas.UnitsPerMeter);
        // A local mounted correction must not undo the descent just completed.
        bool local = !_fighting && tour.Routine?.DirectDescent == true && _distance <= 2.4;
        if (!local && !_evading && scene.Flying && _z < _spec.ChestPosition.Z + 1.4 &&
            Adjust(run, _spec.ChestPosition.Z + 1.9)) return Pending;
        double desired = Geometry.Bearing(_position, next);
        double yaw = Geometry.Turn(camera, desired + _drift.Trim);
        if (Math.Abs(yaw) > 15) return Aim(run, scene, yaw);
        _landMoves++;
        _turns = 0;
        double gained = _landingGap - gap;
        _landingGap = gap;
        _landingPulse = (_position, camera);
        int pulse = _landingMs = ChestRequest.LandingPulse(atlas.DistanceMeters(_position, next),
            game.ForwardFlightRate(run.NowMs), gained, _evading && !_fighting && next == destination ? _landingMs : 0);
        run.Log.Add(_fighting ? "dailyChests.combat" : "dailyChests.interact", $"direct id={_spec.ChestId} reposition={_landMoves} dist={_distance:F2} support={support} gap={gap:F2} ms={pulse} camera={camera:F1} bearing={desired:F1} trim={_drift.Trim:F1} to={destination}");
        return Key(run, "forward", pulse, 220);
    }
}
