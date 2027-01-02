using Apap.Core;

namespace Apap.Plugins.DailyChests;

public sealed record ChestCheckpointPolicyConfig(
    double ScanEmptyConfirmSeconds = 1.6,
    int MinFreshFramesForEmpty = 2,
    double ApproachTimeoutSeconds = 5.0,
    double NudgeHoldSeconds = 0.06,
    string[]? NudgeSequence = null,
    int MaxFRetries = 2,
    double FRetryCooldownSeconds = 1.0,
    double RewardWaitSeconds = 8.0,
    int MinSingleYuni = 200,
    double MimicPostFWindowSeconds = 2.0,
    double MimicPairMaxGapSeconds = 0.6,
    double MimicPairMinConfidence = 0.65,
    bool EnableMimicCombat = true,
    double DismountConfirmTimeoutSeconds = 2.0,
    int MaxDismountAttempts = 2,
    double FrontXMin = 0.38,
    double FrontXMax = 0.62,
    double FrontYMin = 0.15,
    double FrontYMax = 0.68,
    double YawGainDegPerNormX = 75.0,
    double MaxYawStepDeg = 42.0,
    double MinYawStepDeg = 4.0,
    double AttackBurstSeconds = 0.09,
    double SkillECooldownSeconds = 8.0,
    double CombatAttackContinueGraceSeconds = 0.45,
    double CombatTargetLostGraceSeconds = 0.65,
    double CombatSearchYawDeg = 60.0,
    double CombatTimeoutSeconds = 35.0,
    string[]? CancelReceiptKeywords = null,
    double CombatTargetLostTimeoutSeconds = 8.0,
    double AwaitRewardScanDelaySeconds = 3.0,
    double CombatRealignIntervalSeconds = 8.0,
    double CombatMimicMinConfidence = 0.50,
    double CombatRealignXMin = 0.25,
    double CombatRealignXMax = 0.75,
    double CombatLostBlindAttackSeconds = 5.0)
{
    private static readonly string[] DefaultNudgeSequence = ["W", "D", "S", "A"];
    private static readonly string[] DefaultCancelKeywords = ["cancel", "hotkey", "focus", "abort", "interrupted"];

    public string[] EffectiveNudgeSequence => NudgeSequence is { Length: > 0 } ? NudgeSequence : DefaultNudgeSequence;
    public string[] EffectiveCancelKeywords => CancelReceiptKeywords is { Length: > 0 } ? CancelReceiptKeywords : DefaultCancelKeywords;

    public void Validate()
    {
        static void RequirePos(double v)
        {
            if (!double.IsFinite(v) || v <= 0) throw new DataError("dailyChests.invalidPolicyConfig");
        }
        RequirePos(ScanEmptyConfirmSeconds);
        RequirePos(ApproachTimeoutSeconds);
        RequirePos(NudgeHoldSeconds);
        RequirePos(FRetryCooldownSeconds);
        RequirePos(RewardWaitSeconds);
        RequirePos(MimicPostFWindowSeconds);
        RequirePos(MimicPairMaxGapSeconds);
        RequirePos(DismountConfirmTimeoutSeconds);
        RequirePos(YawGainDegPerNormX);
        RequirePos(MaxYawStepDeg);
        RequirePos(MinYawStepDeg);
        RequirePos(AttackBurstSeconds);
        RequirePos(SkillECooldownSeconds);
        RequirePos(CombatAttackContinueGraceSeconds);
        RequirePos(CombatTargetLostGraceSeconds);
        RequirePos(CombatSearchYawDeg);
        RequirePos(CombatTimeoutSeconds);
        RequirePos(CombatTargetLostTimeoutSeconds);
        RequirePos(CombatLostBlindAttackSeconds);
        RequirePos(AwaitRewardScanDelaySeconds);
        RequirePos(CombatRealignIntervalSeconds);

        if (MinFreshFramesForEmpty <= 0 || MaxFRetries <= 0 || MinSingleYuni <= 0 || MaxDismountAttempts <= 0)
            throw new DataError("dailyChests.invalidPolicyConfig");
        if (!double.IsFinite(MimicPairMinConfidence) || MimicPairMinConfidence is <= 0 or > 1.0)
            throw new DataError("dailyChests.invalidPolicyConfig");
        if (!double.IsFinite(CombatMimicMinConfidence) || CombatMimicMinConfidence is <= 0 or > 1.0)
            throw new DataError("dailyChests.invalidPolicyConfig");
        if (!double.IsFinite(FrontXMin) || !double.IsFinite(FrontXMax) || FrontXMin < 0 || FrontXMin >= FrontXMax || FrontXMax > 1.0)
            throw new DataError("dailyChests.invalidPolicyConfig");
        if (!double.IsFinite(CombatRealignXMin) || !double.IsFinite(CombatRealignXMax) || CombatRealignXMin < 0 || CombatRealignXMin >= CombatRealignXMax || CombatRealignXMax > 1.0)
            throw new DataError("dailyChests.invalidPolicyConfig");
        if (!double.IsFinite(FrontYMin) || !double.IsFinite(FrontYMax) || FrontYMin < 0 || FrontYMin >= FrontYMax || FrontYMax > 1.0)
            throw new DataError("dailyChests.invalidPolicyConfig");
        if (MaxYawStepDeg > 180.0 || CombatSearchYawDeg > 180.0 || MinYawStepDeg > MaxYawStepDeg)
            throw new DataError("dailyChests.invalidPolicyConfig");

        foreach (string key in EffectiveNudgeSequence)
        {
            if (key is not ("W" or "A" or "S" or "D"))
                throw new DataError("dailyChests.invalidPolicyConfig");
        }
    }
}

