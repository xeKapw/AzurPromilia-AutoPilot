using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Plugins.EggThief;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void EggRecheckChecks()
    {
        EggRecheck air = default;
        Check(air.Accept("session.waitPage", true, 1, 0) &&
            air.Accept("session.battle", true, 1, 500) &&
            air.Accept("session.waitPage", true, 1, 1500) &&
            !air.Accept("session.waitPage", true, 1, 1501), "egg.hudWindowNotRenewed");

        EggRecheck ground = default;
        Check(!ground.Accept("session.waitPage", false, 1, 0), "egg.groundUnknown");
        ground = default;
        Check(ground.Accept("session.battle", false, 1, 0) && ground.SawBattle &&
            ground.Accept("session.battle", false, 1, 3000) &&
            ground.Accept("session.waitPage", false, 1, 3100) &&
            ground.Accept("session.waitPage", false, 1, 4600) &&
            !ground.Accept("session.waitPage", false, 1, 4601), "egg.postBattleHud");
        EggRecheck mine = default;
        Check(mine.Accept("session.battle", false, 1, 0) &&
            mine.Accept("session.waitPage", false, 1, 100) &&
            mine.Accept("session.battle", false, 1, 1600, worldVisible: true) &&
            !mine.Accept("session.battle", false, 1, 1601, worldVisible: true), "egg.mineWorldDeadline");
        EggRecheck battle = default;
        Check(battle.Accept("session.battle", true, 1, 0) &&
            !battle.Accept("session.waitBlack", true, 1, 1) &&
            !battle.Accept(null, true, 1, 1) &&
            !battle.Accept("session.battle", true, 2, 1), "egg.hardInterrupt");
    }

    private static void EggChecks()
    {
        EggRecheckChecks();
        var nestMap = new AtlasInfo(Width: 100);
        Nest[] nests = [new("a", "", new(10, 5), 1), new("b", "", new(18, 5), 1)];
        Check(EggTargets.Match(nests, nestMap, new(11, 5))?.Id == "a", "egg.receiptNearest");
        Check(EggTargets.Match(nests, nestMap, new(14, 5)) == null &&
            EggTargets.Match(nests, nestMap, new(30, 5)) == null, "egg.receiptNoGuess");
        var vocabulary = new EggWords(["Egg"], ["Found", "x1"], ["Sell"]);
        MineLabelChecks(vocabulary);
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
        PixelRect label = new(768, 685, 384, 96);
        var title = new TextHit("Blue Egg", new(906, 720, 108, 24), .98);
        Check(vocabulary.SameCard([title], label, "BlueEgg") &&
            vocabulary.SameCard([title with { Text = "Blue Egg·Wind" }], label, "BlueEgg-Wind"),
            "egg.confirmExactRewardLabel");
        Check(!vocabulary.SameCard([], label, "BlueEgg") &&
            !vocabulary.SameCard([title], label, "RareBlueEgg") &&
            !vocabulary.SameCard([title with { Text = "Egg" }], label, "BlueEgg") &&
            !vocabulary.SameCard([title with { Text = "Found Blue Egg x1" }], label, "BlueEgg") &&
            !vocabulary.SameCard([title with { Text = "Sell Blue Egg" }], label, "BlueEgg") &&
            !vocabulary.SameCard([title with { Score = .59 }], label, "BlueEgg") &&
            !vocabulary.SameCard([title with { Bounds = new(770, 720, 108, 24) }], label, "BlueEgg") &&
            !vocabulary.SameCard([title with { Bounds = new(906, 687, 108, 24) }], label, "BlueEgg") &&
            !vocabulary.SameCard([title, new("Sell", new(906, 690, 108, 24))], label, "BlueEgg"),
            "egg.rejectPartialLootAndUnrelatedLabels");
        var before = new EggReceipt("", "", new(5, 5, 16, 16), new(0, 5, 4, 2));
        var loot = before with { Loot = "Found Blue Egg" };
        var both = loot with { Card = "Blue Egg" };
        foreach (var baseline in new[] { before, loot, both, both with { Loot = "" } })
        foreach (var current in new[] { before, loot, both, both with { Loot = "" } })
        {
            var read = baseline.NeedsLootRead(current.Card) ? current : current with { Loot = "" };
            Check(read.ChangedFrom(baseline) == current.ChangedFrom(baseline), "egg.skipOnlyRedundantLootRead");
        }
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
            EggBrakeChecks(atlas);
            EggDescentChecks(atlas);
            EggHoverChecks(atlas);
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
            if (id == "felis")
            {
                var landing206 = FineApproach.LandingPoint(atlas, At(0), [0, -6.5536]);
                var release206 = FineApproach.ReleasePoint(atlas, At(0), [0, -6.5536]);
                Close(atlas.DistanceMeters(landing206, At(0)), 2, "egg.felisNorthTwoMeters");
                Close(atlas.DistanceMeters(release206, At(0)), 2.52, "egg.felisDismountAllowance");
                Check(ground.WalkingIn(release206, At(0), landing206) &&
                    ground.WalkingIn(landing206, At(0), landing206) &&
                    Geometry.Bearing(landing206, At(0)) == 180, "egg.felisWalkFromNorth");
            }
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

    private static void EggHoverChecks(AtlasInfo atlas)
    {
        WorldPoint nest = new(250, 500);
        WorldPoint From(double distance, double bearing) =>
            Geometry.Offset(nest, bearing + 180, distance * atlas.UnitsPerMeter);
        var fine = new FineApproach(atlas, true);
        Check(fine.AlignedLanding(.55, 173, 166, 165, true) && fine.AlignedLanding(.66, 59, 48, 45, true) &&
            fine.AlignedLanding(.70, 359, 16, 22, true) && fine.AlignedLanding(.65, 44, 64, 61, true) &&
            fine.AlignedLanding(.90, 291, 283, 267, false), "egg.keepMeasuredGoodLandings");
        // Measured low-hover fixes before 150214 and 150230 crept inside 0.40 m.
        Check(fine.ForwardLanding(From(.60, 154), From(.60, 154), nest, 127, false) &&
            fine.ForwardLanding(From(.63, 216), From(.63, 216), nest, 197, false) &&
            !fine.ForwardLanding(From(.60, 154), From(.60, 154), nest, 127, true) &&
            !fine.ForwardLanding(From(.63, 216), From(.39, 227), nest, 197, false) &&
            !fine.ForwardLanding(From(.63, 216), From(.63, 216), nest, 17, false),
            "egg.stopOnSafeMeasuredApproach");
        Check(!FineApproach.ReadyForLandingTap(-137, 0, true) &&
            !FineApproach.ReadyForLandingTap(134, 0, true) &&
            !FineApproach.ReadyForLandingTap(49, 1, true) &&
            FineApproach.ReadyForLandingTap(-12, 2, true) &&
            FineApproach.ReadyForLandingTap(135, 4, true) &&
            FineApproach.ReadyForLandingTap(135, 0, false), "egg.turnBeforeRearTap");
        // 150151 and 2100020 previously teleported again without dismounting.
        Check(FineApproach.TryOnFoot(.47, false, true, true) && FineApproach.TryOnFoot(.41, false, true, true) &&
            !FineApproach.TryOnFoot(.47, false, true, false) && !FineApproach.TryOnFoot(.47, false, false, true) &&
            !FineApproach.TryOnFoot(.81, true, true, true) && !FineApproach.TryOnFoot(1.26, false, true, true),
            "egg.tryNearbyBeforeReflying");
        Check(FineApproach.FinishDescent(.87, true, 14, true, true) &&
            !FineApproach.TryOnFoot(.87, true, true, true) &&
            !FineApproach.FinishDescent(.87, true, 14, true, false) &&
            !FineApproach.FinishDescent(.96, true, 14, true, true) &&
            FineApproach.FinishDescent(.78, true, 6, false, true) &&
            !FineApproach.FinishDescent(.78, true, 5, false, true), "egg.150223DescendThenRecheck");
        Check(fine.ForwardLanding(From(.64, 183), From(.63, 183), nest, 154, true, true) &&
            !fine.ForwardLanding(From(.64, 183), From(.35, 183), nest, 154, true, true) &&
            !fine.ForwardLanding(From(.64, 183), From(.63, 183), nest, 130, true, true),
            "egg.150122SkipUnsafeExtraPulse");
        var slow = new FineApproach(atlas, true);
        var spot = From(1.04, 90);
        for (int i = 0; i < 3; i++)
        {
            slow.Apply(spot, (0, 55, 90));
            spot = From(.99 - i * .05, 90);
            for (int j = 0; j < 3; j++) slow.Stable(spot, i * 710 + j * 90, .22);
        }
        var goal = slow.DescentAim(spot, nest);
        int baseline = slow.Plan(spot, goal, 90, 3, true, true).Ms;
        int scaled = slow.Plan(spot, goal, 90, 3, true, true, true).Ms;
        Check(scaled > baseline && scaled <= Math.Ceiling(1.5 * baseline) &&
            slow.Plan(spot, goal, 110, 3, true, true, true).Ms == baseline, "egg.shortRunOnlyAlongMeasuredAxis");
        slow.AfterTurn();
        Check(slow.Plan(spot, goal, 90, 3, true, true, true).Ms == baseline, "egg.clearGainOnTurn");
        var approach = From(1.28, 107);
        var shortened = fine.DescentAim(approach, nest);
        Close(atlas.DistanceMeters(shortened, nest), .52, "egg.reserveDismountShiftBeforeDescent");
        Close(atlas.DistanceMeters(approach, shortened), .76, "egg.noLateralDescentCorrection");
        Check(fine.DescentAim(From(.41, 107), nest) == nest, "egg.noReverseBeforeDescent");
        var near = From(.44, 123);
        Check(fine.CloseLanding(near, near, nest, 144) &&
            !fine.CloseLanding(near, From(.38, 123), nest, 144) &&
            !fine.CloseLanding(near, near, nest, 154) &&
            !fine.CloseLanding(From(.46, 0), From(.46, 0), nest, 25), "egg.closeLandingNeedsBothFixes");
        Close(FineApproach.Landing(.70, 359, 359).Ahead, .18, "egg.leaveSpaceAfterDismount");
        Check(FineApproach.Landing(.28, 117, 137).Ahead < -.25, "egg.forwardPulseWouldOvershoot");
        var start = From(.70, 0);
        foreach (double yaw in new[] { -29, -12, 0, 12, 29 })
        foreach (double d in new[] { .43, .63, .85, .91, 1.52 })
        {
            var here = From(d, 0);
            var target = fine.Approach(here, nest, true);
            Check(fine.Plan(here, target, -yaw, 0, true, true).Eighth == 0,
                "egg.noNearStrafeAfterCameraTurn");
        }
        double? Arrow(double? previous, double? last, WorldPoint latest)
        {
            var hover = new FineApproach(atlas, true);
            hover.Stable(start, 0, .22, previous);
            hover.Stable(start, 90, .22, previous);
            return hover.Stable(latest, 180, .22, last) is { } median ? hover.HoverArrow(median, nest) : null;
        }
        Check(Arrow(357, 2, start) == 2 && Arrow(null, 2, start) == null && Arrow(90, 2, start) == null &&
            Arrow(2, 2, From(.85, 0)) == null && Arrow(2, 2, From(.70, 15)) == null,
            "egg.stableArrowAndPositionForTrim");
    }

    private static void EggDescentChecks(AtlasInfo atlas)
    {
        var fine = new FineApproach(atlas, true);
        WorldPoint nest = new(350, 500);
        double u = atlas.UnitsPerMeter;
        var stop = new Waypoint(nest.X, nest.Y, Travel: Travel.Air);
        var drop = stop with { AltitudeSeconds = -2 };
        Check(FineApproach.Inbound(atlas, [stop, drop]) == null, "egg.noHorizontalApproach");
        foreach (double axis in new double[] { 0, 43, 90, 180, 270, 359 })
        {
            WorldPoint At(double ahead, double side = 0) =>
                Geometry.Offset(Geometry.Offset(nest, axis + 180, ahead * u), axis - 90, side * u);
            var bend = At(9);
            var bearing = FineApproach.Inbound(atlas, [new(18, 54), new(bend.X, bend.Y), stop, drop]);
            Close(Geometry.Turn(axis, bearing!.Value), 0, "egg.useFinalHorizontalBearing");
            bool Accept(double ahead, double side = 0) => fine.InZone(At(ahead, side), At(ahead, side), nest, bearing);
            Check(Accept(.65) && Accept(.70, .14) && Accept(.74) && !Accept(.76) &&
                !Accept(.66, .21) && !Accept(.54, -.32), "egg.onlyInboundExtension");
            Check(Accept(-.31) && Accept(0, .31) && !Accept(-.33) && !Accept(0, -.33) &&
                !Accept(-.69) && !Accept(0, .65) && !fine.InZone(At(.68), At(.68), nest, null) &&
                !fine.InZone(At(.69), At(.69, -.22), nest, bearing), "egg.tightElsewhereAndLatestFix");
            Check(FineApproach.FacingIn(axis, axis + 25) && !FineApproach.FacingIn(axis, axis - 31) &&
                !FineApproach.FacingIn(axis, null) && !FineApproach.FacingIn(null, axis) &&
                !fine.InZone(At(0, .60), At(0, .60), nest, axis, .40, .80) &&
                !fine.InZone(At(-.60), At(-.60), nest, axis, .40, .80), "egg.fallbackHonoursApproachSide");
            Check(fine.LineUp(At(.61, -.49), nest, bearing) == nest &&
                fine.LineUp(At(.70, .89), nest, bearing) == nest, "egg.noForcedLateralTarget");
            Close(atlas.DistanceMeters(fine.LineUp(At(2.1, .62), nest, bearing), At(.70)), 0, "egg.convergeFromDistance");
            Close(atlas.DistanceMeters(fine.LineUp(At(1.45), nest, bearing), At(.70)), 0, "egg.preserveReleaseGap");
            Check(fine.LineUp(At(-.6), nest, bearing) == nest && fine.LineUp(At(.27), nest, bearing) == nest,
                "egg.neverReverseToRecoverGap");
            var near = At(.37);
            var pulse = fine.Plan(near, nest, axis, 0, true, true);
            Check(fine.HoldBeforeCrossing(near, near, nest, axis, axis, pulse) &&
                !fine.HoldBeforeCrossing(near, near, nest, axis, axis + 90, pulse) &&
                !fine.HoldBeforeCrossing(near, At(.37, .28), nest, axis, axis, pulse) &&
                !fine.HoldBeforeCrossing(near, near, nest, axis + 180, axis, pulse) &&
                !fine.HoldBeforeCrossing(near, near, nest, axis, null, pulse), "egg.holdOnlyWithSafeForwardLanding");
            var start = At(.98);
            var planned = fine.Plan(start, fine.LineUp(start, nest, axis), axis, 0, true, true);
            Check(!fine.WouldCross(start, nest, planned) && planned.Ms == 32 &&
                fine.Apply(start, planned) is (["forward"], 32), "egg.forecastUsesActualCappedPulse");
        }
        // Measured first fixes on 150102 (both attempts), 150124 and 150105.
        Check(FineApproach.CanDescend(1.05, false, false) && FineApproach.CanDescend(.63, false, false) &&
            FineApproach.CanDescend(.38, true, false) && FineApproach.CanDescend(.43, true, false) &&
            FineApproach.CanDescend(.36, false, false), "egg.noTightPreDescentRetry");
        Check(!FineApproach.CanDescend(1.11, false, false) && !FineApproach.CanDescend(.71, true, false) &&
            FineApproach.CanDescend(.71, true, true), "egg.separateDescentAndDismount");
        Check(FineApproach.AtCore(.38, true) && !FineApproach.AtCore(.38, false) &&
            !FineApproach.AtCore(.43, true) && !FineApproach.AtCore(.60, true) &&
            FineApproach.AtCore(.31, false), "egg.smallReleaseCoreWithReliableFix");
        var first = Geometry.Offset(Geometry.Offset(nest, 281, .37 * u), 11, .09 * u);
        var last = Geometry.Offset(nest, 345 + 180, .60 * u);
        Check(fine.InZone(first, first, nest, 101) && !fine.InZone(last, last, nest, 101, .40, .80)
            && fine.HoldBeforeCrossing(first, first, nest, 101, 94, fine.Plan(first, nest, 101, 0, true, true)),
            "egg.150229ProjectionBeforeAndAfterDescent");
    }

    private static void EggBrakeChecks(AtlasInfo atlas)
    {
        double u = atlas.UnitsPerMeter;
        WorldPoint goal = new(350, 500);
        var stop = new Waypoint(goal.X, goal.Y, Radius: 2.7, Travel: Travel.Air);
        var drop = stop with { AltitudeSeconds = -2 };
        var east = new Waypoint(goal.X + 36 * u, goal.Y, WaypointKind.Takeoff);
        Waypoint[] direct = [east, stop, drop];
        WorldPoint Near(double extra, double direction = 90) =>
            Geometry.Offset(goal, direction, stop.Radius + extra * u);
        bool Brake(WorldPoint here) => FineApproach.BrakeForAlignment(atlas, direct, 1, here);
        bool Early(WorldPoint here) => FineApproach.BrakeForAlignment(atlas, direct, 1, here, direct: true);
        WorldPoint Inbound(double ahead, double side) =>
            Geometry.Offset(Geometry.Offset(goal, 90, ahead * u), 180, side * u);
        Check(Early(Near(1.69)) && !Early(Near(1.71)) && !Early(Near(.2, 270)) &&
            !Early(Inbound(3.35, 1.55)) && !Early(Near(-.05)), "egg.extendedInboundBrake");
        if (atlas.Id == "sprout-valley")
            Check(Early(Inbound(3.11, 1.05)) && !Brake(Inbound(3.11, 1.05)) &&
                Early(Inbound(4.29, .90)) && !Brake(Inbound(4.29, .90)), "egg.brakeAtRecorded150102And150105");
        Check(!FineApproach.BrakeForAlignment(atlas, [east, stop, drop with { Y = 505 }], 1, Near(.9), true) &&
            !FineApproach.BrakeForAlignment(atlas, [east, stop], 1, Near(.9), true) &&
            !FineApproach.BrakeForAlignment(atlas, [east, stop, drop], 2, Near(.9), true),
            "egg.neverExpandTurnLiftOrLevelFinish");
        Check(Brake(Near(.59)) && !Brake(Near(.61)) && !Brake(Near(-.05)), "egg.brakeOnlyInApproachBand");
        Check(!Brake(Near(.2, 270)) && !Brake(Near(.2, 0)) && !Brake(Near(.2, 112)) &&
            Brake(Near(.2, 95)), "egg.brakeOnlyIncomingSide");
        Check(!FineApproach.BrakeForAlignment(atlas, direct, 0, Near(.2)) &&
            !FineApproach.BrakeForAlignment(atlas, direct, 2, Near(.2)) &&
            !FineApproach.BrakeForAlignment(atlas, [east, stop, stop with { Y = 505 }], 1, Near(.2)) &&
            !FineApproach.BrakeForAlignment(atlas, [east, stop with { Kind = WaypointKind.Pass }, drop], 1, Near(.2)) &&
            !FineApproach.BrakeForAlignment(atlas, [east, drop], 1, Near(.2)), "egg.noEarlyTurnTakeoffOrLift");
        var lip = stop with { X = goal.X - 8 * u, AltitudeSeconds = -3 };
        var end = stop with { Radius = 1.8 };
        bool Side(double extra) => FineApproach.BrakeForAlignment(atlas, [lip, end], 1,
            Geometry.Offset(goal, 270, end.Radius + extra * u));
        Check(Side(.39) && !Side(.41) &&
            !FineApproach.BrakeForAlignment(atlas, [stop, stop], 1, Near(.1)) &&
            !FineApproach.BrakeForAlignment(atlas, [east with { X = goal.X + 5 * u }, stop], 1, Near(.1)),
            "egg.shortHorizontalFinishAndNoVerticalRestart");
    }

    private static void MineLabelChecks(EggWords vocabulary)
    {
        var words = vocabulary with { MinePickup = "SecretEgg", MineTitle = "ForestMine" };
        PixelRect content = new(0, 0, 1920, 1080), labels = new(1199, 439, 173, 368);
        var top = EggPrompt.FromIcons([(.86, 1170, 569), (.87, 1178, 623)]);
        var bottom = EggPrompt.FromIcons([(.86, 1178, 569), (.87, 1170, 623)]);
        TextHit egg = new("Secret Egg??", new(1208, 559, 103, 20)), mine = new("Mine", new(1216, 613, 56, 20));
        Check(words.MineChoice(top, [mine, egg], labels, content) is { Selected: true, Wheel: 0 },
            "egg.mineHighlightedEgg");
        Check(words.MineChoice(bottom, [egg, mine], labels, content) is { Selected: false, Wheel: 120 } &&
            words.MineChoice(top, [egg with { Bounds = mine.Bounds }], labels, content) is { Selected: false, Wheel: -120 },
            "egg.mineScrollRelativeToSelection");
        Check(words.MineChoice(bottom, [mine], labels, content) == default &&
            words.MineChoice(top, [egg with { Score = .4 }], labels, content) == default &&
            words.MineChoice(top, [egg with { Text = "Egg" }], labels, content) == default &&
            words.MineChoice(default, [egg], labels, content) == default, "egg.mineNoUnverifiedPickup");
        Check(words.MineChoice(bottom, [new("SecretEgg", new(810, 401, 62, 14))],
            new(799, 321, 115, 246), new(0, 29, 1280, 720)) is { Wheel: 120 }, "egg.mineScaledContent");
        PixelRect title = new(1448, 205, 242, 60);
        TextHit forest = new("Forest", new(1468, 222, 108, 26)), facility = new("Mine", new(1580, 222, 80, 26));
        Check(words.MineVisible([facility, forest], title) && !words.MineVisible([facility], title) &&
            !words.MineVisible([forest, facility with { Score = .4 }], title) &&
            !words.MineVisible([egg with { Text = "ForestMine" }], title), "egg.mineFullTitleInCropOnly");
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
