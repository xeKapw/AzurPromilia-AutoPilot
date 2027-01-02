using Apap.Plugins.Home;
using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using System.Text.Json;
namespace Apap.Algorithms;

internal static partial class Program
{
    private static int _passed;
    private static void Check(bool correct, string test)
    {
        if (!correct) throw new InvalidOperationException(test);
        _passed++;
    }

    private static void Close(double actual, double expected, string test) => Check(Math.Abs(actual - expected) < 1e-7, test);

    public static void Main()
    {
        RoundFaultChecks();
        CommunityChecks();
        CommunityApprovalChecks();
        LayerUpdateChecks.Run();
        CommunityObservationChecks();
        ExplorationArchiveChecks();
        ExternalRunChecks();
        NotificationChecks();
        FarmRecordingChecks();
        PadChecks();
        CheckGameStartPolicy();
        DuelChecks();
        CheckPageRecovery();
        CheckCloudDelay();
        CheckCloudMotion();
        CheckCloudApproach();
        var turnDelay = new CloudDelay(() => null);
        var recovery = turnDelay.Decisions;
        recovery.Read(1, 1);
        recovery.Pivot(0, 75);
        recovery.Pivot(120, -60);
        recovery.Applied(320, .8);
        Check(recovery.RecentStrength(430) == 80 && recovery.RecentStrength(600) == 0,
            "cloud display expires a correction without new observations");
        recovery.Pivot(500, 90);
        recovery.Read(2, 1);
        recovery.Pivot(550, 90);
        turnDelay.KeepStraight();
        var summary = recovery.Summary(turnDelay);
        Check(turnDelay.Adjustments == 1 && summary.Contains("turns=0 bends=0 straight=1"),
            "cancelled turn counts as a changed decision, not a dispatched turn");
        Check(summary.Contains("pivotResume=1/4 avgResumeMs=200") &&
            summary.Contains("redirected=1 interrupted=1 pending=1"),
            "turn outcomes distinguish redirects, capture reset, pending and confirmed recovery");
        var local = new OcrReadiness("zh-CN", "onnx", false, true, false);
        var japanese = local with { Locale = "ja-JP" };
        Check(!japanese.Blocked && (japanese with { Windows = true, Model = false }).Blocked, "Japanese plugin requires local model");
        Check(!local.Blocked && (local with { Model = false }).Blocked, "simplified model can run without Windows only when present");
        foreach (string engine in new[] { "windows", "hybrid", "onnx" })
        {
            var tw = new OcrReadiness("zh-TW", engine, false, true, false);
            Check(tw.Blocked == (engine != "onnx") && !(tw with { Windows = true, Model = false }).Blocked, "traditional model and Windows fallback: " + engine);
            Check((tw with { Locale = "zh-CN" }).Blocked == (engine != "onnx"), "Windows primary reader: " + engine);
        }
        Check(TextMatch.Accepts(ChineseText.Simplify("世界 地圖"), ["世界地图"], exact: true) &&
            !TextMatch.Accepts(ChineseText.Simplify("已領取"), ["领取"], ["已领取"]), "traditional OCR exact and excluded terms");
        DailyChestsLogic();
        ChestReliability();
        ChestPerceptionAndFlightChecks();
        MotionChecks();
        TerrainChecks();
        EggChecks();
        CodexCardChecks();
        OverlayPins();
        OverlayStillnessChecks();
        SessionEditions();
        StartupDiagnostics();
        CaptureRecoveryChecks();
        FlightTurnExpiry();
        GroundHeading();
        var course = new MouseCourse();
        Check(course.Observe(new(356, .8, .9), null, 30, 100) == 356 && course.Visual, "visual wins directly");
        course.Turn(32, 4);
        Check(course.Observe(new(12, .8, .1), null, 200, 200) == 4 && !course.Visual, "weak image uses mouse across north");
        course.Turn(-12, 3);
        Check(course.Observe(null, null, null, 300) == 0, "integrate turns at their actual calibration");
        Check(course.Observe(new(90, .8, .9), null, null, 400) == 0 &&
              course.Observe(new(90, .8, .9), null, null, 400) == 0, "one conflicting frame cannot take over");
        Check(course.Observe(new(92, .8, .9), null, null, 500) == 92 && course.Visual, "confirmed vision resets drift");
        Check(course.Observe(new(10, .1, 1), 96, null, 600) == 96 && !course.Visual, "stable forward arrow anchors mouse");
        Check(course.Observe(null, null, 180, 3200) == null, "unverified mouse prediction expires");
        course.Reset(false);
        Check(course.Observe(null, null, 77, 3300) == 77, "reanchor clears previous heading");
        Check(course.Source == "arrow", "initial arrow is not a mouse estimate");
        for (long at = 3400; at <= 8400; at += 250) course.Observe(null, null, 257, at, stationaryFlight: true);
        Check(course.Observe(null, null, 257, 8500) == 77 && course.Age(8500) == 200,
            "stationary climb preserves the prior course despite a reversed braking arrow");
        Check(course.Observe(new(130, .8, .9), null, null, 8600, true) == 77 &&
            course.Observe(new(132, .8, .9), null, null, 8800, true) == 132 && course.Visual,
            "confirmed camera changes still correct heading during a vertical hold");
        Check(course.Observe(null, null, null, 11400, true) == null &&
            course.Observe(null, null, null, 11500, true) == null, "capture gap cannot revive a stale bearing");
        course.Reset(false);
        Check(course.Observe(null, null, 180, 11600, true) == null, "stationary arrows cannot seed a bearing after reset");
        Check(course.Observe(new(66, .88, .58), null, 152, 12000) == 152 && course.InitialArrow,
            "weak camera leaves the body arrow unverified");
        course.Turn(40, 4, flight: true);
        Check(course.Observe(new(76, .88, 1), null, 152, 12200) == 162 && course.RecheckFlight &&
            course.Observe(new(78, .88, 1), null, 152, 12300) == 78 && course.Visual && !course.InitialArrow,
            "one extra capture resolves a disputed flight heading without accepting a single outlier");
        Check(course.Observe(new(103, .88, 1), null, null, 12400) == 78 && !course.RecheckFlight,
            "moderate disagreement with a measured course does not interrupt cruising");
        course.Turn(40, 4, flight: true);
        Check(course.Observe(new(113, .88, 1), null, null, 12600) == 113 && course.Visual,
            "transit flight compensates the candidate for an intervening turn");
        course.Observe(new(355, .88, 1), null, null, 12700);
        Check(course.RecheckFlight && course.Observe(new(330, .88, 1), null, null, 12800) == 113 &&
            !course.RecheckFlight, "inconsistent observations cannot keep deferring flight inputs");
        course.Turn(140, 4, flight: true);
        Check(course.Observe(new(5, .88, 1), null, null, 13000) == 5, "turn compensation wraps across north");
        course.Observe(new(90, .88, 1), null, null, 13100);
        course.Turn(40, 4);
        Check(course.Observe(new(100, .88, 1), null, null, 13300) == 15 && !course.Visual,
            "ground and chest handoff turns still discard their previous candidate");
        course.Reset(false);
        course.Observe(new(252, .9, .26), null, 130, 14000);
        for (int i = 0; i < 4; i++) course.Turn(200, 4, flight: true);
        Check(course.Observe(null, null, 130, 14800) == 330 && !course.RecheckFlight && course.InitialArrow,
            "weak vision does not impose an extra turn limit");
        course.Reset(false);
        Check(course.Observe(new(252, .9, .26), null, 130, 15000) == 130 &&
            course.Observe(new(252, .9, 1), 132, 130, 15100) == 132 && !course.InitialArrow && !course.RecheckFlight,
            "relocalization can reuse the arrow and displacement can verify it without a pause");
        Check(CameraBearing.Visibility(90, 92, out int cutoff) == 3 && cutoff > 95 &&
            CameraBearing.Visibility(252, 254, out _) == 0 && CameraBearing.Visibility(90, 145, out _) == 0,
            "uniform white overlay distinguishes flat background from saturation and sharp edges");
        UpdateReleases();
        SessionLogs();
        PatrolPlanning();
        CpuScheduling();
        InteractionMatching();
        ConvertRoutes();
        PlaylistRoundTrip();
        MixedRoutes();
        BattleRotations();
        BossCamping();
        var partyEvidence = new PartyEvidence();
        Check(!PartyEvidence.Recovered(0,.20,.19), "revival needs health above threshold");
        Check(PartyEvidence.Recovered(0,0,.201), "revival accepts third slot");
        Check(partyEvidence.SuspectWipe(0,.02,0), "unknown roster empty");
        Check(!partyEvidence.SuspectWipe(0,.08,0), "uncertain slot");
        Check(!partyEvidence.SuspectWipe(.6,0,0), "solo roster");
        Check(partyEvidence.SuspectWipe(.03,.08,0), "unconfirmed slot cannot establish survival");
        Check(!partyEvidence.SuspectWipe(.6,0,.9), "nonadjacent duo");
        Check(!partyEvidence.SuspectWipe(0,0,.031), "last surviving member");
        Check(partyEvidence.SuspectWipe(0,0,.03), "duo wipe boundary");
        Check(!partyEvidence.SuspectWipe(.5,.6,.7) && !partyEvidence.SuspectWipe(0,.04,0), "trio partial loss");
        var reviewClock = new BossReviewClock();
        reviewClock.Advance(500, true, false);
        reviewClock.Advance(800, true, false);
        reviewClock.Advance(900, false, false);
        reviewClock.Advance(900, true, false);
        Check(reviewClock.ClearMs == 800, "hidden HUD and recovery edges excluded");
        reviewClock.Advance(799, true, false);
        Check(!BossOutcome.MayReview(1,.02,true,true,false,reviewClock.ClearMs), "short visible time after animation");
        reviewClock.Advance(1, true, false);
        Check(reviewClock.ClearMs == 1600, "visible time resumes");
        reviewClock.Advance(100, true, true);
        Check(reviewClock.ClearMs == 0, "renewed combat resets review");
        reviewClock.Advance(300, true, false);
        reviewClock.Advance(1300, true, false);
        reviewClock.Advance(300, true, false, locked: true);
        Check(reviewClock.ClearMs == 0, "lock breaks clear interval");
        reviewClock.Advance(200, true, false, combo: true);
        reviewClock.Advance(200, true, false);
        reviewClock.Advance(201, true, false);
        reviewClock.Advance(1399, true, false);
        Check(reviewClock.ClearMs == 0, "combo hold prevents counting flicker");
        reviewClock.Advance(200, true, false);
        Check(reviewClock.ClearMs == 200, "clear interval resumes after combo");
        Check(!BossOutcome.MayReview(2,.7,true,true,false,3000), "high health loss requires checking lock");
        Check(!BossOutcome.MayReview(2,.7,true,true,false,2999,true), "relock cannot bypass three seconds");
        Check(!BossOutcome.MayReview(2,.7,true,true,false,3000,true), "a failed re-lock cannot consume extra bars");
        Check(BossOutcome.MayReview(0,.7,true,true,false,3000,true), "rechecked single bar permits review");
        Check(BossOutcome.MayReview(1,.7,true,true,false,3000,true), "rechecked final bar permits review");
        Check(!BossOutcome.MayReview(2,null,true,true,false,3500,true), "relock never invents missing health");
        Check(!BossOutcome.MayReview(0,.7,true,true,false,BossOutcome.ReviewMs,true), "late recheck cannot qualify");
        Check(!BossOutcome.MayReview(1,.7,true,true,true,3600,true), "combat cancels rechecked candidate");
        Check(Geometry.TurnPixels(Geometry.Turn(10,350),3.2) == -64, "turn toward boss across north");
        CheckTurnLearning();
        Check(Geometry.TurnPixels(170,5) == 460, "limit turn before next observation");
        Check(BossOutcome.MayReview(1,.02,true,true,false,1600), "terminal HP permits review");
        Check(BossOutcome.MayReview(1,.25,true,true,false,1600), "last bar quarter boundary");
        Check(!BossOutcome.MayReview(1,.251,true,true,false,1600), "higher health needs separate verification");
        Check(!BossOutcome.MayReview(1,.02,true,true,false,BossOutcome.ReviewMs), "lost observation timeout");
        Check(!BossOutcome.MayReview(2,.01,true,true,false,2000), "multi-bar transition excluded");
        Check(!BossOutcome.MayReview(0,null,true,true,false,2000), "unknown health excluded");
        Check(!BossOutcome.MayReview(1,.02,true,false,false,2000), "interrupted evidence excluded");
        Check(!BossOutcome.MayReview(1,.02,true,true,true,2000), "ongoing fight excluded");
        Check(!BossOutcome.MayReview(0,.01,true,true,false,100), "brief loss excluded");
        Check(!BossOutcome.MayReview(0,.01,false,true,false,1600), "no engagement excluded");
        Check(!BossOutcome.MayReview(1,.5,true,true,false,1800), "ordinary disengagement excluded");
        var station = new FarmStation(30, 12);
        WorldPoint centerSite = new(100, 100);
        WorldPoint farSite = new(180, 100);
        WorldPoint nearSite = new(135, 100);
        Check(station.ResolveBoss(centerSite, [farSite, nearSite]) == nearSite, "auto includes boundary");
        Check(station.ResolveBoss(centerSite, [farSite]) == null, "auto ignores remote boss");
        Check((station with { Mode = "normal" }).ResolveBoss(centerSite, [centerSite]) == null, "ordinary bypasses boss");
        var wideAuto = station with { Soft = 65 };
        Check(wideAuto.ResolveBoss(centerSite, [farSite]) == farSite, "auto expands with radius");
        Check(wideAuto.ResolveBoss(centerSite, [new(181,100)]) == null, "auto ignores beyond radius plus 15");
        var forcedSite = station with { Mode = "boss" };
        Check(forcedSite.ResolveBoss(centerSite, []) == null, "empty catalog cannot bind");
        Check(forcedSite.ResolveBoss(centerSite, [farSite]) == farSite, "forced includes 80m boundary");
        Check(forcedSite.ResolveBoss(centerSite, [new(181,100)]) == null, "forced rejects remote site");
        Check(forcedSite.ResolveBoss(centerSite, [farSite,nearSite]) == nearSite, "closest wins");
        Check((forcedSite with { Soft = 70 }).ResolveBoss(centerSite, [new(205,100)]) != null, "large radius");
        TextAndPacks();
        var remaining = new FlowRule("a", "remainingTime", "gt", "3600");
        var fields = new Dictionary<string, OutputField[]> { ["a"] = [OutputField.Remaining, OutputField.Visit] };
        remaining.Validate(fields);
        Check(remaining.Matches(3601, default) && !remaining.Matches(3600, default), "duration threshold");
        var otherwise = remaining with { Otherwise = true };
        Check(otherwise.Matches(0, default) && !otherwise.Matches(null, default), "missing is not zero");
        Check((otherwise with { Op = "exists" }).Matches(null, default), "missing branch");
        var deadline = new FlowRule("a", "nextVisitTime", "after", "");
        deadline.Validate(fields);
        Check(deadline.Matches(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch), "deadline inclusive");
        try { (deadline with { Op = "bind" }).Validate(fields, "seconds"); Check(false, "instant mismatch"); }
        catch (DataError error) { Check(error.Key == "wf.invalidVariable", "instant cannot bind seconds"); }
        Check(!OutputField.Remaining.Accepts("123") && OutputField.Remaining.Accepts(0), "no implicit conversion");
        var env = new Dictionary<string, Dictionary<string, object>>
        {
            ["a"] = new() { ["remainingTime"] = 4000, ["count"] = 3, ["completed"] = true }
        };
        var no = new FlowRule("a", "count", "lt", "1");
        var unknownRule = new FlowRule("a", "nextVisitTime", "after", "");
        Check(FlowBranch.Evaluate([remaining, no], env, default) == false, "and false");
        Check(FlowBranch.Evaluate([remaining, no with { Or = true }, no], env, default) == true, "AND before OR");
        Check(FlowBranch.Evaluate([no, unknownRule with { Or = true }], env, default) == null, "unknown skips both branches");
        Check(FlowBranch.Evaluate([unknownRule, no], env, default) == false, "unknown and false");
        var decisions = new Dictionary<string, bool?>();
        var branch = new FlowBranch("outer", false, [remaining]);
        var alternateBranch = branch with { Else = true };
        Check(branch.Selected(decisions, env, default), "select If");
        env["a"]["remainingTime"] = 10;
        Check(!alternateBranch.Selected(decisions, env, default), "Else reuses If decision");
        decisions.Clear();
        Check(alternateBranch.Selected(decisions, env, default), "fresh decision next round");
        var inner = new FlowBranch("inner", false, [unknownRule]);
        Check(!inner.Selected(decisions, env, default) && !(inner with { Else = true }).Selected(decisions, env, default),
            "unknown excludes both inner paths");
        var multi = new FlowStep("b", 1, 1, 0, false, 0, false, Bindings: new()
        {
            ["rounds"] = new("a", "count", "bind", ""),
            ["quantity"] = new("a", "count", "bind", ""),
            ["high"] = new("a", "completed", "bind", "")
        });
        var originalMill = new Job("mill");
        Job[] originalJobs = [originalMill];
        var bound = multi.Resolve(originalJobs, 0, env).Jobs[0];
        Check(bound is { Rounds: 3, Quantity: 3, PreferHighQuality: true } && originalJobs[0] == originalMill,
            "bindings compose without mutating the plan");
        var sequence = new Workflow("plan", "test", "08:15", [
            new(2, 10, [new("a", 2, 2, 3, true, 0, false), new("b", 0, 1, 2, false, 10, false)]),
            new(1, 0, [new("c", 1, 1, 0, false, 0, false)])], 30);
        Check(sequence.Validate(3) == 8, "count repeated steps plus shutdown");
        Check(sequence.Passes().Select(p => p.Remaining).SequenceEqual([5, 4, 3, 2, 1, 0, 0]),
            "exhausting a group skips only its remaining repeats, not the next group or shutdown accounting");
        Job[] maps = [new("daily"), new("farm_shiny", Lines: ["A", "B"]), new("farm_shiny", Lines: ["C", "D"])];
        var held = new HashSet<string> { "B" };
        var lines = new FlowGroup(3, 10, [new("lines", 2, 1, 0, false, 0, false)]);
        WorkflowRounds();
        Check(!maps[1].AllLinesHeld(held), "finding B leaves A in rotation");
        held.Add("A");
        Check(maps[1].AllLinesHeld(held) && !lines.AllLinesHeld(maps, 1, "farm_shiny", held),
            "a held first map does not stop the next map");
        held.UnionWith(["C", "D"]);
        Check(lines.AllLinesHeld(maps, 1, "farm_shiny", held) && !sequence.Groups[0].AllLinesHeld(maps, 1, "farm_shiny", held),
            "only an exhausted line group stops; explicit waits still run");
        var unprotected = maps[1] with { FarmSettings = new(FindAction: "off") };
        Check(!lines.AllLinesHeld([maps[0], unprotected, maps[2]], 1, "farm_shiny", held),
            "an unprotected step keeps its lines eligible across maps and repeated workflow groups");
        held.Remove("B");
        Check(!lines.AllLinesHeld(maps, 1, "farm_shiny", held), "resolving B makes it eligible again");
        Check(sequence.Passes().Select(p => p.Index).SequenceEqual([0, 0, 2, 0, 0, 2, 2]), "reuse prepared route ranges");
        Check(sequence.Passes().Select(p => p.Gap).SequenceEqual([3, 3, 12, 3, 3, 2, 0]), "gap between passes");
        var looped = new Workflow("plan", "test", "", [new(3, 10,
            [new("a", 1, 1, 0, false, 0, false), new("b", 0, 1, 0, false, 5, false)])], 0);
        Check(looped.Validate(1) == 6, "rounds of a loop do not add passes");
        Check(looped.Passes().Select(p => p.First).SequenceEqual([true, false, true, false, true, false]), "every round starts with its first pass");
        Check(looped.Passes().Select(p => p.Gap).SequenceEqual([0, 10, 0, 10, 0, 0]), "gap only between rounds");
        Check(sequence.Passes().Select(p => p.Round).SequenceEqual([1, 1, 1, 2, 2, 2, 1]), "every pass knows the round it belongs to");
        Check(sequence.NextStart(new(2026, 12, 31, 10, 0, 0)) == new DateTime(2027, 1, 1, 8, 15, 0), "schedule tomorrow");
        Check(sequence.NextStart(new(2026, 12, 31, 8, 0, 0)) == new DateTime(2026, 12, 31, 8, 15, 0), "schedule today");
        try { sequence.Validate(2); Check(false, "reject short queue"); }
        catch (DataError error) { Check(error.Key == "error.queue", "reject short queue"); }
        CheckHomePageWaits();
        string[] units = ["m", "s", "h", "hr", "min"];
        Check(HomeSchedule.Duration("001h10m", units) == 4200, "ignore leading clock glyph");
        Check(HomeSchedule.Duration("1hr30min", units) == 5400, "read selected egg duration");
        Check(HomeSchedule.Duration("1hr60min", units) == 0, "reject invalid minute value");
        Check(HomeSchedule.MeasurementOrder(4, [], [1, 2, 3]).SequenceEqual([-1, 1, 2, 3]), "retain queued eggs without active badge");
        CheckEggSelection();
        Check(HomeSchedule.MeasurementOrder(4, [0], [1, 3]).SequenceEqual([0, 1, -1, 3]), "missing badge keeps its own slot");
        Check(HomeSchedule.MeasurementOrder(3, [2], [4, 5]).SequenceEqual([2, 4, 5]), "read active detail and sorted queue");
        Check(HomeSchedule.MeasurementOrder(2, [0], [1, 2]).SequenceEqual([0, -1]), "skip ambiguous waiting list");
        Check(HomeSchedule.RowStart([(22, 1), (24, 3)]) == 21, "infer covered building number");
        Check(HomeSchedule.AtListTop(HomeSchedule.RowStart([(2, 1), (4, 3)]), 52), "infer hidden first building from adjacent columns");
        Check(HomeSchedule.AtListTop(HomeSchedule.RowStart([(8, 3)]), 360), "infer covered first row from second row");
        Check(!HomeSchedule.AtListTop(5, 52), "row five at top still needs scrolling up");
        Check(!HomeSchedule.AtListTop(1, 20), "partially clipped first row is not the scroll origin");
        Check(!HomeSchedule.AtListTop(25, 360), "lower rows cannot confirm the origin");
        Check(HomeSchedule.RowStart([(22, 1), (28, 3)]) == 0, "reject conflicting row labels");
        var now = DateTimeOffset.UnixEpoch;
        var plan = HomeSchedule.Plan(10, [4200, 5400, 5400], 2, now);
        var client = new PixelRect(1, 31, 1920, 1080);
        Check(HomeHarvest.Basket(client, false) == new Pixel(382, 762) &&
            HomeHarvest.Basket(client, true) == new Pixel(1666, 906), "basket centres exclude the window border");
        Check(HomeHarvest.ReturnStep("ap.menu", null, 1, true) == HomeHarvest.ReturnAction.Escape &&
            HomeHarvest.ReturnStep("ap.world", "ap.blocker", 2, true) == HomeHarvest.ReturnAction.Escape &&
            HomeHarvest.ReturnStep("ap.world", null, 0, true) == HomeHarvest.ReturnAction.Arrived,
            "harvest starts only at unobstructed world, not the menu");
        Check(HomeHarvest.ReturnStep("ap.home", null, 10, true) == HomeHarvest.ReturnAction.Stop &&
            HomeHarvest.ReturnStep("ap.world", null, 10, true) == HomeHarvest.ReturnAction.Arrived, "bounded initial escape sequence");
        Check(HomeHarvest.ReturnStep("ap.menu", "ap.settlement", 1) == HomeHarvest.ReturnAction.Escape &&
            HomeHarvest.ReturnStep("ap.world", null, 2) == HomeHarvest.ReturnAction.Escape, "only stop at unobstructed menu");
        Check(HomeHarvest.ReturnStep("ap.home", null, 6) == HomeHarvest.ReturnAction.Stop &&
            HomeHarvest.ReturnStep("ap.menu", null, 6) == HomeHarvest.ReturnAction.Arrived, "check last escape before timeout");
        Check(plan.Ends == now.AddMinutes(250) && plan.Visit == now.AddMinutes(220), "queue end and advance visit");
        var alarm = new HomeAlarm();
        SeedChecks(now);
        var reset = GameDay.Start(GameDay.Of(now));
        var index = new HomeIndex(SeedDay: GameDay.Of(reset.AddSeconds(-1)), SeedAdded: now);
        Check(index.SeedDay != GameDay.Of(reset) && index.SeedAdded == now, "seed purchase resets at Beijing 04:00 independently of add time");
        var hatchRun = alarm.NewRun();
        var firstDone = HomeSchedule.Plan(22, [5160, 5160, 5160, 5160], 15, now, lead: 0);
        var laterDone = HomeSchedule.Plan(10, [5340, 5400, 5400, 5400], 2, now, lead: 0);
        var unreadable = HomeSchedule.Plan(30, [5400, 0], 25, now, lead: 0);
        Check(HomeSchedule.NextCompletion([laterDone, unreadable, firstDone]) == firstDone && firstDone.Visit == now.AddMinutes(344),
            "wake on earliest whole queue completion, not the first egg or an unknown timer");
        Check(HomeSchedule.NextCompletion([unreadable])?.Visit == now.AddMinutes(10) && HomeSchedule.NextCompletion([]) == null,
            "recheck unknown clocks only if no completion is known");
        Check(HomeSchedule.Plan(10, [60], 2, now, lead: 0).Visit == now.AddMinutes(1), "short queue keeps its actual completion");
        var homeJob = new Job("home", Rescan: true, Home: new(["craft", "mill"], true, true, [], [], [], []));
        alarm.Schedule(hatchRun, new("mill", 5, now.AddMinutes(6), homeJob, false));
        alarm.Schedule(hatchRun, new("craft", 7, now.AddMinutes(5), homeJob, true));
        alarm.Schedule(hatchRun, new("craft", 1, now, homeJob, false));
        Check(alarm.Due == now.AddMinutes(5) && alarm.DueGroup(now, hatchRun).Length == 0, "hold first building until group is ready");
        var due = alarm.DueGroup(now.AddMinutes(5), hatchRun);
        Check(due.Select(j => j.Building).SequenceEqual([1, 7]) && due.All(j => j.Home!.Modules is ["craft"] && !j.Rescan && !j.Home.Harvest),
            "only merged buildings revisit without repeating startup");
        Check(alarm.Visits.Length == 3, "dispatch alone must not lose unstarted buildings");
        Check(alarm.DueGroup(now.AddMinutes(6), hatchRun) is [{ Building: 5 }],
            "unfinished first group must yield to the next ready group");
        Check(alarm.DueGroup(now.AddMinutes(6), hatchRun) is [{ Building: 1 }, { Building: 7 }],
            "unfinished group remains eligible after wraparound");
        HomeQueueChecks(now, homeJob);
        alarm.Schedule(hatchRun, new("craft", 1, default, homeJob, false));
        var restored = new HomeAlarm();
        var handover = JsonSerializer.SerializeToUtf8Bytes(index with { Visits = alarm.Visits }, JsonFile.Options);
        var transferred = JsonSerializer.Deserialize<HomeIndex>(handover, JsonFile.Options)!;
        restored.Restore(transferred.Visits!);
        Check(restored.Due == now.AddMinutes(6) && transferred.SeedAdded == now &&
            restored.DueGroup(now.AddHours(1), restored.Generation) is
                [{ Building: 7, Home.Modules: ["craft"] }, { Building: 5, Home.Modules: ["mill"] }],
            "session handover preserves timers and dispatches the overdue group without repeating startup");
        Check(restored.Visits.Select(v => v.Number).SequenceEqual([7, 5]), "restore unfinished group after closing during a visit");
        var selective = homeJob.Home! with { RepeatModules = ["mill", "hatch"] };
        Check(selective.Repeats("mill") && !selective.Repeats("craft") && !selective.Repeats("hatch"), "repeat only enabled and selected modules");
        var generation = restored.NewRun();
        restored.ApplyOptions(generation, selective with { Modules = ["craft"] });
        restored.Schedule(generation, new("craft", 7, now, homeJob with { Home = selective }, false));
        Check(restored.Visits is [{ Module: "mill", Number: 5 }], "disabling craft leaves other modules scheduled and blocks craft rearming");
        alarm.Schedule(hatchRun, new("craft", 7, now.AddMinutes(30), homeJob, false));
        var followUp = alarm.NewRun();
        Check(alarm.DueGroup(now.AddHours(1), hatchRun).Length == 0, "stale run cannot dispatch a group");
        alarm.Schedule(hatchRun, new("mill", 5, now, homeJob, false));
        Check(alarm.Due == now.AddMinutes(6), "ignore stale workers");
        alarm.Cancel();
        alarm.Schedule(followUp, new("mill", 5, now, homeJob, false));
        Check(alarm.Due == null, "manual stop fences pending and in-flight visits");
        var scanOnly = homeJob with { Home = homeJob.Home! with { Modules = [], Harvest = false } };
        var scanStep = new FlowStep("scan", 1, 1, 0, false, 0, false, Binding: new("a", "completed", "bind", ""), Target: "rescan");
        try
        {
            scanStep.Resolve([scanOnly], 0, new() { ["a"] = new() { ["completed"] = false } });
            Check(false, "empty home job after binding");
        }
        catch (DataError error) { Check(error.Key == "wf.invalidVariable", "reject binding that removes the only action"); }
        Check(HomeSchedule.Matches(plan, 3, 2, 1800, plan.Visit), "match queue after two completions");
        Check(HomeSchedule.Matches(plan, 3, 2, 0, plan.Visit), "allow detail reading when clock is missing");
        Check(!HomeSchedule.Matches(plan, 3, 1, 0, plan.Visit), "reject overdue active slot without clock");
        Check(!HomeSchedule.Matches(plan, 3, 2, 0, now), "reject premature completions without clock");
        Check(!HomeSchedule.Matches(plan, 3, 2, 7200, plan.Visit), "reject displaced queue");
        var other = HomeSchedule.Plan(22, [13500], 3, now);
        Check(HomeSchedule.Due([plan, other], plan.Visit).SequenceEqual([10, 22]), "combine nearby visits");
        Check(HomeSchedule.Plan(30, [90], 0, now).Visit == now.AddMinutes(5), "bound short waits");
        var unknown = HomeSchedule.Plan(30, [2000, 0], 1, now);
        Check(unknown.Ends == null && unknown.Visit == now.AddMinutes(10), "retry incomplete schedule");
        var survey = new HomeBuildings();
        survey.Add("mill.template", 0);
        survey.Add("mill.5", 0);
        survey.Add("hatch.10", 2);
        survey.Add("hatch.10", 3);
        survey.Add("furnace.9", 2);
        survey.Add("foundry.26", 8);
        Check(survey.Numbers("mill").SequenceEqual([5]) && survey.Numbers("hatch").SequenceEqual([10]) &&
            survey.Scroll("hatch", 10) == 2, "one inventory retains first position of each numbered building");
        Check(SmeltPlan.Conflicts(survey.Smelters).Length == 0, "other building types do not affect smelting");
        survey.Add("foundry.9", 3);
        Check(SmeltPlan.Conflicts(survey.Smelters).SequenceEqual([9, 26]), "conflicting types require title checks before assignment");
        Check(SmeltPlan.Conflicts([("furnace", 11), ("furnace", 13), ("furnace", 9)]).SequenceEqual([9, 11, 13]),
            "an extra candidate must not displace the second furnace");
        Check(!survey.ObserveRows(null, true) && !survey.ObserveRows(null, true) &&
            !survey.ObserveRows("buildingBottom.21", false) && !survey.ObserveRows("buildingBottom.21", false) &&
            !survey.ObserveRows(null, false) && !survey.ObserveRows("buildingBottom.21", true) &&
            !survey.ObserveRows("buildingBottom.29", true) && survey.ObserveRows("buildingBottom.29", true) && survey.Complete,
            "only consecutive matching terminal rows complete inventory");
        var savedSurvey = survey.Save(new HomeIndex(), DateTimeOffset.UnixEpoch);
        survey.Clear();
        Check(!survey.Complete && !survey.Smelters.Any() && survey.Numbers("mill").Length == 0, "a fresh harvest clears stale positions");
        BuildingScrollChecks();
        Check(ReferenceEquals(savedSurvey, survey.Save(savedSurvey, DateTimeOffset.UtcNow)), "interrupted survey preserves complete inventory");
        survey.Restore(savedSurvey, DateTimeOffset.UnixEpoch.AddHours(1));
        Check(survey.Complete && survey.Scroll("hatch", 10) == 2 && survey.Numbers("mill").SequenceEqual([5]), "reuse inventory across tasks");
        survey.Restore(savedSurvey, DateTimeOffset.UnixEpoch.AddHours(6));
        Check(!survey.Complete, "expire old positions");
        var raw = new HomeIndex(BuildingsChecked: now, Buildings: [new("mill", 19, 11), new("hatch", 10, 2),
            new("furnace", 5, 0), new("furnace", 9, 2), new("furnace", 11, 3), new("furnace", 13, 6),
            new("furnace", 17, 11), new("foundry", 26, 21)]);
        survey.Restore(raw, now);
        Check(ReferenceEquals(raw, survey.ConfirmSmelters(raw, [], now)), "no title readings cannot erase candidates");
        var verified = survey.ConfirmSmelters(raw, [("furnace", 9), ("furnace", 13), ("foundry", 26)], now);
        survey.Restore(verified, now);
        Check(survey.Numbers("furnace").SequenceEqual([9, 13]) && survey.Numbers("foundry").SequenceEqual([26]) &&
            survey.Scroll("mill", 19) == 11 && survey.Scroll("hatch", 10) == 2, "title checks prune only false smelting candidates");
        survey.Restore(raw, now);
        var reused = survey.Save(verified, now.AddHours(1));
        Check(survey.Smelters.Count() == 3 && SmeltPlan.Conflicts(survey.Smelters).Length == 0 && reused.SmeltVerified == now,
            "matching harvest skips repeat probes without extending title validity");
        survey.Restore(reused, now.AddHours(6));
        Check(!survey.Complete, "a later harvest cannot prolong expired verification");
        survey.Restore(raw, now);
        survey.Add("furnace.21", 14);
        Check(survey.Save(verified, now.AddHours(1)).SmeltCandidates == null && SmeltPlan.Conflicts(survey.Smelters).Length == 7,
            "changed building candidates trigger fresh identification");
        // Two successive inventories from the same home: product bubbles cover NO.1, 9 and 13.
        var firstScan = new HomeIndex(BuildingsChecked: now, Buildings: [new("bench", 1, 0), new("bench", 18, 11),
            new("furnace", 9, 2), new("furnace", 11, 3), new("furnace", 13, 6), new("foundry", 26, 20)]);
        survey.Restore(firstScan, now);
        Check(!survey.CanConfirm([("furnace", 13), ("foundry", 26)]), "partial title readings cannot reassign the second furnace");
        var firstVerified = survey.ConfirmSmelters(firstScan, [("furnace", 9), ("furnace", 13), ("foundry", 26)], now);
        survey.Clear();
        survey.Add("cell.1", 0);
        survey.Add("cell.9", 3);
        survey.Add("cell.13", 7);
        survey.Add("furnace.11", 4);
        survey.Add("bench.18", 11);
        survey.Add("foundry.26", 20);
        for (int i = 0; i < 2; i++) survey.ObserveRows("buildingBottom.29", true);
        var covered = survey.Save(firstVerified, now.AddMinutes(9));
        Check(survey.Numbers("bench").SequenceEqual([1, 18]) && survey.Numbers("furnace").SequenceEqual([9, 13]) &&
            survey.Scroll("furnace", 13) == 7 && covered.SmeltVerified == now, "covered cells preserve both order groups and exclude false NO.11");
        survey.Clear();
        survey.Add("pot.1", 0);
        for (int i = 0; i < 2; i++) survey.ObserveRows("buildingBottom.29", true);
        survey.Save(covered, now.AddHours(6));
        Check(survey.Numbers("bench").SequenceEqual([18]) && survey.Numbers("pot").SequenceEqual([1]) && !survey.Numbers("furnace").Any(),
            "positive readings override history and covered scans do not extend missing offsets");
        var orders = Enumerable.Repeat(new ProductionOrder(-1, 0), 12).ToArray();
        orders[8] = new(6, 500);
        Check(SmeltPlan.Valid(orders), "foundry accepts 500");
        orders[4] = orders[8];
        Check(!SmeltPlan.Valid(orders), "second furnace rejects advanced recipes");
        orders[4] = new(0, 501);
        Check(!SmeltPlan.Valid(orders), "reject amounts over 500");
        Check(SmeltPlan.Quantity(0, 500) == 500 && SmeltPlan.Quantity(150, 115) == 115 &&
            SmeltPlan.Quantity(12, 115) == 12, "zero uses current maximum; explicit quantity capped by stock");
        Check(SmeltPlan.Units([("furnace", 17), ("foundry", 6), ("furnace", 9), ("furnace", 9)])
            .SequenceEqual([("foundry", 6, 8), ("furnace", 9, 0), ("furnace", 17, 4)]), "deduplicate and assign furnace plans by number");
        Check(MillView.RecipesBySlot([(0, 0), (1, 5), (2, 1), (3, 2), (4, 3), (5, 4), (6, 6)])
            .SequenceEqual([0, 5, 1, 2, 3, 4, 6]), "corn flour moves to first row when other recipes are depleted");
        Check(MillView.RecipesBySlot([(0, 0), (1, 5), (1, 5)])[5] == -1, "do not use an unread card's original position");
        Check(MillView.RecipesBySlot([(1, 5), (5, 5)]).All(id => id == -1), "reject duplicate names across cards");
        var order = new Apap.Plugins.Home.MillOrder([5, 1, 3, 0]);
        var continuous = new Job("mill", Recipes: [5, 1], MillUntilEmpty: true);
        Check(Apap.Plugins.Home.MillOrder.ValidMode(continuous) && !Apap.Plugins.Home.MillOrder.ValidMode(continuous with { Loop = true }) &&
            !Apap.Plugins.Home.MillOrder.ValidMode(continuous with { Rounds = 2 }) && !Apap.Plugins.Home.MillOrder.ValidMode(continuous with { Recipes = null }),
            "continuous milling requires one finite ordered job");
        Check(!order.Drained(4, false), "empty slots alone cannot complete a mill order");
        Check(Apap.Plugins.Home.MillOrder.CanRefresh(0, true) && !Apap.Plugins.Home.MillOrder.CanRefresh(0, false),
            "refresh starts only on original quality");
        Check(!Apap.Plugins.Home.MillOrder.CanRefresh(1, true) && Apap.Plugins.Home.MillOrder.CanRefresh(1, false),
            "a stale frame after the first click must not trigger a second click");
        Check(!Apap.Plugins.Home.MillOrder.CanRefresh(2, false) && Apap.Plugins.Home.MillOrder.CanRefresh(2, true),
            "finish refresh only after original quality returns");
        for (int frame = 1; frame <= 5; frame++)
            Check(!order.ConfirmGray(frame, false) && order.Current == 5, "keep the same recipe beyond four slots");
        Check(!order.ConfirmGray(6, true) && !order.ConfirmGray(6, true) && !order.ConfirmGray(7, false)
            && order.Current == 5, "ignore transient gray and duplicate frames");
        long grayFrame = 8;
        foreach (int id in new[] { 5, 1, 3, 0 })
            Check(order.Current == id && !order.ConfirmGray(grayFrame++, true) && order.ConfirmGray(grayFrame++, true),
                "advance only after persistent gray in selection order");
        Check(order.Current == null && !order.ConfirmGray(grayFrame, true), "do not return to depleted recipes");
        Check(!order.Drained(3, false) && !order.Drained(4, true) && order.Drained(4, false), "collect the final batch before finishing");
        Graph();
        MapMath();
        Check(Geometry.InCorridor(3, 12, 2), "small bearing error inside the stop circle");
        Check(!Geometry.InCorridor(7, 12, 2), "same angle misses at longer range");
        Check(!Geometry.InCorridor(3, 180, 2), "braking heading is not forward");
        Check(!Geometry.InCorridor(3, -22, 1), "left edge misses a narrow stop");
        var takeoff = new Waypoint(0, 0, WaypointKind.Takeoff);
        var air = new Waypoint(1, 2, Travel: Travel.Air);
        Check(Route.LevelFlightLeg(null, takeoff, 0), "explicit first takeoff");
        Check(!Route.GroundLeg(null, takeoff, 0), "ground patrol still skips takeoff");
        Check(Route.LevelFlightLeg(takeoff, air, 0), "level flight after takeoff");
        Check(!Route.LevelFlightLeg(null, air, 0), "do not begin with an airborne leg");
        Check(!Route.LevelFlightLeg(takeoff, air with { Height = 20 }, 0), "no height inference");
        Check(!Route.LevelFlightLeg(takeoff, air with { Layer = 2 }, 0), "cannot change floor in level flight");
        Check(!Route.LevelFlightLeg(air, air with { Kind = WaypointKind.Land }, 0), "no landing from time alone");
        TimedFlight(takeoff, air);
        SpatialRoutes(takeoff, air);
        Routing();
        NavMesh();
        DiscoveryGroups();
        PatrolGeometry();
        FlightSpeeds();
        FlightHeights();
        FlightPlanning();
        BossStart();
        KiboAssociations(new());
        PartyRotation();
        FarmMath();
        FlightProgressChecks();
        Console.WriteLine($"{_passed} checks passed");
    }