/// <summary>
/// Pure-logic 1:1 port of StarPilot checkpoint_policy.py (zero I/O, monotonic time, frozen-frame safe).
/// </summary>
public sealed class ChestCheckpointPolicy : IChestCheckpointPolicy
{
    private readonly record struct RewardSignature(
        RewardKind Kind,
        int? YuniAmount,
        int EssenceCount,
        long? ConfirmedAtMs,
        string EvidenceSource);

    private readonly ChestCheckpointPolicyConfig _config;
    private ChestCheckpointSpec? _spec;
    private bool _terminated;
    private int _stepSeq;
    private bool _everNudged;
    private bool _everDismounted;
    private bool _mimicTriggered;

    private long? _lastFreshSeq;
    private long? _lastFreshCapturedMs;
    private int _scanFreshFrames;
    private long? _scanFirstFreshMs;
    private int _duplicateFramesIgnored;

    private double? _approachStartedSeconds;
    private int _nudgeCursor;
    private int _fPressCount;
    private double? _lastFPressElapsedSeconds;
    private long? _interactDispatchedAtMs;
    private long? _fDisappearedMs;
    private bool _hpBaselineBeforeF;

    private readonly HashSet<RewardSignature> _preInteractRewardSigs = [];
    private RewardSignature? _preInteractActiveSig;
    private bool _seenRewardAbsentSinceF = true;

    private long? _lastMimicHitMs;
    private long? _lastMimicHitSeq;

    private double? _combatStartedSeconds;
    private double? _lastSkillESeconds;
    private long? _lastCombatTargetMs;
    private long? _lastRealMimicMs;
    private double? _lastCombatRealignSeconds;
    private bool _combatRealignPending;
    private bool _combatRealignTurned;
    private double? _combatLostSinceSeconds;
    private double? _combatBlindAttackSinceSeconds;
    private bool _combatOpeningAligned;
    private int _combatOpeningAlignTurns;
    private bool _combatOpeningAttackDone;
    private int _combatSearchTurnsSinceStep;
    private int _awaitRewardScanTurns;
    private bool _awaitRewardScanSettled;
    private double _combatSearchDir = 1.0;
    private double? _dismountPendingSinceSeconds;
    private int _dismountAttempts;
    private string _lastDismountActionId = string.Empty;

    private readonly HashSet<ChestIntent> _unknownNonIdempotentIntents = [];

    public ChestCheckpointPolicyConfig Config => _config;
    public ChestPhase Phase { get; private set; } = ChestPhase.Scan;
    public int DuplicateFramesIgnored => _duplicateFramesIgnored;

    public ChestCheckpointPolicy(ChestCheckpointPolicyConfig? config = null)
    {
        _config = config ?? new ChestCheckpointPolicyConfig();
        _config.Validate();
    }

    public void Begin(ChestCheckpointSpec spec, long nowMs)
    {
        if (spec is null) throw new DataError("dailyChests.invalidSpec");
        spec.Validate();
        Reset();
        _spec = spec;
        Phase = ChestPhase.Scan;
    }

    public void Reset()
    {
        _spec = null;
        _terminated = false;
        Phase = ChestPhase.Scan;
        _stepSeq = 0;
        _everNudged = false;
        _everDismounted = false;
        _mimicTriggered = false;
        _lastFreshSeq = null;
        _lastFreshCapturedMs = null;
        _scanFreshFrames = 0;
        _scanFirstFreshMs = null;
        _duplicateFramesIgnored = 0;
        _approachStartedSeconds = null;
        _nudgeCursor = 0;
        _fPressCount = 0;
        _lastFPressElapsedSeconds = null;
        _interactDispatchedAtMs = null;
        _fDisappearedMs = null;
        _hpBaselineBeforeF = false;
        _preInteractRewardSigs.Clear();
        _preInteractActiveSig = null;
        _seenRewardAbsentSinceF = true;
        _lastMimicHitMs = null;
        _lastMimicHitSeq = null;
        _combatStartedSeconds = null;
        _lastSkillESeconds = null;
        _lastCombatTargetMs = null;
        _lastRealMimicMs = null;
        _lastCombatRealignSeconds = null;
        _combatRealignPending = false;
        _combatRealignTurned = false;
        _combatLostSinceSeconds = null;
        _combatBlindAttackSinceSeconds = null;
        _combatOpeningAligned = false;
        _combatOpeningAlignTurns = 0;
        _combatOpeningAttackDone = false;
        _combatSearchTurnsSinceStep = 0;
        _awaitRewardScanTurns = 0;
        _awaitRewardScanSettled = false;
        _combatSearchDir = 1.0;
        _dismountPendingSinceSeconds = null;
        _dismountAttempts = 0;
        _lastDismountActionId = string.Empty;
        _unknownNonIdempotentIntents.Clear();
    }

