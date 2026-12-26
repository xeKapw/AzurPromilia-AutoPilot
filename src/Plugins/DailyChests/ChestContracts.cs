using Apap.Core;

namespace Apap.Plugins.DailyChests;

public enum ChestPhase
{
    Scan,
    Approach,
    Interact,
    AwaitReward,
    VerifyMimic,
    Combat,
    Terminal
}

public enum ChestIntent
{
    WaitNextFrame,
    NudgeWasd,
    PressF,
    DismountT,
    TurnYaw,
    CastSkillE,
    AttackLmb,
    Finish
}

public enum ActionExecutionStatus
{
    Succeeded,
    Failed,
    Unknown
}

public enum ChestOutcomeStatus
{
    Empty,
    CollectedNormal,
    CollectedMimic,
    Review,
    Cancelled
}

public enum RecoveryHint
{
    InPlaceMounted,
    NearPointMounted,
    OffMountDrifted
}

public enum RewardKind
{
    None,
    Yuni,
    Essence,
    Both
}

public enum HandoffStage
{
    Idle,
    AdjustAltitudeAndSettle,
    SweepVisual,
    ApproachAndInteract,
    RecoverFlight,
    Complete,
    CaptureViews
}

public enum ChestExitPolicy
{
    InPlaceTakeoff,
    SegmentEndTeleport
}

public readonly record struct ChestPoint3D(double X, double Y, double Z)
{
    public WorldPoint ToWorld2D() => new(X, Y);
}

public sealed record CaveTouchdownResetSpec(int HoldMs, int LiftMs, double PostResetAltitudeMeters)
{
    public static double? ArrivalZ(PlannedChestSegment segment, int waypointIndex, ChestPlannerOptions flight)
    {
        if (segment.TouchdownResetsByWaypointIndex is not { } resets) return null;
        for (int i = waypointIndex - 1; i >= 0; i--)
        {
            if (!resets.TryGetValue(i, out var reset)) continue;
            double z = reset.PostResetAltitudeMeters;
            for (int j = i + 1; j <= waypointIndex; j++)
                z = ChestFlightMath.AfterHold(z, segment.Route.Points[j].AltitudeSeconds, flight);
            return z;
        }
        return null;
    }
}

// Signed durations mirror route altitude holds. Only the final pulse in each direction adds settling time.
internal sealed class CaveTouchdownSequence(CaveTouchdownResetSpec spec, long startMs)
{
    private int _descend = spec.HoldMs;
    private int _lift = spec.LiftMs;
    private long _ready = startMs + (spec.HoldMs == 0 ? 300 : 0);

    public (int PulseMs, bool Done) Advance(long nowMs)
    {
        if (nowMs < _ready) return (0, false);
        bool down = _descend > 0;
        if (!down && _lift == 0) return (0, true);
        ref int remaining = ref (down ? ref _descend : ref _lift);
        int ms = Math.Min(2000, remaining);
        remaining -= ms;
        _ready = nowMs + ms;
        if (remaining == 0) _ready += down ? 300 : 250;
        return (down ? -ms : ms, false);
    }
}

public sealed record ChestCheckpointSpec(
    int WaypointIndex,
    string WaypointId,
    string ChestId,
    int SourceId,
    string MapId,
    ChestPoint3D ChestPosition,
    WorldPoint ViewpointPosition,
    double ViewpointAltitudeAboveChestMeters = 4.0,
    double ApproachRadiusMeters = 2.0,
    double MaxStaySeconds = 60.0,
    bool ForceApproach = false,
    ChestExitPolicy ExitPolicy = ChestExitPolicy.InPlaceTakeoff,
    bool IsReviewFlagged = false,
    string ReviewReason = "")
{
    public void Validate()
    {
        if (WaypointIndex < 0) throw new DataError("dailyChests.invalidSpec");
        if (string.IsNullOrWhiteSpace(WaypointId) || string.IsNullOrWhiteSpace(ChestId) || string.IsNullOrWhiteSpace(MapId))
            throw new DataError("dailyChests.invalidSpec");
        if (!double.IsFinite(ChestPosition.X) || !double.IsFinite(ChestPosition.Y) || !double.IsFinite(ChestPosition.Z))
            throw new DataError("dailyChests.invalidSpec");
        if (!double.IsFinite(ViewpointPosition.X) || !double.IsFinite(ViewpointPosition.Y))
            throw new DataError("dailyChests.invalidSpec");
        if (!double.IsFinite(ViewpointAltitudeAboveChestMeters) || ViewpointAltitudeAboveChestMeters is < -15.0 or > 12.0)
            throw new DataError("dailyChests.invalidSpec");
        if (!double.IsFinite(ApproachRadiusMeters) || ApproachRadiusMeters <= 0)
            throw new DataError("dailyChests.invalidSpec");
        if (!double.IsFinite(MaxStaySeconds) || MaxStaySeconds <= 0)
            throw new DataError("dailyChests.invalidSpec");
    }
}