    private static void TimedFlight(Waypoint takeoff, Waypoint air)
    {
        var atlas = new AtlasInfo(Id: "felis");
        var points = new[] { takeoff with { AltitudeSeconds = 2.5 }, air with
            { Kind = WaypointKind.Pass, AltitudeMode = AltitudeMode.Smooth, AltitudeSeconds = -1 }, air with { X = 2, Y = 4 } };
        var sample = new Route("a", "flight", atlas.Id, "1", 1, points, Flight: true).Checked(atlas);
        Check(sample.Purpose == RoutePurpose.Patrol && RoutePurpose.Accepts(sample, "patrol") && !RoutePurpose.Accepts(sample, "farm") &&
            !RoutePurpose.Accepts(sample, "farm_shiny"),
            "a flight without an explicit purpose belongs to patrol, not ground farming");
        var farmLine = sample with { Purpose = RoutePurpose.FarmShiny };
        Check(RoutePurpose.Accepts(farmLine, "farm_shiny") && !RoutePurpose.Accepts(farmLine, "patrol") &&
            !RoutePurpose.Accepts(farmLine, "farm") && !RoutePurpose.Accepts(farmLine, "rewards"),
            "a line of the farm batch runs with the farm batch only");
        // A line is known by the identifier it was made with, and by its name only when it has none.
        Check(sample.Identity == "name:" + sample.Name, "a line made here has no identifier and is known by its name");
        var identified = sample with { SourceId = "farm:abc" };
        Check(identified.Identity == "id:farm:abc" && identified with { Name = "renamed" } is { Identity: "id:farm:abc" } &&
            identified with { Id = "somewhere-else" } is { Identity: "id:farm:abc" },
            "the identity of a line ignores its stored id and its name once it has an identifier");
        Check(sample with { SourceId = "" } is { Identity: var byName } && byName == "name:" + sample.Name,
            "an empty identifier is no identifier");
        // What a line holds does not depend on which copy it is.
        string key = sample.ContentKey();
        var elsewhere = sample with { Id = "elsewhere", Revision = 9, BaseHash = "abc", SourceId = "farm:x" };
        Check(key == elsewhere.ContentKey(), "the content key ignores the id, the revision, the stored hash and the identifier");
        var renamed = sample with { Name = "renamed" };
        var moved = sample with { Points = [.. sample.Points.Select((p, i) => i == 0 ? p with { X = p.X + 1 } : p)] };
        Check(key != renamed.ContentKey() && key != moved.ContentKey(), "the content key changes with the name and with a point");
        foreach (var (line, what) in new[] { ((sample with { Purpose = "egg" }), "an unknown purpose"),
            ((new Route("b", "walk", atlas.Id, "1", 1, points, Purpose: RoutePurpose.FarmShiny)), "a batch line that is not flown") })
        {
            bool refused = false;
            try { line.Checked(atlas); } catch (DataError ex) when (ex.Key == "route.purpose") { refused = true; }
            Check(refused, what + " is rejected");
        }
        Check(sample.CanContinueMoving(1), "fly through an aligned smooth segment");
        var hover = sample with { Points = [points[0], points[1] with { AltitudeMode = AltitudeMode.Stop }, points[2]] };
        Check(!hover.CanContinueMoving(1), "stop before a stationary change");
        var plan = new GroundPlanner(atlas, sample).Plan(sample);
        Check(plan.Legs.Length == 2 && plan.Legs.All(x => !x.Gap && x.Travel == Travel.Air), "flight preview");
        Close(plan.Distance, Math.Sqrt(20), "flight length");
        foreach (var bad in new Route[] {sample with { Loop = true }, sample with { Flight = false },
            sample with { Points = [air] }, sample with { Points = [takeoff, air with { AltitudeSeconds = FlightSpeed.MaxReferenceSeconds + 1 }] },
            sample with { Points = [takeoff, air with { Travel = Travel.Ground }] }})
        {
            bool rejected = false;
            try { bad.Checked(atlas); } catch (DataError ex) when (ex.Key == "route.flight") { rejected = true; }
            Check(rejected, "invalid flight rejected");
        }
        var timer = new VerticalMotion();
        Check(!timer.BlocksParty(0), "no rotation delay before a vertical command");
        timer.Start(-.95);
        Check(!timer.Ascending && timer.Pulse(0) == 300, "bounded descent");
        Check(timer.Pulse(4000) == 300, "camera gap cannot consume remaining duration");
        timer.Interrupt(4000);
        Check(timer.Pulse(9000) == 300, "interrupt does not advance clock");
        Check(timer.Pulse(9300) == 300 && timer.Pulse(9550) == 100, "last pulse clipped to budget");
        Check(timer.Pulse(9650) == 0 && !timer.Pending, "finished descent");
        Check(timer.BlocksParty(9649) && timer.BlocksParty(10049) && !timer.BlocksParty(10050),
            "wait for a fresh post-descent frame without blocking movement");
        timer.Start(.75);
        Check(timer.Ascending && timer.Pulse(13000) == 300, "fresh climb");
        timer.Interrupt(13200);
        timer.Interrupt(13220);
        Check(timer.Pulse(18000) == 300 && timer.Pulse(18400) == 250 && timer.Pulse(18650) == 0,
            "a real interruption charges only the elapsed portion once");
        timer.Start(-.28);
        Check(timer.Pulse(19000) == 280 && timer.Pulse(19047) == 233 && timer.Pulse(19343) == 0,
            "a late observation cannot replay the final descent pulse");
    }