    public ChestPolicyDecision Step(ChestCheckpointContext context, ChestPerceptionSnapshot snapshot)
    {
        if (_spec is null || _terminated)
            throw new DataError("dailyChests.policyNotActive");
        if (context.ChestId != _spec.ChestId || context.WaypointId != _spec.WaypointId)
            throw new DataError("dailyChests.policyContextMismatch");

        // Track non-idempotent unknown receipts even across duplicate frames.
        if (context.LastReceipt is { } rc)
        {
            if (rc.Status == ActionExecutionStatus.Unknown && rc.Intent is ChestIntent.PressF or ChestIntent.DismountT)
                _unknownNonIdempotentIntents.Add(rc.Intent);
        }

        // 1) Immediate safety & budget guards (always evaluated even on frozen frames).
        if (FindCancelReason(context) is { } cancelReason)
            return Finish(ChestOutcomeStatus.Cancelled, $"action_interrupted:{cancelReason}", context.ElapsedSeconds);

        if (context.ElapsedSeconds >= _spec.MaxStaySeconds)
            return Finish(ChestOutcomeStatus.Review, $"checkpoint_timeout:{Phase}", context.ElapsedSeconds);

        // 2) Global duplicate/frozen frame filter across the entire state machine.
        if (IsDuplicateFrame(snapshot))
        {
            _duplicateFramesIgnored++;
            return new ChestPolicyDecision(Phase, ChestIntent.WaitNextFrame, Note: "duplicate_frame_ignored");
        }
        MarkFreshFrame(snapshot);

        bool? mounted = snapshot.MountHudVisible ?? context.MountedHint;
        if (mounted == false) _everDismounted = true;

        // Watermark any reward already visible BEFORE pressing F so residual popups cannot leak.
        if (Phase is ChestPhase.Scan or ChestPhase.Approach && snapshot.Reward.HasEvidence())
            _preInteractRewardSigs.Add(ToSignature(snapshot.Reward));

        // 3) Advance Interact -> AwaitReward on the very first fresh post-F frame before reward evaluation.
        if (Phase == ChestPhase.Interact)
        {
            Phase = ChestPhase.AwaitReward;
            if (!snapshot.InteractPromptVisible && _fDisappearedMs is null)
                _fDisappearedMs = snapshot.CapturedMs;
        }

        // 4) Post-interaction causal reward confirmation.
        if (Phase is ChestPhase.AwaitReward or ChestPhase.VerifyMimic or ChestPhase.Combat)
        {
            if (IsNewValidChestReward(snapshot))
            {
                var status = _mimicTriggered ? ChestOutcomeStatus.CollectedMimic : ChestOutcomeStatus.CollectedNormal;
                return Finish(status, "reward_confirmed", context.ElapsedSeconds, snapshot.Reward);
            }
        }

        // 5) Phase-specific transitions.
        if (Phase == ChestPhase.Scan)
        {
            _scanFreshFrames++;
            _scanFirstFreshMs ??= snapshot.CapturedMs;
            if (snapshot.InteractPromptVisible)
                return BeginPressF(context, snapshot, "f_prompt_ready_in_scan");
            if (snapshot.BestChest is not null)
            {
                Phase = ChestPhase.Approach;
                _approachStartedSeconds = context.ElapsedSeconds;
                return DecideApproach(snapshot);
            }
            double freshSpanSec = (snapshot.CapturedMs - _scanFirstFreshMs.Value) / 1000.0;
            if (context.ElapsedSeconds >= _config.ScanEmptyConfirmSeconds &&
                _scanFreshFrames >= _config.MinFreshFramesForEmpty &&
                freshSpanSec >= _config.ScanEmptyConfirmSeconds * 0.5)
            {
                return Finish(ChestOutcomeStatus.Empty, "no_chest_or_f_within_scan_window", context.ElapsedSeconds);
            }
            return new ChestPolicyDecision(ChestPhase.Scan, ChestIntent.WaitNextFrame, Note: "scanning_checkpoint");
        }

        if (Phase == ChestPhase.Approach)
        {
            if (snapshot.InteractPromptVisible)
                return BeginPressF(context, snapshot, "f_prompt_ready_after_approach");
            if (context.ElapsedSeconds - _approachStartedSeconds!.Value >= _config.ApproachTimeoutSeconds)
                return Finish(ChestOutcomeStatus.Review, "approach_timeout_no_f_prompt", context.ElapsedSeconds);
            return DecideApproach(snapshot);
        }

        if (Phase == ChestPhase.AwaitReward)
        {
            if (!snapshot.InteractPromptVisible && _fDisappearedMs is null)
                _fDisappearedMs = snapshot.CapturedMs;

            if (CheckCausalMimicTrigger(snapshot) is { } triggerReason)
            {
                _mimicTriggered = true;
                if (!_config.EnableMimicCombat)
                    return Finish(ChestOutcomeStatus.Review, $"mimic_detected_combat_disabled:{triggerReason}", context.ElapsedSeconds);
                Phase = ChestPhase.Combat;
                _combatStartedSeconds = context.ElapsedSeconds;
                _lastCombatTargetMs = snapshot.CapturedMs;
                return DecideCombat(context, snapshot, mounted, triggerReason);
            }

            double sinceF = context.ElapsedSeconds - _lastFPressElapsedSeconds!.Value;
            if (snapshot.InteractPromptVisible &&
                sinceF >= _config.FRetryCooldownSeconds &&
                _fPressCount < _config.MaxFRetries &&
                !_unknownNonIdempotentIntents.Contains(ChestIntent.PressF))
            {
                return BeginPressF(context, snapshot, $"retry_f_{_fPressCount + 1}");
            }

            if (sinceF >= _config.RewardWaitSeconds)
            {
                string reason = _unknownNonIdempotentIntents.Contains(ChestIntent.PressF)
                    ? "press_f_unknown_outcome_timeout"
                    : "await_reward_timeout";
                return Finish(ChestOutcomeStatus.Review, reason, context.ElapsedSeconds);
            }
            if (!snapshot.InteractPromptVisible && _fDisappearedMs is { } fGoneMs &&
                (snapshot.CapturedMs - fGoneMs) / 1000.0 >= _config.AwaitRewardScanDelaySeconds)
            {
                if (_lastMimicHitMs is { } hitMs && (snapshot.CapturedMs - hitMs) / 1000.0 <= _config.MimicPairMaxGapSeconds)
                    return new ChestPolicyDecision(ChestPhase.AwaitReward, ChestIntent.WaitNextFrame, Note: "await_reward_confirming_mimic");
                int maxScanTurns = Math.Max(1, (int)Math.Ceiling(360.0 / _config.CombatSearchYawDeg));
                if (_awaitRewardScanTurns < maxScanTurns)
                {
                    if (_awaitRewardScanTurns > 0 && !_awaitRewardScanSettled)
                    {
                        _awaitRewardScanSettled = true;
                        return new ChestPolicyDecision(ChestPhase.AwaitReward, ChestIntent.WaitNextFrame, Note: "await_reward_search_settle");
                    }
                    _awaitRewardScanTurns++;
                    _awaitRewardScanSettled = false;
                    return new(ChestPhase.AwaitReward, ChestIntent.TurnYaw, NextActionId(ChestIntent.TurnYaw),
                        YawDeltaDeg: Math.Round(_combatSearchDir * _config.CombatSearchYawDeg, 2), Note: "await_reward_search_mimic");
                }
            }
            return new ChestPolicyDecision(ChestPhase.AwaitReward, ChestIntent.WaitNextFrame, Note: "awaiting_reward_or_mimic");
        }

        if (Phase == ChestPhase.Combat)
            return DecideCombat(context, snapshot, mounted, string.Empty);

        return new ChestPolicyDecision(Phase, ChestIntent.WaitNextFrame, Note: "noop_wait");
    }

