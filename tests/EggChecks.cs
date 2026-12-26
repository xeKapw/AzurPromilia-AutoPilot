using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Plugins.EggThief;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void EggChecks()
    {
        var nestMap = new AtlasInfo(Width: 100);
        Nest[] nests = [new("a", "", new(10, 5), 1), new("b", "", new(18, 5), 1)];
        Check(EggTargets.Match(nests, nestMap, new(11, 5))?.Id == "a", "egg.receiptNearest");
        Check(EggTargets.Match(nests, nestMap, new(14, 5)) == null &&
            EggTargets.Match(nests, nestMap, new(30, 5)) == null, "egg.receiptNoGuess");
        var vocabulary = new EggWords(["Egg"], ["Found", "x1"], ["Sell"]);
        Check(EggPrompt.FromIcons([(.81, 1178, 569), (.80, 1170, 623)]) is { Rows: 2, Selected: true, Wheel: 0 },
            "egg.currentRowWinsOverStrongerIcon");
        Check(EggPrompt.FromIcons([(.91, 1170, 569)]) is { Rows: 1, Selected: true, Wheel: 0 } &&
            EggPrompt.FromIcons([(.82, 1172, 568), (.9, 1180, 623)]) is { Rows: 2, Selected: true, IconY: 568 },
            "egg.highlightFollowsIconNotRow");
        Check(EggPrompt.FromIcons([(.8, 1178, 515), (.8, 1178, 569), (.8, 1170, 623), (.8, 1178, 677)])
                is { Rows: 4, Selected: true } &&
            EggPrompt.FromIcons([(.8, 1170, 623), (.8, 1178, 677), (.8, 1178, 731), (.8, 1178, 785)])
                is { Rows: 4, Selected: true }, "egg.fourPickups");
        Check(EggPrompt.FromIcons([(.8, 1178, 515)]) is { Offset: -2, Wheel: 120, Selected: false } &&
            EggPrompt.FromIcons([(.8, 1178, 785)]) is { Offset: 3, Wheel: -120, Selected: false },
            "egg.outerRowsOneNotch");
        Check(EggPrompt.FromIcons([(.91, 1178, 515), (.75, 1178, 677)]) is { Rows: 2, Offset: 1, Wheel: -120 },
            "egg.nearestPickupAcrossGaps");
        var uncertain = EggPrompt.FromIcons([(.78, 1174, 596)]);
        var unselected = EggPrompt.FromIcons([(.81, 1178, 569)]);
        Check(uncertain.TryPickup(0, 0) && uncertain.TryPickup(1, 0) && !uncertain.TryPickup(2, 0) &&
            !unselected.TryPickup(0, 0) && unselected.TryPickup(0, 1) && !unselected.TryPickup(1, 1) &&
            unselected.TryPickup(1, 2) && !unselected.TryPickup(2, 3) &&
            EggPrompt.FromIcons([(.8, 1170, 569)]).TryPickup(2, 2), "egg.limitedFallbackThenNormalSelection");
        Check(EggPrompt.FromIcons([(.4, 1178, 569), (.65, 1170, 623)]) is { Rows: 0, Selected: false, Wheel: 0 } &&
            !default(EggPrompt).TryPickup(0, 1),
            "egg.noPickupNoInput");
        Check(FineApproach.CanReachNest(.3, 180, null) && FineApproach.CanReachNest(1.2, 350, 12) &&
            !FineApproach.CanReachNest(1.3, 0, 0) && !FineApproach.CanReachNest(.6, 90, 130) &&
            !FineApproach.CanReachNest(.45, 90, null), "egg.closeAndFacingForBlindPickup");
        Check(FineApproach.LandingKeys(.26, 53, 55, 202, 201) is ["backward", "left"] &&
            FineApproach.LandingKeys(.34, 265, 264, 133, 114) is ["backward", "right"] &&
            FineApproach.LandingKeys(.19, 307, 308, 120, 115) is ["backward"], "egg.faceNestAfterDismount");
        Check(FineApproach.LandingKeys(.8, 355, 2, 3, 106) is ["forward"] &&
            FineApproach.LandingKeys(.5, 5, 355, 275, 100) is ["right"] &&
            FineApproach.LandingKeys(.4, 270, 275, 0, 80) is ["left"], "egg.keysRelativeToCamera");
        Check(FineApproach.LandingKeys(.17, 180, 180, 0, 0) == null &&
            FineApproach.LandingKeys(.5, 180, 142, 0, 0) == null &&
            FineApproach.LandingKeys(.6, 180, 180, null, 0) == null &&
            FineApproach.LandingKeys(.6, 180, 180, 0, null) == null &&
            FineApproach.LandingKeys(.6, 180, 180, 0, 175) == null &&
            FineApproach.LandingKeys(3, 180, 180, 0, 0) == null, "egg.skipUnsafeLandingTurn");
        Check(!FineApproach.CanReachNest(.26, 53, 201) && !FineApproach.CanReachNest(.19, 307, 115) &&
            FineApproach.CanReachNest(.26, 53, 56) && FineApproach.CanReachNest(.1, 53, 201),
            "egg.deferBlindWhileFacingAway");
        Check(FineApproach.LandingKeys(.7, 90, 92, 0, 90, afterBlind: true) is ["right"] &&
            FineApproach.LandingKeys(.38, 90, 92, 0, 90, afterBlind: true) == null &&
            FineApproach.LandingKeys(.8, 90, 10, 0, 90, afterBlind: true) == null &&
            FineApproach.LandingKeys(.8, 90, 92, null, 90, afterBlind: true) == null,
            "egg.nudgeOnlyWithRoomAndFreshDirectionWhileWaiting");
        Check(FineApproach.BlindOpportunity(0, -1, false, false) &&
            !FineApproach.BlindOpportunity(0, 0, false, false) &&
            FineApproach.BlindOpportunity(0, 0, true, false) &&
            !FineApproach.BlindOpportunity(4, 3, false, false) &&
            FineApproach.BlindOpportunity(5, 3, false, false) &&
            FineApproach.BlindOpportunity(10, 9, false, true) &&
            !FineApproach.BlindOpportunity(10, 10, false, true), "egg.spaceBlindAttemptsAcrossSearch");
        Check(!FineApproach.CanDropNearby(.52, false, 4, true, false, false) &&
            !FineApproach.CanDropNearby(.52, false, 10, false, false, false) &&
            FineApproach.CanDropNearby(.52, false, 10, true, false, false) &&
            !FineApproach.CanDropNearby(.68, false, 10, true, false, false),
            "egg.stallRequiresSeveralAdjustmentsAndCloseFix");
        Check(FineApproach.CanDropNearby(.45, false, 18, false, true, false) &&
            FineApproach.CanDropNearby(.76, false, 14, false, true, false) &&
            !FineApproach.CanDropNearby(.81, false, 14, false, true, false) &&
            FineApproach.CanDropNearby(.60, false, 0, false, false, true),
            "egg.tryDismountBeforeRetry150118");
        Check(FineApproach.CanDropNearby(.48, true, 14, false, true, false) &&
            !FineApproach.CanDropNearby(.51, true, 18, true, true, true),
            "egg.protectOffsetDrop");
        Check(vocabulary.Match([new("Found Herb", new(20, 10, 60, 15))], new(0, 0, 100, 60), true) == null,
            "egg.herbIsNotReward");
        Check(vocabulary.Name("Found: [Blue Egg] x1") == "BlueEgg", "egg.lootName");
        Check(vocabulary.Name("Egg") == null && vocabulary.Name("Sell Blue Egg") == null &&
            vocabulary.Name("Rare Egg") == "RareEgg", "egg.noInventedName");
        Check(vocabulary.Name("Rare Blue Egg", "BlueEgg") == "RareBlueEgg" &&
            vocabulary.Name("Blue Egg", "RareBlueEgg") == "RareBlueEgg" &&
            vocabulary.Name("Egg", "BlueEgg") == "BlueEgg" &&
            vocabulary.Name("Blue Egg", "BiueEgg") == "BlueEgg", "egg.rewardReread");
        var before = new EggReceipt("", "", new(5, 5, 16, 16), new(0, 5, 4, 2));
        var loot = before with { Loot = "Found Blue Egg" };
        var both = loot with { Card = "Blue Egg" };
        Check(loot.ChangedFrom(before) == before.Side && both.ChangedFrom(before) == before.Center &&
            both.ChangedFrom(loot) == before.Center && both.ChangedFrom(both) == null, "egg.newRewardOnly");
        // Pure corridor geometry. The centreline, steering margin and both end caps must clear.
        WorldPoint start = new(0, 0), goal = new(230, 0);
        var straight = FlightPlanner.LowerCruise(start, goal, 164, 325, _ => 140);
        Check(straight is (164, null), "egg.lowStraight");
        Check(FlightPlanner.LowerCruise(start, goal, 167, 179, _ => 195, surveyed: false)
            is (207, null), "egg.unsurveyedTreetops");
        var detour = FlightPlanner.LowerCruise(start, goal, 164, 325,
            c => c.X is >= 163 and <= 180 && Math.Abs(c.Z) <= 8 ? 305 : 179);
        Check(detour.Bend is { } bend && Route.GentleBend(start, bend, goal) &&
            detour.Height == 191 && Math.Abs(bend.Y) <= 30, "egg.oneBend");
        Check(FlightPlanner.LowerCruise(start, goal, 164, 325, c => c.X == 100 ? 305 : 140)
            is (317, null), "egg.doNotCrossUnknownUnderside");
        Check(FlightPlanner.LowerCruise(start, goal, 164, 325, c => c.X == 150 ? null : 140)
            is (325, null), "egg.missingCorridor");
        Check(FlightPlanner.LowerCruise(new(0, 60), start, 151, 199,
            c => c is { X: 6, Z: 33 } ? 170 : 125) is (182, null), "egg.sideClearance");
        Check(FlightPlanner.LowerCruise(start, goal, 164, 325, c => c.X == 234 ? 277 : 140)
            is (289, null), "egg.approachEndCap");
        Check(FlightPlanner.LowerCruise(start, goal, 164, 196, c => c is { X: 120, Z: 0 } ? 182 : 170)
            is (194, null), "egg.noSmallDetour");
        var order = EggOrder.Order(new double[,] {
            { 0, 82, 30 }, { 12, 0, 30 }, { 25, 100, 0 }, { 10, 80, 10 }
        }, [10, 80, 10]);
        Check(order.Length == 3 && order[0].From == 3 && order[1].From == order[0].To &&
            order[2].From == order[1].To && order.Select(o => o.To).Distinct().Count() == 3, "egg.planOnce");
        Check(Math.Abs(Array.FindIndex(order, o => o.To == 0) - Array.FindIndex(order, o => o.To == 1)) == 1,
            "egg.nearbyBeforeDistant");
        Check(EggOrder.Order(new double[,] { { 0, 13 }, { 13, 0 }, { 29, 10 } }, [10, 10])[0].To == 1,
            "egg.recentOrigin");
        Check(EggOrder.Order(new double[,] { { 0, 40 }, { 12, 0 }, { 11, 22 } }, [10, 10], true)[0].To == 0,
            "egg.startNearby");
        var reset = new DateTimeOffset(2026, 12, 24, 4, 0, 0, TimeSpan.FromHours(8));
        var day = DiscoverySnapshot.ScanDay(reset);
        EggHistoryChecks(reset.ToUniversalTime(), day);
        foreach (string id in new[] { "sprout-valley", "felis" })
        {
            var atlas = new AtlasInfo(id);
            double u = atlas.UnitsPerMeter;
            WorldPoint At(double dx) => new(250 + dx * u, 500);
            KiboSite Site(string key, double dx) => new(key, "egg", "", key, At(dx).X, 500, 1, false, 105, []);
            var catalog = new KiboMap(id, "1", [Site("a", 0), Site("b", 3), Site("c", 25)]);
            Discovery Row(int key, double dx, string kind = "discovery.egg") =>
                new(key, reset, kind, At(dx), id, "patrol", "");
            (Nest[] Pending, HashSet<string> Marked) Targets(params Discovery[] rows) => EggTargets.Today(catalog, atlas, new(rows,
                new Dictionary<long, DiscoveryMeasurement>()), day);
            Nest[] Eligible(params Discovery[] rows) => Targets(rows).Pending;
            var marked = Targets(Row(31, 0), Row(32, 0, "discovery.suspectEgg") with { Review = "caught" },
                Row(33, 3) with { Review = "falsePositive" }, Row(34, 25) with { Review = "caught", Time = reset.AddTicks(-1) },
                Row(35, 1.5) with { Review = "caught" }, Row(36, 3, "discovery.special") with { Review = "caught" },
                Row(37, 25) with { Review = "caught", MapId = "other" }, Row(38, 25));
            Check(marked.Marked.SetEquals(["a"]) && marked.Pending is [{ Id: "c" }], "egg.manualMarkByNestAndDay");
            var undone = Targets(Row(39, 3) with { Review = "" });
            Check(undone.Marked.Count == 0 && undone.Pending is [{ Id: "b" }], "egg.undoManualMark");
            Check(Eligible(Row(1, 0) with { Time = reset.AddMilliseconds(-1) }).Length == 0, "egg.scanDay");
            Check(Eligible(Row(2, .2, "discovery.suspectEgg"), Row(3, 0), Row(4, .1))
                is [{ Id: "a", Suspect: false }], "egg.distinct");
            Check(Eligible(Row(5, 1.5), Row(6, 25) with { Review = "caught" }, Row(7, 40),
                Row(8, 0) with { MapId = "other" }).Length == 0, "egg.exclusions");
            Check(Eligible(Row(9, 3.1, "discovery.suspectEgg")) is [{ Id: "b", Suspect: true }], "egg.suspect");
            var found = new MappedDiscovery(10, reset, "discovery.egg", At(0), id, "patrol", "", null, null, null, null);
            var receipt = new EggResult(reset, id, "a", "", "egg.taken", null, null, 1);
            var later = receipt with { Time = reset.AddMinutes(1) };
            Check(EggTargets.Receipts([found], [receipt, later, later with { Time = reset.AddDays(1) },
                later with { Time = reset.AddMinutes(2), Reason = "egg.skipped" }], catalog, atlas)
                .Single().Receipt == later, "egg.discoveryLinksLatestSuccessOnSameDay");
            Check(EggTargets.PreviewHistory(Enumerable.Repeat(later, 101).Append(receipt), DiscoverySnapshot.ScanDay(reset.AddDays(1)),
                receipt.Id, receipt.Time).Last() == receipt, "egg.discoveryLinkBeyondPreview");
            var results = new[] { receipt, receipt with { Id = "c", Map = "other" },
                receipt with { Id = "c", Reason = "egg.skipped" } };
            Check(EggTargets.Captured([found, found with { Id = 11, Kind = "discovery.suspectEgg" },
                found with { Id = 12, Position = At(1.5) }, found with { Id = 13, Position = At(25) },
                found with { Id = 14, Time = reset.AddTicks(-1) }, found with { Id = 15, MapId = "other" }],
                results, catalog, atlas).SequenceEqual([10L, 11L]), "egg.receiptScope");
            Check(!EggTargets.Captured([found with { Review = "" }, found with { Review = "falsePositive" },
                found with { Review = "caught" }, found with { Unlocated = true }, found with { Kind = "discovery.special" }],
                results, catalog, atlas).Any(), "egg.receiptManualOverride");
            Discovery[] raw = [Row(20, 0), Row(21, 0) with { Review = "" }, Row(22, 0) with { Review = "falsePositive" },
                Row(23, 0, "discovery.special"), Row(24, 25) with { Review = "caught" }];
            var snapshot = new DiscoverySnapshot(raw, new Dictionary<long, DiscoveryMeasurement>());
            var effective = EggTargets.Effective(snapshot, raw, results, catalog, atlas);
            Check(effective.Select(d => d.Review).SequenceEqual(["caught", "", "falsePositive", null, "caught"]) &&
                raw[0].Review == null && EggTargets.Effective(snapshot, raw, [], catalog, atlas)[0].Review == null,
                "egg.receiptProjectionIsReversible");
            var projected = snapshot with { Rows = effective };
            var pins = projected.OverlayPins(atlas, true, true, day, includeCaught: true)
                .Select(d => new OverlayPin(d.Position, d.Kind, d, Done: d.Review == "caught")).ToArray();
            Check(projected.OverlayPins(atlas, true, true, day).Select(d => d.Id).SequenceEqual([21L, 23L]) &&
                OverlayPin.Nearest(pins, At(0), "egg")?.Scan?.Id == 21 &&
                OverlayPin.CustomPins(pins, null, atlas, ["discovery.egg"], []).Single().Scan?.Id == 21 &&
                OverlayPin.Nearest(pins, At(0)) is { Done: true, Scan.Id: 20 }, "egg.receiptDisplayTrackAndToggle");
            var pending = pins[0] with { Done = false };
            Check(pending.ReviewChange(effective[0], toggle: true) == "" &&
                pending.ReviewChange(effective[0], toggle: false) == null &&
                pins[0].ReviewChange(effective[0], toggle: false) == "" &&
                pending.ReviewChange(raw[0] with { Review = "" }, toggle: false) == "caught" &&
                pending.ReviewChange(raw[0] with { Review = "falsePositive" }, toggle: true) == null,
                "egg.receiptOverrideAndStaleMark");
            var fine = new FineApproach(atlas, true);
            Check(FineApproach.ReleasePoint(atlas, At(0), null) == At(0) &&
                FineApproach.ReleasePoint(atlas, At(0), [0, 0]) == At(0), "egg.noDropBias");
            var drop = FineApproach.ReleasePoint(atlas, At(0), [1.8, 1.8]);
            Close(Geometry.Bearing(drop, At(0)), 315, "egg.releaseFacesNorthWest");
            Close(atlas.DistanceMeters(drop, At(0)) - .52,
                1.8 * Math.Sqrt(2) * atlas.MetersPerPixel / u, "egg.offsetInAtlasPixels");
            var north = FineApproach.LandingPoint(atlas, At(0), [0, -10]);
            var release = FineApproach.ReleasePoint(atlas, At(0), [0, -10]);
            Close(Geometry.Bearing(north, At(0)), 180, "egg.walkSouth");
            Close(atlas.DistanceMeters(north, At(0)), 10 * atlas.MetersPerPixel / u, "egg.northTenPixels");
            Close(atlas.DistanceMeters(release, north), .52, "egg.releaseBeyondLanding");
            var ground = new FineApproach(atlas, false);
            Check(ground.WalkingIn(north, At(0), north) && ground.WalkingIn(release, At(0), north) &&
                !ground.WalkingIn(At(0), At(0), north) && !ground.WalkingIn(At(2), At(0), north) &&
                !ground.WalkingIn(north, At(0), null) && !fine.WalkingIn(north, At(0), north),
                "egg.walkOnlyOnAuthoredGroundSegment");
            Check(ground.Step(north, At(0), 180, 0, false, true) is { Keys: ["forward"], Ms: <= 185 },
                "egg.walkBackToNest");
            Check(FineApproach.NeedsFacingTap(.86, -15, 318, 8, true) &&
                FineApproach.NeedsFacingTap(.52, 17, 332, 293, true) &&
                FineApproach.NeedsFacingTap(3, 0, 180, null, true), "egg.faceAfterTurn");
            Check(!FineApproach.NeedsFacingTap(.35, 0, 318, 8, true) &&
                !FineApproach.NeedsFacingTap(.86, -60, 4, 8, true) &&
                !FineApproach.NeedsFacingTap(.86, -25, 4, 339, true) &&
                !FineApproach.NeedsFacingTap(.86, 0, 358, 5, true) &&
                !FineApproach.NeedsFacingTap(.86, 0, 180, null, false), "egg.skipUnsafeOrRedundantTap");
            Check(FineApproach.NeedsFacingTap(.8, -4, 2, 2, false, true) &&
                !FineApproach.NeedsFacingTap(.38, 0, 2, 2, true, true) &&
                !FineApproach.NeedsFacingTap(.8, 31, 2, 2, true, true), "egg.estimatedTapBounds");
            Check(FineApproach.StableArrow(357, 4, null, null) == 4 &&
                FineApproach.StableArrow(120, 148, null, null) == null &&
                FineApproach.StableArrow(null, 120, null, null) == null, "egg.arrowConsistency");
            Check(FineApproach.StableArrow(358, 2, 359, 45) == null &&
                FineApproach.StableArrow(160, 158, 0, 75) == null &&
                FineApproach.StableArrow(358, 2, 90, 45) == 2, "egg.rejectStaleArrowAllowLandingError");
            var landing = new FineApproach(atlas, false, justLanded: true);
            Check(landing.GroundView(350, 100) == (350.0, ViewSource.Camera), "egg.cameraPriority");
            landing.GroundCourse.Turn(Geometry.TurnPixels(105, 10), 10);
            Check(landing.GroundView(null, 500) == (36.0, ViewSource.Mouse) &&
                landing.GroundView(null, 2700) == (null, ViewSource.Probe) &&
                landing.GroundView(87, 2800) == (87.0, ViewSource.Camera), "egg.clippedTurnExpiryAndRecovery");
            (double? Angle, ViewSource Source) WithHeading(FineApproach approach)
            {
                approach.Stable(At(0), 100, .22, 358);
                approach.Stable(At(0), 190, .22, 359);
                approach.Stable(At(0), 280, .22, 2);
                return approach.GroundView(null, 280);
            }
            Check(WithHeading(new(atlas, false, justLanded: true)) == (2.0, ViewSource.Arrow) &&
                WithHeading(new(atlas, false)).Angle == null &&
                WithHeading(new(atlas, true, justLanded: true)).Angle == null, "egg.onlyNewGroundLanding");
            foreach (double axis in new[] { 0.0, 45.0, 90.0, 180.0 })
            {
                var approach = new FineApproach(atlas, false, justLanded: true);
                approach.Step(At(0), At(1), 90 - axis, 0, true);
                Check((WithHeading(approach).Source == ViewSource.Arrow) == (axis == 0),
                    "egg.arrowOnlyOnStraightForwardAxis");
            }
            var turned = new FineApproach(atlas, false, justLanded: true);
            turned.AfterTurn();
            Check(WithHeading(turned).Angle == null, "egg.noArrowImmediatelyAfterTurn");
            turned.AfterFacingTap(315);
            Check(WithHeading(turned).Source == ViewSource.Arrow, "egg.arrowAfterAlignment");
            Check(new FineApproach(atlas, true).Step(At(0), At(1), 64, 0, false, true).Keys is ["forward"] &&
                new FineApproach(atlas, true).Step(At(0), At(1), 44, 0, false, true).Keys is ["forward", "right"],
                "egg.forwardOnFinalApproachOnlyWithinCone");
            Check(fine.AlignedLanding(.74, 168, 163, 160, true) &&
                fine.AlignedLanding(.77, 3, 355, 358, true), "egg.forwardShift");
            Check(!fine.AlignedLanding(.75, 100, 100, 10, true) &&
                !fine.AlignedLanding(.74, 90, 90, null, true) &&
                !fine.AlignedLanding(.74, 90, 180, 90, true) &&
                !fine.AlignedLanding(.9, 90, 90, 90, true), "egg.noBlindDismount");
            Close(EggOrder.TransferCost(atlas, At(0), At(95), At(180)), 2, "egg.transferUnits");
            // 0.46 m at 20 degrees would cross the centre by 8.8 cm, at 25 by 10.3 cm.
            Check(fine.AlignedLanding(.46, 0, 0, 20, true) &&
                !fine.AlignedLanding(.46, 0, 0, 25, true), "egg.landingOvershoot");
            Check(!fine.AlignedLanding(.74, 0, 0, 30, true) &&
                fine.AlignedLanding(.74, 0, 0, 30, false), "egg.narrowLateralDrift");
            Close(EggOrder.TransferCost(atlas, At(0), null, At(180)), 0, "egg.continuation");
            Close(atlas.DistanceMeters(fine.Approach(At(-.9), At(0), true), At(0)), .18, "egg.narrowGap");
            Close(atlas.DistanceMeters(fine.Approach(At(.9), At(0), false), At(0)), .34, "egg.openGap");
            Check(fine.Approach(At(.1), At(0), true) == At(0), "egg.neverMoveOutward");
            Check(new FineApproach(atlas, false).Step(At(0), At(-.3), 90, 0, true)
                is { Keys: ["backward"], Ms: <= 30 }, "egg.behind");
            Check(new FineApproach(atlas, false).Step(At(0), At(.3), 90, 0, true)
                is { Keys: ["backward"], Ms: <= 30 }, "egg.noBlindForward");
            Check(new FineApproach(atlas, false).Step(At(0), At(.7), 90, 0, false)
                is { Keys: ["forward"], Ms: <= 40 }, "egg.approachRim");
            Check(fine.Stable(At(1), 0, .22) == null && fine.Stable(At(.05), 90, .22) == null &&
                fine.Stable(At(.04), 180, .22) == null && fine.Stable(At(0), 270, .22) == At(.04), "egg.steady");
            Check(fine.Step(At(0), At(1), 0, 0, true) is { Keys: ["right"], Ms: 96 }, "egg.east");
            Check(fine.Stable(At(0), 420, .22) == null, "egg.release");
            Check(new FineApproach(atlas, true).Step(At(0), At(2), 90, 0, false).Keys is ["forward"], "egg.camera");
            Check(new FineApproach(atlas, false).Step(At(0), At(-2), 0, 0, true)
                is { Keys: ["left"], Ms: <= 90 }, "egg.ground");
        }
    }

    private static void EggHistoryChecks(DateTimeOffset reset, DateTime day)
    {
        var taken = new EggResult(reset, "sprout-valley", "a", "", "egg.taken", null, null, 1);
        var before = taken with { Time = reset.AddTicks(-1), Id = "b" };
        var retry = taken with { Time = reset.AddSeconds(1), Id = "b", Reason = "egg.skipped", AttemptId = 11 };
        var last = taken with { Time = reset.AddDays(1).AddTicks(-1), Id = "c", AttemptId = 12, Interactions = 3 };
        var photo = last with { Evidence = "card.jpg", EggName = "BlueEgg" };
        var next = retry with { Time = reset.AddDays(1), Id = "d" };
        var daily = EggTargets.Daily([before, taken, retry, last, photo, next], day);
        Check(daily.Taken.SetEquals(["a", "c"]) && daily.Failed.SetEquals(["b"]) &&
            taken is { AttemptId: null, Interactions: null },
            "egg.confirmationDay");
        var tomorrow = EggTargets.Daily([photo, next], day.AddDays(1));
        Check(tomorrow.Taken.Count == 0 && tomorrow.Failed.SetEquals(["d"]), "egg.photoNotNewPickup");

        var other = retry with { Map = "felis", Id = "a" };
        var latest = retry with { Time = reset.AddSeconds(2), AttemptId = 13 };
        var success = taken with { Time = reset.AddSeconds(3), AttemptId = 14 };
        var repeated = Enumerable.Range(1, 1001).Select(i => retry with
            { Id = "a", Time = reset.AddSeconds(3 + i), AttemptId = 14 + i });
        var kept = EggTargets.Retain([before, taken, retry, other, latest, success, .. repeated], day);
        Check(kept.Length == 1000 && kept[0].AttemptId == 1015 && kept[996].AttemptId == 19 &&
            kept[997] == success && kept[998] == latest && kept[999] == other, "egg.reserveDailyBeforeHistory");
        var valley = EggTargets.Daily(kept.Where(r => r.Map == taken.Map), day);
        var felis = EggTargets.Daily(kept.Where(r => r.Map == other.Map), day);
        Check(valley.Taken.SetEquals(["a"]) && valley.Failed.SetEquals(["b"]) &&
            felis.Taken.Count == 0 && felis.Failed.SetEquals(["a"]), "egg.dailyBeyondFirstPage");
        var preview = EggTargets.PreviewHistory(kept.Where(r => r.Map == taken.Map).Append(taken).Append(before), day).ToArray();
        Check(preview.Length == 101 && preview[^1] == success, "egg.todaysMarkerBeyondFirstPage");
        Check(EggTargets.Retain([taken, retry, next], day).SequenceEqual([next, retry, taken]), "egg.newestFirst");
        var crowded = EggTargets.Retain([taken, .. repeated.Select(r => r with { Id = $"b{r.AttemptId}" })], day);
        Check(crowded.Length == 1000 && crowded[^1] == taken, "egg.successBeforeRetryOverflow");
        Check(last.SameReceipt(photo) && !last.SameReceipt(photo with { AttemptId = 99 }) &&
            !last.SameReceipt(photo with { Map = other.Map }), "egg.receiptIdentity");
        const string image = "0123456789abcdef0123456789abcdef.jpg";
        var old = before with { Evidence = image };
        var shared = taken with { Evidence = image.ToUpperInvariant() };
        Check(!EggResult.ExpiredEvidence([old, shared], reset.AddHours(1), day).Any() &&
            !EggResult.ExpiredEvidence([old], old.Time, day).Any(), "egg.sharedOrAtCutoff");
        Check(EggResult.ExpiredEvidence([old, old, old with { Evidence = "../" + image }, photo], reset, day)
            .SequenceEqual([image]), "egg.onlyRegisteredEvidence");
    }
}
