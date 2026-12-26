using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.DailyChests;

public sealed record ChestHandoffOptions
{
    public ChestPlannerOptions Flight { get; init; } = new();
    public Func<string, double?>? BakedStandingZ { get; init; }
    public Func<string, double?>? BakedTouchdownFloorZ { get; init; }
    public Func<string, double[]?>? BakedSafeDismountRadii { get; init; }
    public Func<PlannedChestSegment, double?>? TakeoffGroundZ { get; init; }
    public double EmptyTouchdownDepthMeters { get; init; } = 10.0;
    public int EmptyTouchdownMaxHoldMs { get; init; } = 1800;
    public int EmptyTouchdownSettleMs { get; init; } = 300;
    public double EmptyTouchdownMaxDropMeters { get; init; } = 4.0;
    public double EmptyTouchdownMaxSpreadMeters { get; init; } = 1.5;
    public double EmptyTouchdownObstacleToleranceMeters { get; init; } = 0.35;
    public double EmptyTouchdownHoverFloorMeters { get; init; } = 1.0;
    public double SafeDismountMaxDropMeters { get; init; } = 3.0;
    public double SafeDismountMaxProbeMeters { get; init; } = 8.0;
    public double SafeDismountMarginMeters { get; init; } = 1.0;
    public int SweepWindowSettleMs { get; init; } = 300;
    public double LaunchLiftMeters { get; init; } = 0;
    public double AltitudeToleranceMeters { get; init; } = .25;
    public double SurfaceToleranceMeters { get; init; } = 2;
    public double MaxStandingSlopeRatio { get; init; } = 0.5;
    public double MaxStandingSlopeDeltaMeters { get; init; } = 6.0;
    public int VerticalPulseMs { get; init; } = 300;
    public int MaxVerticalHoldMs { get; init; } = 1800;
    public int SettleMs { get; init; } = 500;
    public int TurnSettleMs { get; init; } = 150;
    public int CombatTurnSettleMs { get; init; } = 90;
    public double SweepStepDeg { get; init; } = 45;
    public bool SweepFullCircle { get; init; } = false;
    public int InitialSweepMaxTurns { get; init; } = 6;
    public int MaxSweepTurnsPerAngle { get; init; } = 2;
    public double AimToleranceDeg { get; init; } = 5;
    public double SweepAimToleranceDeg { get; init; } = 12.0;
    public double DashAimToleranceDeg { get; init; } = 3.0;
    public int ConfirmedBearingTtlMs { get; init; } = 2500;
    public double PreDashDropMeters { get; init; } = 0.0;
    public double PreDashMinViewpointAltMeters { get; init; } = 1.2;
    public int PreDashSettleMs { get; init; } = 150;
    public double OverheadDropRadiusMeters { get; init; } = 2.0;
    public double OverheadRepositionClimbMeters { get; init; } = 1.8;
    public int OverheadRepositionMaxHops { get; init; } = 3;
    public int OverheadRepositionMaxTurns { get; init; } = 6;
    public double OverheadRepositionAimToleranceDeg { get; init; } = 10.0;
    public int OverheadRepositionMinHopMs { get; init; } = 140;
    public int OverheadRepositionMaxHopMs { get; init; } = 800;
    public int OverheadRepositionBudgetMs { get; init; } = 4500;
    public double BodyAlignToleranceDeg { get; init; } = 25.0;
    public int BodyAlignTapMs { get; init; } = 180;
    public int BodyAlignSettleMs { get; init; } = 160;
    public double HorizontalFovDeg { get; init; } = 75;
    public double MountedMetersPerSecond { get; init; } = 8.8;
    public double DismountLeadMeters { get; init; } = .45;
    public double BrakingMeters { get; init; } = 2.0;
    public int MinForwardMs { get; init; } = 0;
    public int MaxForwardMs { get; init; } = 520;
    public int BrakeMs { get; init; } = 55;
    public int PromptBrakeMs { get; init; } = 140;
    public int BrakeSettleMs { get; init; } = 400;
    public int PromptBrakeSettleMs { get; init; } = 220;
    public int DashMaxMs { get; init; } = 1100;
    public int DashPulseMs { get; init; } = 350;
    public double DashSegmentMeters { get; init; } = 3.5;
    public int DashMinSegments { get; init; } = 2;
    public int DashMaxSegments { get; init; } = 8;
    public double DashMinProgressMeters { get; init; } = 1.0;
    public double DashStopRadiusMeters { get; init; } = 2.3;
    public double DashOvershootMeters { get; init; } = 0.8;
    public int DashMinOvershootMs { get; init; } = 350;
    public double WalkMetersPerSecond { get; init; } = 5.5;
    public int WalkMaxStepMs { get; init; } = 650;
    public int WalkSettleMs { get; init; } = 180;
    public int WalkApproachBudgetMs { get; init; } = 8500;
    public int MaxWalkTurns { get; init; } = 6;
    public double WalkVisualStepDeg { get; init; } = 45;
    public int WalkVisualMaxTurns { get; init; } = 8;
    public int WalkVisualMaxSteps { get; init; } = 6;
    public int WalkVisualMinStepMs { get; init; } = 220;
    public int WalkVisualMaxStepMs { get; init; } = 450;
    public int WalkVisualBackoffMaxStepMs { get; init; } = 780;
    public int WalkVisualBlindFollowMaxSteps { get; init; } = 1;
    public double WalkBearingFilterMinDistMeters { get; init; } = 2.0;
    public double WalkBearingMaxOffsetDeg { get; init; } = 95.0;
    public double WalkMapStopRadiusMeters { get; init; } = 1.2;
    public int DismountRetryMs { get; init; } = 1200;
    public int ApproachBudgetMs { get; init; } = 8000;
    public double ApproachStallProgressMeters { get; init; } = 0.5;
    public int ApproachStallLimit { get; init; } = 3;
    public int CameraMissingFallbackMs { get; init; } = 500;
    public int StationaryHeadingHoldMs { get; init; } = 15000;
    public int MountUnknownLimitMs { get; init; } = 600;
    public int WaitLogIntervalMs { get; init; } = 1500;
    public int LandingSettleMs { get; init; } = 350;
    public int TouchdownLimitMs { get; init; } = 1800;
    public int DismountSettleMs { get; init; } = 450;
    public int AirInteractFallbackMs { get; init; } = 2000;
    public int AirInteractOvershootFallbackMs { get; init; } = 2500;
    public double AirInteractOvershootMeters { get; init; } = 3.5;
    public int AirInteractPromptGoneFallbackMs { get; init; } = 7500;
    public int RewardMinYuni { get; init; } = 200;
    public string DismountKey { get; init; } = "T";
    public string SkillEKey { get; init; } = "E";
    public int SkillESettleMs { get; init; } = 160;
    public int AttackCooldownMs { get; init; } = 45;
    public int TapMs { get; init; } = 60;
    public int WalkInteractTapMs { get; init; } = 90;
    public int NudgeMs { get; init; } = 100;
    public int NudgeSettleMs { get; init; } = 360;
    public int NudgeRounds { get; init; } = 2;
    public int JumpIntervalMs { get; init; } = 180;
    public int JumpHoldMs { get; init; } = 650;
    public int FlightConfirmMs { get; init; } = 300;
    public int LaunchTimeoutMs { get; init; } = 3500;
    public int LaunchRetries { get; init; } = 2;
    public int EscapeMs { get; init; } = 150;
    public int RecoveryBudgetMs { get; init; } = 18000;
    public int ClickHoverMs { get; init; } = 90;