    private ChestPolicyDecision BeginPressF(ChestCheckpointContext context, ChestPerceptionSnapshot snapshot, string note)
    {
        _hpBaselineBeforeF = snapshot.EnemyHpBars.Length > 0;
        Phase = ChestPhase.Interact;
        _fPressCount++;
        _lastFPressElapsedSeconds = context.ElapsedSeconds;
        _interactDispatchedAtMs = snapshot.CapturedMs;
        _fDisappearedMs = null;
        _awaitRewardScanTurns = 0;
        _awaitRewardScanSettled = false;

        if (snapshot.Reward.HasEvidence())
        {
            var sig = ToSignature(snapshot.Reward);
            _preInteractRewardSigs.Add(sig);
            _preInteractActiveSig = sig;
            _seenRewardAbsentSinceF = false;
        }
        else
        {
            _preInteractActiveSig = null;
            _seenRewardAbsentSinceF = true;
        }

        return new(ChestPhase.Interact, ChestIntent.PressF, NextActionId(ChestIntent.PressF), Note: note);
    }

    private ChestPolicyDecision DecideApproach(ChestPerceptionSnapshot snapshot)
    {
        if (snapshot.BestChest is { } chest)
        {
            if (chest.CenterX < _config.FrontXMin || chest.CenterX > _config.FrontXMax)
            {
                double yaw = Math.Round(BoundedYawForTarget(chest), 2);
                return new(ChestPhase.Approach, ChestIntent.TurnYaw, NextActionId(ChestIntent.TurnYaw),
                    YawDeltaDeg: yaw, Note: "align_chest_center");
            }
            _everNudged = true;
            _nudgeCursor++;
            return new(ChestPhase.Approach, ChestIntent.NudgeWasd, NextActionId(ChestIntent.NudgeWasd),
                NudgeKey: "W", HoldSeconds: _config.NudgeHoldSeconds, Note: "nudge_toward_chest");
        }

        var seq = _config.EffectiveNudgeSequence;
        string key = seq[_nudgeCursor % seq.Length];
        _everNudged = true;
        _nudgeCursor++;
        return new(ChestPhase.Approach, ChestIntent.NudgeWasd, NextActionId(ChestIntent.NudgeWasd),
            NudgeKey: key, HoldSeconds: _config.NudgeHoldSeconds, Note: $"fallback_nudge_{key}");
    }

