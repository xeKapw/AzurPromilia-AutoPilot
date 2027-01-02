using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Plugins.DailyChests;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void BakedNavigationChecks()
    {
        const string data = """
            {
              "schema_version":1,"map_id":"test-map",
              "source_config_sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
              "atlas":{"revision":"1","width":400,"height":400,"meters_per_pixel":1},
              "teleports":[{"name":"start","ground_altitude_meters":100}],
              "caves":[{"id":"cave","entry_elevation_meters":105}],
              "chests":[{"chest_id":"c","world_xyz":[1,100,3],"viewpoint_map_xy":[30,10],
                "viewpoint_altitude_above_chest_meters":1.8,"under_canopy":true,
                "exit_policy":"SegmentEndTeleport","standing_z_meters":100.25}],
              "leg_nodes":[[0,10],[30,10],[40,10]],"leg_ceilings":[[0,1,115],[0,2,125]]
            }
            """;
        const string map = "test-map";
        var baked = ChestBakedStaticNav.ParseJson(data, map);
        foreach (string invalid in new[] { "{", "{}", data.Replace("test-map", "other"), data.Replace("version\":1", "version\":2"),
            data.Replace("115", "1e500"), data.Replace("0,1,115", "1,0,115"), data.Replace("0,2,125", "0,3,125"),
            data.Replace("0,2,125", "0,1,125"), data.Replace("SegmentEndTeleport", "bad") })
        {
            bool rejected = false;
            try { ChestBakedStaticNav.ParseJson(invalid, map); }
            catch (System.Text.Json.JsonException) { rejected = true; }
            Check(rejected, "reject invalid baked JSON");
        }
        var atlas = new AtlasInfo(map, "1", 400, 400, 1, true);
        WorldPoint start = new(200, 190), view = new(230, 190);
        Check(baked.TryGetTeleportElevation("start", out double ground) && ground == 100 &&
            baked.TryGetCaveEntryElevation("cave", out double entry) && entry == 105, "static elevations");
        Check(baked.TryGetChest("c", out var c) && c.UnderCanopy && c.WorldZ == 3, "canopy and real-world position");
        Check(baked.TryGetLegTerrainCeiling(atlas, view, start, out double z) && z == 115 &&
            baked.TryGetLegTerrainCeiling(atlas, start, new(230.3, 190), out z) && z == 115 &&
            !baked.TryGetLegTerrainCeiling(atlas, start, new(230.4, 190), out _), "symmetric lookup and tolerance");
        var variant = ChestBakedStaticNav.ParseJson(data.Replace("\"standing_z_meters\":100.25",
            "\"approach_viewpoints\":[[0,2]]"), map);
        Check(variant.TryGetStandingZ("c") == null && variant.Viewpoint(atlas, "c", start, []) == new WorldPoint(240, 190)
            && variant.Viewpoint(atlas, "c", view, []) == view, "prefix-specific viewpoint and missing standing height");
        var handoff = new ChestHandoffOptions { BakedStandingZ = baked.TryGetStandingZ };
        Check(handoff.BakedStandingZ("c") == 100.25 && (handoff.BakedStandingZ("missing") ?? 100) == 100,
            "standing elevation and fallback");
        var zones = new[] { new ResolvedBossZone("boss", new(215, 190), 120, 4, 25, 20) };
        double Sample(double alt) => ChestTerrainSampler.SamplePathMaxObstacleAltitude(atlas, null, start, view,
            2, alt, zones, alt, alt, baked);
        Check(Sample(110) == 145 && Sample(90) == 115, "boss top is dynamic and separate from terrain");
        var config = new ChestMapPlanConfig(map, map, [new("start", 0, 10)], [new("c", 1, map, 1, 100, 3, 40, 10)]);
        var planner = new ChestRoutePlanner([config], null, new Dictionary<string, ChestBakedStaticNav> { [map] = baked })
        {
            MissingTerrain = (_, _) => throw new InvalidOperationException("Uncovered leg")
        };
        var baseline = planner.BuildSegments(map, atlas, null, []).Single();
        var cp = baseline.CheckpointsByWaypointIndex.Values.Single();
        Check(cp.ViewpointPosition == view && cp.ExitPolicy == ChestExitPolicy.SegmentEndTeleport &&
            baseline.Route.Points[0].AltitudeSeconds == 1.17, "baked viewpoint, policy and terrain climb");
        var recovery = planner.BuildRecoverySegment(map, atlas, null, start, ["c"]);
        Check(recovery != null && recovery.Route.Points.SequenceEqual(baseline.Route.Points), "baked recovery trajectory");
        Check(baseline.Route is { Flight: true, SpatialVersion: null, FlightReference: null, FarmVersion: null } &&
            baseline.Route.Points.All(p => p is { AltitudeMode: AltitudeMode.Stop, Vertical: null, Actions: null }) &&
            recovery?.Route.Points.All(p => p.AltitudeMode == AltitudeMode.Stop) == true,
            "chest flight and recovery keep stationary commands independent of farm actions and XYZ targets");
    }

    private static void ChestPerceptionAndFlightChecks()
    {
        BakedNavigationChecks();
        LootChecks();
        var rewards = new ChestRewardTracker();
        Check(rewards.Observe(1, 100, true, 200, false).ConfirmedAtMs == 100, "initial payout");
        Check(rewards.Observe(2, 200, true, null, false).Kind == RewardKind.None, "icon alone is insufficient");
        Check(rewards.Observe(3, 300, true, 200, true).ConfirmedAtMs == 100, "delayed essence is same popup");
        rewards.Observe(4, 400, false, null, false);
        rewards.Observe(5, 999, false, null, false);
        Check(rewards.Observe(6, 1000, true, 200, false).ConfirmedAtMs == 100, "599ms absence not enough");
        rewards.Observe(7, 1100, false, null, false);
        rewards.Observe(7, 1800, false, null, false);
        Check(rewards.Observe(8, 1850, true, 200, false).ConfirmedAtMs == 100, "duplicate cannot prove absence");
        rewards.Observe(9, 1900, false, null, false);
        rewards.Observe(10, 2500, false, null, false);
        var next = rewards.Observe(11, 2550, true, 200, false);
        Check(next.ConfirmedAtMs == 2550 && next.MeetsThreshold(200), "600ms closes; nearby identical payout valid");
        Check(rewards.Observe(12, 2550, true, 215, false) == next, "frozen timestamp ignored");
        Check(rewards.Observe(13, 8500, true, 200, false).ConfirmedAtMs == 2550, "gap without evidence not absence");
        rewards.ChangeSource();
        Check(rewards.Observe(13, 8500, true, null, false).YuniAmount == null, "source change clears cached amount");
        Check(rewards.Observe(14, 8600, true, 200, false).ConfirmedAtMs == 2550, "source change preserves popup");
        rewards.Reset();
        Check(!rewards.Observe(0, 10, true, 199, false).MeetsThreshold(200), "low amount");
        Check(!rewards.Observe(0, 20, true, 17, false).MeetsThreshold(200), "no addition across reads");
        Check(rewards.Observe(0, 30, false, null, true).MeetsThreshold(200), "essence accepted");
        Check(!new RewardEvidence(RewardKind.Both, 215, 0).MeetsThreshold(200), "incomplete both evidence");
        Check(!new RewardEvidence(RewardKind.None, 215).MeetsThreshold(200), "kind required");

        var cfg = new ChestHandoffOptions
        {
            Flight = new(AscendMetersPerSecond: 8, DescendMetersPerSecond: 6, AscendDeadSeconds: 0.06, DescendDeadSeconds: 0.03),
            LaunchLiftMeters = 2
        };
        cfg.Validate();
        Waypoint[] path = [new(1, 1, AltitudeSeconds: 2), new(4, 5, AltitudeSeconds: -1)];
        Close(ChestFlightMath.ArrivalZ(100, path, cfg), 111.7, "signed ascent and descent after launch");
        Check(ChestFlightMath.VerticalMs(-12, cfg) == -300 && ChestFlightMath.VerticalMs(.1, cfg) == 0 &&
            ChestFlightMath.VerticalMs(12, cfg with { VerticalPulseMs = 150 }) == 150,
            "legacy pulses preserve direction, tolerance and configured limits");
        foreach (double delta in new[] { .8, -.6 })
        {
            int pulse = ChestFlightMath.VerticalMs(delta, cfg);
            Check(pulse == Math.Sign(delta) * 100, "pulse uses configured signed stop rate without startup");
            Close(ChestFlightMath.AfterPulse(100, pulse / 1000d, cfg.Flight), 100 + delta, "pulse displacement round trip");
        }
        Check(ChestFlightMath.VerticalHoldMs(-12, cfg) == -cfg.MaxVerticalHoldMs, "descent clamps to configured max hold");
        Check(ChestFlightMath.VerticalHoldMs(.1, cfg) == 0, "avoid residual pulse");
        Check(ChestFlightMath.VerticalHoldMs(1, cfg) == 185, "correct vertical calibration with dead time");
        var defFlight = new ChestPlannerOptions();
        Check(defFlight.AscendMetersPerSecond == 9.0 && defFlight.DescendMetersPerSecond == 9.0 &&
            defFlight.AscendDeadSeconds == 0.06 && defFlight.DescendDeadSeconds == 0.03,
            "default planner flight calibration uses verified Stop-mode parameters");
        foreach (double spd in new[] { 800d, 887d, 900d, 1026d })
        {
            double hold = ChestFlightMath.StationaryHoldSeconds(0, 7.0, defFlight, spd)!.Value;
            Close(ChestFlightMath.MetersForHold(hold, defFlight, spd), 7.0, $"7m lift round trip at speed {spd:F0}");
        }
        var (adjMs, adjM) = ChestFlightMath.StationaryAdjustment(0.81, 1800, defFlight, 887);
        Check(adjMs == 151 && Math.Abs(adjM - 0.81) < 0.02, "887-speed 0.81m touchdown lift stays calibrated without 340ms dead-time inflation");
        Check(ChestFlightMath.StationaryHoldSeconds(0, 0, defFlight, 887) == 0 &&
            ChestFlightMath.StationaryHoldSeconds(0.04, 0, defFlight, 887) == 0.04 &&
            ChestFlightMath.StationaryHoldSeconds(-0.81, 7.02, defFlight, 887) == 0 &&
            ChestFlightMath.StationaryHoldSeconds(double.NaN, 0, defFlight, 887) == null &&
            ChestFlightMath.StationaryHoldSeconds(1e9, 0, defFlight, 887) == null,
            "stationary hold handles zero, fine dead-time taps, exact cancellation, NaN, and overflow safely");
        var mount800 = new FlightSpeed(new(800, 800, false, DateTimeOffset.UtcNow));
        Check(VerticalMotion.StationaryHold(mount800, 0, 2, 0, false, true) == mount800.Duration(2, AltitudeMode.Stop, 0) &&
            VerticalMotion.StationaryHold(mount800, 0, 30, 0, false, false) is > 30,
            "mixed time keeps its original semantics; oversized chest holds cannot silently clip");
        Check(ChestFlightMath.StandingZ(12, 22, 21.8, 2) == 22, "raised landing");
        Check(ChestFlightMath.StandingZ(12, 22, 12.2, 2) == 12, "ignore ceiling");
        Check(ChestFlightMath.StandingZ(null, 22, 10, 2) == null, "unknown terrain and unrelated obstacle");
        Check(ChestFlightMath.ForwardMs(2.9, 2.5, cfg) == 0, "reserve dismount lead");
        Check(ChestFlightMath.ForwardMs(12, 2.5, cfg) == cfg.MaxForwardMs, "bounded approach");
        Check(ChestFlightMath.ForwardMs(3.5, 2.5, cfg) is > 0 and < 100, "distance-based short approach");
        Check(ChestFlightMath.Sweep(355, 45, true).SequenceEqual([355, 310, 400]), "forced sector");
        var scan = ChestFlightMath.Sweep(355, 45, false).ToArray();
        Check(Enumerable.Range(0, 360).All(a => scan.Min(b => Math.Abs(Geometry.Turn(a, b))) <= 22.5),
            "wraparound and full sweep");

        const string bossJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-far","map_unit_x":-150,"map_unit_y":0,"elevation_meters":100},
                {"name":"tp-boss","map_unit_x":0,"map_unit_y":40,"landing_map_unit_x":5,"landing_map_unit_y":10,"elevation_meters":120,"boss_name":"BossAlpha","boss_locale":"zh-CN"}
              ],
              "chests":[
                {"id":"c1","source_id":1,"world_x":0,"height_y":120,"world_z":0,"map_unit_x":25,"map_unit_y":10}
              ]
            }
            """;
        var (bossCfg, bossOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(bossJson);
        var bossAtlas = new AtlasInfo("sprout-valley", "1", 400, 400, 1, HasImage: true);
        var bossPlanner = new ChestRoutePlanner([bossCfg], bossOpt);
        var bossSeg = bossPlanner.BuildSegments("sprout-valley", bossAtlas, null, []).Single();
        var takeoff = bossSeg.Route.Points[0];
        Check(takeoff.Position == new WorldPoint(205, 190) && takeoff.Teleport == new WorldPoint(200, 160) &&
            takeoff.BossName == "BossAlpha" && takeoff.BossLocale == "zh-CN",
            "boss departure separates map pin from landing and carries metadata");
        var bossRecovery = bossPlanner.BuildRecoverySegment("sprout-valley", bossAtlas, null, takeoff.Teleport!.Value, ["c1"])!;
        Check(bossRecovery.Route.Points[0].Position == takeoff.Position &&
            bossRecovery.Route.Points[0].Teleport == takeoff.Teleport &&
            bossRecovery.Route.Points[0].BossName == "BossAlpha",
            "boss recovery matches map pin and preserves landing metadata");

        const string avoidTpJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-near","map_unit_x":0,"map_unit_y":0,"elevation_meters":100},
                {"name":"tp-alt","map_unit_x":120,"map_unit_y":0,"elevation_meters":100}
              ],
              "overrides":[
                {"chest_id":"c-avoid","avoid_teleports":["tp-near"]}
              ],
              "chests":[
                {"id":"c-avoid","source_id":1,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":15,"map_unit_y":0},
                {"id":"c-keep-1","source_id":2,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":-20,"map_unit_y":0},
                {"id":"c-keep-2","source_id":3,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":-40,"map_unit_y":0}
              ]
            }
            """;
        var (avoidCfg, avoidOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(avoidTpJson);
        var avoidPlanner = new ChestRoutePlanner([avoidCfg], avoidOpt);
        var avoidSegs = avoidPlanner.BuildSegments("sprout-valley", bossAtlas, null, []);
        var avoidedSeg = avoidSegs.Single(s => s.CheckpointsByWaypointIndex.Values.Any(cp => cp.ChestId == "c-avoid"));
        var keptSeg = avoidSegs.Single(s => s.CheckpointsByWaypointIndex.Values.Any(cp => cp.ChestId == "c-keep-1"));
        Check(avoidedSeg.Route.Points[0].Position == new WorldPoint(320, 200) &&
            keptSeg.Route.Points[0].Position == new WorldPoint(200, 200) &&
            !keptSeg.CheckpointsByWaypointIndex.Values.Any(cp => cp.ChestId == "c-avoid"),
            "avoid_teleports excludes chest from avoided anchor and its segments");

        const string afterOrderJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-0","map_unit_x":0,"map_unit_y":0,"elevation_meters":100}
              ],
              "overrides":[
                {"chest_id":"c-first-near","after_chest_id":"c-far"}
              ],
              "chests":[
                {"id":"c-first-near","source_id":1,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":15,"map_unit_y":0},
                {"id":"c-mid","source_id":2,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":40,"map_unit_y":0},
                {"id":"c-far","source_id":3,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":75,"map_unit_y":0}
              ]
            }
            """;
        var (afterCfg, afterOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(afterOrderJson);
        var afterSegs = new ChestRoutePlanner([afterCfg], afterOpt).BuildSegments("sprout-valley", bossAtlas, null, []);
        Check(afterSegs.Count == 1, "after_chest_id keeps constrained chests in one segment");
        var orderedIds = afterSegs[0].CheckpointsByWaypointIndex
            .OrderBy(kv => kv.Key).Select(kv => kv.Value.ChestId).ToArray();
        Check(orderedIds.SequenceEqual(["c-mid", "c-far", "c-first-near"]),
            "after_chest_id defers near first chest to immediately follow target chest");

        const string afterTermJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-0","map_unit_x":0,"map_unit_y":0,"elevation_meters":100}
              ],
              "must_end_segment_chest_ids":["c-term"],
              "overrides":[
                {"chest_id":"c-near","after_chest_id":"c-term"}
              ],
              "chests":[
                {"id":"c-near","source_id":1,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":15,"map_unit_y":0},
                {"id":"c-mid","source_id":2,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":45,"map_unit_y":0},
                {"id":"c-term","source_id":3,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":70,"map_unit_y":0}
              ]
            }
            """;
        var (termCfg, termOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(afterTermJson);
        var termSeg = new ChestRoutePlanner([termCfg], termOpt).BuildSegments("sprout-valley", bossAtlas, null, []).Single();
        var termOrder = termSeg.CheckpointsByWaypointIndex
            .OrderBy(kv => kv.Key).Select(kv => kv.Value.ChestId).ToArray();
        Check(termOrder.SequenceEqual(["c-mid", "c-near", "c-term"]),
            "after_chest_id targeting a terminal chest inserts right before it so terminal still exits by teleport");

        const string clearDepJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-canopy","map_unit_x":0,"map_unit_y":0,"elevation_meters":100,"departure_clear_map_xy":[[20,0],[40,0]]}
              ],
              "chests":[
                {"id":"c-high","source_id":1,"world_x":0,"height_y":140,"world_z":0,"map_unit_x":100,"map_unit_y":0}
              ]
            }
            """;
        var (clearCfg, clearOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(clearDepJson);
        var clearSeg = new ChestRoutePlanner([clearCfg], clearOpt).BuildSegments("sprout-valley", bossAtlas, null, []).Single();
        Check(clearSeg.DepartureLaunchLiftMeters is >= 1.0 and <= 3.0 &&
            clearSeg.Route.Points.Length == 4 &&
            clearSeg.Route.Points[0].AltitudeSeconds == 0 &&
            clearSeg.Route.Points[1].Kind == WaypointKind.Pass && clearSeg.Route.Points[1].AltitudeSeconds == 0 &&
            clearSeg.Route.Points[2].Kind == WaypointKind.Stop && clearSeg.Route.Points[2].AltitudeSeconds > 3.0,
            "departure_clear_map_xy defers takeoff climb to final open-sky clear waypoint");
        Close(ChestFlightMath.DepartureClearMountedLift(1.0), 0.0, "departure clear mounted lift avoids unpaired space hold under canopy");
        Close(ChestFlightMath.DepartureClearMountedLift(2.5), 1.5, "explicit departure lift override keeps positive extra lift");
        var clearFlight = new ChestPlannerOptions(TakeoffInitialLiftMeters: 8.0);
        double groundAdjSec = ChestFlightMath.DepartureClearGroundLaunchAdjustSeconds(1.0, clearFlight);
        Check(groundAdjSec is < -0.78 and > -0.85, "departure clear on-foot launch trims 7.0m excess lift back to natural hover");
        Check(Math.Abs(ChestFlightMath.AfterHold(8.0, groundAdjSec, clearFlight) - 1.0) < 0.1,
            "departure clear ground launch adjustment lands near clear lift height");

        Close(ChestFlightMath.MountedTeleportLift(8.0), 7.0, "mounted teleport lift aligns with takeoff lift minus hover");
        Close(ChestFlightMath.MountedTeleportLift(2.0), 3.0, "mounted teleport lift respects native 3m floor");
        var backProbe = ChestFlightMath.PlanWalkStep(3.0, 3.0, 0, afterDash: true, hasCamera: false, cfg);
        Check(backProbe is { Key: "backward", AbortWalk: false } && backProbe.DurationMs is >= 180 and <= 320,
            "missing camera after dash probes backward instead of charging forward");
        Check(ChestFlightMath.PlanWalkStep(2.8, 3.0, 1, afterDash: true, hasCamera: false, cfg).AbortWalk,
            "missing camera after first probe hands off to 4-way nudge");
        Check(ChestFlightMath.PlanWalkStep(3.5, 3.0, 1, afterDash: true, hasCamera: true, cfg).AbortWalk,
            "drifting farther from chest aborts walk immediately");
        Check(ChestFlightMath.PlanWalkStep(3.0, 3.0, 0, afterDash: false, hasCamera: true, cfg) is { Key: "forward", AbortWalk: false },
            "oriented walk moves forward toward chest");
        Check(ChestFlightMath.NudgeDirection(0, afterDash: true) == "backward" &&
            ChestFlightMath.NudgeDirection(0, afterDash: false) == "forward",
            "post-dash nudge turns back first");

        var walkInit = ChestFlightMath.EvaluateWalkProgress(4.4, double.PositiveInfinity, 0, movedSinceLastEval: false, cfg);
        Check(walkInit is { BestDistance: 4.4, Stalls: 0, Aborted: false },
            "walk progress initializes best distance on first observation");
        var afterTurn1 = ChestFlightMath.EvaluateWalkProgress(4.4, walkInit.BestDistance, walkInit.Stalls, movedSinceLastEval: false, cfg);
        var afterTurn2 = ChestFlightMath.EvaluateWalkProgress(4.4, afterTurn1.BestDistance, afterTurn1.Stalls, movedSinceLastEval: false, cfg);
        var afterTurn3 = ChestFlightMath.EvaluateWalkProgress(4.4, afterTurn2.BestDistance, afterTurn2.Stalls, movedSinceLastEval: false, cfg);
        Check(afterTurn3 is { BestDistance: 4.4, Stalls: 0, Aborted: false },
            "in-place turns and camera waits do not consume walk stall budget");
        var stall1 = ChestFlightMath.EvaluateWalkProgress(4.2, 4.4, 0, movedSinceLastEval: true, cfg);
        Check(stall1 is { BestDistance: 4.4, Stalls: 1, Aborted: false },
            "insufficient walk progress increments stall count");
        var improved = ChestFlightMath.EvaluateWalkProgress(3.6, stall1.BestDistance, stall1.Stalls, movedSinceLastEval: true, cfg);
        Check(improved is { BestDistance: 3.6, Stalls: 0, Aborted: false },
            "meaningful walk progress updates best distance and resets stalls");
        var stallLimit = ChestFlightMath.EvaluateWalkProgress(3.4, 3.6, cfg.ApproachStallLimit - 1, movedSinceLastEval: true, cfg);
        Check(stallLimit is { Stalls: 3, Aborted: true },
            "reaching walk stall limit aborts walk to nudge");
        var drifted = ChestFlightMath.EvaluateWalkProgress(4.0, 3.6, 0, movedSinceLastEval: true, cfg);
        Check(drifted.Aborted && drifted.Stalls == cfg.ApproachStallLimit,
            "walking farther away aborts immediately");
        Check(cfg.MaxWalkTurns == 6 && cfg.WalkApproachBudgetMs == 8500,
            "walk turn cap and budget defaults cover 360-degree visual scan and post-overshoot recovery");
        bool badWalkTurnsRejected = false;
        try { new ChestHandoffOptions { MaxWalkTurns = 0 }.Validate(); } catch (DataError) { badWalkTurnsRejected = true; }
        Check(badWalkTurnsRejected, "invalid MaxWalkTurns rejected");

        Check(cfg.DashMaxMs == 1100 && cfg.DashMinSegments == 2 && cfg.DashMaxSegments == 8 && Math.Abs(cfg.DashSegmentMeters - 3.5) < 1e-6,
            "segmented dash caps each W hold at 1.1s with 3.5m steps and 8-segment cap");
        Check(ChestFlightMath.PlanDashSegments(2.0, cfg) == 0,
            "within dash stop radius needs zero dash segments");
        Check(ChestFlightMath.PlanDashSegments(6.0, cfg) == 2 &&
            ChestFlightMath.PlanDashSegments(7.5, cfg) == 3 &&
            ChestFlightMath.PlanDashSegments(11.0, cfg) == 4,
            "typical 6-11m viewpoints allocate 2-4 segments of up to 1.1s");
        Check(ChestFlightMath.PlanDashSegments(15.6, cfg) == 5 &&
            ChestFlightMath.PlanDashSegments(27.8, cfg) == 8 &&
            ChestFlightMath.PlanDashSegments(50.0, cfg) == 8,
            "far override viewpoints scale segments up to configured 8-segment cap");
        Check(ChestFlightMath.PlanDashSegmentMs(2.0, cfg) == 0 &&
            ChestFlightMath.PlanDashSegmentMs(9.0, cfg) == 1100 &&
            ChestFlightMath.PlanDashSegmentMs(28.3, cfg) == 1100,
            "every single dash burst stays capped at 1.1s at 900 base speed");
        Check(ChestFlightMath.PlanDashSegmentMs(9.0, cfg, effectiveSpeed: 1026) is >= 900 and < 1000 &&
            ChestFlightMath.PlanDashSegmentMs(9.0, cfg, effectiveSpeed: 850) == 1100 &&
            ChestFlightMath.PlanDashSegmentMs(9.0, cfg, effectiveSpeed: 700) == 1100,
            "dash burst scales down for fast mounts and enforces hard 1.1s cap for slow mounts");
        int shortDashMs = ChestFlightMath.PlanDashSegmentMs(2.6, cfg);
        Check(shortDashMs is >= 400 and < 1000,
            "short remaining distance scales dash burst down to prevent overshoot");
        Check(!ChestFlightMath.ShouldStopDashRetry(9.2, 15.6, 1, 3, cfg),
            "normal segment progress allows next segmented burst");
        Check(ChestFlightMath.ShouldStopDashRetry(15.0, 15.6, 1, 3, cfg),
            "stalled segment under minimum progress aborts further dashing");
        Check(ChestFlightMath.ShouldStopDashRetry(4.0, 10.0, 2, 2, cfg),
            "reaching segment limit stops dashing cleanly");
        bool badDashSegmentsRejected = false;
        try { new ChestHandoffOptions { DashMinSegments = 3, DashMaxSegments = 2 }.Validate(); } catch (DataError) { badDashSegmentsRejected = true; }
        Check(badDashSegmentsRejected, "invalid dash segment range rejected");

        Check(cfg.AirInteractFallbackMs == 2000 && cfg.AirInteractOvershootFallbackMs == 2500 &&
            cfg.AirInteractOvershootMeters == 3.5 && cfg.AirInteractPromptGoneFallbackMs == 7500 &&
            cfg.PromptBrakeMs == 140 && cfg.RewardMinYuni == 200,
            "air interact fallback uses 2.0s prompt-visible, 2.5s overshoot (>3.5m), and 7.5s normal prompt-gone");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 1999, cfg.AirInteractFallbackMs, true, cfg.AirInteractPromptGoneFallbackMs),
            "air interact fallback waits 2.0s when prompt remains visible");
        Check(ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 2000, cfg.AirInteractFallbackMs, true, cfg.AirInteractPromptGoneFallbackMs),
            "air interact fallback triggers at 2.0s when prompt remains visible");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 7499, cfg.AirInteractFallbackMs, false, cfg.AirInteractPromptGoneFallbackMs, 2.9, cfg.AirInteractOvershootMeters, cfg.AirInteractOvershootFallbackMs),
            "air interact fallback extends to 7.5s when prompt vanished within normal range (<=3.5m)");
        Check(ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 7500, cfg.AirInteractFallbackMs, false, cfg.AirInteractPromptGoneFallbackMs, 2.9, cfg.AirInteractOvershootMeters, cfg.AirInteractOvershootFallbackMs),
            "air interact fallback triggers at 7.5s if no reward arrives after prompt vanished");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 2499, cfg.AirInteractFallbackMs, false, cfg.AirInteractPromptGoneFallbackMs, 4.0, cfg.AirInteractOvershootMeters, cfg.AirInteractOvershootFallbackMs),
            "overshot aerial interact waits until 2.5s before early fallback");
        Check(ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, false, 2500, cfg.AirInteractFallbackMs, false, cfg.AirInteractPromptGoneFallbackMs, 4.0, cfg.AirInteractOvershootMeters, cfg.AirInteractOvershootFallbackMs),
            "overshot aerial interact (>3.5m) falls back early at 2.5s without waiting 7.5s");
        var vScan = ChestFlightMath.PlanWalkVisual(null, 0, 0, 0, cfg);
        Check(vScan is { Action: "turn", YawDeg: 45 }, "walk visual scan sweeps 45 deg when chest not in frame");
        Check(ChestFlightMath.PlanWalkVisual(null, cfg.WalkVisualMaxTurns, 0, 0, cfg).Action == "done",
            "walk visual scan finishes after full 360-degree sweep");
        var vAim = ChestFlightMath.PlanWalkVisual(new ChestDetectionBox(0.75, 0.65, 0.1, 0.1, 0.85), 1, 0, 0, cfg);
        Check(vAim.Action == "turn" && vAim.YawDeg > 10, "walk visual centers detected chest before walking");
        var vWalk = ChestFlightMath.PlanWalkVisual(new ChestDetectionBox(0.51, 0.70, 0.1, 0.1, 0.85), 1, 0, 0, cfg);
        Check(vWalk.Action == "forward" && vWalk.DurationMs is >= 220 and <= 450,
            "walk visual steps forward toward centered chest");
        Check(ChestFlightMath.PlanWalkVisual(new ChestDetectionBox(0.51, 0.70, 0.1, 0.1, 0.85), 1, cfg.WalkVisualMaxSteps, 0, cfg).Action == "done",
            "walk visual hands off to fallback nudges after max visual steps");

        const string walkChainJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-boss","map_unit_x":0,"map_unit_y":20,"landing_map_unit_x":0,"landing_map_unit_y":0,"elevation_meters":100,"boss_name":"BossB","boss_locale":"zh-CN"}
              ],
              "walk_chains":[
                {"id":"walk-01","teleport_name":"tp-boss","chest_id":"c-walk","viewpoint_map_xy":[-10,5],"key_steps":[{"key":"A","duration_ms":4000},{"key":"W","duration_ms":5000},{"key":"A","duration_ms":2000}]}
              ],
              "chests":[
                {"id":"c-walk","source_id":9,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":-15,"map_unit_y":10}
              ]
            }
            """;
        var (walkCfg, walkOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(walkChainJson);
        var walkSeg = new ChestRoutePlanner([walkCfg], walkOpt).BuildSegments("sprout-valley", bossAtlas, null, []).Single();
        Check(walkSeg.SegmentId == "walk-01" && !walkSeg.Route.Flight && walkSeg.WalkApproach != null &&
            walkSeg.WalkApproach.Steps.Length == 3 &&
            walkSeg.WalkApproach.Steps[0] == new WalkKeyStep("left", 4000) &&
            walkSeg.WalkApproach.Steps[1] == new WalkKeyStep("forward", 5000) &&
            walkSeg.WalkApproach.Steps[2] == new WalkKeyStep("left", 2000) &&
            walkSeg.CheckpointsByWaypointIndex[1].ExitPolicy == ChestExitPolicy.SegmentEndTeleport,
            "walk_chains builds grounded teleport+walk segment without flight");

        var seqMounted = new WalkApproachSequence(new WalkApproachSpec([new("left", 4000), new("forward", 1000)]), 0);
        Check(seqMounted.Step(200, true).Kind == WalkApproachActionKind.Wait, "walk chain waits for teleport HUD settle");
        Check(seqMounted.Step(500, true) is { Kind: WalkApproachActionKind.TapDismount, Binding: "T" },
            "walk chain taps T when mounted/flying after teleport");
        Check(seqMounted.Step(1000, false) is { Kind: WalkApproachActionKind.HoldKey, Binding: "left", DurationMs: 500 },
            "walk chain begins rolling 500ms holds across 4000ms step after dismount");
        Check(seqMounted.Step(4900, false) is { Kind: WalkApproachActionKind.HoldKey, Binding: "left", DurationMs: 100 },
            "walk chain clamps final hold pulse to remaining step time");
        Check(seqMounted.Step(5000, false).Kind == WalkApproachActionKind.Release,
            "walk chain releases cleanly at step boundary");
        Check(seqMounted.Step(5080, false) is { Kind: WalkApproachActionKind.HoldKey, Binding: "forward", DurationMs: 500 },
            "walk chain advances to next key step after short gap");
        Check(seqMounted.Step(6080, false).Kind == WalkApproachActionKind.Release,
            "walk chain releases after final step");
        Check(seqMounted.Step(6380, false).Kind == WalkApproachActionKind.Done,
            "walk chain completes after final settle");

        var seqOnFoot = new WalkApproachSequence(new WalkApproachSpec([new("left", 600)]), 0);
        Check(seqOnFoot.Step(500, false) is { Kind: WalkApproachActionKind.HoldKey, Binding: "left", DurationMs: 500 },
            "walk chain skips T dismount when player is already on foot");

        const string soloPrefJson = """
            {
              "map_id":"sprout-valley",
              "teleports":[
                {"name":"tp-a","map_unit_x":0,"map_unit_y":0,"elevation_meters":100},
                {"name":"tp-b","map_unit_x":150,"map_unit_y":0,"elevation_meters":100}
              ],
              "overrides":[
                {"chest_id":"c-solo","preferred_teleport":"tp-b","solo_segment":true,"exit_policy":"SegmentEndTeleport"}
              ],
              "chests":[
                {"id":"c-solo","source_id":1,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":20,"map_unit_y":0},
                {"id":"c-a1","source_id":2,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":-20,"map_unit_y":0},
                {"id":"c-b1","source_id":3,"world_x":0,"height_y":100,"world_z":0,"map_unit_x":140,"map_unit_y":0}
              ]
            }
            """;
        var (soloCfg, soloOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(soloPrefJson);
        var soloSegs = new ChestRoutePlanner([soloCfg], soloOpt).BuildSegments("sprout-valley", bossAtlas, null, []);
        var soloSeg = soloSegs.Single(s => s.CheckpointsByWaypointIndex.Values.Any(cp => cp.ChestId == "c-solo"));
        Check(soloSegs.Count == 3 && soloSeg.CheckpointsByWaypointIndex.Count == 1 &&
            soloSeg.Route.Points[0].Position == new WorldPoint(350, 200),
            "preferred_teleport + solo_segment isolates target chest on requested anchor without merging");
        Check(ChestFlightMath.ShouldCompleteOnLateReward(true, new RewardEvidence(RewardKind.Yuni, 200, 0), cfg.RewardMinYuni),
            "late reward after air F fallback completes chest immediately");
        Check(!ChestFlightMath.ShouldCompleteOnLateReward(false, new RewardEvidence(RewardKind.Yuni, 200, 0), cfg.RewardMinYuni),
            "reward without prior interact does not auto-complete");
        Check(!ChestFlightMath.ShouldCompleteOnLateReward(true, new RewardEvidence(RewardKind.Yuni, 150, 0), cfg.RewardMinYuni),
            "sub-threshold yuni does not trigger late reward completion");
        Check(!ChestFlightMath.ShouldAbortDismount(2, 1500, cfg.DismountRetryMs) &&
            !ChestFlightMath.ShouldAbortDismount(3, 1199, cfg.DismountRetryMs) &&
            ChestFlightMath.ShouldAbortDismount(3, 1200, cfg.DismountRetryMs),
            "dismount aborts after 3 failed retries instead of stalling until checkpoint timeout");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(false, true, false, false, false, 2500, cfg.AirInteractFallbackMs),
            "grounded interact does not trigger air fallback");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, true, false, false, 2500, cfg.AirInteractFallbackMs),
            "reward evidence suppresses air fallback");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, false, true, false, 2500, cfg.AirInteractFallbackMs),
            "mimic or combat threat suppresses air fallback");
        Check(!ChestFlightMath.ShouldFallbackAirInteract(true, true, false, false, true, 2500, cfg.AirInteractFallbackMs),
            "air fallback fires at most once per checkpoint");

        // Regression tests for post-mimic takeoff standing altitude poisoning & continuous vertical hold recovery.
        var realFlightCfg = new ChestHandoffOptions
        {
            Flight = new(AscendMetersPerSecond: 9.0, DescendMetersPerSecond: 9.0, AscendDeadSeconds: 0.06, DescendDeadSeconds: 0.03),
            LaunchLiftMeters = 8.0
        };
        realFlightCfg.Validate();
        Close(ChestFlightMath.ResolveStandingZ(128.8, 159.3, chestZ: 149.26, distanceFromChestMeters: 4.0, realFlightCfg),
            149.26, "multi-layer cliff drop cell rejects 20m navmesh dip and falls back to chest Z");
        Close(ChestFlightMath.ResolveStandingZ(180.0, 190.7, chestZ: 138.04, distanceFromChestMeters: 3.0, realFlightCfg),
            138.04, "overhead cliff roof cell rejects 42m navmesh spike and falls back to chest Z");
        Close(ChestFlightMath.ResolveStandingZ(146.5, null, chestZ: 149.26, distanceFromChestMeters: 4.0, realFlightCfg),
            146.5, "walkable slope within distance-scaled tolerance uses navmesh ground Z");
        Close(ChestFlightMath.ResolveStandingZ(120.0, 149.5, chestZ: 149.26, distanceFromChestMeters: 1.0, realFlightCfg),
            149.5, "raised platform roof within surface tolerance uses obstacle Z");
        Close(ChestFlightMath.ResolveStandingZ(null, null, chestZ: 149.26, distanceFromChestMeters: 2.0, realFlightCfg),
            149.26, "missing navmesh falls back safely to chest Z");
        int recoverDownMs = ChestFlightMath.VerticalHoldMs(151.06 - 157.26, realFlightCfg);
        Check(recoverDownMs is < -700 and > -750, "post-takeoff descent uses one continuous dead-time-compensated hold");
        double afterRecover = ChestFlightMath.AfterHold(157.26, recoverDownMs / 1000.0, realFlightCfg.Flight);
        Check(Math.Abs(afterRecover - 151.06) < 0.02 && ChestFlightMath.VerticalHoldMs(151.06 - afterRecover, realFlightCfg) == 0,
            "single continuous recovery hold lands accurately on return altitude");
        Check(ChestFlightMath.VerticalHoldMs(0.2, realFlightCfg) == 0, "within altitude tolerance needs zero vertical hold");
        Check(ChestFlightMath.VerticalHoldMs(25.0, realFlightCfg) == realFlightCfg.MaxVerticalHoldMs,
            "large altitude hold clamps to safe single-hold cap");

        // Negative viewpoint altitude (force-touchdown, e.g. -10m): press extra descend into ground without poisoning next-leg climb or handoff ArrivalZ.
        const string touchdownJson = """
            {
              "map_id":"sprout-valley",
              "planner_defaults":{
                "takeoff_initial_lift_meters":8.0,
                "ascend_meters_per_second":9.0,
                "descend_meters_per_second":9.0,
                "ascend_dead_seconds":0.06,
                "descend_dead_seconds":0.03
              },
              "teleports":[
                {"name":"tp-td","map_unit_x":0,"map_unit_y":0,"elevation_meters":100.0}
              ],
              "overrides":[
                {"chest_id":"c-td-1","viewpoint_override_map_xy":[40,0],"viewpoint_altitude_above_chest_meters":-10.0,"exit_policy":"InPlaceTakeoff"},
                {"chest_id":"c-td-2","viewpoint_override_map_xy":[80,0],"viewpoint_altitude_above_chest_meters":-10.0,"exit_policy":"SegmentEndTeleport"}
              ],
              "chests":[
                {"id":"c-td-1","source_id":91,"world_x":0,"height_y":116.8,"world_z":0,"map_unit_x":48,"map_unit_y":0},
                {"id":"c-td-2","source_id":92,"world_x":0,"height_y":150.5,"world_z":0,"map_unit_x":88,"map_unit_y":0}
              ]
            }
            """;
        var (tdCfg, tdOpt) = ChestCoordinateTransform.ParseMapPlanConfigJson(touchdownJson);
        var tdSeg = new ChestRoutePlanner([tdCfg], tdOpt).BuildSegments("sprout-valley", bossAtlas, null, []).Single();
        var tdStops = tdSeg.CheckpointsByWaypointIndex.OrderBy(kv => kv.Key).ToArray();
        Check(tdStops.Length == 2, "force-touchdown pair stays in one segment");
        tdStops[0].Value.Validate();
        tdStops[1].Value.Validate();
        bool badDeepAltRejected = false;
        try { (tdStops[0].Value with { ViewpointAltitudeAboveChestMeters = -16.0 }).Validate(); } catch (DataError) { badDeepAltRejected = true; }
        Check(badDeepAltRejected, "viewpoint altitude below -15m rejected");
        double td1Desc = tdSeg.Route.Points[tdStops[0].Key].AltitudeSeconds;
        double td2Desc = tdSeg.Route.Points[tdStops[1].Key].AltitudeSeconds;
        Check(td1Desc < -1.4 && td2Desc < -1.4, "both force-touchdown viewpoints emit >10m extra descend hold");
        double climbBetween = tdSeg.Route.Points
            .Skip(tdStops[0].Key + 1).Take(tdStops[1].Key - tdStops[0].Key - 1)
            .Where(p => p.AltitudeSeconds > 0).Sum(p => ChestFlightMath.AfterHold(0, p.AltitudeSeconds, tdOpt));
        Check(climbBetween < 40.0, "post-touchdown climb starts from ground Z instead of underground -10m");
        var tdHandoff = new ChestHandoffOptions { Flight = tdOpt, LaunchLiftMeters = tdOpt.TakeoffInitialLiftMeters };
        double td1Arr = ChestFlightMath.ArrivalZ(100.0, tdSeg.Route.Points.AsSpan(0, tdStops[0].Key + 1), tdHandoff,
            tdSeg.DepartureLaunchLiftMeters, tdSeg.CheckpointsByWaypointIndex);
        double td2Arr = ChestFlightMath.ArrivalZ(100.0, tdSeg.Route.Points.AsSpan(0, tdStops[1].Key + 1), tdHandoff,
            tdSeg.DepartureLaunchLiftMeters, tdSeg.CheckpointsByWaypointIndex);
        Close(td1Arr, 116.8, "first force-touchdown ArrivalZ clamps to chest ground Z");
        Close(td2Arr, 150.5, "second force-touchdown ArrivalZ clamps to chest ground Z");
        Check(ChestFlightMath.VerticalHoldMs(116.8 - td1Arr, tdHandoff) == 0 &&
              ChestFlightMath.VerticalHoldMs(150.5 - td2Arr, tdHandoff) == 0,
            "handoff sends zero corrective altitude pulses after force-touchdown");

        // Empty-sweep safe touchdown calibration: 10m press hold + speed-aware recovery + 3m flat floor filter.
        var calFlight = new ChestPlannerOptions(AscendMetersPerSecond: 9.0, DescendMetersPerSecond: 9.0, AscendDeadSeconds: 0.06, DescendDeadSeconds: 0.03);
        var calOpts = new ChestHandoffOptions { Flight = calFlight };
        calOpts.Validate();
        int tdHold900 = ChestFlightMath.TouchdownHoldMs(10.0, 900, calOpts);
        int tdHold1026 = ChestFlightMath.TouchdownHoldMs(10.0, 1026, calOpts);
        Check(tdHold900 == 1141 && tdHold1026 == 1005,
            "10m touchdown hold scales with real OCR flight speed");
        int fastLiftMs = ChestFlightMath.VerticalHoldMs(1.6, calOpts, effectiveSpeed: 1026);
        double fastAfter = ChestFlightMath.AfterHold(100.0, fastLiftMs / 1000.0, calFlight, effectiveSpeed: 1026);
        Check(Math.Abs(fastAfter - 101.6) < 0.05, "speed-aware post-touchdown lift restores exact 1.6m target altitude before resweep");
        int stepLiftMs = ChestFlightMath.VerticalHoldMs(3.6, calOpts, effectiveSpeed: 900);
        double stepAfter = ChestFlightMath.AfterHold(98.0, stepLiftMs / 1000.0, calFlight, effectiveSpeed: 900);
        Check(Math.Abs(stepAfter - 101.6) < 0.05, "lower-floor viewpoint lifts over 2m ledge back to chest+1.6m before resweep");

        int fgw = 40;
        var flatAtlas = new AtlasInfo("sprout-valley", "1", 80, 80, 1.0);
        byte[] fTags = new byte[fgw * fgw];
        ushort[] fGq = new ushort[fgw * fgw];
        ushort[] fOq = new ushort[fgw * fgw];
        Array.Fill(fGq, (ushort)1000); // 100.0m flat floor
        Array.Fill(fOq, (ushort)65535);
        for (int r = 0; r < fgw; r++)
            for (int col = 28; col < fgw; col++)
                fGq[r * fgw + col] = 850; // 85.0m cliff drop on east side (wx >= 16)
        byte[] flatApnv = BuildSyntheticApnv(100, (ushort)fgw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, fTags, fGq, fOq, []);
        var flatMesh = NavMeshPack.Parse("sprout-valley", flatApnv, 1.0, 0, 0);
        var flatVp = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 0, 0);
        var cliffEdgeVp = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 16, 0);
        var midAirVp = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 0, 0);
        Close(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, flatMesh, flatVp, 101.8, calOpts) ?? double.NaN,
            100.0, "flat viewpoint within 4m drop approves safe touchdown floor Z");
        Close(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, flatMesh, flatVp, 103.6, calOpts) ?? double.NaN,
            100.0, "2m lower flat floor (3.6m drop from chest+1.6m) approves safe touchdown floor Z");
        Check(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, flatMesh, midAirVp, 104.5, calOpts) == null,
            "mid-air viewpoint >4m above floor rejects touchdown calibration");
        Check(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, flatMesh, cliffEdgeVp, 101.8, calOpts) == null,
            "cliff-edge viewpoint with steep 7x7 footprint spread rejects touchdown calibration");

        // 7x7 diagonal cliff, ground obstacle, and overhead canopy checks (+-1.5m at 0.5m step).
        ushort[] diagGq = (ushort[])fGq.Clone();
        diagGq[21 * fgw + 21] = 850; // diagonal corner (+2,+2 cell) cliff drop while orthogonal +-1.5m stays flat
        byte[] diagApnv = BuildSyntheticApnv(100, (ushort)fgw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, fTags, diagGq, fOq, []);
        var diagMesh = NavMeshPack.Parse("sprout-valley", diagApnv, 1.0, 0, 0);
        Check(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, diagMesh, flatVp, 101.8, calOpts) == null,
            "7x7 dense check catches diagonal corner cliff missed by orthogonal 5-point cross");
        ushort[] obsOq = (ushort[])fOq.Clone();
        obsOq[20 * fgw + 21] = 1006; // 100.6m ground rock (>0.35m above 100.0m floor, below viewpoint)
        byte[] obsApnv = BuildSyntheticApnv(100, (ushort)fgw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, fTags, fGq, obsOq, []);
        var obsMesh = NavMeshPack.Parse("sprout-valley", obsApnv, 1.0, 0, 0);
        Check(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, obsMesh, flatVp, 101.8, calOpts) == null,
            "7x7 dense check rejects ground obstacle protruding >0.35m below viewpoint");
        ushort[] canopyOq = (ushort[])fOq.Clone();
        canopyOq[20 * fgw + 21] = 1200; // 120.0m high tree canopy well above 101.8m viewpoint
        byte[] canopyApnv = BuildSyntheticApnv(100, (ushort)fgw, 2f, -40f, -40f, 0f, 0.1f, 0f, 0.1f, fTags, fGq, canopyOq, []);
        var canopyMesh = NavMeshPack.Parse("sprout-valley", canopyApnv, 1.0, 0, 0);
        Close(ChestFlightMath.ResolveSafeTouchdownFloorZ(flatAtlas, canopyMesh, flatVp, 101.8, calOpts) ?? double.NaN,
            100.0, "high overhead tree canopy above viewpoint does not falsely reject flat touchdown ground");

        // 8-sector safe dismount cliff guard (live NavMesh + zero-NavMesh baked radii).
        var cliffChest = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 14, 0);
        var radii = ChestFlightMath.ResolveSafeDismountRadii(flatAtlas, flatMesh, cliffChest, 100.0, calOpts);
        Check(radii is { Length: 8 } && radii[0] < 2.0 && radii[4] >= 5.0,
            "8-sector safe dismount radii tightly cap cliff side (east) while keeping flat side (west) open");
        var overCliff = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 18, 0);
        var onFlatSide = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 11, 0);
        Check(!ChestFlightMath.IsSafeToDismount(overCliff, 101.6, cliffChest, 100.0, null, flatAtlas, flatMesh, calOpts),
            "live navmesh blocks airborne dismount over >=3m cliff drop");
        Check(ChestFlightMath.IsSafeToDismount(onFlatSide, 101.6, cliffChest, 100.0, null, flatAtlas, flatMesh, calOpts),
            "live navmesh permits dismount on flat side within 3m");
        Check(!ChestFlightMath.IsSafeToDismount(overCliff, 101.6, cliffChest, 100.0, radii, flatAtlas, null, calOpts),
            "zero-navmesh baked 8-sector guard blocks dismount when overshot onto cliff side");
        Check(ChestFlightMath.IsSafeToDismount(onFlatSide, 101.6, cliffChest, 100.0, radii, flatAtlas, null, calOpts),
            "zero-navmesh baked 8-sector guard permits dismount on safe flat side");
        var farFlatSide = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 3, 0); // 11m west on flat side (maxed-out 7.0m sector)
        Check(ChestFlightMath.IsSafeToDismount(farFlatSide, 101.6, cliffChest, 100.0, radii, flatAtlas, null, calOpts),
            "maxed-out flat sector permits dismount beyond 8m probe horizon instead of false cliff block");
        var overChestCenter = ChestCoordinateTransform.MapUnitsToWorld(flatAtlas, 15.5, 0); // 1.5m from chest center (within 2.0m overhead drop zone)
        Check(ChestFlightMath.IsSafeToDismount(overChestCenter, 105.0, cliffChest, 100.0, radii, flatAtlas, null, calOpts),
            "dismounting directly above chest platform (<=2m) is allowed even when hovering high");
        Check(ChestFlightMath.PlanOverheadHopMs(1.8, calOpts, 900) == 0 &&
            ChestFlightMath.PlanOverheadHopMs(3.0, calOpts, 900) is >= 140 and <= 300 &&
            ChestFlightMath.PlanOverheadHopMs(12.0, calOpts, 900) == calOpts.OverheadRepositionMaxHopMs &&
            ChestFlightMath.PlanOverheadHopMs(5.0, calOpts, 1050) < ChestFlightMath.PlanOverheadHopMs(5.0, calOpts, 800),
            "overhead XY reposition hop scales with distance and mount speed within safe bounds");

        // Baked JSON parsing for safe_dismount_radii.
        const string bakedWithRadii = """
            {
              "schema_version":1,"map_id":"test-map",
              "source_config_sha256":"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
              "atlas":{"revision":"1","width":400,"height":400,"meters_per_pixel":1},
              "teleports":[{"name":"start","ground_altitude_meters":100}],
              "caves":[],
              "chests":[{"chest_id":"c","world_xyz":[1,100,3],"viewpoint_map_xy":[30,10],
                "viewpoint_altitude_above_chest_meters":1.6,"under_canopy":false,
                "exit_policy":"InPlaceTakeoff","standing_z_meters":100.0,
                "touchdown_floor_z":100.0,"safe_dismount_radii":[1.0,2.0,5.0,6.0,7.0,6.0,5.0,2.0]}],
              "leg_nodes":[[0,10],[30,10]],"leg_ceilings":[[0,1,115]]
            }
            """;
        var parsedRadii = ChestBakedStaticNav.ParseJson(bakedWithRadii, "test-map");
        Check(parsedRadii.TryGetSafeDismountRadii("c") is { Length: 8 } pr && pr[0] == 1.0 && pr[4] == 7.0,
            "baked static nav parses 8-sector safe_dismount_radii");
        bool badRadiiRejected = false;
        try { ChestBakedStaticNav.ParseJson(bakedWithRadii.Replace("[1.0,2.0,5.0,6.0,7.0,6.0,5.0,2.0]", "[1.0,2.0]"), "test-map"); }
        catch (System.Text.Json.JsonException) { badRadiiRejected = true; }
        Check(badRadiiRejected, "baked static nav rejects malformed safe_dismount_radii");

        // Multi-frame ChestSweepWindow confirmation and early ascent confirmation.
        var win = new ChestSweepWindow();
        Check(!win.Add(null, 90) && !win.Add(null, 90) && win.Add(null, 90) && !win.Confirmed,
            "sweep window finishes empty direction in 3 frames");
        win.Reset();
        var boxA = new ChestDetectionBox(0.50, 0.50, 0.08, 0.08, 0.85);
        var boxB = new ChestDetectionBox(0.52, 0.51, 0.08, 0.08, 0.88);
        Check(!win.Add(boxA, 90) && win.Add(boxB, 90) && win.Confirmed && win.ConfirmedEarly,
            "sweep window confirms immediately on 2 consistent frames");
        win.Reset();
        var boxFar = new ChestDetectionBox(0.70, 0.50, 0.08, 0.08, 0.80);
        Check(!win.Add(boxA, 90) && !win.Add(boxFar, 90) && !win.Confirmed && win.Add(boxA, 90) && win.Confirmed,
            "inconsistent hits require 3rd hit before confirming");
        Check(!win.Drifted(93, 5) && win.Drifted(102, 5), "sweep window detects heading drift");

        // Aim bearing matching & reacquire sequence.
        var originPt = new WorldPoint(100, 100);
        var eastChest = new WorldPoint(112, 100);
        var nearChest = new WorldPoint(103.4, 100);
        double eastBearing = Geometry.Bearing(originPt, eastChest);
        Check(ChestFlightMath.MatchesSearchBearing(originPt, eastChest, eastBearing, boxA, calOpts),
            "centered chest matches search bearing");
        Check(!ChestFlightMath.MatchesSearchBearing(originPt, eastChest, eastBearing + 120, boxA, calOpts),
            "far off-bearing detection is filtered out");
        Check(ChestFlightMath.MatchesSearchBearing(originPt, nearChest, eastBearing + 54, boxA, calOpts),
            "close-range chest within 6m is not rejected by minimap bearing jitter");
        Close(ChestFlightMath.ReacquireHeading(100, 0, 120), 85, "first reacquire probes -15 deg");
        Close(ChestFlightMath.ReacquireHeading(100, 1, 120), 115, "second reacquire probes +15 deg");
        Close(ChestFlightMath.ReacquireHeading(100, 2, 120), 120, "third reacquire falls back to map bearing");

        // Shared VerticalMotion.Adjustment & DailyChestLedger revision tracking.
        var fs = new FlightSpeed();
        var adj = VerticalMotion.Adjustment(fs, 1000, 3.6, 1800);
        Check(adj.Milliseconds == 752 && Math.Abs(adj.Meters - 3.6) < 0.15,
            "shared VerticalMotion.Adjustment computes Stop-mode hold and expected rise");
        var revLedger = new DailyChestLedger();
        var revCycle = new DateOnly(2026, 12, 21);
        revLedger.RecordOutcome("c1", revCycle, new ChestOutcome(ChestOutcomeStatus.CollectedNormal, RecoveryHint.InPlaceMounted, "ok",
            Reward: new RewardEvidence(RewardKind.Yuni, 200, 0), MinSingleYuniChecked: 200), DateTimeOffset.UtcNow);
        var pending1 = revLedger.PendingWrites();
        Check(pending1.Length == 1 && pending1[0].Key == revCycle && pending1[0].Value == 1,
            "ledger marks cycle dirty with revision 1 after outcome");
        revLedger.RecordOutcome("c2", revCycle, new ChestOutcome(ChestOutcomeStatus.Empty, RecoveryHint.InPlaceMounted, "empty"), DateTimeOffset.UtcNow);
        revLedger.MarkSaved(revCycle, pending1[0].Value);
        Check(revLedger.PendingWrites().Length == 1 && revLedger.PendingWrites()[0].Value == 2,
            "stale save completion never clears newer ledger revision");
        revLedger.MarkSaved(revCycle, 2);
        Check(revLedger.PendingWrites().Length == 0, "current revision mark clears dirty flag");

        // Option A defaults: pre-dash drop disabled, fresh bearing TTL, overhead XY reposition, coarse sweep tolerance, and tight dash aim.
        Check(calOpts.PreDashDropMeters == 0.0 && calOpts.ConfirmedBearingTtlMs == 2500 &&
            calOpts.OverheadDropRadiusMeters == 2.0 && calOpts.OverheadRepositionClimbMeters == 1.8 &&
            calOpts.OverheadRepositionMaxHops == 3 && calOpts.OverheadRepositionMaxTurns == 6 &&
            calOpts.OverheadRepositionAimToleranceDeg == 10.0 && calOpts.EmptyTouchdownHoverFloorMeters == 1.0 &&
            calOpts.DashAimToleranceDeg == 3.0 && calOpts.SweepAimToleranceDeg == 12.0 &&
            calOpts.InitialSweepMaxTurns == 6 && calOpts.MaxSweepTurnsPerAngle == 2,
            "option A defaults configured cleanly");
        bool badInitialSweepRejected = false;
        try { new ChestHandoffOptions { InitialSweepMaxTurns = 1 }.Validate(); } catch (DataError) { badInitialSweepRejected = true; }
        Check(badInitialSweepRejected, "invalid InitialSweepMaxTurns rejected");
        bool badOvershootRejected = false;
        try { new ChestHandoffOptions { AirInteractOvershootMeters = 0.5 }.Validate(); } catch (DataError) { badOvershootRejected = true; }
        Check(badOvershootRejected, "invalid AirInteractOvershootMeters rejected");
        bool badSweepTolRejected = false;
        try { new ChestHandoffOptions { SweepAimToleranceDeg = 25.0 }.Validate(); } catch (DataError) { badSweepTolRejected = true; }
        Check(badSweepTolRejected, "invalid SweepAimToleranceDeg exceeding FOV coverage rejected");
        Check(!ChestFlightMath.CanDashOnFreshVisualCenter(1000, 1400, 2500, hasCamera: false, lostElapsedMs: 400, cameraMissingFallbackMs: 500),
            "fresh visual center waits for camera fallback grace before authorizing blind dash");
        Check(ChestFlightMath.CanDashOnFreshVisualCenter(1000, 1600, 2500, hasCamera: false, lostElapsedMs: 600, cameraMissingFallbackMs: 500),
            "fresh visual center authorizes bounded dash when camera stays missing past grace");
        Check(!ChestFlightMath.CanDashOnFreshVisualCenter(1000, 4000, 2500, hasCamera: false, lostElapsedMs: 600, cameraMissingFallbackMs: 500),
            "expired visual center never authorizes blind dash");

        // Late mimic pair (> 2.0s after F disappears) still triggers combat across AwaitReward, while late pure HP bar alone does not.
        var lateSpec = new ChestCheckpointSpec(
            WaypointIndex: 1, WaypointId: "wp-late", ChestId: "c-late", SourceId: 100999,
            MapId: "sprout-valley", ChestPosition: new ChestPoint3D(0, 0, 100), ViewpointPosition: new WorldPoint(0, 0));
        var promotedFinal = ChestFlightMath.ResolveEffectiveExitPolicy(lateSpec, 0);
        Check(promotedFinal.ExitPolicy == ChestExitPolicy.SegmentEndTeleport,
            "final uncompleted chest in segment promotes to SegmentEndTeleport to skip redundant takeoff");
        Check(ChestFlightMath.MatchesCheckpointIdentity(lateSpec, promotedFinal),
            "promoted final segment checkpoint still matches planned checkpoint identity in handoff Begin");
        Check(!ChestFlightMath.MatchesCheckpointIdentity(lateSpec, promotedFinal with { ChestId = "other" }),
            "mismatched ChestId fails checkpoint identity check");
        Check(ChestFlightMath.ResolveEffectiveExitPolicy(lateSpec, 1).ExitPolicy == ChestExitPolicy.InPlaceTakeoff,
            "non-final chest in segment preserves InPlaceTakeoff");
        var latePolicy = new ChestCheckpointPolicy(new ChestCheckpointPolicyConfig());
        latePolicy.Begin(lateSpec, 10000);
        var lateCtx = new ChestCheckpointContext("sprout-valley", "seg-late", "route-late", 1, "wp-late", "c-late", new(0, 0), 0.1, 0, 0, true, true);
        var lateF = new ChestPerceptionSnapshot(1, 10100, 3840, 2160, true, true, false, null, null, [], new RewardEvidence());
        Check(latePolicy.Step(lateCtx, lateF).Intent == ChestIntent.PressF, "late mimic test presses F");
        var lateGone = new ChestPerceptionSnapshot(2, 10300, 3840, 2160, false, true, false, null, null, [], new RewardEvidence());
        Check(latePolicy.Step(lateCtx with { ElapsedSeconds = 0.3 }, lateGone).Intent == ChestIntent.WaitNextFrame, "F disappears and enters AwaitReward");
        var wildHpBar = new ChestDetectionBox(0.5, 0.35, 0.1, 0.02, 0.9);
        var latePureHp = new ChestPerceptionSnapshot(3, 15500, 3840, 2160, false, true, false, null, null, [wildHpBar], new RewardEvidence());
        var latePureHpDecision = latePolicy.Step(lateCtx with { ElapsedSeconds = 5.5 }, latePureHp);
        Check(latePureHpDecision.Phase == ChestPhase.AwaitReward && latePureHpDecision.Intent != ChestIntent.DismountT,
            "pure new HP bar past 2s post-F window does not false-trigger combat");
        var lateMimicBox = new ChestDetectionBox(0.5, 0.42, 0.14, 0.16, 0.92);
        var lateMimic1 = new ChestPerceptionSnapshot(4, 16320, 3840, 2160, false, true, false, null, lateMimicBox, [wildHpBar], new RewardEvidence());
        Check(latePolicy.Step(lateCtx with { ElapsedSeconds = 6.32 }, lateMimic1).Intent == ChestIntent.WaitNextFrame,
            "first late high-confidence mimic frame arms pair detector");
        var lateMimic2 = new ChestPerceptionSnapshot(5, 16780, 3840, 2160, false, true, false, null, lateMimicBox, [wildHpBar], new RewardEvidence());
        Check(latePolicy.Step(lateCtx with { ElapsedSeconds = 6.78 }, lateMimic2).Intent == ChestIntent.DismountT,
            "second late high-confidence mimic frame within 0.6s triggers combat and dismount");

        bool badPreDashRejected = false;
        try { new ChestHandoffOptions { PreDashDropMeters = 5.0 }.Validate(); } catch (DataError) { badPreDashRejected = true; }
        Check(badPreDashRejected, "invalid PreDashDropMeters rejected");
        bool badTtlRejected = false;
        try { new ChestHandoffOptions { ConfirmedBearingTtlMs = 100 }.Validate(); } catch (DataError) { badTtlRejected = true; }
        Check(badTtlRejected, "invalid ConfirmedBearingTtlMs rejected");
        bool badOverheadRejected = false;
        try { new ChestHandoffOptions { OverheadDropRadiusMeters = 0.2 }.Validate(); } catch (DataError) { badOverheadRejected = true; }
        Check(badOverheadRejected, "invalid OverheadDropRadiusMeters rejected");
        ChestHandoffBoundaryChecks(calOpts);
    }
}
