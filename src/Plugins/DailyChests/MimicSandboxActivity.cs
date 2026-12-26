using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.DailyChests;

/// <summary>
/// Zero-waste local Mimic combat sandbox (enabled strictly by APAP_MIMIC_SANDBOX=1):
/// skips all navigation, teleporting, and ledger writes and drives the exact production
/// ChestPerceptionEngine + ChestCheckpointPolicy combat loop in place until F10 stop.
/// </summary>
internal sealed class MimicSandboxActivity : IActivity
{
    private static readonly ChestCheckpointSpec SandboxSpec = new(
        WaypointIndex: 0,
        WaypointId: "mimic-sandbox-wp",
        ChestId: "mimic-sandbox",
        SourceId: 0,
        MapId: "sprout-valley",
        ChestPosition: new(0, 0, 0),
        ViewpointPosition: new(0, 0),
        MaxStaySeconds: 180.0);

    private readonly GameSession _game;
    private readonly AtlasInfo _atlas;
    private readonly ChestPerceptionEngine _vision;
    private readonly ChestCheckpointPolicy _policy;
    private readonly ChestHandoffOptions _options;
    private readonly TurnCalibration _turn;
    private readonly DailyChestsCombatBridge? _combatBridge;

    private bool _combatPrimed;
    private long _startMs;
    private long _readyMs;
    private long _lastSeq = -1;
    private long _lastLogMs;

    public string Label => "dailyChests.sandbox";
    public string MapId => _atlas.Id;
    public int RetryLimit => 0;
    public int Count => 1;

    public MimicSandboxActivity(
        GameSession game,
        AtlasInfo atlas,
        ChestPerceptionEngine vision,
        ChestHandoffOptions options,
        TurnCalibration? turn = null,
        DailyChestsCombatBridge? combatBridge = null)
    {
        _game = game;
        _atlas = atlas;
        _vision = vision;
        _options = options;
        _turn = turn ?? new(game.Settings.TurnProfile());
        _combatBridge = combatBridge;
        _policy = new ChestCheckpointPolicy(new ChestCheckpointPolicyConfig(CombatTimeoutSeconds: 120.0));
    }