    private ChestPolicyDecision DecideCombat(
        ChestCheckpointContext context,
        ChestPerceptionSnapshot snapshot,
        bool? mounted,
        string triggerNote)
    {
        if (context.ElapsedSeconds - _combatStartedSeconds!.Value >= _config.CombatTimeoutSeconds)
            return Finish(ChestOutcomeStatus.Review, "combat_timeout", context.ElapsedSeconds);

        // Dismount confirmation gate: wait for visual off-mount confirmation instead of double-toggling T.
        if (mounted != false)
        {
            if (_dismountPendingSinceSeconds is { } pendingSince)
            {
                if (context.ElapsedSeconds - pendingSince < _config.DismountConfirmTimeoutSeconds)
                    return new ChestPolicyDecision(ChestPhase.Combat, ChestIntent.WaitNextFrame, Note: "awaiting_dismount_visual_confirm");

                if (_unknownNonIdempotentIntents.Contains(ChestIntent.DismountT) || _dismountAttempts >= _config.MaxDismountAttempts)
                    return Finish(ChestOutcomeStatus.Review, "dismount_visual_confirm_timeout", context.ElapsedSeconds);

                _dismountAttempts++;
                _dismountPendingSinceSeconds = context.ElapsedSeconds;
                _lastDismountActionId = NextActionId(ChestIntent.DismountT);
                return new(ChestPhase.Combat, ChestIntent.DismountT, _lastDismountActionId, Note: $"retry_dismount_{_dismountAttempts}");
            }

            if (_unknownNonIdempotentIntents.Contains(ChestIntent.DismountT))
                return new ChestPolicyDecision(ChestPhase.Combat, ChestIntent.WaitNextFrame, Note: "dismount_receipt_unknown_waiting_visual_confirm");

            _everDismounted = true;
            _dismountAttempts++;
            _dismountPendingSinceSeconds = context.ElapsedSeconds;
            _lastDismountActionId = NextActionId(ChestIntent.DismountT);
            return new ChestPolicyDecision(
                ChestPhase.Combat,
                ChestIntent.DismountT,
                ActionId: _lastDismountActionId,
                Note: string.IsNullOrEmpty(triggerNote) ? "dismount_before_attack" : triggerNote);
        }

        _dismountPendingSinceSeconds = null;
        _unknownNonIdempotentIntents.Remove(ChestIntent.DismountT);

        _lastCombatRealignSeconds ??= context.ElapsedSeconds;
        ChestDetectionBox? activeMimic = snapshot.BestMimic ??
            (snapshot.CombatMimic is { } cm && cm.Confidence >= _config.CombatMimicMinConfidence ? cm : null);
        if (activeMimic is not null)
            _lastRealMimicMs = snapshot.CapturedMs;

        // After 8s target loss, tap LMB for CombatLostBlindAttackSeconds using in-game attack magnetism to re-acquire or finish an occluded mimic.
        if (_combatBlindAttackSinceSeconds is { } blindSince)
        {
            if (activeMimic is not null)
            {
                _combatBlindAttackSinceSeconds = null;
                _combatLostSinceSeconds = null;
                _combatRealignPending = true;
                _combatRealignTurned = false;
                _combatSearchTurnsSinceStep = 0;
                _lastCombatRealignSeconds = context.ElapsedSeconds;
            }
            else
            {
                if (context.ElapsedSeconds - blindSince >= _config.CombatLostBlindAttackSeconds)
                    return Finish(ChestOutcomeStatus.Review, "combat_target_lost_timeout", context.ElapsedSeconds);
                return new(ChestPhase.Combat, ChestIntent.AttackLmb, NextActionId(ChestIntent.AttackLmb),
                    AttackBurstSeconds: _config.AttackBurstSeconds, Note: "combat_lost_blind_attack");
            }
        }

        if (_combatOpeningAttackDone &&
            context.ElapsedSeconds - _lastCombatRealignSeconds.Value >= _config.CombatRealignIntervalSeconds)
        {
            if (!_combatRealignPending) _combatRealignTurned = false;
            _combatRealignPending = true;
        }

        // Periodic 8s check and post-search/blind re-acquisition require a >=50% real mimic box: tolerate wide front zone and cap turns to 1 so close-up mimics never deadlock out of attacks.
        if (_combatRealignPending)
        {
            if (activeMimic is { } realMimic)
            {
                _lastCombatTargetMs = snapshot.CapturedMs;
                _combatLostSinceSeconds = null;
                _combatSearchTurnsSinceStep = 0;
                if (realMimic.CenterX != 0.5)
                    _combatSearchDir = realMimic.CenterX > 0.5 ? 1.0 : -1.0;

                if (!_combatRealignTurned &&
                    (realMimic.CenterX < _config.CombatRealignXMin || realMimic.CenterX > _config.CombatRealignXMax))
                {
                    _combatRealignTurned = true;
                    return new(ChestPhase.Combat, ChestIntent.TurnYaw, NextActionId(ChestIntent.TurnYaw),
                        YawDeltaDeg: Math.Round(BoundedYawForTarget(realMimic), 2), Note: "combat_realign_turn");
                }

                _combatRealignPending = false;
                _combatRealignTurned = false;
                _lastCombatRealignSeconds = context.ElapsedSeconds;
                _everNudged = true;
                return new(ChestPhase.Combat, ChestIntent.NudgeWasd, NextActionId(ChestIntent.NudgeWasd),
                    NudgeKey: "W", HoldSeconds: _config.NudgeHoldSeconds, Note: "combat_realign_face_w");
            }

            // If we just turned toward a confirmed mimic and the character body briefly occluded it while its HP bar stays visible, unlock auto-aim immediately instead of spinning away.
            if (_combatRealignTurned && snapshot.EnemyHpBars.Length > 0 &&
                _lastRealMimicMs is { } turnedMimicMs && (snapshot.CapturedMs - turnedMimicMs) / 1000.0 <= 2.0)
            {
                _combatRealignPending = false;
                _combatRealignTurned = false;
                _lastCombatRealignSeconds = context.ElapsedSeconds;
            }
            else
            {
                _combatLostSinceSeconds ??= context.ElapsedSeconds;
                if (context.ElapsedSeconds - _combatLostSinceSeconds.Value >= _config.CombatTargetLostTimeoutSeconds)
                    return StartLostBlindAttack(context.ElapsedSeconds);

                if (_lastRealMimicMs is { } lastMimicMs &&
                    (snapshot.CapturedMs - lastMimicMs) / 1000.0 < _config.CombatTargetLostGraceSeconds)
                    return new(ChestPhase.Combat, ChestIntent.WaitNextFrame, Note: "combat_realign_wait_mimic");

                _combatRealignTurned = false;
                return DecideCombatSearchStep("combat_search_turn");
            }
        }

        // Auto-aim combat: align to front + tap W once before opening LMB when mimic is detected, then weave E and LMB;
        // tolerate HP-bar-only occlusion during each 8s window and verify a real mimic every 8s.
        ChestDetectionBox? target = activeMimic
            ?? (snapshot.EnemyHpBars.Length > 0 ? snapshot.EnemyHpBars[0] : null);
        if (target is { } mimic)
        {
            _lastCombatTargetMs = snapshot.CapturedMs;
            _combatLostSinceSeconds = null;
            _combatSearchTurnsSinceStep = 0;
            if (mimic.CenterX != 0.5)
                _combatSearchDir = mimic.CenterX > 0.5 ? 1.0 : -1.0;

            if (!_combatOpeningAttackDone)
            {
                ChestDetectionBox? openingMimic = snapshot.BestMimic ?? (_combatOpeningAlignTurns > 0 ? activeMimic : null);
                if (!_combatOpeningAligned && (openingMimic is not null || _combatOpeningAlignTurns > 0))
                {
                    if (openingMimic is not null && _combatOpeningAlignTurns < 3 &&
                        (openingMimic.CenterX < _config.FrontXMin || openingMimic.CenterX > _config.FrontXMax))
                    {
                        _combatOpeningAlignTurns++;
                        return new(ChestPhase.Combat, ChestIntent.TurnYaw, NextActionId(ChestIntent.TurnYaw),
                            YawDeltaDeg: Math.Round(BoundedYawForTarget(openingMimic), 2), Note: "combat_opening_align_turn");
                    }
                    _combatOpeningAligned = true;
                    _everNudged = true;
                    return new(ChestPhase.Combat, ChestIntent.NudgeWasd, NextActionId(ChestIntent.NudgeWasd),
                        NudgeKey: "W", HoldSeconds: _config.NudgeHoldSeconds, Note: "combat_opening_face_w");
                }
                _combatOpeningAligned = true;
                _combatOpeningAttackDone = true;
                _lastCombatRealignSeconds = context.ElapsedSeconds;
                return new(ChestPhase.Combat, ChestIntent.AttackLmb, NextActionId(ChestIntent.AttackLmb),
                    AttackBurstSeconds: _config.AttackBurstSeconds, Note: "combat_auto_aim_opening_attack");
            }
            if (_lastSkillESeconds is null || context.ElapsedSeconds - _lastSkillESeconds.Value >= _config.SkillECooldownSeconds)
            {
                _lastSkillESeconds = context.ElapsedSeconds;
                return new(ChestPhase.Combat, ChestIntent.CastSkillE, NextActionId(ChestIntent.CastSkillE), Note: "combat_auto_aim_skill_e");
            }
            return new(ChestPhase.Combat, ChestIntent.AttackLmb, NextActionId(ChestIntent.AttackLmb),
                AttackBurstSeconds: _config.AttackBurstSeconds, Note: "combat_auto_aim_attack");
        }

        _combatLostSinceSeconds ??= context.ElapsedSeconds;
        if (context.ElapsedSeconds - _combatLostSinceSeconds.Value >= _config.CombatTargetLostTimeoutSeconds)
            return StartLostBlindAttack(context.ElapsedSeconds);

        if (_lastCombatTargetMs is { } lastTargetMs)
        {
            double lostSec = (snapshot.CapturedMs - lastTargetMs) / 1000.0;
            if (lostSec < _config.CombatAttackContinueGraceSeconds && _combatOpeningAttackDone)
                return new(ChestPhase.Combat, ChestIntent.AttackLmb, NextActionId(ChestIntent.AttackLmb),
                    AttackBurstSeconds: _config.AttackBurstSeconds, Note: "combat_flicker_continue_attack");
            if (lostSec < _config.CombatTargetLostGraceSeconds)
                return new(ChestPhase.Combat, ChestIntent.WaitNextFrame, Note: "combat_target_occluded_grace");
        }

        _combatRealignPending = true;
        _combatRealignTurned = false;
        return DecideCombatSearchStep("combat_search_turn");
    }