    private static void Graph()
    {
        var set = new PageSet("p", ["p.a", "p.b", "p.c", "p.d"], [
            new("p.fast","p.a","p.b",1, Binding:"M"),
            new("p.other","p.a","p.b",2, Hit:"icon"),
            new("p.first","p.a","p.c",1, Binding:"Tab"),
            new("p.second","p.c","p.b",3, Hit:"target"),
            new("p.unavailable","p.b","p.missing",2, Binding:"A"),
            new("p.cost","p.b","p.d",1, Hit:"submit", Reversible:false,Permission:"purchase")]);
        var graph = new PageGraph(set, new("p", ["p.b"], []));
        Check(graph.Rejected.Contains("p.unavailable") && graph.Rejected.Contains("p.b"), "invalid local definitions");
        Check(graph.Neighbors("p.a").SequenceEqual(["p.b", "p.c"]), "deduplicate visible neighbor set");
        Check(!graph.Neighbors("p.missing").Any(), "unknown page has no adjacent page");
        Check(graph.Path("p.a", "p.b", _ => true).Single().Id == "p.fast", "shortest parallel edge");
        Dictionary<string, int> failures = new() { ["p.fast"] = 1 };
        Check(graph.Path("p.a", "p.b", _ => true, failures).Single().Id == "p.other", "ineffective edge cost");
        var alternate = graph.Path("p.a", "p.b", e => e.Hit == null, failures);
        Check(alternate.Length == 2 && alternate[1].Id == "p.second", "only first edge needs visible source");
        Check(graph.Path("p.b", "p.d", _ => true).Length == 0, "no implicit consumption");
        Check(graph.Path("p.b", "p.d", _ => true, permission: "purchase").Length == 1, "allowed effect");
        Check(graph.Path("p.a", "p.a", _ => true).Length == 0, "already at destination");
    }

