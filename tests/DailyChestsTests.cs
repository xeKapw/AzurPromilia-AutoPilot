using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Plugins.DailyChests;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void DailyChestsLogic()
    {
        BossEscapeChecks();
        AmountChecks();
        DailyChestsLedgerChecks();
        DailyChestsPolicyChecks();
        DailyChestsPlannerChecks();
        CaveChainChecks();
    }

    private static void CaveChainChecks()
    {
        const string json = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"high","map_unit_x":-45,"map_unit_y":0,"elevation_meters":205},
                {"name":"flat","map_unit_x":-100,"map_unit_y":0,"elevation_meters":131.5}
              ],
              "chests":[
                {"id":"b","source_id":2,"world_x":0,"height_y":104.971,"world_z":0,"map_unit_x":105,"map_unit_y":0},
                {"id":"a","source_id":1,"world_x":0,"height_y":106.876,"world_z":0,"map_unit_x":25,"map_unit_y":0}
              ],
              "cave_chains":[{"id":"cave","entry_map_xy":[-50,0],"steps":[
                {"chest_id":"a","viewpoint_map_xy":[20,0],"viewpoint_altitude_above_chest_meters":2.2},
                {"chest_id":"b","before_transit_map_xy":[[70,-10]],"viewpoint_map_xy":[100,0],
                 "viewpoint_altitude_above_chest_meters":2.2}
              ]}]
            }
            """;
        var (config, _) = ChestCoordinateTransform.ParseMapPlanConfigJson(json);
        var cave = config.CaveChains!.Single();
        Check(cave is { TouchdownResetHoldMs: 1600, TouchdownResetLiftMeters: 1.8, EntryElevationMeters: null },
            "entry defaults preserved");
        var options = new ChestPlannerOptions(AscendMetersPerSecond: 8.74, DescendMetersPerSecond: 8.72,
            AscendDeadSeconds: .34, DescendDeadSeconds: .36, MaxChestsPerSegment: 1, MaxDirectLegMeters: 12);
        var planner = new ChestRoutePlanner([config], options);
        var atlas = new AtlasInfo(config.MapId, "1", 400, 400, 1, HasImage: true);
        const int w = 40;
        var ground = Enumerable.Repeat((ushort)1315, w * w).ToArray();
        var roof = Enumerable.Repeat(ushort.MaxValue, w * w).ToArray();
        for (int i = 0; i < roof.Length; i++)
            if (i % w >= w / 2) roof[i] = 2000;
        var bytes = BuildSyntheticApnv(100, w, 10f, -200f, -200f, 0f, .1f, 0f, .1f, new byte[w * w], ground, roof, []);
        var mesh = NavMeshPack.Parse(config.MapId, bytes, 1, 0, 0);
        var segment = planner.BuildSegments(config.MapId, atlas, mesh, []).Single();
        var points = segment.Route.Points;
        var stops = segment.CheckpointsByWaypointIndex;
        var reset = segment.TouchdownResetsByWaypointIndex![1];
        Check(points.Length == 5 && points[0].Teleport == new WorldPoint(100, 200) &&
            points[1].Position == new WorldPoint(150, 200) && points[1].Kind == WaypointKind.Stop,
            "lower 3D time wins over nearer high anchor");
        Check(mesh.TryObstacleHeight(atlas, points[2].Position, out float h) && Math.Abs(h - 200) < .01 &&
            points.Skip(2).All(p => p.AltitudeSeconds <= 0), "no climbs into 200m cave ceiling");
        Check(reset is { HoldMs: 1600, LiftMs: 550 }, "short lift includes startup even below outdoor minimum");
        Close(reset.PostResetAltitudeMeters, 133.3, "ground sampled at entry plus calibrated lift");
        Check(stops.Count == 2 && stops[2] is { ChestId: "a", ExitPolicy: ChestExitPolicy.InPlaceTakeoff } &&
            stops[4] is { ChestId: "b", ExitPolicy: ChestExitPolicy.SegmentEndTeleport }, "fixed order and exit");
        Close(points[2].AltitudeSeconds, -3.14, "24.224m drop with dead time");
        Check(points[3].Kind == WaypointKind.Pass && points[3].Position == new WorldPoint(270, 210) &&
            points[3].AltitudeSeconds == 0, "level indoor turn");
        Close(points[4].AltitudeSeconds, -.58, "1.905m correction survives outdoor threshold");
        double Arrival(PlannedChestSegment leg, int i) =>
            CaveTouchdownResetSpec.ArrivalZ(leg, i, options) ?? double.NaN;
        Close(Arrival(segment, 2), 109.0584, "arrival from reset, not takeoff");
        Close(Arrival(segment, 4), 107.14, "second arrival includes both rounded holds");
        var handoff = new ChestHandoffOptions { Flight = options, LaunchLiftMeters = 8 };
        foreach (var (index, stop) in stops)
        {
            double target = stop.ChestPosition.Z + stop.ViewpointAltitudeAboveChestMeters;
            Check(ChestFlightMath.VerticalHoldMs(target - Arrival(segment, index), handoff) == 0,
                "rounding never requests an upward correction at these cave stops");
        }
        var multiple = segment with { TouchdownResetsByWaypointIndex = new Dictionary<int, CaveTouchdownResetSpec>
            { [3] = reset with { PostResetAltitudeMeters = 111 }, [1] = reset } };
        Check(CaveTouchdownResetSpec.ArrivalZ(multiple, 1, options) == null, "strictly prior reset only");
        Close(Arrival(multiple, 4), 109.0816, "latest prior reset discards old holds");

        var resume = planner.BuildSegments(config.MapId, atlas, mesh, ["a"]).Single();
        var selectedCave = DailyChestSelection.ForRun(planner, atlas, mesh, [segment], segment.SegmentId, ["a"]).Single();
        Check(selectedCave.Route.Points.SequenceEqual(resume.Route.Points) &&
            selectedCave.TouchdownResetsByWaypointIndex![1] == reset &&
            DailyChestSelection.ChestIds(selectedCave).SequenceEqual(["b"]), "single cave job resumes through entry and turns");
        Check(DailyChestSelection.ForRun(planner, atlas, mesh, [segment], segment.SegmentId, ["a", "b"]).Count == 0,
            "fully collected cave job is empty");
        var recovery = planner.BuildRecoverySegment(config.MapId, atlas, mesh, points[0].Position, ["b"])!;
        foreach (var leg in new[] { resume, recovery })
        {
            Check(leg.CheckpointsByWaypointIndex.Single().Key == 4 && leg.TouchdownResetsByWaypointIndex![1] == reset &&
                leg.Route.Points.SequenceEqual(points.Select((p, i) => i == 2 ? p with { Kind = WaypointKind.Pass } : p)),
                "resume and recovery keep entry, descent and bends");
            Close(Arrival(leg, 4), 107.14, "completed first viewpoint retains descent");
        }
        var first = planner.BuildSegments(config.MapId, atlas, mesh, ["b"]).Single();
        Check(first.Route.Points.Length == 3 && first.CheckpointsByWaypointIndex[2].ExitPolicy == ChestExitPolicy.SegmentEndTeleport,
            "last outstanding chest exits cave");
        Check(planner.BuildSegments(config.MapId, atlas, null, ["a", "b"]).Count == 0, "complete cave needs no mesh");
        var explicitConfig = config with { CaveChains = [cave with { EntryElevationMeters = 131.5, TouchdownResetHoldMs = 0 }] };
        var noMesh = new ChestRoutePlanner([explicitConfig], options).BuildSegments(config.MapId, atlas, null, []).Single();
        Check(noMesh.TouchdownResetsByWaypointIndex![1] == reset with { HoldMs = 0 }, "explicit elevation and no descent");
        double SecondHold(double delta)
        {
            var higher = config.Chests[0] with { HeightY = config.Chests[1].HeightY + delta };
            var changed = explicitConfig with { Chests = [higher, config.Chests[1]] };
            var capped = new ChestRoutePlanner([changed], options with { MaxAltitudeCommandSeconds = 4 });
            return capped.BuildSegments(config.MapId, atlas, null, []).Single().Route.Points[4].AltitudeSeconds;
        }
        Close(SecondHold(.049), 0, "cave retains near-zero guard");
        Close(SecondHold(.874), .44, "small positive cave change includes ascend dead time");
        Close(SecondHold(-80), -4, "cave retains maximum duration");
        bool missingGround = false;
        try { planner.BuildSegments(config.MapId, atlas, null, []); }
        catch (DataError) { missingGround = true; }
        Check(missingGround, "missing entry elevation and unavailable mesh cannot fabricate a reset");
        foreach (var invalid in new[] { cave with { TouchdownResetHoldMs = -1 }, cave with { TouchdownResetHoldMs = 4001 },
            cave with { TouchdownResetLiftMeters = .49 }, cave with { TouchdownResetLiftMeters = 5.01 },
            cave with { Steps = [] }, cave with { EntryMapXY = [1] }, cave with { Steps = [cave.Steps[0], cave.Steps[0]] },
            cave with { Steps = [cave.Steps[0] with { ChestId = "missing" }] } })
        {
            bool rejected = false;
            try { _ = new ChestRoutePlanner([config with { CaveChains = [invalid] }], options); }
            catch (DataError) { rejected = true; }
            Check(rejected, "invalid cave rejected");
        }

        var sequence = new CaveTouchdownSequence(reset, 100);
        Check(sequence.Advance(100) == (-1600, false) && sequence.Advance(1999) == (0, false) &&
            sequence.Advance(2000) == (550, false) && sequence.Advance(2799) == (0, false) &&
            sequence.Advance(2800) == (0, true), "single bounded descent and both settles");
        var split = new CaveTouchdownSequence(new(4000, 2100, 133.3), 0);
        Check(split.Advance(0) == (-2000, false) && split.Advance(1999) == (0, false) &&
            split.Advance(2000) == (-2000, false) && split.Advance(4299) == (0, false) &&
            split.Advance(4300) == (2000, false) && split.Advance(6300) == (100, false) &&
            split.Advance(6650) == (0, true), "both directions split without intermediate settle");
        var skip = new CaveTouchdownSequence(reset with { HoldMs = 0 }, 0);
        Check(skip.Advance(0) == (0, false) && skip.Advance(300) == (550, false) &&
            skip.Advance(1100) == (0, true), "zero descent skips hold");
    }

    private static void BossEscapeChecks()
    {
        var options = new BossBarOptions();
        options.Validate();
        static BossBarReading Band(int w, int h, int x0, int x1, int y0, int y1, int gap = 0)
        {
            int stride = w * 4 + 12;
            byte[] pixels = new byte[h * stride];
            for (int x = x0; x < x1; x++)
            {
                if (gap > 0 && x % gap == 0) continue;
                for (int y = y0; y < y1; y++)
                {
                    int k = y * stride + x * 4;
                    pixels[k] = 90;
                    pixels[k + 1] = 110;
                    pixels[k + 2] = 220;
                }
            }
            return BossBarOptions.Default.Measure(pixels, w, h, stride);
        }
        var full = Band(3840, 2160, 1315, 2525, 187, 203);
        Check(full is { Hit: true, FillRatio: 1, MaxContiguousRunRatio: 1, AboveRedRatio: 0 }, "4K full boss bar");
        var quarter = Band(1920, 1080, 658, 809, 93, 102);
        Check(Band(2560, 1080, 978, 1129, 93, 102) == quarter, "1080p wide center shift");
        Check(Band(3440, 1440, 1317, 2123, 125, 135) == Band(2560, 1440, 877, 1683, 125, 135),
            "1440p wide center shift");
        Check(quarter.Hit && quarter.FillRatio == .25, "quarter health inclusive");
        Check(!Band(1920, 1080, 658, 808, 93, 102).Hit, "below quarter health");
        Check(!Band(1920, 1080, 658, 1262, 84, 102).Hit, "red flash above bar");
        Check(!Band(1920, 1080, 658, 1262, 93, 102, 50).Hit, "short fragmented red strips");
        Check(!Band(1920, 1080, 658, 1262, 400, 409).Hit, "ordinary overhead health ignored");
        Check(!Band(3440, 1440, 1317, 2123, 125, 131).Hit, "exactly sixty percent is not a column");
        Check(Band(3440, 1440, 1317, 2123, 125, 132).Hit, "ultrawide center and height scaling");
        Check(!options.Measure(new byte[4], 1, 1, 4).Hit, "no room for control strip");
        foreach (var invalid in new[] { options with { MinFill = double.NaN }, options with { ConfirmFrames = 1 },
            options with { MinRun = 0 }, options with { MaxAbove = 1 }, options with { Top = options.Bottom } })
        {
            bool rejected = false;
            try { invalid.Validate(); } catch (DataError) { rejected = true; }
            Check(rejected, "invalid boss threshold");
        }

        var guard = new BossEscapeGuard();
        bool Seen(long sequence, bool hit = true, long source = 1) => guard.Observe(source, sequence, hit, options);
        Check(!Seen(10) && !Seen(10) && Seen(11), "duplicate cannot confirm twice");
        guard.Reset();
        Check(!Seen(12) && !Seen(13, false) && !Seen(14), "miss clears consecutive hits");
        Check(!Seen(13) && !Seen(14, source: 2), "rollback and capture change break continuity");
        guard.Reset();
        Check(!Seen(15, source: 2) && Seen(18, source: 2), "waypoint reset and increasing sequence");
        var escape = BossEscapeGuard.Escape(1.25);
        Check(escape is { Finished: true, FlightRestored: false, RequireTeleportRecovery: true,
            Stage: HandoffStage.Complete, Outcome: { Status: ChestOutcomeStatus.Review, IsCollected: false,
                Reason: "boss_aggro_escape" } }, "boss abort bypasses launch and completion");
        var transit = BossEscapeGuard.Split(["a", "b", "c"], null);
        Check(transit.Skipped == "a" && transit.Remaining.SequenceEqual(["b", "c"]), "transit skips next target");
        var active = BossEscapeGuard.Split(["b", "c", "b"], "b");
        Check(active.Skipped == "b" && active.Remaining.SequenceEqual(["c"]), "handoff excludes incident");
        Check(BossEscapeGuard.Split(["last"], "last").Remaining.Count == 0 && escape.RequireTeleportRecovery,
            "last target still requires escape");
    }

    private static void DailyChestsLedgerChecks()
    {
        var ledger = new DailyChestLedger();
        var beforeReset = new DateTimeOffset(2026, 12, 19, 3, 59, 59, TimeSpan.FromHours(8));
        var atReset = new DateTimeOffset(2026, 12, 19, 4, 0, 0, TimeSpan.FromHours(8));
        var cyclePrev = ledger.ResolveCycleDate(beforeReset);
        var cycleCurr = ledger.ResolveCycleDate(atReset);
        Check(cyclePrev == new DateOnly(2026, 12, 18), "beijing 03:59:59 belongs to previous game day");
        Check(cycleCurr == new DateOnly(2026, 12, 19), "beijing 04:00:00 starts new game day");

        // Sub-threshold (< 200) Yuni MUST be rejected from recording as collected.
        bool rejectedLowYuni = false;
        try
        {
            var bad = new ChestOutcome(
                ChestOutcomeStatus.CollectedNormal,
                RecoveryHint.InPlaceMounted,
                Reward: new RewardEvidence(RewardKind.Yuni, YuniAmount: 199, ConfirmedAtMs: 1000),
                MinSingleYuniChecked: 200);
            ledger.RecordOutcome("chest-100-100701", cycleCurr, bad, atReset);
        }
        catch (DataError)
        {
            rejectedLowYuni = true;
        }
        Check(rejectedLowYuni, "sub-200 yuni cannot be recorded as collected");

        // Review and Cancelled are NOT completed; CollectedNormal and Empty ARE completed.
        ledger.RecordOutcome("chest-100-100701", cycleCurr,
            new ChestOutcome(ChestOutcomeStatus.Review, RecoveryHint.NearPointMounted, "timeout") { Detected = true }, atReset);
        Check(ledger.GetEntry("chest-100-100701", cycleCurr)?.Unopened == true, "detected without reward is red");
        Check(!ledger.IsCompletedForCycle("chest-100-100701", cycleCurr), "review outcome remains resumable");

        var validReward = new RewardEvidence(RewardKind.Yuni, YuniAmount: 240, ConfirmedAtMs: 2000, EvidenceSource: "4k");
        ledger.RecordOutcome("chest-100-100701", cycleCurr,
            new ChestOutcome(ChestOutcomeStatus.CollectedNormal, RecoveryHint.InPlaceMounted, "ok", validReward, 4.2, false, 200),
            atReset.AddSeconds(10));
        Check(ledger.IsCompletedForCycle("chest-100-100701", cycleCurr), "collected normal marks chest completed");
        Check(!ledger.IsCompletedForCycle("chest-100-100701", cyclePrev), "completion isolated per daily cycle");

        // Collected status cannot be downgraded to Empty/Review in the same cycle.
        ledger.RecordOutcome("chest-100-100701", cycleCurr,
            new ChestOutcome(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "revisit"), atReset.AddSeconds(30));
        var entry = ledger.GetEntry("chest-100-100701", cycleCurr);
        Check(entry is { Status: ChestOutcomeStatus.CollectedNormal, Attempts: 3, Unopened: false }, "reward clears red and resists downgrade");

        // Round-trip JSON export/import and corrupt JSON rejection.
        string json = ledger.ExportJson(cycleCurr);
        var restored = new DailyChestLedger();
        bool wrongCycle = false;
        try { restored.ImportJson(json, cyclePrev); }
        catch (DataError) { wrongCycle = true; }
        Check(wrongCycle && restored.CompletedChestIds(cycleCurr).Count == 0, "reject another day's ledger before merging");
        restored.ImportJson(json, cycleCurr);
        Check(restored.IsCompletedForCycle("chest-100-100701", cycleCurr), "ledger snapshot round-trips");
        var empty = new ChestOutcome(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "empty");
        var views = new ChestViewSet(Guid.NewGuid(), 2);
        restored.RecordOutcome("other", cycleCurr, empty with { Views = views }, atReset);
        Check(restored.GetEntry("other", cycleCurr)?.Unopened == false, "photos alone are not evidence of a chest");
        restored.RecordOutcome("chest-100-100701", cyclePrev, empty, atReset.AddDays(-1));
        long beforeClear = restored.Revision;
        Check(restored.CompletedChestIds(cycleCurr, collectedOnly: true).SequenceEqual(["chest-100-100701"]) &&
            restored.CompletedChestIds(cyclePrev, collectedOnly: true).Count == 0 &&
            DailyChestLedger.IsCollectedStatus(ChestOutcomeStatus.CollectedMimic), "only actual rewards mark daily map pins");
        Check(restored.ClearChests(cycleCurr, ["chest-100-100701", "missing", "chest-100-100701"]) == 1,
            "partial reset counts each existing chest once");
        Check(restored.Revision > beforeClear && restored.CompletedChestIds(cycleCurr, collectedOnly: true).Count == 0,
            "clearing a route invalidates pickup pins");
        var saved = new DailyChestLedger();
        saved.ImportJson(restored.ExportJson(cycleCurr));
        Check(saved.GetEntry("other", cycleCurr)?.Views == views && saved.HasViews(cycleCurr, views.Id) &&
            !saved.HasViews(cyclePrev, views.Id), "chest views round-trip with their own point and day");
        saved.RecordOutcome("other", cycleCurr, empty, atReset.AddMinutes(1));
        Check(!saved.HasViews(cycleCurr, views.Id), "a new sweep cannot reuse another attempt's pictures");
        Check(saved.CompletedChestIds(cycleCurr).SequenceEqual(["other"]) &&
            restored.IsCompletedForCycle("chest-100-100701", cyclePrev), "partial reset preserves other segments and cycles");
        Check(restored.ClearChests(cycleCurr.AddDays(1), ["other"]) == 0, "absent cycle stays empty");

        bool rejectedCorrupt = false;
        try { restored.ImportJson("{corrupt"); }
        catch (DataError) { rejectedCorrupt = true; }
        Check(rejectedCorrupt, "corrupt ledger JSON throws DataError");
    }

    private static void DailyChestsPolicyChecks()
    {
        var spec = new ChestCheckpointSpec(
            WaypointIndex: 1,
            WaypointId: "seg1-vp-100701",
            ChestId: "chest-100-100701",
            SourceId: 100701,
            MapId: "sprout-valley",
            ChestPosition: new ChestPoint3D(500, 500, 100),
            ViewpointPosition: new WorldPoint(494, 500));

        // 1) Frozen frames never confirm EMPTY.
        var policy = new ChestCheckpointPolicy();
        policy.Begin(spec, 1000);
        var ctx0 = new ChestCheckpointContext("sprout-valley", "seg1", "seg1", 1, spec.WaypointId, spec.ChestId, spec.ViewpointPosition, 0.2);
        var snap1 = new ChestPerceptionSnapshot(10, 1200, 3840, 2160, false, true, true, null, null, [], new RewardEvidence());
        Check(policy.Step(ctx0, snap1).Intent == ChestIntent.WaitNextFrame, "first scan frame waits");

        var ctxLate = ctx0 with { ElapsedSeconds = 3.0 };
        var frozen = snap1 with { FrameSequence = 10, CapturedMs = 4000 };
        var frozenDecision = policy.Step(ctxLate, frozen);
        Check(frozenDecision.Intent == ChestIntent.WaitNextFrame && frozenDecision.Note == "duplicate_frame_ignored",
            "duplicate frame sequence ignored and does not confirm empty");

        var freshLate = snap1 with { FrameSequence = 11, CapturedMs = 4000 };
        var emptyDecision = policy.Step(ctxLate, freshLate);
        Check(emptyDecision.Intent == ChestIntent.Finish && emptyDecision.Outcome?.Status == ChestOutcomeStatus.Empty,
            "fresh scan frames past window confirm empty");

        // 2) Residual pre-F reward is rejected; new post-F >= 200 reward confirms CollectedNormal.
        policy.Begin(spec, 5000);
        var residual = new RewardEvidence(RewardKind.Yuni, YuniAmount: 300, ConfirmedAtMs: 4900, EvidenceSource: "prev");
        var snapPreF = new ChestPerceptionSnapshot(20, 5100, 3840, 2160, true, true, false, null, null, [], residual);
        var pressF = policy.Step(ctx0 with { ElapsedSeconds = 0.1 }, snapPreF);
        Check(pressF.Intent == ChestIntent.PressF, "f prompt visible triggers press F");

        var snapStillResidual = snapPreF with { FrameSequence = 21, CapturedMs = 5400, InteractPromptVisible = false };
        var stillWait = policy.Step(ctx0 with { ElapsedSeconds = 0.4 }, snapStillResidual);
        Check(stillWait.Intent == ChestIntent.WaitNextFrame, "residual pre-F reward rejected");

        var freshReward = new RewardEvidence(RewardKind.Yuni, YuniAmount: 250, ConfirmedAtMs: 5800, EvidenceSource: "curr");
        var snapPaid = snapStillResidual with { FrameSequence = 22, CapturedMs = 5900, Reward = freshReward };
        var collected = policy.Step(ctx0 with { ElapsedSeconds = 0.9 }, snapPaid);
        Check(collected.Intent == ChestIntent.Finish && collected.Outcome?.Status == ChestOutcomeStatus.CollectedNormal,
            "post-F valid >=200 yuni reward confirms normal collection");

        // 3) G06 causal mimic trigger + M3 dismount visual confirmation gate + G09 front-zone attack.
        policy.Begin(spec, 10000);
        var snapAtF = new ChestPerceptionSnapshot(30, 10100, 3840, 2160, true, true, false, null, null, [], new RewardEvidence());
        Check(policy.Step(ctx0 with { ElapsedSeconds = 0.1 }, snapAtF).Intent == ChestIntent.PressF, "mimic flow presses F");

        var hpBar = new ChestDetectionBox(0.5, 0.35, 0.1, 0.02, 0.9);
        var mimicBox = new ChestDetectionBox(0.5, 0.38, 0.12, 0.15, 0.88);
        var snapMimicMounted = new ChestPerceptionSnapshot(31, 10600, 3840, 2160, false, true, false, null, mimicBox, [hpBar], new RewardEvidence());
        var dismount = policy.Step(ctx0 with { ElapsedSeconds = 0.6 }, snapMimicMounted);
        Check(dismount.Intent == ChestIntent.DismountT, "new enemy HP post-F triggers mimic combat and dismount T");

        // Next frame still shows mounted=true within confirm timeout -> MUST wait, NOT double-press T.
        var snapStillMounted = snapMimicMounted with { FrameSequence = 32, CapturedMs = 10900 };
        var waitOffMount = policy.Step(ctx0 with { ElapsedSeconds = 0.9 }, snapStillMounted);
        Check(waitOffMount.Intent == ChestIntent.WaitNextFrame && waitOffMount.Note == "awaiting_dismount_visual_confirm",
            "waits for off-mount visual confirmation instead of double toggling T");

        // Visual off-mount confirmed -> high-confidence mimic aligns front & taps W once before opening LMB, then weaves E and auto-aim LMB.
        var snapOffMount = snapStillMounted with { FrameSequence = 33, CapturedMs = 11200, MountHudVisible = false };
        var openFaceW = policy.Step(ctx0 with { ElapsedSeconds = 1.2, HeadingDeg = 0, CameraDeg = 170 }, snapOffMount);
        Check(openFaceW is { Intent: ChestIntent.NudgeWasd, NudgeKey: "W", Note: "combat_opening_face_w" },
            "confirmed high-confidence mimic taps W once to face forward before opening attack");
        var openAttack = policy.Step(ctx0 with { ElapsedSeconds = 1.3, HeadingDeg = 0, CameraDeg = 170 }, snapOffMount with { FrameSequence = 34, CapturedMs = 11300 });
        Check(openAttack.Intent == ChestIntent.AttackLmb && openAttack.AttackBurstSeconds <= 0.12,
            "after opening align+W, mimic opens with light LMB attack");
        Check(policy.Step(ctx0 with { ElapsedSeconds = 1.45 }, snapOffMount with { FrameSequence = 35, CapturedMs = 11450 }).Intent == ChestIntent.CastSkillE,
            "mimic combat weaves skill E right after opening LMB");

        var closeUpMimic = mimicBox with { CenterY = 0.65 };
        var snapCloseUp = snapOffMount with { FrameSequence = 36, CapturedMs = 11600, BestMimic = closeUpMimic };
        var attack = policy.Step(ctx0 with { ElapsedSeconds = 1.6 }, snapCloseUp);
        Check(attack.Intent == ChestIntent.AttackLmb && attack.AttackBurstSeconds <= 0.12, "close-up mimic receives rapid light LMB attack");
        Check(policy.Step(ctx0 with { ElapsedSeconds = 1.75 }, snapOffMount with { FrameSequence = 37, CapturedMs = 11750, BestMimic = closeUpMimic with { CenterX = 0.85 } }).Intent == ChestIntent.AttackLmb,
            "off-center mimic in view continues auto-aim LMB without stopping to turn after opening align");
        Check(policy.Step(ctx0 with { ElapsedSeconds = 1.90 }, snapOffMount with { FrameSequence = 38, CapturedMs = 11900, BestMimic = closeUpMimic with { CenterX = 0.50, CenterY = 0.78 } }).Intent == ChestIntent.AttackLmb,
            "mimic behind character back but still visible continues auto-aim LMB");

        // Brief visual flicker continues LMB; extended sight loss visually searches; essence finishes mimic chest.
        var snapFlicker = snapCloseUp with { FrameSequence = 39, CapturedMs = 12100, BestMimic = null, EnemyHpBars = [] };
        Check(policy.Step(ctx0 with { ElapsedSeconds = 2.1 }, snapFlicker).Intent == ChestIntent.AttackLmb, "brief visual flicker continues light LMB combo");
        var searchTurn = policy.Step(ctx0 with { ElapsedSeconds = 2.7 }, snapFlicker with { FrameSequence = 40, CapturedMs = 12700 });
        Check(searchTurn.Intent == ChestIntent.TurnYaw && searchTurn.Note == "combat_search_turn", "extended sight loss triggers visual search turn");
        var essence = new RewardEvidence(RewardKind.Essence, EssenceCount: 1, ConfirmedAtMs: 12800, EvidenceSource: "4k");
        var mimicWin = policy.Step(ctx0 with { ElapsedSeconds = 2.85 }, snapOffMount with { FrameSequence = 41, CapturedMs = 12850, Reward = essence });
        Check(mimicWin.Intent == ChestIntent.Finish && mimicWin.Outcome is { Status: ChestOutcomeStatus.CollectedMimic, MimicTriggered: true },
            "essence reward finishes mimic chest");

        // Sustained sight loss (>= 8s) runs 5s blind LMB magnetism before aborting cleanly to fly to next chest.
        policy.Begin(spec, 20000);
        Check(policy.Step(ctx0 with { ElapsedSeconds = 0.1 }, snapAtF with { FrameSequence = 50, CapturedMs = 20100 }).Intent == ChestIntent.PressF &&
              policy.Step(ctx0 with { ElapsedSeconds = 0.6 }, snapMimicMounted with { FrameSequence = 51, CapturedMs = 20600 }).Intent == ChestIntent.DismountT &&
              policy.Step(ctx0 with { ElapsedSeconds = 1.0 }, snapOffMount with { FrameSequence = 52, CapturedMs = 21000 }).Note == "combat_opening_face_w" &&
              policy.Step(ctx0 with { ElapsedSeconds = 1.1 }, snapOffMount with { FrameSequence = 53, CapturedMs = 21100 }).Intent == ChestIntent.AttackLmb &&
              policy.Step(ctx0 with { ElapsedSeconds = 1.8 }, snapFlicker with { FrameSequence = 54, CapturedMs = 21800 }).Intent == ChestIntent.TurnYaw,
            "lost-target flow enters visual search after opening attack");
        var blindStart = policy.Step(ctx0 with { ElapsedSeconds = 9.9 }, snapFlicker with { FrameSequence = 55, CapturedMs = 29900 });
        var blindKeep = policy.Step(ctx0 with { ElapsedSeconds = 14.0 }, snapFlicker with { FrameSequence = 56, CapturedMs = 34000 });
        var lostAbort = policy.Step(ctx0 with { ElapsedSeconds = 15.0 }, snapFlicker with { FrameSequence = 57, CapturedMs = 35000 });
        Check(blindStart is { Intent: ChestIntent.AttackLmb, Note: "combat_lost_blind_attack" } &&
              blindKeep is { Intent: ChestIntent.AttackLmb, Note: "combat_lost_blind_attack" } &&
              lostAbort.Intent == ChestIntent.Finish && lostAbort.Outcome?.Reason == "combat_target_lost_timeout",
            "sustained 8s mimic sight loss tries 5s blind LMB magnetism then aborts cleanly to fly to next chest");

        // Post-F >= 3s without reward scans 360deg to catch off-screen/edge mimics and pauses on first hit to confirm pair.
        policy.Begin(spec, 30000);
        Check(policy.Step(ctx0 with { ElapsedSeconds = 0.1 }, snapAtF with { FrameSequence = 60, CapturedMs = 30100, MountHudVisible = false }).Intent == ChestIntent.PressF &&
              policy.Step(ctx0 with { ElapsedSeconds = 0.5 }, snapFlicker with { FrameSequence = 61, CapturedMs = 30500, MountHudVisible = false }).Intent == ChestIntent.WaitNextFrame,
            "post-F waits calmly before 3s scan threshold");
        var scanTurn = policy.Step(ctx0 with { ElapsedSeconds = 3.6 }, snapFlicker with { FrameSequence = 62, CapturedMs = 33600, MountHudVisible = false });
        Check(scanTurn.Intent == ChestIntent.TurnYaw && scanTurn.Note == "await_reward_search_mimic",
            "post-F >= 3s without reward starts 360deg mimic scan");
        var edgeMimicSnap = snapOffMount with { FrameSequence = 63, CapturedMs = 33950, EnemyHpBars = [] };
        Check(policy.Step(ctx0 with { ElapsedSeconds = 3.95 }, edgeMimicSnap).Note == "await_reward_confirming_mimic" &&
              policy.Step(ctx0 with { ElapsedSeconds = 4.15 }, edgeMimicSnap with { FrameSequence = 64, CapturedMs = 34150 }).Note == "combat_opening_face_w" &&
              policy.Step(ctx0 with { ElapsedSeconds = 4.30 }, edgeMimicSnap with { FrameSequence = 65, CapturedMs = 34300 }).Intent == ChestIntent.AttackLmb,
            "first mimic hit during post-F scan confirms 2-frame pair, faces W once, and opens combat");

        var defaultPolicyCfg = new ChestCheckpointPolicyConfig();
        var defaultPlannerOpts = new ChestPlannerOptions();
        Check(defaultPolicyCfg.CombatTimeoutSeconds >= 30.0 && defaultPlannerOpts.MaxStaySeconds >= defaultPolicyCfg.CombatTimeoutSeconds + 20.0,
            "default checkpoint MaxStaySeconds leaves ample headroom above CombatTimeoutSeconds");
    }

    private static void DailyChestsPlannerChecks()
    {
        // Build a synthetic NavMesh with flat 10m ground and a tall 28m obstacle strip between x=100..160.
        const int gw = 40;
        const float cell = 2f;
        const float xmin = -40f;
        const float zmin = -40f;
        const double scale = 2.0;
        var atlas = new AtlasInfo("sprout-valley", "1", 400, 400, 0.5, HasImage: true);

        byte[] tags = new byte[gw * gw];
        ushort[] gq = new ushort[gw * gw];
        ushort[] oq = new ushort[gw * gw];
        Array.Fill(gq, (ushort)100); // ground = 10.0m
        Array.Fill(oq, (ushort)65535);
        for (int r = 0; r < gw; r++) oq[r * gw + 20] = 280; // 28.0m tall tree canopy barrier along col 20

        byte[] apnv = BuildSyntheticApnv(100, gw, cell, xmin, zmin, 0f, 0.1f, 0f, 0.1f, tags, gq, oq, []);
        var mesh = NavMeshPack.Parse("sprout-valley", apnv, scale, 0, 0);

        // Teleport at (-30, 0) map units -> world X=(200-30)*0.5=85, Y=100.
        // Chest A (regular, perched on a 30m-high platform above 10m ground -> HeightY = 40.0m!)
        // Chest B (regular, at ground 10m)
        // Chest C (SegmentEndTeleport indoor/one-way chest at ground 10m, placed closer to teleport to verify lock-to-tail)
        var tp = new TeleportAnchorConfig("tp-01", -30, 0, ElevationMeters: 10.0);
        var chestA = new ChestCatalogEntry("chest-elevated", 1, "sprout-valley", 0, 40.0, 0, 20, 0);
        var chestB = new ChestCatalogEntry("chest-ground", 2, "sprout-valley", 0, 10.0, 0, 30, 10);
        var chestC = new ChestCatalogEntry("chest-indoor-end", 3, "sprout-valley", 0, 10.0, 0, -10, 0);

        var mapCfg = new ChestMapPlanConfig(
            MapId: "sprout_valley",
            DisplayName: "sprout-valley",
            Teleports: [tp],
            Chests: [chestC, chestA, chestB],
            MustEndSegmentChestIds: ["chest-indoor-end"]);

        var planner = new ChestRoutePlanner([mapCfg]);
        var segments = planner.BuildSegments("sprout-valley", atlas, mesh, []);
        Check(segments.Count == 1, "single teleport with one terminal chest packs into one segment");

        var seg = segments[0];
        var statusLedger = new DailyChestLedger();
        var at = DateTimeOffset.UnixEpoch;
        var day = statusLedger.ResolveCycleDate(at);
        var ids = DailyChestSelection.ChestIds(seg);
        Check(statusLedger.SegmentStatus(day, seg, null) == "pending", "unattempted segment");
        foreach (var status in new[] { "task.partial", "task.failed", "task.stopped", "task.unavailable" })
            Check(statusLedger.SegmentStatus(day, seg, status) == "failed", "latest failed attempt");
        statusLedger.RecordOutcome(ids[0], day, new(ChestOutcomeStatus.Review, RecoveryHint.NearPointMounted, "review"), at);
        Check(statusLedger.SegmentStatus(day, seg, null) == "failed", "review on ledger");
        foreach (var id in ids)
            statusLedger.RecordOutcome(id, day, new(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "empty"), at);
        Check(statusLedger.SegmentStatus(day, seg, "task.failed") == "done", "ledger completion takes priority");
        statusLedger.ClearChests(day, [ids[0]]);
        Check(statusLedger.SegmentStatus(day, seg, "task.done") == "pending", "partially cleared ledger is resumable");
        var orderedSpecs = seg.CheckpointsByWaypointIndex.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToArray();
        Check(orderedSpecs.Length == 3, "all three chests bound to explicit viewpoint waypoints");
        var replayLedger = new DailyChestLedger();
        int interrupted = seg.CheckpointsByWaypointIndex.Keys.Order().ElementAt(1);
        replayLedger.RecordOutcome(orderedSpecs[2].ChestId, day,
            new(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "empty"), at);
        Check(DailyChestSelection.Pending(seg, 0, interrupted, replayLedger, day).SequenceEqual([orderedSpecs[1].ChestId]),
            "replaying a segment excludes both a skipped prefix and ledger-complete chests, retaining the interrupted chest");
        Check(DailyChestSelection.Pending(seg, interrupted + 1, interrupted, replayLedger, day).Count == 0,
            "the last pending chest still ends the segment after takeover");
        Check(orderedSpecs[^1].ChestId == "chest-indoor-end" && orderedSpecs[^1].ExitPolicy == ChestExitPolicy.SegmentEndTeleport,
            "SegmentEndTeleport chest locked strictly at segment tail despite being closest to teleport");

        // Elevated chest on 40m shelf MUST keep viewpoint target altitude at 40+4=44m (NOT ground 10+4=14m).
        var elevatedSpec = orderedSpecs.First(s => s.ChestId == "chest-elevated");
        Check(Math.Abs(elevatedSpec.ChestPosition.Z + elevatedSpec.ViewpointAltitudeAboveChestMeters - 44.0) < 0.01,
            "elevated chest viewpoint altitude anchored to chest height + 4m");

        // Takeoff waypoint climbs BEFORE flying over 28m obstacle + 4.5m clearance (climb > 0 at index 0).
        Check(seg.Route.Points[0].Kind == WaypointKind.Takeoff && seg.Route.Points[0].AltitudeSeconds > 2.0,
            "climb-before-fly applied on takeoff waypoint over 3D obstacle canopy");

        // Multiple SegmentEndTeleport chests under the same teleport MUST split into separate segments.
        var chestD = new ChestCatalogEntry("chest-cave-end", 4, "sprout-valley", 0, 10.0, 0, 0, -20);
        var multiTermCfg = mapCfg with
        {
            Chests = [chestA, chestB, chestC, chestD],
            MustEndSegmentChestIds = ["chest-indoor-end", "chest-cave-end"]
        };
        var multiPlanner = new ChestRoutePlanner([multiTermCfg]);
        var multiSegs = multiPlanner.BuildSegments("sprout-valley", atlas, mesh, []);
        Check(multiSegs.Count >= 2, "two SegmentEndTeleport chests split into distinct segments");
        var job = new Job("daily-chests", multiSegs[1].SegmentId, Resume: true, Category: atlas.Id);
        Check(DailyChestSelection.Accepts(job) && DailyChestSelection.Accepts(new Job("daily-chests")) &&
            !DailyChestSelection.Accepts(job with { Loop = true }), "single segment and legacy full jobs accept no loop");
        var prior = DailyChestSelection.ChestIds(multiSegs[0]);
        var selected = DailyChestSelection.ForRun(multiPlanner, atlas, mesh, multiSegs, job.RouteId, prior);
        Check(ReferenceEquals(selected.Single(), multiSegs[1]), "earlier completions cannot renumber requested segment");
        Check(DailyChestSelection.ForRun(multiPlanner, atlas, mesh, multiSegs, multiSegs[0].SegmentId, prior).Count == 0,
            "finished segment never falls through to another segment");
        Check(DailyChestSelection.ForRun(multiPlanner, atlas, mesh, multiSegs, "", []).SequenceEqual(multiSegs),
            "empty route selects complete map");
        var pending = DailyChestSelection.ForRun(multiPlanner, atlas, mesh, multiSegs, "", prior);
        Check(pending.SelectMany(DailyChestSelection.ChestIds).Order().SequenceEqual(
            multiSegs.Skip(1).SelectMany(DailyChestSelection.ChestIds).Order()), "legacy full map honors ledger");
        bool unknown = false;
        try { DailyChestSelection.ForRun(multiPlanner, atlas, mesh, multiSegs, "unknown", []); }
        catch (DataError) { unknown = true; }
        Check(unknown, "unknown segment cannot clear or run the entire map");
        foreach (var ms in multiSegs)
        {
            var cps = ms.CheckpointsByWaypointIndex.OrderBy(kv => kv.Key).Select(kv => kv.Value).ToArray();
            int termCount = cps.Count(c => c.ExitPolicy == ChestExitPolicy.SegmentEndTeleport);
            Check(termCount <= 1, "at most one terminal chest per segment");
            if (termCount == 1) Check(cps[^1].ExitPolicy == ChestExitPolicy.SegmentEndTeleport, "terminal chest always last in segment");
        }

        // Dynamic recovery segment from an arbitrary teleport anchor builds valid route for remaining chests.
        var recovery = planner.BuildRecoverySegment("sprout-valley", atlas, mesh, new WorldPoint(85, 100), ["chest-ground", "chest-indoor-end"]);
        Check(recovery != null && recovery.CheckpointsByWaypointIndex.Count == 2, "recovery segment built on the fly");

        // Full map config JSON parser preserves overrides, must-end list, and planner defaults.
        const string sampleMapJson = """
        {
          "schema_version": 1,
          "map_id": "sprout_valley",
          "display_name": "sprout-valley",
          "planner_defaults": { "viewpoint_lead_meters": 6.0, "default_viewpoint_altitude_above_chest_meters": 4.0, "max_chests_per_segment": 6 },
          "must_end_segment_chest_ids": ["chest-100-101007"],
          "overrides": [
            { "chest_id": "chest-100-101007", "viewpoint_override_map_xy": [2313.3, -429.1], "viewpoint_altitude_above_chest_meters": 1.5, "force_approach": true, "exit_policy": "SegmentEndTeleport" }
          ],
          "teleports": [{ "name": "tp-01", "map_unit_x": 1686.9, "map_unit_y": -245.2 }],
          "chests": [{ "id": "chest-100-101007", "source_id": 101007, "map_id": "sprout-valley", "world_x": 604.677, "height_y": 106.876, "world_z": -143.37, "map_unit_x": 2315.9, "map_unit_y": -387.6 }]
        }
        """;
        var (parsedCfg, parsedOpts) = ChestCoordinateTransform.ParseMapPlanConfigJson(sampleMapJson);
        Check(parsedCfg.MapId == "sprout-valley" && parsedCfg.Chests.Length == 1 && parsedCfg.MustEndSegmentChestIds?.Length == 1,
            "map plan JSON parsed with normalized map id and terminal chest");
        Check(parsedCfg.Overrides?[0] is { ForceApproach: true, ExitPolicy: ChestExitPolicy.SegmentEndTeleport, ViewpointAltitudeAboveChestMeters: 1.5 },
            "chest override parsed cleanly");
        Check(Math.Abs(parsedOpts.ViewpointLeadMeters - 6.0) < 1e-6, "planner defaults parsed");

        // User physical heuristic: flat +120m direct flight (200m vs TP+80m) stays in 1 segment,
        // while a tall 60m mountain barrier between chests triggers splitting to the second teleport.
        var wideAtlas = new AtlasInfo("sprout-valley", "1", 1000, 1000, 1.0, HasImage: true);
        var tpLeft = new TeleportAnchorConfig("tp-left", -150, 0, ElevationMeters: 10.0);
        var tpRight = new TeleportAnchorConfig("tp-right", 150, 0, ElevationMeters: 10.0);
        var cLeft = new ChestCatalogEntry("c-left", 10, "sprout-valley", 0, 10.0, 0, -130, 0);
        var cRight = new ChestCatalogEntry("c-right", 11, "sprout-valley", 0, 10.0, 0, 70, 0); // 200m direct from cLeft vs 80m from tpRight
        var pairCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpLeft, tpRight], [cLeft, cRight]);

        // Flat terrain (no tall obstacle): 200m direct (~16s) beats 10.5s TP + 80m (~6.4s) = 16.9s -> 1 segment!
        var flatSegs = new ChestRoutePlanner([pairCfg]).BuildSegments("sprout-valley", wideAtlas, null, []);
        Check(flatSegs.Count == 1 && flatSegs[0].CheckpointsByWaypointIndex.Count == 2,
            "flat 200m direct flight beats teleport+80m and chains into one segment");

        // Tall 70m obstacle barrier sitting between cLeft and cRight (around mx=0 -> col=20 on a 40-cell mesh):
        // Direct flight must climb +64.5m and descend -64.5m (~18s extra!) -> switches to tpRight -> 2 segments!
        ushort[] tallOq = new ushort[gw * gw];
        Array.Fill(tallOq, (ushort)65535);
        for (int r = 0; r < gw; r++) tallOq[r * gw + 20] = 800; // 80.0m barrier along wx=0 (mx=0)
        byte[] wallApnv = BuildSyntheticApnv(100, gw, 10f, -200f, -200f, 0f, 0.1f, 0f, 0.1f, tags, gq, tallOq, []);
        var barrierMesh = NavMeshPack.Parse("sprout-valley", wallApnv, 1.0, 0, 0);
        var barrierSegs = new ChestRoutePlanner([pairCfg]).BuildSegments("sprout-valley", wideAtlas, barrierMesh, []);
        Check(barrierSegs.Count == 2, "tall 3D obstacle barrier makes teleport faster and splits into two segments");

        // Arrival descent at a low chest MUST NOT be cancelled out by subsequent departure climb toward a high chest.
        var tpValley = new TeleportAnchorConfig("tp-valley", -100, 0, ElevationMeters: 10.0);
        var chestLow = new ChestCatalogEntry("c-low", 21, "sprout-valley", 0, 10.0, 0, -40, 0);
        var chestHigh = new ChestCatalogEntry("c-high", 22, "sprout-valley", 0, 45.0, 0, 10, 0);
        var lowToHighCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpValley], [chestLow, chestHigh]);
        var lowToHighSegs = new ChestRoutePlanner([lowToHighCfg]).BuildSegments("sprout-valley", wideAtlas, null, []);
        Check(lowToHighSegs.Count == 1, "low-to-high pair stays in one segment");
        var lhSeg = lowToHighSegs[0];
        var lowEntry = lhSeg.CheckpointsByWaypointIndex.Single(kv => kv.Value.ChestId == "c-low");
        var highEntry = lhSeg.CheckpointsByWaypointIndex.Single(kv => kv.Value.ChestId == "c-high");
        Check(lhSeg.Route.Points[lowEntry.Key].AltitudeSeconds <= 0,
            "low chest viewpoint never mixes positive next-leg climb into its arrival altitude command");
        Check(highEntry.Key == lowEntry.Key + 2 && lhSeg.Route.Points[lowEntry.Key + 1].AltitudeSeconds > 2.0,
            "dedicated unbound climb waypoint inserted after low chest viewpoint before flying to high chest");
        var defaultHandoffOpts = new ChestHandoffOptions { LaunchLiftMeters = new ChestPlannerOptions().TakeoffInitialLiftMeters };
        double arrivedLowZ = ChestFlightMath.ArrivalZ(10.0, lhSeg.Route.Points.AsSpan(0, lowEntry.Key + 1), defaultHandoffOpts);
        double arrivedHighZ = ChestFlightMath.ArrivalZ(10.0, lhSeg.Route.Points.AsSpan(0, highEntry.Key + 1), defaultHandoffOpts);
        Check(Math.Abs(arrivedLowZ - 14.0) < 1.0 && Math.Abs(arrivedHighZ - 49.0) < 1.5,
            "ChestFlightMath.ArrivalZ matches both low chest (+4m) and high chest (+4m) viewpoints");

        // Dead-time alignment: planner Stop-mode holds match ChestFlightMath.StationaryHoldSeconds and ArrivalZ.
        var deadOpts = new ChestPlannerOptions(
            AscendMetersPerSecond: 9.0,
            DescendMetersPerSecond: 9.0,
            AscendDeadSeconds: 0.06,
            DescendDeadSeconds: 0.03);
        var deadSeg = new ChestRoutePlanner([lowToHighCfg], deadOpts).BuildSegments("sprout-valley", wideAtlas, null, [])[0];
        var deadLow = deadSeg.CheckpointsByWaypointIndex.Single(kv => kv.Value.ChestId == "c-low");
        var deadHigh = deadSeg.CheckpointsByWaypointIndex.Single(kv => kv.Value.ChestId == "c-high");
        var deadHandoff = new ChestHandoffOptions { Flight = deadOpts, LaunchLiftMeters = deadOpts.TakeoffInitialLiftMeters };
        double deadLowZ = ChestFlightMath.ArrivalZ(10.0, deadSeg.Route.Points.AsSpan(0, deadLow.Key + 1), deadHandoff);
        double deadHighZ = ChestFlightMath.ArrivalZ(10.0, deadSeg.Route.Points.AsSpan(0, deadHigh.Key + 1), deadHandoff);
        double descRef = deadSeg.Route.Points[deadLow.Key].AltitudeSeconds;
        double descHold = ChestFlightMath.StationaryHoldSeconds(descRef, 0, deadOpts, 900)!.Value;
        Check(Math.Abs(descHold - descRef) < 0.02 && Math.Abs(deadLowZ - 14.0) < 0.25 && Math.Abs(deadHighZ - 49.0) < 0.25,
            "dead-time aligned planner holds match ChestFlightMath.StationaryHoldSeconds and ArrivalZ");

        // Excluded chest IDs are omitted from planned routes while remaining archived in catalog.
        var excludedCfg = lowToHighCfg with { ExcludedChestIds = ["c-low"] };
        var excludedSegs = new ChestRoutePlanner([excludedCfg]).BuildSegments("sprout-valley", wideAtlas, null, []);
        var excludedPlannedIds = excludedSegs.SelectMany(s => s.CheckpointsByWaypointIndex.Values).Select(c => c.ChestId).ToArray();
        Check(excludedPlannedIds.Length == 1 && excludedPlannedIds[0] == "c-high",
            "excluded_chest_ids removes archived tricky chests from planned segments");

        // Approach timeout & stall options validate bounds.
        bool invalidBudgetRejected = false;
        try { new ChestHandoffOptions { ApproachBudgetMs = 0 }.Validate(); } catch (DataError) { invalidBudgetRejected = true; }
        bool invalidStallRejected = false;
        try { new ChestHandoffOptions { ApproachStallLimit = 0 }.Validate(); } catch (DataError) { invalidStallRejected = true; }
        bool invalidCameraFallbackRejected = false;
        try { new ChestHandoffOptions { CameraMissingFallbackMs = 0 }.Validate(); } catch (DataError) { invalidCameraFallbackRejected = true; }
        bool invalidWaitIntervalRejected = false;
        try { new ChestHandoffOptions { WaitLogIntervalMs = 100 }.Validate(); } catch (DataError) { invalidWaitIntervalRejected = true; }
        Check(invalidBudgetRejected && invalidStallRejected && invalidCameraFallbackRejected && invalidWaitIntervalRejected,
            "ChestHandoffOptions rejects invalid approach, fallback, and wait log limits");

        // Under-canopy entry descent: descends at open-sky entry waypoint and flies horizontally under +45m roof.
        ushort[] canopyGq = new ushort[gw * gw];
        ushort[] canopyOq = new ushort[gw * gw];
        Array.Fill(canopyGq, (ushort)100); // 10.0m open ground
        Array.Fill(canopyOq, (ushort)65535);
        for (int r = 0; r < gw; r++)
        {
            for (int col = 22; col < gw; col++)
            {
                canopyGq[r * gw + col] = 550; // 55.0m canopy roof for wx >= 20m (mx >= 20)
                canopyOq[r * gw + col] = 600; // 60.0m obstacle top
            }
        }
        byte[] canopyApnv = BuildSyntheticApnv(100, gw, 10f, -200f, -200f, 0f, 0.1f, 0f, 0.1f, tags, canopyGq, canopyOq, []);
        var canopyMesh = NavMeshPack.Parse("sprout-valley", canopyApnv, 1.0, 0, 0);
        var caveChest = new ChestCatalogEntry("c-cave", 31, "sprout-valley", 0, 10.0, 0, 35, 0);
        var caveOv = new ChestWaypointOverride("c-cave", ViewpointOverrideMapXY: [30, 0], BeforeTransitMapXY: [[10, 0]], UnderCanopy: true);
        var caveCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpValley], [caveChest], Overrides: [caveOv]);
        var caveSeg = new ChestRoutePlanner([caveCfg]).BuildSegments("sprout-valley", wideAtlas, canopyMesh, [])[0];
        var caveCp = caveSeg.CheckpointsByWaypointIndex.Single().Value;
        Check(caveCp.ExitPolicy == ChestExitPolicy.SegmentEndTeleport &&
              caveSeg.Route.Points.Length == 3 &&
              caveSeg.Route.Points[1].Kind == WaypointKind.Stop &&
              caveSeg.Route.Points[1].AltitudeSeconds < 0 &&
              caveSeg.Route.Points[2].AltitudeSeconds == 0,
            "under_canopy entry descends at open-sky transit point and flies horizontally under roof");

        // Auto-fallback selects same-level open-sky clearing instead of diving onto a +45m canopy roof.
        var autoOverhangChest = new ChestCatalogEntry("c-overhang", 32, "sprout-valley", 0, 10.0, 0, 22, 0);
        var autoOverhangCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpValley], [autoOverhangChest]);
        var autoOverhangSeg = new ChestRoutePlanner([autoOverhangCfg]).BuildSegments("sprout-valley", wideAtlas, canopyMesh, [])[0];
        var autoCp = autoOverhangSeg.CheckpointsByWaypointIndex.Single().Value;
        bool hasAutoGround = canopyMesh.TryGroundHeight(wideAtlas, autoCp.ViewpointPosition, out float autoVpG);
        Check(hasAutoGround && Math.Abs(autoVpG - 10.0) <= 2.5 && autoCp.ExitPolicy == ChestExitPolicy.SegmentEndTeleport,
            "auto viewpoint fallback avoids +45m roof and locks overhead-canopy chest to SegmentEndTeleport");

        var minFwdOpts = new ChestHandoffOptions { MinForwardMs = 180, MaxForwardMs = 520 };
        Check(ChestFlightMath.ForwardMs(2.9, 2.5, minFwdOpts) == 0 &&
              ChestFlightMath.ForwardMs(3.5, 2.5, minFwdOpts) == 180 &&
              ChestFlightMath.ForwardMs(10.0, 2.5, minFwdOpts) == 520,
            "mounted forward approach enforces MinForwardMs floor and higher MaxForwardMs cap");

        bool invalidDashRejected = false;
        try { new ChestHandoffOptions { DashMaxMs = 200 }.Validate(); } catch (DataError) { invalidDashRejected = true; }
        bool invalidWalkRejected = false;
        try { new ChestHandoffOptions { WalkMetersPerSecond = 0 }.Validate(); } catch (DataError) { invalidWalkRejected = true; }
        bool invalidTurnCapRejected = false;
        try { new ChestHandoffOptions { MaxSweepTurnsPerAngle = 0 }.Validate(); } catch (DataError) { invalidTurnCapRejected = true; }
        Check(invalidDashRejected && invalidWalkRejected && invalidTurnCapRejected,
            "ChestHandoffOptions validates continuous dash, walk catch-up, and sweep turn cap parameters");

        // 3D Line-of-Sight: rejects a flat viewpoint hidden behind a 5m terrain mound and picks an unobstructed side.
        ushort fgw = 40;
        byte[] fTags = new byte[fgw * fgw];
        ushort[] fGq = new ushort[fgw * fgw];
        ushort[] fOq = new ushort[fgw * fgw];
        Array.Fill(fGq, (ushort)100); // 10.0m
        Array.Fill(fOq, (ushort)65535);
        for (int r = 0; r < fgw; r++)
            fGq[r * fgw + 18] = 150; // 15.0m ridge at wx = -4m (between viewpoint at wx=-7.5m and chest at wx=0)
        byte[] ridgeApnv = BuildSyntheticApnv(100, fgw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, fTags, fGq, fOq, []);
        var ridgeMesh = NavMeshPack.Parse("sprout-valley", ridgeApnv, 1.0, 0, 0);
        var ridgeAtlas = new AtlasInfo("sprout-valley", "1", 200, 200, 1.0);
        var tpWest = new TeleportAnchorConfig("tp-west", -30, 0, ElevationMeters: 10.0);
        var ridgeChest = new ChestCatalogEntry("c-ridge", 33, "sprout-valley", 0, 10.0, 0, 0, 0);
        var ridgeCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpWest], [ridgeChest]);
        var ridgeOpts = new ChestPlannerOptions(ViewpointLeadMeters: 7.5, DefaultViewpointAltitudeAboveChestMeters: 2.2);
        var ridgeSeg = new ChestRoutePlanner([ridgeCfg], ridgeOpts).BuildSegments("sprout-valley", ridgeAtlas, ridgeMesh, [])[0];
        var ridgeCp = ridgeSeg.CheckpointsByWaypointIndex.Single().Value;
        bool losClear = ChestTerrainSampler.HasClearLineOfSight(
            ridgeAtlas, ridgeMesh, ridgeCp.ViewpointPosition, 12.2, ridgeCp.ChestPosition.ToWorld2D(), 10.0);
        Check(losClear && ridgeCp.ViewpointPosition.X > ridgeCp.ChestPosition.X - 4.0,
            "3D terrain LOS rejects behind-ridge viewpoint and moves to unobstructed side");

        // Boss territory avoidance: chest sitting 16m from a boss gets a viewpoint strictly further away (>=24m)
        // and any flight crossing a boss cylinder lifts above boss_y + clearanceAbove.
        var bossZone = new BossAvoidZoneConfig("boss-fire", 0, 0, ElevationMeters: 100.0, RadiusMeters: 24.0, ClearanceAboveMeters: 22.0, ClearanceBelowMeters: 22.0);
        var bossEdgeChest = new ChestCatalogEntry("c-boss-edge", 34, "sprout-valley", 0, 110.0, 0, 16, 0);
        var tpBossSouth = new TeleportAnchorConfig("tp-boss-s", 0, -60, ElevationMeters: 100.0);
        var bossCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpBossSouth], [bossEdgeChest], BossAvoidZones: [bossZone]);
        var bossOpts = new ChestPlannerOptions(ViewpointLeadMeters: 7.5, DefaultViewpointAltitudeAboveChestMeters: 2.2);
        var bossSeg = new ChestRoutePlanner([bossCfg], bossOpts).BuildSegments("sprout-valley", ridgeAtlas, null, [])[0];
        var bossCp = bossSeg.CheckpointsByWaypointIndex.Single().Value;
        var bossWorld = ChestCoordinateTransform.MapUnitsToWorld(ridgeAtlas, 0, 0);
        double vpBossDist = bossCp.ViewpointPosition.DistanceTo(bossWorld);
        double vpChestDist = bossCp.ViewpointPosition.DistanceTo(bossCp.ChestPosition.ToWorld2D());
        Check(vpBossDist >= 23.9 && vpChestDist >= 6.0,
            "boss territory pushes edge-chest viewpoint safely outside 24m boss zone and keeps >=6m stand-off");

        var crossFrom = ChestCoordinateTransform.MapUnitsToWorld(ridgeAtlas, -40, 0);
        var crossTo = ChestCoordinateTransform.MapUnitsToWorld(ridgeAtlas, 40, 0);
        var resolvedBoss = new ResolvedBossZone("boss-fire", bossWorld, 100.0, 24.0, 22.0, 22.0);
        double bossCruiseCeiling = ChestTerrainSampler.SamplePathMaxObstacleAltitude(
            ridgeAtlas, null, crossFrom, crossTo, 2.0, 100.0, [resolvedBoss], fromAlt: 105.0, toAlt: 105.0);
        double undergroundCeiling = ChestTerrainSampler.SamplePathMaxObstacleAltitude(
            ridgeAtlas, null, crossFrom, crossTo, 2.0, 40.0, [resolvedBoss], fromAlt: 40.0, toAlt: 40.0);
        Check(bossCruiseCeiling >= 122.0 && undergroundCeiling <= 45.0,
            "boss cylinder lifts overflying routes above boss_y+22m while ignoring deep underground legs");

        // Post-ordering mountain split: two chests separated by a 150m mountain split into separate teleport segments.
        ushort[] mtnGq = new ushort[gw * gw];
        ushort[] mtnOq = new ushort[gw * gw];
        Array.Fill(mtnGq, (ushort)100); // 10.0m valley
        Array.Fill(mtnOq, (ushort)65535);
        for (int r = 0; r < gw; r++)
            for (int col = 19; col <= 21; col++)
                mtnGq[r * gw + col] = 2000; // 200.0m mountain wall at wx in [-10, +20]
        byte[] mtnApnv = BuildSyntheticApnv(100, gw, 10f, -200f, -200f, 0f, 0.1f, 0f, 0.1f, tags, mtnGq, mtnOq, []);
        var mtnMesh = NavMeshPack.Parse("sprout-valley", mtnApnv, 1.0, 0, 0);
        var tpEastMtn = new TeleportAnchorConfig("tp-e-mtn", 60, 0, ElevationMeters: 10.0);
        var tpWestMtn = new TeleportAnchorConfig("tp-w-mtn", -60, 0, ElevationMeters: 10.0);
        var cWestMtn = new ChestCatalogEntry("c-w-mtn", 35, "sprout-valley", 0, 10.0, 0, -40, 0);
        var cEastMtn = new ChestCatalogEntry("c-e-mtn", 36, "sprout-valley", 0, 10.0, 0, 40, 0);
        var mtnCfg = new ChestMapPlanConfig("sprout-valley", "sprout-valley", [tpWestMtn, tpEastMtn], [cWestMtn, cEastMtn]);
        var mtnSegs = new ChestRoutePlanner([mtnCfg]).BuildSegments("sprout-valley", wideAtlas, mtnMesh, []);
        Check(mtnSegs.Count == 2,
            "3D mountain wall splits cross-mountain pair into separate teleport segments instead of climbing 190m");

        // DailyChestLedger ClearCycle resets only the target cycle so fresh runs still persist progress for resume.
        var clearLedger = new DailyChestLedger();
        var d1 = new DateOnly(2026, 12, 19);
        var d2 = new DateOnly(2026, 12, 20);
        var okOutcome = new ChestOutcome(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "sweep_empty", ElapsedSeconds: 3.0);
        clearLedger.RecordOutcome("c-1", d1, okOutcome, DateTimeOffset.UtcNow);
        clearLedger.RecordOutcome("c-2", d2, okOutcome, DateTimeOffset.UtcNow);
        clearLedger.ClearCycle(d1);
        Check(clearLedger.CompletedChestIds(d1).Count == 0 && clearLedger.CompletedChestIds(d2).Count == 1,
            "DailyChestLedger.ClearCycle clears only the target cycle without touching other days");

        // 3D LOS blocks non-walkable stone walls even when ground height is 0 (obstacle height holds wall top).
        byte[] losWallTags = new byte[fgw * fgw];
        ushort[] losWallGq = new ushort[fgw * fgw];
        ushort[] losWallOq = new ushort[fgw * fgw];
        Array.Fill(losWallGq, (ushort)100); // 10.0m ground
        Array.Fill(losWallOq, (ushort)65535);
        for (int r = 0; r < fgw; r++)
        {
            losWallTags[r * fgw + 18] = 2; // non-walkable wall cell at wx = -4m
            losWallGq[r * fgw + 18] = 0;   // 0m ground height (typical wall cell in apnav)
            losWallOq[r * fgw + 18] = 160; // 16.0m stone wall obstacle top
        }
        byte[] losWallApnv = BuildSyntheticApnv(100, fgw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, losWallTags, losWallGq, losWallOq, []);
        var losWallMesh = NavMeshPack.Parse("sprout-valley", losWallApnv, 1.0, 0, 0);
        var losWallVp = ChestCoordinateTransform.MapUnitsToWorld(ridgeAtlas, -8, 0);
        var losWallCh = ChestCoordinateTransform.MapUnitsToWorld(ridgeAtlas, 0, 0);
        Check(!ChestTerrainSampler.HasClearLineOfSight(ridgeAtlas, losWallMesh, losWallVp, 12.2, losWallCh, 10.0),
            "3D terrain LOS rejects non-walkable obstacle walls even when cell ground height is 0");
        Check(ChestFlightMath.CanRunGroundCombatAction(false, sceneFlying: true, isCombatPhase: true) &&
              !ChestFlightMath.CanRunGroundCombatAction(false, sceneFlying: true, isCombatPhase: false) &&
              !ChestFlightMath.CanRunGroundCombatAction(true, sceneFlying: false, isCombatPhase: true),
            "ground combat actions ignore stuck flight-key HUD when off-mount HUD is confirmed");
        Check(!ChestFlightMath.IsEffectivelyFlyingForRecovery(sceneFlying: true, mountHudVisible: false, dismountedOrLanded: true) &&
              ChestFlightMath.IsEffectivelyFlyingForRecovery(sceneFlying: true, mountHudVisible: true, dismountedOrLanded: true) &&
              ChestFlightMath.IsEffectivelyFlyingForRecovery(sceneFlying: true, mountHudVisible: false, dismountedOrLanded: false),
            "post-dismount recovery ignores stuck flight-key HUD until mount icons return while leaving pure aerial chests untouched");
    }
}