    private ChestPolicyDecision StartLostBlindAttack(double elapsedSeconds)
    {
        _combatBlindAttackSinceSeconds = elapsedSeconds;
        _combatRealignPending = false;
        _combatRealignTurned = false;
        return new(ChestPhase.Combat, ChestIntent.AttackLmb, NextActionId(ChestIntent.AttackLmb),
            AttackBurstSeconds: _config.AttackBurstSeconds, Note: "combat_lost_blind_attack");
    }

    private ChestPolicyDecision DecideCombatSearchStep(string turnNote)
    {
        int turnsPerCircle = Math.Max(1, (int)Math.Ceiling(360.0 / _config.CombatSearchYawDeg));
        if (_combatSearchTurnsSinceStep >= turnsPerCircle)
        {
            _combatSearchTurnsSinceStep = 0;
            _everNudged = true;
            return new ChestPolicyDecision(
                ChestPhase.Combat,
                ChestIntent.NudgeWasd,
                ActionId: NextActionId(ChestIntent.NudgeWasd),
                NudgeKey: "W",
                HoldSeconds: _config.NudgeHoldSeconds,
                Note: "combat_search_step_w");
        }
        _combatSearchTurnsSinceStep++;
        return new ChestPolicyDecision(
            ChestPhase.Combat,
            ChestIntent.TurnYaw,
            ActionId: NextActionId(ChestIntent.TurnYaw),
            YawDeltaDeg: Math.Round(_combatSearchDir * _config.CombatSearchYawDeg, 2),
            Note: turnNote);
    }

