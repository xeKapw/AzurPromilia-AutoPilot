using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Base;
using Apap.Plugins.DailyChests;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void ChestHandoffBoundaryChecks(ChestHandoffOptions calOpts)
    {
        // Handoff camera fusion: Seed inherits transit steering, Turn integrates clamped mouse pixels, and a single +90deg glitch is rejected.
        var handoffCourse = new MouseCourse();
        handoffCourse.Seed(126.0, 1000);
        int turnPx1 = Geometry.TurnPixels(125.8, 4.0);
        handoffCourse.Turn(turnPx1, 4.0);
        double expectedAfter1 = 126.0 + turnPx1 / 4.0;
        double? afterTurn = handoffCourse.Observe(null, null, null, 1300, stationaryFlight: true);
        Check(afterTurn is { } tDeg && Math.Abs(Geometry.Turn(tDeg, expectedAfter1)) < 0.1,
            "seeded MouseCourse integrates clamped handoff Turn pixels accurately without raw CameraDeg");
        int turnPx2 = Geometry.TurnPixels(Geometry.Turn(expectedAfter1, 251.8), 4.0);
        handoffCourse.Turn(turnPx2, 4.0);
        double? afterGlitch = handoffCourse.Observe(new Apap.Games.AzurPromilia.Vision.CameraBearing(341.0, 0.8, 0.9), null, null, 1500, stationaryFlight: true);
        Check(afterGlitch is { } gDeg && Math.Abs(Geometry.Turn(gDeg, 251.8)) < 1.0,
            "single +90deg conflicting camera reading is rejected instead of poisoning sweep bearing");
        double? afterAtlas = handoffCourse.Observe(new Apap.Games.AzurPromilia.Vision.CameraBearing(254.0, 0.8, 0.95), null, null, 1700, stationaryFlight: true);
        Check(afterAtlas is { } aDeg && Math.Abs(aDeg - 254.0) < 0.01 && handoffCourse.Source == "atlas",
            "agreeing reliable atlas bearing locks MouseCourse cleanly");

        // Grounded walk visual: reject opposite-hemisphere false detections at >=2m and allow close-range blind follow-up step.
        var walkPos = new WorldPoint(0, 0);
        var walkChest = new WorldPoint(0, -4.0);
        var centerBox = new ChestDetectionBox(0.5, 0.65, 0.1, 0.1, 0.85);
        Check(!ChestFlightMath.MatchesWalkBearing(walkPos, walkChest, 180.0, centerBox, calOpts),
            "grounded walk rejects false detection in opposite hemisphere at 4m");
        Check(ChestFlightMath.MatchesWalkBearing(walkPos, walkChest, 20.0, centerBox, calOpts),
            "grounded walk accepts chest detection in target hemisphere");
        Check(ChestFlightMath.MatchesWalkBearing(walkPos, new WorldPoint(0, -1.5), 180.0, centerBox, calOpts),
            "grounded walk exempts close range (<2m) from bearing rejection");
        var blindFollow = ChestFlightMath.PlanWalkVisual(null, 0, visualSteps: 1, aimTurns: 0, calOpts, blindSteps: 0, distanceMeters: 2.2);
        Check(blindFollow is { Action: "blind_forward", DurationMs: 220 },
            "grounded walk takes one close-range follow step if chest occludes right after visual approach");
        var noSecondBlind = ChestFlightMath.PlanWalkVisual(null, 0, visualSteps: 1, aimTurns: 0, calOpts, blindSteps: 1, distanceMeters: 2.2);
        Check(noSecondBlind.Action == "turn",
            "grounded walk limits blind follow-up to WalkVisualBlindFollowMaxSteps");
        var farBox = new ChestDetectionBox(0.46, 0.48, 0.08, 0.1, 0.88);
        var closeBox = new ChestDetectionBox(0.50, 0.80, 0.10, 0.12, 0.90);
        var normalFarStep = ChestFlightMath.PlanWalkVisual(farBox, 0, visualSteps: 0, aimTurns: 0, calOpts);
        var backoffFarStep = ChestFlightMath.PlanWalkVisual(farBox, 0, visualSteps: 0, aimTurns: 0, calOpts, afterBackoff: true);
        var backoffCloseStep = ChestFlightMath.PlanWalkVisual(closeBox, 0, visualSteps: 0, aimTurns: 0, calOpts, afterBackoff: true);
        var backoffSecondStep = ChestFlightMath.PlanWalkVisual(farBox, 0, visualSteps: 1, aimTurns: 0, calOpts, afterBackoff: true);
        Check(normalFarStep is { Action: "forward", DurationMs: <= 450 } &&
              backoffFarStep is { Action: "forward", DurationMs: > 700 and <= 780 } &&
              backoffCloseStep is { Action: "forward", DurationMs: < 300 } &&
              backoffSecondStep is { Action: "forward", DurationMs: <= 450 },
            "backoff visual reopen boosts first far forward W step to clear turn-around and backup gap without overshooting close or follow-up steps");
        Check(ChestFlightMath.IsAboveBottomHud(new ChestDetectionBox(0.57, 0.61, 0.08, 0.1, 0.90), 0.87),
            "normal in-world chest above bottom HUD passes filter");
        Check(!ChestFlightMath.IsAboveBottomHud(new ChestDetectionBox(0.12, 0.92, 0.04, 0.05, 0.77), 0.87),
            "bottom-left/bottom-right HUD icon false positive at y=0.92 is filtered out");

        // Turn-budget scaling for APAP learned TurnCalibration (460 px clamp) and bearing-cap fallback boundaries.
        Check(ChestFlightMath.EffectiveTurnBudget(2, 90.0, 3.2, maxCap: 8) == 2,
            "default 3.2 ppd preserves base sweep turn limit");
        Check(ChestFlightMath.EffectiveTurnBudget(6, 180.0, 3.2, maxCap: 12) == 6,
            "default 3.2 ppd preserves initial sweep turn limit");
        Check(ChestFlightMath.EffectiveTurnBudget(2, 90.0, 19.1, maxCap: 8) == 5,
            "high learned 19.1 ppd scales 90deg sweep budget to cover 460px per-turn clamp");
        Check(ChestFlightMath.EffectiveTurnBudget(6, 180.0, 19.1, maxCap: 12) == 9,
            "high learned 19.1 ppd scales initial 180deg sweep budget");
        Check(ChestFlightMath.EffectiveTurnBudget(2, 90.0, 80.0, maxCap: 8) == 8,
            "extreme 80 ppd stays bounded by maxCap");
        Check(ChestFlightMath.EffectiveTurnBudget(2, 90.0, double.NaN, maxCap: 8) == 2 &&
              ChestFlightMath.EffectiveTurnBudget(2, 90.0, 0.0, maxCap: 8) == 2,
            "invalid ppd falls back safely to base turn limit");
        Check(ChestFlightMath.CanDashAfterBearingTurnCap(-6.0, 12.0) &&
              !ChestFlightMath.CanDashAfterBearingTurnCap(22.0, 12.0) &&
              !ChestFlightMath.CanDashAfterBearingTurnCap(double.NaN, 12.0),
            "bearing turn-cap fallback allows small residual offset and rejects large or invalid offsets");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 2800, 2000, false, 7500, 3.6, 3.5, 2500, dashed: false) &&
              ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 2800, 2000, false, 7500, 3.6, 3.5, 2500, dashed: true) &&
              ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 2100, 2000, true, 7500, 3.6, 3.5, 2500, dashed: false),
            "non-dashed viewpoint F waits full prompt-gone window while dashed overshoot and still-visible F keep fast fallback");
        Check(calOpts.NudgeSettleMs >= 300, "WASD nudge settle leaves time for single-frame F prompt to appear before next step");
        Check(calOpts.TapMs == 60 && calOpts.WalkInteractTapMs == 90,
            "walking-stage interact tap uses 90ms while airborne/other taps stay at 60ms");
        Check(TakeoffTiming.TapMs == 50 && TakeoffTiming.IntervalMs == 170 &&
            TakeoffTiming.HoldMs == 500 && TakeoffTiming.TotalMs == 840 && calOpts.TouchdownRetryHoldMs == 650,
            "chest relaunch shares the route timing while a single touchdown retry keeps its own hold");
        (calOpts with { LaunchTimeoutMs = TakeoffTiming.TotalMs + 1 }).Validate();
        bool rejectsShortLaunch = false;
        try { (calOpts with { LaunchTimeoutMs = TakeoffTiming.TotalMs }).Validate(); }
        catch (DataError) { rejectsShortLaunch = true; }
        Check(rejectsShortLaunch, "launch timeout must leave time to observe the completed jump sequence");

        // CapCruiseToViewpoint prevents overhead sky structures (e.g. Felis City airship) from forcing sky-high climbs.
        const string airshipJson = """
            {
              "map_id":"felis",
              "teleports":[{"name":"tp-city","map_unit_x":0,"map_unit_y":0,"elevation_meters":246.7}],
              "overrides":[
                {"chest_id":"c-plaza","viewpoint_override_map_xy":[20,0],"viewpoint_altitude_above_chest_meters":1.6,
                 "exit_policy":"SegmentEndTeleport","preferred_teleport":"tp-city","solo_segment":true,"cap_cruise_to_viewpoint":true}
              ],
              "chests":[{"id":"c-plaza","source_id":2,"map_id":"felis","world_x":0,"height_y":272.15,"world_z":0,"map_unit_x":25,"map_unit_y":0}]
            }
            """;
        var (airCfg, airOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(airshipJson);
        int agw = 40;
        var airAtlas = new AtlasInfo("felis", "1", 80, 80, 1.0);
        byte[] aTags = new byte[agw * agw];
        ushort[] aGq = new ushort[agw * agw];
        ushort[] aOq = new ushort[agw * agw];
        Array.Fill(aGq, (ushort)2500);
        Array.Fill(aOq, (ushort)4750); // 475m overhead airship
        var airMesh = NavMeshPack.Parse("felis", BuildSyntheticApnv(101, (ushort)agw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, aTags, aGq, aOq, []), 1.0, 0, 0);
        var airSeg = new ChestRoutePlanner([airCfg], airOpt).BuildSegments("felis", airAtlas, airMesh, []).Single();
        Check(airSeg.Route.Points[0].AltitudeSeconds is > 2.2 and < 2.8 &&
              airSeg.Route.Points[1].AltitudeSeconds is < -0.25 and > -0.50,
            "cap_cruise_to_viewpoint climbs to viewpoint + clearance to clear railings without climbing to 475m airship");

        // Option A: Stationary heading hold across high-PPD multi-turn sweeps in minimap-icon blind zones and blind-sweep unwind.
        const double highPpd = 23.61;
        double tracked = ChestFlightMath.NormalizeHeading(190.0);
        var blindCourse = new MouseCourse();
        blindCourse.Seed(tracked, 1000);
        long tMs = 1550; // after 500ms SettleMs
        for (int i = 0; i < 9; i++)
        {
            double yaw = Geometry.Turn(tracked, 2.5);
            int px = Geometry.TurnPixels(yaw, highPpd);
            blindCourse.Turn(px, highPpd);
            tracked = ChestFlightMath.AdvanceHeading(tracked, px, highPpd);
            tMs += 350;
            double? obs = blindCourse.Observe(null, null, null, tMs, stationaryFlight: true);
            if (!obs.HasValue && ChestFlightMath.CanHoldStationaryHeading(1000, tMs, calOpts.StationaryHeadingHoldMs))
            {
                blindCourse.Seed(tracked, tMs);
                obs = tracked;
            }
            Check(obs.HasValue, $"stationary heading stays alive at turn {i + 1} despite >2500ms minimap blind zone");
        }
        Check(Math.Abs(Geometry.Turn(tracked, 2.5)) <= 1.0,
            "9 high-PPD clamped turns from 190deg reach 2.5deg accurately when stationary heading is preserved");
        Check(ChestFlightMath.CanHoldStationaryHeading(1000, 16000, 15000) &&
              !ChestFlightMath.CanHoldStationaryHeading(1000, 16001, 15000) &&
              !ChestFlightMath.CanHoldStationaryHeading(0, 1000, 15000),
            "stationary heading hold respects configured upper time bound");
        Check(Math.Abs(ChestFlightMath.BlindUnwindResidual(45.0, 12.0) - 45.0) < 0.01 &&
              Math.Abs(ChestFlightMath.BlindUnwindResidual(250.0, 12.0) - (-110.0)) < 0.01 &&
              ChestFlightMath.BlindUnwindResidual(-11.0, 12.0) == 0.0 &&
              ChestFlightMath.BlindUnwindResidual(double.NaN, 12.0) == 0.0,
            "blind sweep unwind computes shortest residual outside tolerance and stops inside tolerance");

        // Mimic combat guards: 2s pure-HP-bar anti-wild-mob search, 4s periodic front-alignment (TurnYaw + W), and 8s lost timeout.
        var combatSpec = new ChestCheckpointSpec(
            WaypointIndex: 0,
            WaypointId: "wp-0",
            ChestId: "c-mimic",
            SourceId: 100701,
            MapId: "sprout-valley",
            ChestPosition: new ChestPoint3D(0, 0, 10),
            ViewpointPosition: new WorldPoint(0, 0));
        var combatCtx = new ChestCheckpointContext("sprout-valley", "seg-1", "r-1", 0, "wp-0", "c-mimic", new WorldPoint(0, 0), 0.0);
        var combatPolicy = new ChestCheckpointPolicy();
        var wildHp = new ChestDetectionBox(0.5, 0.35, 0.1, 0.02, 0.9);
        var realMimic = new ChestDetectionBox(0.5, 0.42, 0.12, 0.14, 0.88);
        var fSnap = new ChestPerceptionSnapshot(1, 1000, 3840, 2160, true, false, false, null, null, [], new RewardEvidence());

        // 1) Pure HP bar tolerates occlusion up to the 8s check (no 4s interruption), then searches if no >=50% mimic; wild HP bar never resets 8s + 5s abort.
        combatPolicy.Begin(combatSpec, 1000);
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.4 }, fSnap with { FrameSequence = 2, CapturedMs = 1400, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }).Note == "combat_opening_face_w" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 3, CapturedMs = 1500, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.7 }, fSnap with { FrameSequence = 4, CapturedMs = 1700, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] }).Intent == ChestIntent.CastSkillE &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 4.6 }, fSnap with { FrameSequence = 5, CapturedMs = 5600, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.3 }, fSnap with { FrameSequence = 6, CapturedMs = 9300, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb,
            "pure HP bar under 8s keeps attacking smoothly without stopping at 4s");
        var check8sSearch = combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 7, CapturedMs = 9600, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] });
        Check(check8sSearch.Intent == ChestIntent.TurnYaw && check8sSearch.Note == "combat_search_turn",
            "at 8s check without a >=50% real mimic, combat stops chasing HP bar and enters visual search");
        var hpOnlyBlind = combatPolicy.Step(combatCtx with { ElapsedSeconds = 16.7 }, fSnap with { FrameSequence = 8, CapturedMs = 17700, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] });
        var hpOnlyBlindKeep = combatPolicy.Step(combatCtx with { ElapsedSeconds = 20.5 }, fSnap with { FrameSequence = 9, CapturedMs = 21500, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] });
        var hpOnlyAbort = combatPolicy.Step(combatCtx with { ElapsedSeconds = 21.8 }, fSnap with { FrameSequence = 10, CapturedMs = 22800, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] });
        Check(hpOnlyBlind is { Intent: ChestIntent.AttackLmb, Note: "combat_lost_blind_attack" } &&
              hpOnlyBlindKeep is { Intent: ChestIntent.AttackLmb, Note: "combat_lost_blind_attack" } &&
              hpOnlyAbort.Intent == ChestIntent.Finish && hpOnlyAbort.Outcome?.Reason == "combat_target_lost_timeout",
            "wild-mob HP bar never resets the 8s search or 5s blind-attack abort");

        // 2) Re-acquiring real mimic after 8s check search aligns camera + taps W before resuming attack.
        combatPolicy.Begin(combatSpec, 15000);
        var offCenterMimic = realMimic with { CenterX = 0.82 };
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 10, CapturedMs = 15100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.4 }, fSnap with { FrameSequence = 11, CapturedMs = 15400, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }).Note == "combat_opening_face_w" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 12, CapturedMs = 15500, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 13, CapturedMs = 23600, InteractPromptVisible = false, BestMimic = null, EnemyHpBars = [wildHp] }).Note == "combat_search_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.9 }, fSnap with { FrameSequence = 14, CapturedMs = 23900, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] }).Note == "combat_realign_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.1 }, fSnap with { FrameSequence = 15, CapturedMs = 24100, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }).Note == "combat_realign_face_w" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.3 }, fSnap with { FrameSequence = 16, CapturedMs = 24300, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }).Intent == ChestIntent.CastSkillE,
            "re-acquiring real mimic after 8s search centers camera, taps W, and resumes combat");

        // 3) High-confidence off-center mimic aligns to front + taps W ONCE before opening attack; thereafter keeps auto-aim until 8s realign.
        combatPolicy.Begin(combatSpec, 20000);
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 20, CapturedMs = 20100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.3 }, fSnap with { FrameSequence = 21, CapturedMs = 20300, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] }) is { Intent: ChestIntent.TurnYaw, Note: "combat_opening_align_turn", YawDeltaDeg: > 0 } &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.4 }, fSnap with { FrameSequence = 22, CapturedMs = 20400, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] }) is { Intent: ChestIntent.NudgeWasd, NudgeKey: "W", Note: "combat_opening_face_w" } &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 23, CapturedMs = 20500, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.7 }, fSnap with { FrameSequence = 24, CapturedMs = 20700, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] }).Intent == ChestIntent.CastSkillE &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.3 }, fSnap with { FrameSequence = 25, CapturedMs = 28300, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb,
            "opening align turns off-center high-confidence mimic to front and taps W once, then auto-aims without constant realign");
        var realignTurn = combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 26, CapturedMs = 28600, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] });
        var realignW = combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.8 }, fSnap with { FrameSequence = 27, CapturedMs = 28800, InteractPromptVisible = false, BestMimic = realMimic, EnemyHpBars = [wildHp] });
        var resumeAttack = combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.0 }, fSnap with { FrameSequence = 28, CapturedMs = 29000, InteractPromptVisible = false, BestMimic = offCenterMimic, EnemyHpBars = [wildHp] });
        Check(realignTurn is { Intent: ChestIntent.TurnYaw, Note: "combat_realign_turn", YawDeltaDeg: > 0 } &&
              realignW is { Intent: ChestIntent.NudgeWasd, NudgeKey: "W", Note: "combat_realign_face_w" } &&
              resumeAttack.Intent == ChestIntent.CastSkillE,
            "at 8s without reward, combat turns to center mimic, taps W to face it, and resumes attacking");

        // 4) Combat-only 0.50 mimic threshold sustains 8s verification without lowering 0.65 trigger threshold.
        combatPolicy.Begin(combatSpec, 25000);
        var midMimic = new ChestDetectionBox(0.65, 0.74, 0.09, 0.18, 0.59);
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 30, CapturedMs = 25100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 31, CapturedMs = 25500, InteractPromptVisible = false, CombatMimic = midMimic }).Intent == ChestIntent.WaitNextFrame &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.7 }, fSnap with { FrameSequence = 32, CapturedMs = 25700, InteractPromptVisible = false, CombatMimic = midMimic }).Intent == ChestIntent.WaitNextFrame,
            "sub-0.65 CombatMimic never triggers combat entry on its own");
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.9 }, fSnap with { FrameSequence = 33, CapturedMs = 25900, InteractPromptVisible = false, EnemyHpBars = [wildHp], CombatMimic = midMimic }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.0 }, fSnap with { FrameSequence = 34, CapturedMs = 34000, InteractPromptVisible = false, EnemyHpBars = [wildHp], CombatMimic = midMimic }).Note == "combat_realign_face_w" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.2 }, fSnap with { FrameSequence = 35, CapturedMs = 34200, InteractPromptVisible = false, EnemyHpBars = [wildHp], CombatMimic = midMimic }).Intent == ChestIntent.CastSkillE,
            "once in combat, >=0.50 CombatMimic passes the 8s check and resumes skill/attack");

        // 5) Re-acquiring a close-up mimic in the wide front zone (x=0.65) skips extra turn and unlocks attacks immediately;
        //    turning once for an edge mimic (x=0.82) that then gets body-occluded still unlocks auto-aim instead of spinning away.
        combatPolicy.Begin(combatSpec, 30000);
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 40, CapturedMs = 30100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 41, CapturedMs = 30500, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 42, CapturedMs = 38600, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Note == "combat_search_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.9 }, fSnap with { FrameSequence = 43, CapturedMs = 38900, InteractPromptVisible = false, EnemyHpBars = [wildHp], CombatMimic = midMimic }).Note == "combat_realign_face_w" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.1 }, fSnap with { FrameSequence = 44, CapturedMs = 39100, InteractPromptVisible = false, EnemyHpBars = [wildHp], CombatMimic = midMimic }).Intent == ChestIntent.CastSkillE,
            "re-acquiring close-up mimic at x=0.65 taps W immediately and resumes skill/attack without turn deadlock");

        combatPolicy.Begin(combatSpec, 35000);
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 50, CapturedMs = 35100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 51, CapturedMs = 35500, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 52, CapturedMs = 43600, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Note == "combat_search_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.9 }, fSnap with { FrameSequence = 53, CapturedMs = 43900, InteractPromptVisible = false, EnemyHpBars = [wildHp], BestMimic = offCenterMimic }).Note == "combat_realign_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 9.1 }, fSnap with { FrameSequence = 54, CapturedMs = 44100, InteractPromptVisible = false, EnemyHpBars = [wildHp], BestMimic = null }).Intent == ChestIntent.CastSkillE,
            "brief body occlusion right after a realign turn unlocks auto-aim attack instead of looping 60deg search");

        // 6) During 5s post-8s blind LMB magnetism: re-spotting a >=50% mimic realigns + taps W and restarts fresh 8s cycle; reward finishes immediately.
        combatPolicy.Begin(combatSpec, 40000);
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 60, CapturedMs = 40100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 61, CapturedMs = 40500, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 62, CapturedMs = 48600, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Note == "combat_search_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 16.7 }, fSnap with { FrameSequence = 63, CapturedMs = 56700, InteractPromptVisible = false, EnemyHpBars = [] }).Note == "combat_lost_blind_attack" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 18.0 }, fSnap with { FrameSequence = 64, CapturedMs = 58000, InteractPromptVisible = false, CombatMimic = offCenterMimic with { Confidence = 0.58 }, EnemyHpBars = [wildHp] }).Note == "combat_realign_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 18.2 }, fSnap with { FrameSequence = 65, CapturedMs = 58200, InteractPromptVisible = false, CombatMimic = midMimic, EnemyHpBars = [wildHp] }).Note == "combat_realign_face_w" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 18.4 }, fSnap with { FrameSequence = 66, CapturedMs = 58400, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Intent == ChestIntent.CastSkillE &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 26.0 }, fSnap with { FrameSequence = 67, CapturedMs = 66000, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 26.4 }, fSnap with { FrameSequence = 68, CapturedMs = 66400, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Note == "combat_search_turn",
            "re-spotting a >=50% mimic during 5s blind LMB realigns, taps W, and restarts a fresh 8s combat cycle");

        combatPolicy.Begin(combatSpec, 50000);
        var blindReward = new RewardEvidence(RewardKind.Yuni, YuniAmount: 240, ConfirmedAtMs: 67500, EvidenceSource: "4k");
        Check(combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.1 }, fSnap with { FrameSequence = 70, CapturedMs = 50100 }).Intent == ChestIntent.PressF &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 0.5 }, fSnap with { FrameSequence = 71, CapturedMs = 50500, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Intent == ChestIntent.AttackLmb &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 8.6 }, fSnap with { FrameSequence = 72, CapturedMs = 58600, InteractPromptVisible = false, EnemyHpBars = [wildHp] }).Note == "combat_search_turn" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 16.7 }, fSnap with { FrameSequence = 73, CapturedMs = 66700, InteractPromptVisible = false, EnemyHpBars = [] }).Note == "combat_lost_blind_attack" &&
              combatPolicy.Step(combatCtx with { ElapsedSeconds = 17.6 }, fSnap with { FrameSequence = 74, CapturedMs = 67600, InteractPromptVisible = false, EnemyHpBars = [], Reward = blindReward }).Outcome is { Status: ChestOutcomeStatus.CollectedMimic, Reason: "reward_confirmed" },
            "reward during 5s blind LMB finishes mimic checkpoint immediately");

        // 7) Per-chest allow_walk_dismount tri-state override parses cleanly and propagates into planned checkpoints.
        const string walkDismountJson = """
            {
              "map_id":"felis",
              "teleports":[{"name":"tp-0","map_unit_x":0,"map_unit_y":0,"elevation_meters":100}],
              "overrides":[
                {"chest_id":"c-forbid","allow_walk_dismount":false},
                {"chest_id":"c-allow","allow_walk_dismount":true}
              ],
              "chests":[
                {"id":"c-forbid","source_id":1,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":15,"map_unit_y":0},
                {"id":"c-allow","source_id":2,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":30,"map_unit_y":0},
                {"id":"c-default","source_id":3,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":45,"map_unit_y":0}
              ]
            }
            """;
        var (wdCfg, wdOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(walkDismountJson);
        var wdAtlas = new AtlasInfo("felis", "1", 400, 400, 1, HasImage: true);
        var wdSeg = new ChestRoutePlanner([wdCfg], wdOpt).BuildSegments("felis", wdAtlas, null, []).Single();
        var wdMap = wdSeg.CheckpointsByWaypointIndex.Values.ToDictionary(cp => cp.ChestId, cp => cp.AllowWalkDismount);
        Check(wdMap["c-forbid"] == false && wdMap["c-allow"] == true && wdMap["c-default"] == null,
            "allow_walk_dismount tri-state override propagates false/true/null to checkpoints");
        bool badWalkDismount = false;
        try { ChestCoordinateTransform.ParseMapPlanConfigJson(walkDismountJson.Replace("false", "\"bad\"")); }
        catch (DataError) { badWalkDismount = true; }
        Check(badWalkDismount, "non-boolean allow_walk_dismount rejects invalid catalog");
    }
}