    public void Validate()
    {
        Flight.Validate();
        if (new[] { SurfaceToleranceMeters, AltitudeToleranceMeters, MaxStandingSlopeDeltaMeters, SweepStepDeg, AimToleranceDeg, HorizontalFovDeg,
                     MountedMetersPerSecond, BrakingMeters, DismountLeadMeters, ApproachStallProgressMeters,
                     DashStopRadiusMeters, DashOvershootMeters, DashSegmentMeters, WalkMetersPerSecond }.Any(v => !double.IsFinite(v) || v <= 0) ||
            !double.IsFinite(MaxStandingSlopeRatio) || MaxStandingSlopeRatio is < 0 or > 2.0 ||
            MaxStandingSlopeDeltaMeters < SurfaceToleranceMeters || MaxStandingSlopeDeltaMeters > 20.0 ||
            MaxVerticalHoldMs is < 500 or > 2000 ||
            StationaryHeadingHoldMs is < 1000 or > 60000 ||
            !double.IsFinite(EmptyTouchdownDepthMeters) || EmptyTouchdownDepthMeters is < 1.0 or > 20.0 ||
            EmptyTouchdownMaxHoldMs is < 500 or > 2500 ||
            EmptyTouchdownSettleMs is < 100 or > 1500 ||
            !double.IsFinite(EmptyTouchdownMaxDropMeters) || EmptyTouchdownMaxDropMeters is < 0.5 or > 8.0 ||
            !double.IsFinite(EmptyTouchdownMaxSpreadMeters) || EmptyTouchdownMaxSpreadMeters is < 0.2 or > 4.0 ||
            !double.IsFinite(EmptyTouchdownObstacleToleranceMeters) || EmptyTouchdownObstacleToleranceMeters is < 0.05 or > 2.0 ||
            !double.IsFinite(EmptyTouchdownHoverFloorMeters) || EmptyTouchdownHoverFloorMeters is < 0.0 or > 3.0 ||
            !double.IsFinite(SafeDismountMaxDropMeters) || SafeDismountMaxDropMeters is < 0.5 or > 10.0 ||
            !double.IsFinite(SafeDismountMaxProbeMeters) || SafeDismountMaxProbeMeters is < 2.0 or > 20.0 ||
            !double.IsFinite(SafeDismountMarginMeters) || SafeDismountMarginMeters is < 0.0 or > 3.0 ||
            !double.IsFinite(DashAimToleranceDeg) || DashAimToleranceDeg <= 0 || DashAimToleranceDeg > AimToleranceDeg ||
            !double.IsFinite(SweepAimToleranceDeg) || SweepAimToleranceDeg < AimToleranceDeg ||
            SweepAimToleranceDeg * 2 >= SweepStepDeg || SweepStepDeg + 2 * SweepAimToleranceDeg > HorizontalFovDeg ||
            ConfirmedBearingTtlMs is < 500 or > 10000 ||
            !double.IsFinite(PreDashDropMeters) || PreDashDropMeters is < 0 or > 4.0 ||
            !double.IsFinite(PreDashMinViewpointAltMeters) || PreDashMinViewpointAltMeters is < 0.2 or > 8.0 ||
            PreDashSettleMs is < 50 or > 1000 ||
            !double.IsFinite(OverheadDropRadiusMeters) || OverheadDropRadiusMeters is < 0.8 or > 4.0 ||
            !double.IsFinite(OverheadRepositionClimbMeters) || OverheadRepositionClimbMeters is < 0 or > 3.0 ||
            OverheadRepositionMaxHops is < 1 or > 6 ||
            OverheadRepositionMaxTurns is < 2 or > 10 ||
            !double.IsFinite(OverheadRepositionAimToleranceDeg) || OverheadRepositionAimToleranceDeg is < 3.0 or > 25.0 ||
            OverheadRepositionMinHopMs is < 60 or > 500 ||
            OverheadRepositionMaxHopMs < OverheadRepositionMinHopMs || OverheadRepositionMaxHopMs > 1500 ||
            OverheadRepositionBudgetMs is < 1000 or > 12000 ||
            !double.IsFinite(BodyAlignToleranceDeg) || BodyAlignToleranceDeg is < 5 or > 90 ||
            BodyAlignTapMs is < 60 or > 400 || BodyAlignSettleMs is < 50 or > 600 ||
            SweepWindowSettleMs is < 100 or > 1000 ||
            !double.IsFinite(DashMinProgressMeters) || DashMinProgressMeters < 0 ||
            DashMinSegments < 1 || DashMaxSegments < DashMinSegments || DashMaxSegments > 8 ||
            !double.IsFinite(LaunchLiftMeters) || LaunchLiftMeters < 0 || SweepStepDeg > 45 ||
            AimToleranceDeg * 2 >= SweepStepDeg || SweepStepDeg + 2 * AimToleranceDeg > HorizontalFovDeg ||
            string.IsNullOrWhiteSpace(DismountKey) || string.IsNullOrWhiteSpace(SkillEKey) ||
            SkillESettleMs is <= 0 or > 2000 || AttackCooldownMs is < 0 or > 1000 ||
            WalkInteractTapMs is < 40 or > 300 ||
            SettleMs is < 500 or > 1000 ||
            NudgeRounds is < 1 or > 4 || LaunchRetries is < 1 or > 2 ||
            ApproachBudgetMs is <= 0 or > 30000 || ApproachStallLimit is < 1 or > 10 ||
            InitialSweepMaxTurns is < 2 or > 10 ||
            MaxSweepTurnsPerAngle is < 1 or > 8 || MaxWalkTurns is < 1 or > 12 ||
            !double.IsFinite(WalkVisualStepDeg) || WalkVisualStepDeg is <= 0 or > 90 ||
            WalkVisualMaxTurns is < 1 or > 16 || WalkVisualMaxSteps is < 1 or > 12 ||
            WalkVisualMinStepMs is < 80 or > 1500 || WalkVisualMaxStepMs < WalkVisualMinStepMs || WalkVisualMaxStepMs > 2000 ||
            WalkVisualBackoffMaxStepMs < WalkVisualMaxStepMs || WalkVisualBackoffMaxStepMs > 1500 ||
            WalkVisualBlindFollowMaxSteps is < 0 or > 3 ||
            !double.IsFinite(WalkBearingFilterMinDistMeters) || WalkBearingFilterMinDistMeters is < 0.5 or > 8.0 ||
            !double.IsFinite(WalkBearingMaxOffsetDeg) || WalkBearingMaxOffsetDeg is < 45.0 or > 180.0 ||
            !double.IsFinite(WalkMapStopRadiusMeters) || WalkMapStopRadiusMeters is < 0.5 or > 3.0 ||
            DashMaxMs is < 500 or > 10000 || DashPulseMs is < 100 or > 1000 || DashMinOvershootMs < 0 ||
            WalkMaxStepMs is < 100 or > 2000 || WalkSettleMs <= 0 || WalkApproachBudgetMs is < 500 or > 20000 ||
            DismountRetryMs is < 300 or > 5000 ||
            PromptBrakeMs is < 0 or > 500 ||
            AirInteractFallbackMs is < 500 or > 8000 ||
            AirInteractOvershootFallbackMs < AirInteractFallbackMs ||
            AirInteractOvershootFallbackMs > AirInteractPromptGoneFallbackMs ||
            !double.IsFinite(AirInteractOvershootMeters) || AirInteractOvershootMeters is < 1.5 or > 10.0 ||
            AirInteractPromptGoneFallbackMs < AirInteractFallbackMs || AirInteractPromptGoneFallbackMs > 10000 ||
            RewardMinYuni is < 1 or > 100000 ||
            CameraMissingFallbackMs is <= 0 or > 10000 || MountUnknownLimitMs is <= 0 or > 10000 ||
            WaitLogIntervalMs is < 250 or > 30000 ||
            JumpIntervalMs <= TapMs || LaunchTimeoutMs <= JumpHoldMs + 2 * JumpIntervalMs ||
            RecoveryBudgetMs <= LaunchTimeoutMs || ClickHoverMs < 0 || TouchdownLimitMs <= 0 ||
            new[] { VerticalPulseMs, TapMs, NudgeMs, MaxForwardMs, BrakeMs, JumpHoldMs, EscapeMs }
                .Any(ms => ms is <= 0 or > 2000) ||
            MinForwardMs < 0 || MinForwardMs > MaxForwardMs ||
            new[] { TurnSettleMs, CombatTurnSettleMs, BrakeSettleMs, PromptBrakeSettleMs, LandingSettleMs, DismountSettleMs, NudgeSettleMs, FlightConfirmMs }
                .Any(ms => ms <= 0))
            throw new DataError("dailyChests.invalidHandoffOptions");
    }
}