    private bool IsNewValidChestReward(ChestPerceptionSnapshot snapshot)
    {
        if (!snapshot.Reward.HasEvidence())
        {
            _seenRewardAbsentSinceF = true;
            return false;
        }
        if (!snapshot.Reward.MeetsThreshold(_config.MinSingleYuni)) return false;
        if (_interactDispatchedAtMs is null) return false;

        var sig = ToSignature(snapshot.Reward);
        if (snapshot.Reward.ConfirmedAtMs is { } confirmedAtMs)
            return confirmedAtMs > _interactDispatchedAtMs.Value && !_preInteractRewardSigs.Contains(sig);

        if (!_seenRewardAbsentSinceF && (sig == _preInteractActiveSig || _preInteractRewardSigs.Contains(sig)))
            return false;
        return true;
    }

    private string? CheckCausalMimicTrigger(ChestPerceptionSnapshot snapshot)
    {
        if (_fDisappearedMs is null) return null;
        double dtSec = (snapshot.CapturedMs - _fDisappearedMs.Value) / 1000.0;
        if (dtSec < 0) return null;

        if (dtSec <= _config.MimicPostFWindowSeconds &&
            snapshot.EnemyHpBars.Length > 0 && !_hpBaselineBeforeF)
            return "g06_new_hp_bar_post_f";

        if (snapshot.BestMimic is { } mimic && mimic.Confidence >= _config.MimicPairMinConfidence)
        {
            bool dupSeq = snapshot.FrameSequence > 0 && _lastMimicHitSeq.HasValue && snapshot.FrameSequence <= _lastMimicHitSeq.Value;
            if (dupSeq) return null;

            if (_lastMimicHitMs is { } prevMs)
            {
                double gapSec = (snapshot.CapturedMs - prevMs) / 1000.0;
                if (gapSec > 0 && gapSec <= _config.MimicPairMaxGapSeconds)
                    return "g06_mimic_pair_post_f";
            }
            _lastMimicHitMs = snapshot.CapturedMs;
            _lastMimicHitSeq = snapshot.FrameSequence > 0 ? snapshot.FrameSequence : null;
        }
        return null;
    }