    private static void MapMath()
    {
        // The map transform is a similarity in physical pixels, independent of a visible player marker.
        Check(Geometry.RetryRegistration(true, 20, 1499) && !Geometry.RetryRegistration(true, 2, 1500),
            "a pinned map gets time to settle even at high frame rates");
        Check(Geometry.RetryRegistration(false, 1, 0) && !Geometry.RetryRegistration(false, 2, 40),
            "ordinary relocation still falls back after two misses");
        Check(PositionContinuity.Continuous(true, 1680) && !PositionContinuity.Continuous(false, 1680),
            "slow stationary landing samples do not relax movement continuity");
        Check(!PositionContinuity.Continuous(true, 2501), "stale landing sample starts a new sequence");
        Check(Geometry.Settled(new(600, 500), new(598, 504), 1080), "small registration jitter");
        Check(!Geometry.Settled(new(600, 500), new(598, 511), 1080), "map still panning vertically");
        Check(!Geometry.Settled(new(600, 500), new(605, 500), 1080), "map still panning horizontally");
        Check(Geometry.Settled(new(600, 500), new(605, 500), 2160), "projection tolerance follows UI scale");
        var view = new PixelRect(70, 90, 1420, 870);
        foreach (var pin in new[] { view.Center, new Pixel(view.X, view.Y), new Pixel(view.Right - 1, view.Bottom - 1) })
        {
            var clicks = Enumerable.Range(0, 3).Select(i => Geometry.MapSelection(pin, view, 1080, i)).ToArray();
            Check(clicks[0] == pin && clicks.Distinct().Count() == 3 &&
                clicks.All(p => p is { } hit && view.Contains(hit)), "reselect near the pin without clicking outside the map");
            Check(Geometry.MapSelection(pin, view, 1080, 3) == null, "selection retries stop");
        }
        Check(Geometry.TryUndoZoom("selection", .25, .43) && Geometry.TryUndoZoom("stalled", .25, .45),
            "large zoom change needs a failed selection or stalled drag");
        Check(Geometry.TryUndoZoom("selection", .25, .36) && Geometry.TryUndoZoom("marker", 0, 0) &&
            !Geometry.TryUndoZoom("registration", .25, .5) && !Geometry.TryUndoZoom("stalled", .2, double.NaN),
            "repeated selection misses can recover even with an unknown initial zoom");
        var zoomHints = new MapZoomHints();
        zoomHints.Confirm("a", "tp", .45, .44);
        Check(!zoomHints.ShouldEnlarge("a", "tp", .45), "ignore scale jitter");
        zoomHints.Confirm("a", "tp", .45, .38);
        Check(zoomHints.ShouldEnlarge("a", "tp", MapZoomHints.Scale(.30, 1620)) &&
            !zoomHints.ShouldEnlarge("a", "tp", .38) && !zoomHints.ShouldEnlarge("b", "tp", .45) &&
            !zoomHints.ShouldEnlarge("a", "other", .45), "normalized zoom hints are pin specific");
        zoomHints.Confirm("a", "tp", 0, .45);
        Check(!zoomHints.ShouldEnlarge("a", "tp", .45), "direct success removes zoom hint");
        Check(Geometry.MapSelection(new(view.Right, view.Y), view, 1080, 0) == null, "pan before selecting outside the map");
        foreach (var dest in new Pixel[] { new(-490, 4817), new(1550, 250), new(1340, -4700), new(7000, 7000) })
        {
            var (start, end) = Geometry.MapPan(view, dest);
            Check(view.Contains(start) && view.Contains(end), "map drag stays inside observed viewport");
            foreach (int attempt in new[] { 1, 2 })
            {
                var (retryStart, retryEnd) = Geometry.MapPan(view, dest, attempt);
                Check(retryStart != start && view.Contains(retryStart) && view.Contains(retryEnd), "retry changes drag strip inside the map");
                Check(retryEnd.X - retryStart.X == end.X - start.X && retryEnd.Y - retryStart.Y == end.Y - start.Y, "retry preserves drag vector");
            }
            var moved = new WorldPoint(dest.X + end.X - start.X, dest.Y + end.Y - start.Y);
            var center = new WorldPoint(view.Center.X, view.Center.Y);
            Check(moved.DistanceTo(center) < center.DistanceTo(new(dest.X, dest.Y)), "drag brings anchor closer");
        }
        var map = new MapFix(.31, -.19, 547.5, 650.8, view, null, 1, 10);
        Check(map.Position == null, "no inferred position without a marker");
        foreach (var pixel in new Pixel[] { new(70,90), new(1215, 734), view.Center })
            Check(map.Project(map.Unproject(pixel)) == pixel, "inverse map similarity");
        var zoomed = new MapFix(.2, 0, 33, 51, view, new(75,105), 1, 12);
        Check(zoomed.Position == new WorldPoint(48,72), "marker locates actual position");
        Check(zoomed.Project(new(83,101)) == new Pixel(250,250), "map zoom and pan");
        WorldPoint a = new(7, 8);
        foreach (int deg in new[] { 0, 37, 90, 135, 180, 225, 270, 315, 359 })
            Close(Geometry.Turn(deg, Geometry.Bearing(a, Geometry.Offset(a, deg, 30))), 0, $"bearing {deg}");
        Close(Geometry.Project(new(10, 9), a, new(11, 10)), .7, "off-axis projection");
        Close(Geometry.Turn(358, 2), 4, "clockwise wrap");
        Close(Geometry.Turn(2, 358), -4, "counterclockwise wrap");
        Close(Geometry.Project(a, a, a), 0, "zero length");
        Check(Geometry.Intersects(new(0, 0), new(3, 0), new(1, 0), new(2, 0)), "collinear overlap");
        Check(!Geometry.Intersects(new(0, 0), new(3, 0), new(4, 0), new(5, 0)), "collinear separation");
        Check(Geometry.Crossed(new(2, 2), new(6, 2), new(4, 2), .5, 7), "pass through point");
        Check(!Geometry.Crossed(new(2, 2), new(90, 2), new(4, 2), .5, 7), "jump is not passage");
        var cursor = new PathCursor([new(0,0), new(30,30), new(0,30), new(30,0)]);
        cursor.Aim(new(15, 15), 30, 1);
        Check(cursor.Segment == 0, "no branch hopping");
        Check(cursor.Aim(new(29, 29), 8, 2) == new WorldPoint(30,30), "stop lookahead at hard turn");
        cursor.Aim(new(29, 30), 7, 3);
        Check(cursor.Segment == 1, "contiguous advance");
        var corner = new PathCursor([new(0, 0), new(10, 0), new(10, 12)]);
        var after = new WorldPoint(10, 3);
        corner.Aim(after, 5, .3, (_, _) => false);
        Check(corner.Segment == 0, "do not cut a corner across blocked ground");
        var aim = corner.Aim(after, 5, .3, (_, _) => true);
        Check(corner.Segment == 1 && aim.Y > after.Y, "walk on after a measured bend instead of turning back");
        Close(Geometry.PulseSeconds(true, 1.4, 1.4, true, 1, 5), .2, "short walking correction");
        Close(Geometry.PulseSeconds(false, 1.4, 1.4, true, 1, 5), .5, "preserve airborne minimum pulse");
        Close(Geometry.PulseSeconds(true, 8, 3, false, 7, 5), .6, "do not subtract the final tolerance from a bend");
    }