public static class ChestFlightMath
{
    public static double? StandingZ(double? ground, double? obstacle, double expected, double tolerance)
    {
        if (ground is { } g && !double.IsFinite(g)) ground = null;
        if (obstacle is { } roof && double.IsFinite(roof) && Math.Abs(roof - expected) <= tolerance &&
            (!ground.HasValue || Math.Abs(roof - expected) < Math.Abs(ground.Value - expected))) return roof;
        return ground;
    }

    // Guards against 2.5D multi-layer NavMesh cliff drops, bridge underpasses, and cave roofs near a chest.
    public static double ResolveStandingZ(
        double? ground, double? obstacle, double chestZ, double distanceFromChestMeters, ChestHandoffOptions options)
    {
        double dist = double.IsFinite(distanceFromChestMeters) ? Math.Max(0, distanceFromChestMeters) : 0;
        double maxGroundDelta = Math.Clamp(
            options.SurfaceToleranceMeters + dist * options.MaxStandingSlopeRatio,
            options.SurfaceToleranceMeters,
            options.MaxStandingSlopeDeltaMeters);
        double? validGround = ground is { } g && double.IsFinite(g) && Math.Abs(g - chestZ) <= maxGroundDelta ? g : null;
        double? validObstacle = obstacle is { } o && double.IsFinite(o) && Math.Abs(o - chestZ) <= options.SurfaceToleranceMeters ? o : null;
        if (validObstacle is { } roof && (!validGround.HasValue || Math.Abs(roof - chestZ) < Math.Abs(validGround.Value - chestZ)))
            return roof;
        return validGround ?? chestZ;
    }