public sealed record ChestDetectionBox(double CenterX, double CenterY, double Width, double Height, double Confidence)
{
    public bool IsValid =>
        double.IsFinite(CenterX) && double.IsFinite(CenterY) &&
        double.IsFinite(Width) && double.IsFinite(Height) &&
        double.IsFinite(Confidence) &&
        CenterX is >= 0 and <= 1 && CenterY is >= 0 and <= 1 &&
        Width >= 0 && Height >= 0 && Confidence is >= 0 and <= 1;
}

public sealed record RewardEvidence(
    RewardKind Kind = RewardKind.None,
    int? YuniAmount = null,
    int EssenceCount = 0,
    long? ConfirmedAtMs = null,
    string EvidenceSource = "")
{
    public bool HasEvidence()
    {
        bool hasYuni = YuniAmount is > 0;
        bool hasEssence = EssenceCount > 0;
        return Kind switch
        {
            RewardKind.Yuni => hasYuni,
            RewardKind.Essence => hasEssence,
            RewardKind.Both => hasYuni && hasEssence,
            _ => false
        };
    }

    public bool MeetsThreshold(int minSingleYuni)
    {
        if (minSingleYuni <= 0 || !HasEvidence()) return false;
        return EssenceCount > 0 || YuniAmount is { } y && y >= minSingleYuni;
    }
}

public sealed record ChestPerceptionSnapshot(
    long FrameSequence,
    long CapturedMs,
    int NativeWidth,
    int NativeHeight,
    bool InteractPromptVisible,
    bool? MountHudVisible,
    bool FlyingHudVisible,
    ChestDetectionBox? BestChest,
    ChestDetectionBox? BestMimic,
    ChestDetectionBox[] EnemyHpBars,
    RewardEvidence Reward,
    bool BossHpBarVisible = false);

public readonly record struct BossBarReading(double FillRatio, double MaxContiguousRunRatio, double AboveRedRatio, bool Hit);

public sealed record BossBarOptions
{
    public static BossBarOptions Default { get; } = new();
    public double HalfWidth { get; init; } = .280;
    public double Top { get; init; } = .0865;
    public double Bottom { get; init; } = .0940;
    public double AboveFar { get; init; } = .0085;
    public double AboveNear { get; init; } = .0028;
    public int MinFarPixels { get; init; } = 6;
    public int MinNearPixels { get; init; } = 2;
    public int RedMin { get; init; } = 220;
    public int RedGreenMin { get; init; } = 110;
    public int RedBlueMin { get; init; } = 130;
    public int GreenMax { get; init; } = 145;
    public int BlueMax { get; init; } = 130;
    public double ColumnThreshold { get; init; } = .60;
    public double MinFill { get; init; } = .25;
    public double MinRun { get; init; } = .20;
    public double MaxAbove { get; init; } = .15;
    public int ConfirmFrames { get; init; } = 2;

    public void Validate()
    {
        static bool Unit(double v) => v is > 0 and <= 1;
        if (!Unit(HalfWidth) || !Unit(Top) || !Unit(Bottom) || Top >= Bottom ||
            !Unit(AboveNear) || !Unit(AboveFar) || AboveNear >= AboveFar || AboveFar >= Top ||
            MinNearPixels < 1 || MinFarPixels <= MinNearPixels ||
            RedMin is < 1 or > 255 || RedGreenMin is < 1 or > 255 || RedBlueMin is < 1 or > 255 ||
            GreenMax is < 0 or > 255 || BlueMax is < 0 or > 255 ||
            !Unit(ColumnThreshold) || ColumnThreshold >= 1 || !Unit(MinFill) || !Unit(MinRun) ||
            !(MaxAbove is >= 0 and < 1) || ConfirmFrames < 2)
            throw new DataError("dailyChests.invalidVisionOptions");
    }

    private bool Red(ReadOnlySpan<byte> bytes, int offset)
    {
        int r = bytes[offset + 2], g = bytes[offset + 1], b = bytes[offset];
        return r >= RedMin && r - g >= RedGreenMin && r - b >= RedBlueMin && g <= GreenMax && b <= BlueMax;
    }