    private double BoundedYawForTarget(ChestDetectionBox target)
    {
        double raw = (target.CenterX - 0.5) * _config.YawGainDegPerNormX;
        double mag = Math.Clamp(Math.Abs(raw), _config.MinYawStepDeg, _config.MaxYawStepDeg);
        return Math.CopySign(mag, raw == 0 ? 1.0 : raw);
    }

    private string? FindCancelReason(ChestCheckpointContext context)
    {
        var rc = context.LastReceipt;
        if (rc is null || rc.Status == ActionExecutionStatus.Succeeded) return null;
        string lower = rc.InterruptedReason.ToLowerInvariant();
        foreach (string kw in _config.EffectiveCancelKeywords)
        {
            if (lower.Contains(kw, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrEmpty(rc.InterruptedReason) ? kw : rc.InterruptedReason;
        }
        return null;
    }

    private bool IsDuplicateFrame(ChestPerceptionSnapshot snapshot)
    {
        if (snapshot.FrameSequence > 0 && _lastFreshSeq.HasValue)
            return snapshot.FrameSequence <= _lastFreshSeq.Value;
        if (snapshot.FrameSequence == 0 && _lastFreshCapturedMs.HasValue)
            return snapshot.CapturedMs <= _lastFreshCapturedMs.Value;
        return false;
    }

    private void MarkFreshFrame(ChestPerceptionSnapshot snapshot)
    {
        if (snapshot.FrameSequence > 0) _lastFreshSeq = snapshot.FrameSequence;
        _lastFreshCapturedMs = snapshot.CapturedMs;
    }

    private string NextActionId(ChestIntent intent)
    {
        _stepSeq++;
        return $"{_spec!.ChestId}:{_stepSeq}:{intent}";
    }

    private RecoveryHint CurrentRecoveryHint() =>
        _everDismounted || _mimicTriggered ? RecoveryHint.OffMountDrifted :
        _everNudged ? RecoveryHint.NearPointMounted :
        RecoveryHint.InPlaceMounted;

    private ChestPolicyDecision Finish(
        ChestOutcomeStatus status,
        string reason,
        double elapsedSeconds,
        RewardEvidence? reward = null)
    {
        Phase = ChestPhase.Terminal;
        _terminated = true;
        int? minYuni = status is ChestOutcomeStatus.CollectedNormal or ChestOutcomeStatus.CollectedMimic
            ? _config.MinSingleYuni
            : null;
        var outcome = new ChestOutcome(
            Status: status,
            Recovery: CurrentRecoveryHint(),
            Reason: reason,
            Reward: reward ?? new RewardEvidence(),
            ElapsedSeconds: elapsedSeconds,
            MimicTriggered: _mimicTriggered,
            MinSingleYuniChecked: minYuni);
        outcome.Validate();
        return new ChestPolicyDecision(
            Phase: ChestPhase.Terminal,
            Intent: ChestIntent.Finish,
            Outcome: outcome,
            Note: reason);
    }

    private static RewardSignature ToSignature(RewardEvidence reward) =>
        new(reward.Kind, reward.YuniAmount, reward.EssenceCount, reward.ConfirmedAtMs, reward.EvidenceSource);
}