    private const double MaxStationaryHoldSeconds = int.MaxValue / 1000.0;

    public static double SecondsForDelta(double deltaMeters, ChestPlannerOptions flight, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(deltaMeters) || deltaMeters == 0) return 0;
        bool up = deltaMeters > 0;
        double rate = (up ? flight.AscendMetersPerSecond : flight.DescendMetersPerSecond) * FlightSpeed.Scale(effectiveSpeed);
        if (!double.IsFinite(rate) || rate <= 0) return 0;
        double dead = up ? flight.AscendDeadSeconds : flight.DescendDeadSeconds;
        return Math.CopySign(dead + Math.Abs(deltaMeters) / rate, deltaMeters);
    }

    public static double MetersForHold(double signedSeconds, ChestPlannerOptions flight, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(signedSeconds) || signedSeconds == 0) return 0;
        bool up = signedSeconds > 0;
        double dead = up ? flight.AscendDeadSeconds : flight.DescendDeadSeconds;
        double effective = Math.Max(0, Math.Abs(signedSeconds) - dead);
        double rate = (up ? flight.AscendMetersPerSecond : flight.DescendMetersPerSecond) * FlightSpeed.Scale(effectiveSpeed);
        if (!double.IsFinite(rate) || rate <= 0) return 0;
        return Math.CopySign(effective * rate, signedSeconds);
    }

    public static double? StationaryHoldSeconds(double referenceSeconds, double extraMeters, ChestPlannerOptions flight, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(referenceSeconds) || !double.IsFinite(extraMeters)) return null;
        if (referenceSeconds == 0 && extraMeters == 0) return 0;
        double meters = MetersForHold(referenceSeconds, flight) + extraMeters;
        if (Math.Abs(meters) < 1e-9)
            return extraMeters == 0 && referenceSeconds != 0 ? referenceSeconds : 0;
        double hold = SecondsForDelta(meters, flight, effectiveSpeed);
        if (!double.IsFinite(hold) || Math.Abs(hold) > MaxStationaryHoldSeconds) return null;
        return hold;
    }

    public static (int Milliseconds, double Meters) StationaryAdjustment(
        double deltaMeters, int maxHoldMs, ChestPlannerOptions flight, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(deltaMeters) || deltaMeters == 0 || maxHoldMs <= 0) return default;
        double seconds = SecondsForDelta(deltaMeters, flight, effectiveSpeed);
        if (!double.IsFinite(seconds) || seconds == 0) return default;
        int ms = (int)Math.Clamp(Math.Round(Math.Abs(seconds) * 1000), 1, maxHoldMs);
        double moved = MetersForHold(Math.CopySign(ms / 1000.0, deltaMeters), flight, effectiveSpeed);
        return (ms, moved);
    }

    // Legacy pulses represent steady motion. Only a complete hold pays startup time.
    public static double AfterPulse(double altitude, double seconds, ChestPlannerOptions flight) =>
        altitude + seconds * (seconds >= 0 ? flight.AscendMetersPerSecond : flight.DescendMetersPerSecond);

    public static int VerticalMs(double delta, ChestHandoffOptions options)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) <= options.AltitudeToleranceMeters) return 0;
        double rate = delta > 0 ? options.Flight.AscendMetersPerSecond : options.Flight.DescendMetersPerSecond;
        return Math.Sign(delta) * (int)Math.Clamp(Math.Round(1000 * Math.Abs(delta) / rate), 1, options.VerticalPulseMs);
    }

    public static double AfterHold(double altitude, double seconds, ChestPlannerOptions flight, double? effectiveSpeed = null) =>
        altitude + MetersForHold(seconds, flight, effectiveSpeed);

    // GroundTravel has already consumed the arrival waypoint's signed AltitudeSeconds.
    public static double ArrivalZ(double takeoffGroundZ, ReadOnlySpan<Waypoint> throughArrival, ChestHandoffOptions options,
        double? launchLiftOverride = null, IReadOnlyDictionary<int, ChestCheckpointSpec>? checkpoints = null)
    {
        double z = takeoffGroundZ + (launchLiftOverride ?? options.LaunchLiftMeters);
        for (int i = 0; i < throughArrival.Length; i++)
        {
            z = AfterHold(z, throughArrival[i].AltitudeSeconds, options.Flight);
            if (checkpoints != null && checkpoints.TryGetValue(i, out var cp) && cp.ViewpointAltitudeAboveChestMeters < 0)
                z = Math.Max(z, cp.ChestPosition.Z);
        }
        return z;
    }

    public static int VerticalHoldMs(double delta, ChestHandoffOptions options, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(delta) || Math.Abs(delta) <= options.AltitudeToleranceMeters) return 0;
        return Math.Sign(delta) * HoldMs(delta, options.Flight, effectiveSpeed, 1, options.MaxVerticalHoldMs);
    }

    public static int TouchdownHoldMs(double depthMeters, double? effectiveSpeed, ChestHandoffOptions options) =>
        !double.IsFinite(depthMeters) || depthMeters <= 0 ? 0 :
            HoldMs(-depthMeters, options.Flight, effectiveSpeed, 200, options.EmptyTouchdownMaxHoldMs);

    private static int HoldMs(double delta, ChestPlannerOptions flight, double? speed, int min, int max) =>
        (int)Math.Clamp(Math.Round(1000 * Math.Abs(SecondsForDelta(delta, flight, speed))), min, max);

    // Dense 7x7 (49-point, +-1.5m at 0.5m step) walkability, ground-obstacle, and flatness audit within 4.0m drop.
    // Ignores overhead roofs/canopies above viewpointZ so open ground beneath high trees remains eligible.
    public static double? ResolveSafeTouchdownFloorZ(
        AtlasInfo atlas, NavMeshPack? mesh, WorldPoint viewpoint, double viewpointZ, ChestHandoffOptions options)
    {
        if (mesh == null || !double.IsFinite(viewpointZ)) return null;
        if (!mesh.TryGroundHeight(atlas, viewpoint, out float center) || !float.IsFinite(center)) return null;
        double drop = viewpointZ - center;
        if (drop < 0.0 || drop > options.EmptyTouchdownMaxDropMeters) return null;
        const double step = 0.5;
        double low = center, high = center;
        for (int ix = -3; ix <= 3; ix++)
        {
            for (int iy = -3; iy <= 3; iy++)
            {
                var pt = new WorldPoint(viewpoint.X + ix * step, viewpoint.Y + iy * step);
                if (!mesh.IsWalkable(atlas, pt) || !mesh.TryGroundHeight(atlas, pt, out float z) || !float.IsFinite(z))
                    return null;
                if (mesh.TryObstacleHeight(atlas, pt, out float top) && float.IsFinite(top) &&
                    top <= viewpointZ + 0.5 && top > z + options.EmptyTouchdownObstacleToleranceMeters)
                    return null;
                if (z < low) low = z;
                if (z > high) high = z;
                if (high - low > options.EmptyTouchdownMaxSpreadMeters) return null;
            }
        }
        return Math.Round(center, 2);
    }

    public static int DismountSector(WorldPoint chest, WorldPoint position)
    {
        double angle = Math.Atan2(position.Y - chest.Y, position.X - chest.X);
        if (angle < 0) angle += 2 * Math.PI;
        return (int)Math.Floor((angle + Math.PI / 8.0) / (Math.PI / 4.0)) & 7;
    }

    // Computes 8-sector (45-deg) safe dismount reach around a chest where ground/obstacle drop stays strictly < 3m.
    public static double[]? ResolveSafeDismountRadii(
        AtlasInfo atlas, NavMeshPack? mesh, WorldPoint chest, double chestZ, ChestHandoffOptions options)
    {
        if (mesh == null || !double.IsFinite(chestZ)) return null;
        var radii = new double[8];
        const double step = 0.5;
        ReadOnlySpan<double> rayOffsets = [0.0, -15.0 * Math.PI / 180.0, 15.0 * Math.PI / 180.0];
        for (int s = 0; s < 8; s++)
        {
            double baseAngle = s * (Math.PI / 4.0);
            double sectorReach = options.SafeDismountMaxProbeMeters;
            foreach (double offset in rayOffsets)
            {
                double a = baseAngle + offset;
                double cos = Math.Cos(a), sin = Math.Sin(a);
                double raySafe = 0.0;
                for (double r = step; r <= options.SafeDismountMaxProbeMeters + 1e-6; r += step)
                {
                    var pt = new WorldPoint(chest.X + cos * r, chest.Y + sin * r);
                    if (!IsPointSafeForDismount(atlas, mesh, pt, chestZ, options)) break;
                    raySafe = r;
                }
                if (raySafe < sectorReach) sectorReach = raySafe;
            }
            radii[s] = Math.Max(0.0, Math.Round(sectorReach - options.SafeDismountMarginMeters, 1));
        }
        return radii;
    }

    private static bool IsPointSafeForDismount(
        AtlasInfo atlas, NavMeshPack mesh, WorldPoint pt, double chestZ, ChestHandoffOptions options)
    {
        double ceiling = chestZ + 2.5;
        double? floor = SampleFloorBelow(atlas, mesh, pt, ceiling);
        if (floor is { } z)
            return chestZ - z < options.SafeDismountMaxDropMeters;
        // 2.5D NavMesh cells covered by a high roof/canopy only store the overhead surface, not a cliff drop.
        return (mesh.TryGroundHeight(atlas, pt, out float g) && float.IsFinite(g) && g > ceiling) ||
            (mesh.TryObstacleHeight(atlas, pt, out float o) && float.IsFinite(o) && o > ceiling);
    }

    public static bool IsSafeToDismount(
        WorldPoint position, double currentZ, WorldPoint chest, double chestZ,
        double[]? bakedRadii, AtlasInfo? atlas, NavMeshPack? mesh, ChestHandoffOptions options)
    {
        double dist = position.DistanceTo(chest);
        // Directly above the chest platform itself: dropping vertically lands on the chest, never off a cliff.
        if (dist <= options.OverheadDropRadiusMeters)
            return true;
        if (mesh != null && atlas != null)
        {
            const double checkR = 0.75;
            ReadOnlySpan<(double Dx, double Dy)> probes = [(0, 0), (checkR, 0), (-checkR, 0), (0, checkR), (0, -checkR)];
            for (int i = 0; i < probes.Length; i++)
            {
                var pt = new WorldPoint(position.X + probes[i].Dx, position.Y + probes[i].Dy);
                if (!IsPointSafeForDismount(atlas, mesh, pt, chestZ, options)) return false;
            }
            return true;
        }
        if (bakedRadii is { Length: 8 })
        {
            double sectorRadius = bakedRadii[DismountSector(chest, position)];
            double maxBakedRadius = Math.Max(0.0, Math.Round(options.SafeDismountMaxProbeMeters - options.SafeDismountMarginMeters, 1));
            // A maxed-out sector radius means zero cliff drop was detected out to the probe horizon (open flat terrain).
            if (sectorRadius >= maxBakedRadius - 1e-6)
                return true;
            return dist <= sectorRadius;
        }
        return true;
    }

    public static int PlanOverheadHopMs(double distanceMeters, ChestHandoffOptions options, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters <= options.OverheadDropRadiusMeters)
            return 0;
        double speedScale = effectiveSpeed is { } s && double.IsFinite(s) && s is > 300 and < 2500
            ? Math.Clamp(s / 900.0, 0.55, 1.85) : 1.0;
        double mps = options.MountedMetersPerSecond * speedScale;
        double travel = Math.Max(0.8, distanceMeters - 1.2);
        int rawMs = (int)Math.Round(1000.0 * travel / mps);
        return Math.Clamp(rawMs, options.OverheadRepositionMinHopMs, options.OverheadRepositionMaxHopMs);
    }

    private static double? SampleFloorBelow(AtlasInfo atlas, NavMeshPack mesh, WorldPoint pt, double ceilingZ)
    {
        double? best = null;
        if (mesh.TryGroundHeight(atlas, pt, out float g) && float.IsFinite(g) && g <= ceilingZ)
            best = g;
        if (mesh.TryObstacleHeight(atlas, pt, out float o) && float.IsFinite(o) && o <= ceilingZ)
            best = best.HasValue ? Math.Max(best.Value, o) : o;
        return best;
    }

    public static int ForwardMs(double distance, double radius, ChestHandoffOptions options)
    {
        double free = distance - options.DismountLeadMeters - Math.Max(radius, options.BrakingMeters);
        if (free <= 0) return 0;
        int raw = (int)Math.Floor(1000 * free / options.MountedMetersPerSecond);
        if (raw <= 0 && options.MinForwardMs <= 0) return 0;
        return Math.Clamp(raw, options.MinForwardMs, options.MaxForwardMs);
    }

    public readonly record struct WalkStepPlan(string? Key, int DurationMs, bool AbortWalk);
    public readonly record struct WalkProgressResult(double BestDistance, int Stalls, bool Aborted);
    public readonly record struct WalkVisualPlan(string Action, double YawDeg, int DurationMs);

    public static double MountedTeleportLift(double takeoffInitialLiftMeters) =>
        Math.Clamp(takeoffInitialLiftMeters - 1.0, 3.0, 12.0);

    public static double DepartureClearMountedLift(double clearLaunchLiftMeters) =>
        Math.Clamp(clearLaunchLiftMeters - 1.0, 0.0, 6.0);

    // When a departure-clear segment launches from foot via 3-Space (TakeoffInitialLiftMeters),
    // trim the excess lift back down to clearLaunchLiftMeters before horizontal exit.
    public static double DepartureClearGroundLaunchAdjustSeconds(double clearLaunchLiftMeters, ChestPlannerOptions flight)
    {
        double delta = clearLaunchLiftMeters - flight.TakeoffInitialLiftMeters;
        if (!double.IsFinite(delta) || Math.Abs(delta) <= 0.25) return 0;
        return Math.Round(SecondsForDelta(delta, flight), 2);
    }

    public static bool MatchesWalkBearing(WorldPoint position, WorldPoint chest, double? heading,
        ChestDetectionBox box, ChestHandoffOptions options)
    {
        if (heading is not double cam || !double.IsFinite(cam)) return true;
        double dist = position.DistanceTo(chest);
        if (dist < options.WalkBearingFilterMinDistMeters) return true;
        double bearing = cam + (box.CenterX - .5) * options.HorizontalFovDeg;
        return Math.Abs(Geometry.Turn(bearing, Geometry.Bearing(position, chest))) <= options.WalkBearingMaxOffsetDeg;
    }

    public static WalkVisualPlan PlanWalkVisual(
        ChestDetectionBox? box, int scanTurns, int visualSteps, int aimTurns, ChestHandoffOptions options,
        int blindSteps = 0, double distanceMeters = double.PositiveInfinity, bool afterBackoff = false)
    {
        if (box != null)
        {
            if (visualSteps >= options.WalkVisualMaxSteps)
                return new("done", 0, 0);
            double offset = (box.CenterX - 0.5) * options.HorizontalFovDeg;
            if (Math.Abs(offset) > options.AimToleranceDeg * 1.5 && aimTurns < 3)
                return new("turn", offset, 0);
            double farFactor = Math.Clamp((0.82 - box.CenterY) / 0.35, 0, 1);
            int maxStepMs = afterBackoff && visualSteps == 0 ? options.WalkVisualBackoffMaxStepMs : options.WalkVisualMaxStepMs;
            int ms = (int)Math.Round(options.WalkVisualMinStepMs +
                farFactor * (maxStepMs - options.WalkVisualMinStepMs));
            return new("forward", 0, ms);
        }
        if (visualSteps > 0 && visualSteps < options.WalkVisualMaxSteps &&
            blindSteps < options.WalkVisualBlindFollowMaxSteps &&
            double.IsFinite(distanceMeters) && distanceMeters <= 3.5)
            return new("blind_forward", 0, options.WalkVisualMinStepMs);
        if (scanTurns < options.WalkVisualMaxTurns)
            return new("turn", options.WalkVisualStepDeg, 0);
        return new("done", 0, 0);
    }

    public static int PlanDashSegments(double distanceMeters, ChestHandoffOptions options)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters <= options.DashStopRadiusMeters)
            return 0;
        int needed = (int)Math.Ceiling(distanceMeters / options.DashSegmentMeters);
        return Math.Clamp(needed, options.DashMinSegments, options.DashMaxSegments);
    }

    public static int PlanDashSegmentMs(double distanceMeters, ChestHandoffOptions options, double? effectiveSpeed = null)
    {
        if (!double.IsFinite(distanceMeters) || distanceMeters <= options.DashStopRadiusMeters)
            return 0;
        // Scale down for faster mounts while keeping DashMaxMs (1100ms) as a hard upper cap for all speeds.
        double speedScale = effectiveSpeed is { } s && double.IsFinite(s) && s is > 300 and < 2500
            ? Math.Clamp(900.0 / s, 0.75, 1.0) : 1.0;
        int scaledMaxMs = Math.Clamp((int)Math.Round(options.DashMaxMs * speedScale), 400, options.DashMaxMs);
        if (distanceMeters >= options.DashSegmentMeters)
            return scaledMaxMs;
        double ratio = Math.Clamp(distanceMeters / options.DashSegmentMeters, 0.35, 1.0);
        return Math.Clamp((int)Math.Ceiling(scaledMaxMs * ratio), 400, scaledMaxMs);
    }

    public static bool ShouldStopDashRetry(
        double currentDistance, double segmentStartDistance, int segmentsDone, int segmentLimit, ChestHandoffOptions options)
    {
        if (segmentsDone >= segmentLimit) return true;
        if (segmentsDone > 0 && double.IsFinite(segmentStartDistance) &&
            segmentStartDistance - currentDistance < options.DashMinProgressMeters)
            return true;
        return false;
    }

    public static WalkProgressResult EvaluateWalkProgress(
        double distance, double bestDistance, int stalls, bool movedSinceLastEval, ChestHandoffOptions options)
    {
        if (!double.IsFinite(bestDistance))
            return new(distance, 0, Aborted: false);
        if (!movedSinceLastEval)
            return new(bestDistance, stalls, Aborted: false);
        if (distance > bestDistance + 0.3)
            return new(bestDistance, options.ApproachStallLimit, Aborted: true);
        if (distance + options.ApproachStallProgressMeters < bestDistance)
            return new(distance, 0, Aborted: false);
        int nextStalls = stalls + 1;
        return new(bestDistance, nextStalls, Aborted: nextStalls >= options.ApproachStallLimit);
    }

    public static WalkStepPlan PlanWalkStep(
        double distance, double bestDistance, int hops, bool afterDash, bool hasCamera, ChestHandoffOptions options)
    {
        if (hops > 0 && distance > bestDistance + 0.3)
            return new(null, 0, AbortWalk: true);
        if (!hasCamera)
        {
            if (afterDash && hops == 0)
            {
                int backMs = (int)Math.Clamp(Math.Round((distance - 0.8) / options.WalkMetersPerSecond * 1000), 180, 320);
                return new("backward", backMs, AbortWalk: false);
            }
            return new(null, 0, AbortWalk: true);
        }
        int forwardMs = (int)Math.Clamp(Math.Round((distance - 0.8) / options.WalkMetersPerSecond * 1000), 180, options.WalkMaxStepMs);
        return new("forward", forwardMs, AbortWalk: false);
    }

    public static string NudgeDirection(int stepIndex, bool afterDash) => (stepIndex & 3) switch
    {
        0 => afterDash ? "backward" : "forward",
        1 => afterDash ? "left" : "right",
        2 => afterDash ? "right" : "backward",
        _ => afterDash ? "forward" : "left"
    };

    // If pressing F while still airborne leaves the mount flying past the grace window without
    // reward or combat signals, drop out of AwaitReward and dismount to retry from the ground.
    // Wait longer when the F prompt already disappeared (the game likely accepted the open animation),
    // unless the mount already overshot past AirInteractOvershootMeters (indicating a missed press).
    public static bool ShouldFallbackAirInteract(
        bool flying, bool awaitingReward, bool hasReward, bool hasThreat, bool alreadyUsed, long elapsedMs,
        int fallbackMs, bool promptVisible = true, int? promptGoneFallbackMs = null,
        double? distanceToChestMeters = null, double overshootMeters = double.PositiveInfinity, int? overshootFallbackMs = null,
        bool dashed = true)
    {
        int limit;
        if (promptVisible)
            limit = fallbackMs;
        else if (dashed && distanceToChestMeters is { } dist && double.IsFinite(dist) && dist > overshootMeters && overshootFallbackMs is { } overMs)
            limit = Math.Max(fallbackMs, Math.Min(overMs, promptGoneFallbackMs ?? overMs));
        else
            limit = Math.Max(fallbackMs, promptGoneFallbackMs ?? fallbackMs);
        return flying && awaitingReward && !hasReward && !hasThreat && !alreadyUsed && elapsedMs >= limit;
    }

    public static ChestCheckpointSpec ResolveEffectiveExitPolicy(ChestCheckpointSpec spec, int remainingUncompletedAfter) =>
        remainingUncompletedAfter <= 0 && spec.ExitPolicy != ChestExitPolicy.SegmentEndTeleport
            ? spec with { ExitPolicy = ChestExitPolicy.SegmentEndTeleport }
            : spec;

    public static bool IsAboveBottomHud(ChestDetectionBox box, double excludeY) =>
        double.IsFinite(box.CenterY) && box.CenterY < excludeY;

    public static bool MatchesCheckpointIdentity(ChestCheckpointSpec planned, ChestCheckpointSpec active) =>
        planned.WaypointIndex == active.WaypointIndex &&
        planned.ChestId == active.ChestId &&
        planned.WaypointId == active.WaypointId;

    public static bool ShouldCompleteOnLateReward(bool everPressedInteract, RewardEvidence reward, int minYuni) =>
        everPressedInteract && reward.MeetsThreshold(minYuni);

    public static bool ShouldAbortDismount(int dismountTries, long elapsedSinceDismountMs, int retryMs, int maxTries = 3) =>
        dismountTries >= maxTries && elapsedSinceDismountMs >= retryMs;

    public static bool CanDashOnFreshVisualCenter(
        long visualCenteredAtMs, long nowMs, int ttlMs, bool hasCamera, long lostElapsedMs, int cameraMissingFallbackMs) =>
        !hasCamera && visualCenteredAtMs > 0 && nowMs >= visualCenteredAtMs && nowMs - visualCenteredAtMs <= ttlMs &&
        lostElapsedMs >= cameraMissingFallbackMs;

    // Geometry.TurnPixels clamps each pulse to 460 px; scale fixed turn budgets when APAP's
    // learned pixels-per-degree reduces per-turn angular reach, while preserving base limits at low ppd.
    public static int EffectiveTurnBudget(int baseLimit, double expectedSpanDeg, double pixelsPerDegree, int maxCap = 12)
    {
        int clampedBase = Math.Max(1, baseLimit);
        int cap = Math.Max(clampedBase, maxCap);
        if (!double.IsFinite(pixelsPerDegree) || pixelsPerDegree <= 0 ||
            !double.IsFinite(expectedSpanDeg) || expectedSpanDeg <= 0)
            return clampedBase;
        double maxDegPerTurn = 460.0 / pixelsPerDegree;
        if (!double.IsFinite(maxDegPerTurn) || maxDegPerTurn <= 0) return clampedBase;
        int needed = (int)Math.Ceiling(expectedSpanDeg / maxDegPerTurn) + 1;
        return Math.Clamp(needed, clampedBase, cap);
    }

    public static bool CanDashAfterBearingTurnCap(double offsetDeg, double fallbackToleranceDeg) =>
        double.IsFinite(offsetDeg) && double.IsFinite(fallbackToleranceDeg) &&
        Math.Abs(offsetDeg) <= Math.Max(0, fallbackToleranceDeg);

    public static double NormalizeHeading(double degrees) =>
        double.IsFinite(degrees) ? (degrees % 360.0 + 360.0) % 360.0 : 0.0;

    public static double AdvanceHeading(double degrees, int pixels, double pixelsPerDegree) =>
        !double.IsFinite(degrees) || !double.IsFinite(pixelsPerDegree) || pixelsPerDegree <= 0
            ? NormalizeHeading(degrees)
            : NormalizeHeading(degrees + pixels / pixelsPerDegree);

    public static bool CanHoldStationaryHeading(long anchorMs, long nowMs, int maxHoldMs) =>
        anchorMs > 0 && maxHoldMs > 0 && nowMs >= anchorMs && nowMs - anchorMs <= maxHoldMs;

    public static double BlindUnwindResidual(double netBlindYawDeg, double toleranceDeg)
    {
        if (!double.IsFinite(netBlindYawDeg) || !double.IsFinite(toleranceDeg)) return 0.0;
        double residual = Geometry.Turn(0.0, NormalizeHeading(netBlindYawDeg));
        return Math.Abs(residual) > Math.Max(0.0, toleranceDeg) ? residual : 0.0;
    }

    public static bool MatchesSearchBearing(WorldPoint position, WorldPoint chest, double heading,
        ChestDetectionBox box, ChestHandoffOptions options)
    {
        if (!double.IsFinite(heading)) return false;
        double dist = position.DistanceTo(chest);
        if (dist <= Math.Max(options.DashStopRadiusMeters, 6.0)) return true;
        double bearing = heading + (box.CenterX - .5) * options.HorizontalFovDeg;
        double limit = dist <= 10.0 ? 65.0 : 45.0;
        return Math.Abs(Geometry.Turn(bearing, Geometry.Bearing(position, chest))) <= limit;
    }

    internal static double ReacquireHeading(double? last, int side, double map) =>
        last is double bearing && side < 2 ? bearing + (side == 0 ? -15 : 15) : map;

    // Visit centre and both edges first. Never infer coverage from a submitted turn.
    public static IEnumerable<double> Sweep(double centre, double step, bool forced)
    {
        int steps = (int)Math.Ceiling(45 / step);
        double increment = 45.0 / steps;
        yield return centre;
        for (int i = 1; i <= steps; i++) yield return centre - increment * i;
        for (int i = 1; i <= steps; i++) yield return centre + increment * i;
        if (forced) yield break;
        for (int i = steps + 1; i < 7 * steps; i++) yield return centre + increment * i;
    }

    // Ground combat trusts explicit off-mount HUD even when game flight-key hints stay stuck on screen.
    public static bool CanRunGroundCombatAction(bool? mountHudVisible, bool sceneFlying, bool isCombatPhase) =>
        mountHudVisible == false && (isCombatPhase || !sceneFlying);

    // After dismounting or landing, ignore a stuck flight-key HUD until mount icons confirm real airborne takeoff.
    public static bool IsEffectivelyFlyingForRecovery(bool sceneFlying, bool? mountHudVisible, bool dismountedOrLanded) =>
        sceneFlying && (!dismountedOrLanded || mountHudVisible != false);
}