    public void Reset(long releasedAt)
    {
        _game.Reset();
        _policy.Reset();
        _vision.ResetForNewRun();
        _combatBridge?.SetHandoffActive(false);
        _combatPrimed = false;
        _startMs = _readyMs = _lastLogMs = 0;
        _lastSeq = -1;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (frame is null || !_game.IsCurrent(frame)) return StepResult.Continue;
        _combatBridge?.SetHandoffActive(true);
        _combatBridge?.Clear();
        var scene = await _game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
        if (_game.BlockedReason is { } blocked)
        {
            run.Fail(blocked);
            return StepResult.Unavailable;
        }
        if (scene == null && (_combatBridge == null || !_combatBridge.TryConsume(frame, out scene)))
            return StepResult.Continue;
        if (scene == null || scene.Page != "ap.world" || scene.Overlay != null) return StepResult.Continue;

        long now = run.NowMs;
        if (now < _readyMs || frame.CapturedMs < _readyMs || frame.Sequence <= _lastSeq)
            return StepResult.Continue;
        _lastSeq = frame.Sequence;

        var snap = await _vision.InspectAsync(frame, scene, now, detectObjects: true, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        run.Status("dailyChests.sandbox");

        if (!_combatPrimed)
        {
            if (snap.BestMimic is not { } mimic)
            {
                if (now - _lastLogMs >= 2000)
                {
                    _lastLogMs = now;
                    run.Log.Add("dailyChests.combat", "sandbox waiting_for_mimic");
                }
                return StepResult.Continue;
            }
            _startMs = now;
            _policy.Begin(SandboxSpec, now);
            var ctxPrime = MakeContext(scene, 0.1);
            var fakeAtF = snap with { FrameSequence = Math.Max(1, frame.Sequence - 3), CapturedMs = Math.Max(1, snap.CapturedMs - 500), InteractPromptVisible = true, BestMimic = null, EnemyHpBars = [] };
            _ = _policy.Step(ctxPrime, fakeAtF);
            var fakeHp = new ChestDetectionBox(mimic.CenterX, Math.Max(0.05, mimic.CenterY - 0.12), 0.08, 0.02, 0.95);
            // Pass BestMimic=null on the synthetic trigger frame so opening face-W and skill-E fire on real frames.
            var fakeTrigger = snap with { FrameSequence = Math.Max(2, frame.Sequence - 2), CapturedMs = Math.Max(2, snap.CapturedMs - 200), InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [fakeHp], MountHudVisible = true };
            _ = _policy.Step(MakeContext(scene, 0.2), fakeTrigger);
            _combatPrimed = true;
            run.Stage("dailyChests.combat", $"sandbox locked_mimic conf={mimic.Confidence:F2}@({mimic.CenterX:F2},{mimic.CenterY:F2})");
        }

        double elapsed = Math.Max(0.3, (now - _startMs) / 1000.0);
        var decision = _policy.Step(MakeContext(scene, elapsed), snap);
        switch (decision.Intent)
        {
            case ChestIntent.DismountT when snap.MountHudVisible == true || scene.Flying:
                run.Send(new(InputKind.Tap, _options.DismountKey, _options.TapMs));
                _readyMs = now + _options.DismountSettleMs;
                run.Log.Add("dailyChests.combat", $"sandbox action=dismount_T note={decision.Note}");
                break;
            case ChestIntent.TurnYaw:
                run.Send(new(InputKind.Turn, Value: Geometry.TurnPixels(decision.YawDeltaDeg, _turn.PixelsPerDegree)));
                _readyMs = now + _options.CombatTurnSettleMs;
                if (now - _lastLogMs >= 800)
                {
                    _lastLogMs = now;
                    run.Log.Add("dailyChests.combat", $"sandbox action=turn yaw={decision.YawDeltaDeg:F1} note={decision.Note}");
                }
                break;
            case ChestIntent.NudgeWasd when ChestFlightMath.CanRunGroundCombatAction(snap.MountHudVisible, scene.Flying, isCombatPhase: true):
                int faceMs = Math.Clamp((int)Math.Round(1000 * decision.HoldSeconds), 40, 150);
                string binding = decision.NudgeKey switch { "A" => "left", "S" => "backward", "D" => "right", _ => "forward" };
                run.Send(new(InputKind.Hold, _game.Settings.Bindings[binding], faceMs));
                _readyMs = now + faceMs + 70;
                run.Log.Add("dailyChests.combat", $"sandbox action=face_{decision.NudgeKey} ms={faceMs} note={decision.Note}");
                break;
            case ChestIntent.CastSkillE when ChestFlightMath.CanRunGroundCombatAction(snap.MountHudVisible, scene.Flying, isCombatPhase: true):
                run.Send(new(InputKind.Tap, _options.SkillEKey, _options.TapMs));
                _readyMs = now + _options.TapMs + _options.SkillESettleMs;
                run.Log.Add("dailyChests.combat", $"sandbox action=cast_E note={decision.Note}");
                break;
            case ChestIntent.AttackLmb when ChestFlightMath.CanRunGroundCombatAction(snap.MountHudVisible, scene.Flying, isCombatPhase: true):
                int burst = (int)Math.Round(1000 * decision.AttackBurstSeconds);
                run.Send(new(InputKind.Click, DurationMs: burst, From: frame.Content.Center));
                _readyMs = now + burst + _options.ClickHoverMs + _options.AttackCooldownMs;
                if (now - _lastLogMs >= 1000)
                {
                    _lastLogMs = now;
                    run.Log.Add("dailyChests.combat", $"sandbox action=attack_LMB ms={burst} note={decision.Note}");
                }
                break;
            case ChestIntent.Finish:
                run.Stage("dailyChests.combat", $"sandbox finish reason={decision.Outcome?.Reason}");
                return StepResult.Done;
        }
        return StepResult.Continue;
    }

    private ChestCheckpointContext MakeContext(Scene scene, double elapsedSeconds) =>
        new(SandboxSpec.MapId, "mimic-sandbox", "mimic-sandbox", 0, SandboxSpec.WaypointId, SandboxSpec.ChestId,
            new(0, 0), elapsedSeconds, scene.HeadingDeg, scene.CameraDeg, scene.Mounted ? true : null, scene.Flying);

    public void Dispose()
    {
        _combatBridge?.SetHandoffActive(false);
        _vision.Dispose();
        _game.Dispose();
    }
}