    private static void Routing()
    {
        var atlas = new AtlasInfo(Width: 100, Height: 100, MetersPerPixel: 1);
        WorldPoint[] square = [new(35,30),new(65,30),new(65,70),new(35,70)];
        var route = new Route("test","test", atlas.Id,atlas.Version,1,
            [new(5, 50), new(95, 50)], [square], []);
        var straight = route with { Points = [new(5,5),new(15,5,WaypointKind.Pass),new(30,5)] };
        Check(straight.CanContinueMoving(1), "continuous pass segment");
        Check(!straight.CanContinueMoving(0) && !straight.CanContinueMoving(2), "endpoint brakes");
        var flight = route with { Flight = true, Points = [
            new(5, 50, WaypointKind.Takeoff), new(15, 50, WaypointKind.Pass, Travel: Travel.Air),
            new(30, 50, WaypointKind.Stop, Travel: Travel.Air)] };
        var airPlanner = new GroundPlanner(atlas, flight);
        bool Rejoin(Waypoint middle, Waypoint end) => airPlanner.CanRejoinFlight(
            flight with { Points = [flight.Points[0], middle, end] }, 1, new(10,50));
        var via = flight.Points[1];
        var end = flight.Points[2];
        Check(Rejoin(via, end), "blocked pass can rejoin directly before the next stop");
        Check(!Rejoin(via with { Kind = WaypointKind.Stop }, end), "cannot bypass a stop");
        Check(!Rejoin(via with { AltitudeMode = AltitudeMode.Smooth, AltitudeSeconds = 1 }, end),
            "cannot bypass even a smooth ascent");
        Check(!Rejoin(via, end with { Layer = 1 }), "cannot rejoin across layers");
        Check(!Rejoin(via, end with { X = 15, Y = 60 }), "do not cut a corner");
        Check(!Rejoin(via, end with { X = 90 }), "bypass respects fences");
        Check(!airPlanner.CanRejoinFlight(flight, 1, new(10, 80)), "unrelated parallel track");
        Check(!airPlanner.CanRejoinFlight(flight, 2, new(20, 50)), "cannot bypass last point");
        var bend = straight with { Points = [new(5,5),new(15,5,WaypointKind.Pass),new(15,15)] };
        Check(!bend.CanContinueMoving(1), "reorient before sharp bend");
        var transfer = straight with { Points = [new(5,5),new(15,5,WaypointKind.Pass),new(25,5,Teleport:new(8,8))] };
        Check(!transfer.CanContinueMoving(1), "brake before map transition");
        var mandatory = straight with { Points = [new(5,5),new(15,5,WaypointKind.Interact),new(25,5)] };
        Check(!mandatory.CanContinueMoving(1), "interactions always require confirmation");
        var planner = new GroundPlanner(atlas, route.Checked(atlas));
        Check(!planner.Reaches(new(66,50,Radius:35),new(34,50),null,1), "fence across arrival radius");
        Check(!planner.Reaches(new(66,50,WaypointKind.Pass),new(75,50),new(32,50),50),
            "fence across a measured segment");
        Check(planner.Reaches(new(25,15,WaypointKind.Pass),new(30,15),new(21,15),10),
            "continuous unobstructed crossing");
        void Detour(Route line, int minPoints)
        {
            var path = planner.Plan(line).Legs.Single().Path;
            Check(path.Length >= minPoints && path[0] == line.Points[0].Position && path[^1] == line.Points[^1].Position,
                "obstacle detour preserves endpoints");
            for (int i = 1; i < path.Length; i++) Check(planner.Clear(path[i-1], path[i]), "no wall clipping");
        }
        Detour(route, 4);
        Detour(route with { Points = [new(12.5, 8.25), new(87.5, 90.75)] }, 3);
        Check(planner.Find(new(50, 50), new(0, 0)).Length == 0, "blocked start");
        Check(planner.Find(new(50, 90), new(35, 30)).Length == 0, "fence corner");
        Check(planner.Find(new(5, 5), new(15, 5)).SequenceEqual([new WorldPoint(5, 5), new(15, 5)]), "straight");
        Check(planner.Find(new(5,5), new(15,5), obstructions: [new(10, 5)]).Length > 2, "transient obstacle");
        Check(planner.Find(new(5,5), new(15,5), obstructions: [new(10,5), new(11,4.5)]).Length > 2, "remembered obstacles");
        Check(planner.Find(new(5,5), new(15,5), obstructions: [new(5,40)]).Length == 2, "distant obstacle is free");
        Check(planner.Connect(new(5,5),new(15,5, Layer:1)).Length == 0, "no floor jump");
        Check(planner.Connect(new(5,5),new(15,5, Travel:Travel.Air)).Length == 0, "no guessed altitude");
        Check(!Route.GroundLeg(new(2,3,Layer:1),new(5,3,Layer:1),0), "skipped layer is not a landing");
        Check(!Route.GroundLeg(new(2,3,WaypointKind.Takeoff),new(5,3),0), "no ground continuation after takeoff");
        var layered = route with { Points = [new(5,5),new(30,5,Layer:1),new(40,5,Layer:1)] };
        Check(new GroundPlanner(atlas, layered).Plan(layered).Legs.All(l => l.Gap), "same-layer legs on unreachable floor");
        var split = route with { Fences = [[new(49,0),new(51,0),new(51,99.99),new(49,99.99)]] };
        Check(new GroundPlanner(atlas, split).Plan(split).Legs[0].Gap, "explicit gap");
        var road = route with { Fences = [], Roads = [[new(5,45),new(95,45)]] };
        var pathOnRoad = new GroundPlanner(atlas, road).Plan(road).Legs.Single().Path;
        Check(pathOnRoad.Any(p => p.Y < 47), "prefer road");
        Check(planner.Plan(route with { Loop = true }).Legs.Length == 2, "loop");
        try
        {
            (route with { Points = [new(-1,0)] }).Checked(atlas);
            Check(false, "bounds");
        }
        catch (DataError error) { Check(error.Key == "route.bounds", "bounds reason"); }
        var rows = Enumerable.Range(0, 12).Select(i => new WorldPoint[]
            { new(6 + i * 7, 15), new(9 + i * 7, 15), new(9 + i * 7, 39), new(6 + i * 7, 39) }).ToArray();
        var indexed = new GroundPlanner(atlas, route with { Fences = rows });
        Check(!indexed.Clear(new(2, 11), new(6, 15)), "touching the first fence corner");
        Check(!indexed.Clear(new(82, 30), new(88, 20)), "crossing only the last fence");
        Check(!indexed.Clear(new(7, 20), new(8, 22)), "segment entirely inside a fence");
        Check(indexed.Clear(new(11, 5), new(11, 50)), "open corridor between fences");
    }
}