    public BossBarReading Measure(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0 || stride < 4L * width ||
            pixels.Length < (height - 1L) * stride + 4L * width) return default;
        int x0 = Math.Clamp((int)Math.Round(width * .5 - height * HalfWidth), 0, width - 1);
        int x1 = Math.Clamp((int)Math.Round(width * .5 + height * HalfWidth), x0 + 1, width);
        int y0 = Math.Clamp((int)Math.Round(height * Top), 0, height - 1);
        int y1 = Math.Clamp((int)Math.Round(height * Bottom), y0 + 1, height);
        if (y0 == 0) return default;
        int ay0 = Math.Clamp(y0 - Math.Max(MinFarPixels, (int)Math.Round(height * AboveFar)), 0, y0);
        int ay1 = Math.Clamp(y0 - Math.Max(MinNearPixels, (int)Math.Round(height * AboveNear)), ay0 + 1, y0);
        int filled = 0, run = 0, longest = 0, above = 0;
        double threshold = (y1 - y0) * ColumnThreshold;
        for (int x = x0; x < x1; x++)
        {
            int red = 0;
            for (int y = y0; y < y1; y++)
                if (Red(pixels, y * stride + x * 4)) red++;
            if (red > threshold)
            {
                filled++;
                longest = Math.Max(longest, ++run);
            }
            else run = 0;
        }
        for (int y = ay0; y < ay1; y++)
        for (int x = x0; x < x1; x++)
            if (Red(pixels, y * stride + x * 4)) above++;
        double columns = x1 - x0;
        double fill = filled / columns, maxRun = longest / columns, over = above / (columns * (ay1 - ay0));
        return new(fill, maxRun, over, fill >= MinFill && maxRun >= MinRun && over <= MaxAbove);
    }
}

public sealed class BossEscapeGuard
{
    public const string Reason = "boss_aggro_escape";
    public const string StatusKey = "dailyChests.bossEscape";
    private long _source, _sequence;
    private int _hits;

    public void Reset() => _hits = 0;

    public bool Observe(long source, long sequence, bool visible, BossBarOptions options)
    {
        if (!visible) { Reset(); return false; }
        if (_hits > 0 && _source == source && sequence == _sequence) return false;
        if (_source != source || sequence < _sequence) Reset();
        (_source, _sequence) = (source, sequence);
        return ++_hits == options.ConfirmFrames;
    }

    public static HandoffStepResult Escape(double seconds) =>
        new(true, HandoffStage.Complete, new(ChestOutcomeStatus.Review, RecoveryHint.OffMountDrifted,
            Reason, ElapsedSeconds: seconds), FlightRestored: false, RequireTeleportRecovery: true, StatusKey: StatusKey);

    // A transit waypoint is bound to the next unfinished chest, not the previous stop.
    public static (string? Skipped, List<string> Remaining) Split(IEnumerable<string> pending, string? active)
    {
        var ids = pending.Distinct(StringComparer.Ordinal).ToList();
        string? skipped = active ?? ids.FirstOrDefault();
        if (skipped != null) ids.Remove(skipped);
        return (skipped, ids);
    }
}

public sealed record ActionReceipt(
    string ActionId,
    ChestIntent Intent,
    ActionExecutionStatus Status,
    long StartedMs,
    long EndedMs,
    string InterruptedReason = "");

public sealed record ChestCheckpointContext(
    string MapId,
    string SegmentId,
    string RouteId,
    int WaypointIndex,
    string WaypointId,
    string ChestId,
    WorldPoint CurrentPosition,
    double ElapsedSeconds,
    double? HeadingDeg = null,
    double? CameraDeg = null,
    bool? MountedHint = null,
    bool? FlyingHint = null,
    ActionReceipt? LastReceipt = null);

// Slots 0..3 follow the atlas bearings north, east, south, west.
public sealed record ChestViewSet(Guid Id, int Estimated);

public sealed record ChestOutcome(
    ChestOutcomeStatus Status,
    RecoveryHint Recovery,
    string Reason = "",
    RewardEvidence? Reward = null,
    double ElapsedSeconds = 0,
    bool MimicTriggered = false,
    int? MinSingleYuniChecked = null)
{
    public bool IsCollected => Status is ChestOutcomeStatus.CollectedNormal or ChestOutcomeStatus.CollectedMimic;
    public bool Detected { get; init; }
    public ChestViewSet? Views { get; init; }

    public void Validate()
    {
        if (!double.IsFinite(ElapsedSeconds) || ElapsedSeconds < 0)
            throw new DataError("dailyChests.invalidOutcome");
        if (!IsCollected) return;
        var reward = Reward ?? new RewardEvidence();
        if (!reward.HasEvidence())
            throw new DataError("dailyChests.rewardMissing");
        if (reward.EssenceCount == 0)
        {
            if (MinSingleYuniChecked is not > 0 || !reward.MeetsThreshold(MinSingleYuniChecked.Value))
                throw new DataError("dailyChests.rewardBelowThreshold");
        }
        else if (MinSingleYuniChecked is > 0 && !reward.MeetsThreshold(MinSingleYuniChecked.Value))
        {
            throw new DataError("dailyChests.rewardBelowThreshold");
        }
    }
}

public sealed record ChestPolicyDecision(
    ChestPhase Phase,
    ChestIntent Intent,
    string ActionId = "",
    string NudgeKey = "",
    double HoldSeconds = 0,
    double YawDeltaDeg = 0,
    double AttackBurstSeconds = 0,
    ChestOutcome? Outcome = null,
    string Note = "");

public sealed record HandoffStepResult(
    bool Finished,
    HandoffStage Stage,
    ChestOutcome? Outcome = null,
    bool FlightRestored = false,
    bool RequireTeleportRecovery = false,
    string StatusKey = "dailyChests.handoff");
