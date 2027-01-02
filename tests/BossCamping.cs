using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.Farm;
using System.Text.Json;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void BossCamping()
    {
        BossRecognition();
        BossChallengeRules();
        var strip = new BossReading(0, .1);
        Check(!BossOutcome.SearchAgain(1599, 50000) && BossOutcome.SearchAgain(1672, 50000) &&
            BossOutcome.SearchAgain(9999, 1) && !BossOutcome.SearchAgain(10000, 50000) &&
            !BossOutcome.SearchAgain(1672, 0), "boss reacquisition stays within the target and fight deadlines");
        var mixedFight = new BattlePlan(new Job("farm"), mixed: true);
        Check(mixedFight.FightLimitMs(true) == 300000 && mixedFight.FightLimitMs(false) == 90000 &&
            new BattlePlan(new Job("farm", FightSeconds: 47)).FightLimitMs(true) == 47000 &&
            new BattlePlan(new Job("farm", FightSeconds: 450), mixed: true).FightLimitMs(true) == 450000,
            "only mixed normal combat with a bound boss extends the default budget");
        Check(BossOutcome.MayReview(0, .25, true, true, false, 1600) &&
            !BossOutcome.MayReview(0, null, true, true, false, 3200, true),
            "no pips is valid for a single bar but never evidence of zero health");
        Check(strip.MatchesFill(651, 97, 62) && strip.MatchesFill(653, 94, 59) &&
            !strip.MatchesFill(651, 167, 62) && !strip.MatchesFill(832, 97, 62) &&
            !strip.MatchesFill(651, 97, 29) && !new BossReading(1, null).MatchesFill(651, 97, 62),
            "only the matching native top fill is fixed, including a short bar with no remaining pips");
        var opening = new BossOpening();
        opening.Read(1000, new(1, 1), true, false, false);
        opening.Missing(1100, false);
        Check(!opening.Hit, "a lock followed by empty space cannot establish combat");
        opening.Missing(1200, true);
        Check(opening.Hit, "a combo can arrive after the only full bar");
        opening.Read(1250, new(1, null), false, true, false);
        Check(opening.Hit, "a fading star on the same opening panel does not erase a visible hit");
        opening.Read(1300, new(1, null), true, false, true);
        Check(!opening.Hit, "a pip alone never identifies a boss opening");
        opening.Read(1400, new(2, 1), true, true, true);
        Check(!opening.Hit, "an extra bar vetoes a burst");
        opening.Read(1500, new(0, null), false, true, true);
        Check(!opening.Hit, "a panel without a lock cannot start an opening");
        opening.Read(1550, new(1, 1), true, false, true);
        opening.Read(2700, new(1, 1), true, false, false);
        opening.Read(2800, new(1, 1), true, false, false);
        Check(!opening.Hit, "a surviving boss cannot extend its first hit by remaining locked");
        opening = default;
        opening.Read(3000, new(0, null), true, true, false);
        opening.Missing(4201, true);
        Check(!opening.Hit, "an unrelated late combo cannot rescue an old panel");
        Check(!BossOutcome.MayReview(0, null, true, true, false, 3000, false, true) &&
            !BossOutcome.MayReview(0, null, true, true, false, 2999, true, true) &&
            !BossOutcome.MayReview(0, null, true, true, true, 3200, true, true) &&
            BossOutcome.MayReview(0, null, true, true, false, 3000, true, true),
            "a locked panel hit requires a fresh post-combat lock check and three clear seconds");
        Check(PartyEvidence.LiveCombatHud(false, true, false, 2) &&
            !PartyEvidence.LiveCombatHud(true, true, false, 0) &&
            !PartyEvidence.LiveCombatHud(false, false, false, 2) &&
            !PartyEvidence.LiveCombatHud(true, true, true, 2), "combat HUD can override a near-empty HP pause only");
        var risk = new PartyEvidence();
        Check(!risk.SuspectWipe(.85, 0, 0) && !risk.NearWipe &&
            !risk.SuspectWipe(.25, 0, 0) && risk.NearWipe, "only a low solo slot needs early revival checks");
        risk.SuspectWipe(.8, .9, .6);
        risk.SuspectWipe(0, .9, .6);
        Check(!risk.NearWipe && !risk.SuspectWipe(0, .9, 0) && risk.NearWipe && risk.Alive,
            "one survivor can still fight while watching for a defeat dialog");
        var probe = new RevivalProbe();
        probe.Observe(1000, risk.NearWipe);
        Check(probe.CheckHud(1000) && !probe.CheckHud(1499) && probe.CheckHud(1500) &&
            !probe.TryRead(1500), "visible skills skip optional text reads");
        Check(probe.TryRead(1550, missingHud: true) &&
            !probe.TryRead(4049, missingHud: true) && probe.TryRead(4050, missingHud: true),
            "early optional reads are separated by 2.5 seconds");
        Check(!probe.CheckHud(7000) && !probe.TryRead(7000, missingHud: true),
            "old health evidence expires even with no further observations");
        probe.Reset();
        Check(!probe.CheckHud(1000) && !probe.TryRead(1000, title: true, button: true) &&
            !probe.TryRead(1000, title: true, blocked: true) && probe.TryRead(1000, title: true),
            "complete and protected dialogs need no retry, a partial title can trigger one immediately");
        Check(!probe.TryRead(2199, panel: true) && probe.TryRead(2200, button: true) &&
            !probe.TryRead(2201, panel: true), "all panel indicators share the same read limit");
        probe.Observe(5000, true);
        probe.Observe(5100, false);
        Check(!probe.CheckHud(5500) && !probe.TryRead(5500, missingHud: true),
            "fresh healthy readings cancel early checks");
        var party = new PartyEvidence();
        party.SuspectWipe(.03,0,0);
        Check(!party.Alive, "unknown team health cannot confirm a kill");
        party.SuspectWipe(0, .65, 0);
        Check(party.Alive && !party.Partial(1), "solo empty slots are not casualties");
        party.SuspectWipe(0, .7, .4);
        party.SuspectWipe(0, .03, .4);
        Check(!party.Partial(0) && party.Partial(1) && !party.Partial(2), "duo partial threshold");
        Check(!PartyEvidence.RecoveredSlots(party.Fallen,.8,0,.9), "living slot cannot prove recovery");
        party.SuspectWipe(.8, .7, .4);
        party.SuspectWipe(.01, .02, .5);
        Check(party.Partial(2) && !PartyEvidence.RecoveredSlots(party.Fallen,.7,.2,.4), "two fallen require both recovered");
        Check(PartyEvidence.RecoveredSlots(party.Fallen,.7,.21,.4), "same slots recovered");
        Check(party.SuspectWipe(0,0,0) && !party.Partial(1), "wipe precedes partial recovery");
        party.SuspectWipe(.8, 0, .4);
        Check(!party.ConfirmPartial(1, 1, 1000) && party.CheckingPartial &&
            !party.ConfirmPartial(1, 1, 1400) && !party.ConfirmPartial(1, 2, 1319),
            "a static reading or a short flicker cannot start healing");
        party.SuspectWipe(.8, .5, 0);
        Check(!party.ConfirmPartial(1, 3, 1320) && !party.ConfirmPartial(1, 4, 1950) &&
            !party.ConfirmPartial(1, 5, 2450) && !party.ConfirmPartial(1, 6, 3119) &&
            party.ConfirmPartial(1, 7, 3120) && party.HealingSlots == 4 && !party.CheckingPartial,
            "changing casualties restarts the 1.8 second confirmation");
        Check(!party.ConfirmPartial(0, 8, 3500, 4, 4) && !party.ConfirmPartial(0, 9, 4450, 4, 4) &&
            !party.ConfirmPartial(0, 10, 5350, 4, 4) && !party.ConfirmPartial(0, 10, 5500, 4, 4) &&
            party.ConfirmPartial(0, 11, 5650, 4, 4), "solo output still needs four distinct frames with a survivor");
        party.ConfirmPartial(1, 12, 6000);
        party.CancelPartial();
        Check(!party.ConfirmPartial(1, 13, 8100) && !party.ConfirmPartial(2, 14, 8450) && !party.CheckingPartial,
            "station exit, hidden HUD or a higher threshold cancels a pending check");
        Check(!party.Partial(1, 3, 1) && !party.Partial(0, 5, 1) && party.Partial(0, 5, 4) &&
            party.Partial(2, 5, 4) && party.Partial(2, 4), "bench ignored, main or last fighter overrides the threshold");
        party.SuspectWipe(0, .5, 0);
        Check(party.Partial(0, 5) && !party.Partial(0, 7) && !party.Partial(-1, 5, 1),
            "both selected fighters down, third slot alive, healing requires a pin");
        party.ConfirmPartial(2, 15, 8800);
        Check(party.SuspectWipe(0, 0, 0) && !party.ConfirmPartial(2, 16, 9200, 5, 1) && !party.CheckingPartial,
            "a full wipe during the check supersedes partial healing");
        party.SuspectWipe(0, .05, 0);
        Check(!party.Partial(0, 5, 1), "ambiguous survivor cannot cause a teleport");
        party.SuspectWipe(.9, .35, .25);
        Check(!party.Partial(1, 7, 1), "low HP alone does not cause a boss rest");
        party.SuspectWipe(0, .35, .25);
        Check(!party.ConfirmPartial(0, 17, 9600, 1, 1) && !party.ConfirmPartial(0, 18, 9800, 1, 1) &&
            !party.ConfirmPartial(0, 19, 10100, 1, 1) && !party.ConfirmPartial(0, 20, 13000, 1, 1),
            "a long observation gap invalidates partial confirmation");
        var start = new WorldPoint(150,150);
        var line = new Route("r","r","m","1",1,[new(150,150,Teleport:start)]);
        Check(line.HealingPin(null) == start, "ordinary start pin");
        var special = line.Points[0] with { BossName = "boss" };
        Check((line with { Points = [special] }).HealingPin(null) == null, "boss cannot be used to heal");
        Check((line with { Points = [new(100,100),line.Points[0]] }).HealingPin(null) == null, "manual start");
        Check((line with { Points = [special,new(70,70,Teleport:new(70,70)),new(90,90,Teleport:new(90,90))] })
            .HealingPin(new(75,75)) == new WorldPoint(70,70), "nearest route pin excluding boss");
        var area = JsonSerializer.Deserialize<FarmStation>("""{"seconds":30,"soft":12,"hard":24}""", JsonSerializerOptions.Web)!;
        Check(area is { BossCampKills: 5, BossDailyLimit: 5, BossRespawnS: 60 }, "old station defaults");
        var center = new WorldPoint(100, 100);
        foreach (var invalid in new[] { area with { BossCampKills = 0 }, area with { BossCampKills = 21 },
            area with { BossDailyLimit = -1 }, area with { BossDailyLimit = 51 }, area with { BossRespawnS = 4.99 },
            area with { BossRespawnS = double.NaN }, area with { BossRespawnS = 600.1 } })
        {
            try { invalid.Check(new(), center); Check(false, "invalid camp accepted"); }
            catch (DataError err) { Check(err.Key == "farm.badCamp", "invalid camp message"); }
        }

        var site = new WorldPoint(110, 100);
        Check(area.AtBoss(center, site, [site]), "correct site");
        Check(!area.AtBoss(center, site, [site,new(102,100)]), "nearer site wins");
        Check(area.AtBoss(new(125,100), site, [site]), "legacy hard radius no longer suppresses boss evidence");
        var camp = new BossCamp(new(100,100,Station:area), site, "a", 1);
        Check(camp.ReturnPoint().Position == site, "return within fences");
        var ground = new CombatGround(null, null);
        var arena = new Waypoint(339, 810, Station: new(30, 0, Mode: "boss"));
        var edge = new WorldPoint(361.4, 814.8);
        double face = Geometry.Bearing(edge, arena.Position);
        Check(ground.TowardBoss(arena, null, edge, arena.Position, face, default) is { Side: 0, Ms: 380 },
            "return inward from a measured 22.9m offset beyond the ordinary chase radius");
        Check(ground.TowardBoss(arena, null, edge, arena.Position, null, default) == null &&
            ground.TowardBoss(arena, null, edge, arena.Position, face + 20, default) == null,
            "a missing or unaligned camera cannot authorize a return step");
        Check(ground.TowardBoss(camp.Anchor, null, center, site, 90, default) is { Side: 0, Ms: 240 } &&
            ground.TowardBoss(camp.Anchor, null, new(102,100), site, 90, default) == null,
            "slow down near the spawn and stop within the camp radius");
        WorldPoint[][] excluded = [[new(101,99),new(101,101),new(102,101),new(102,99)]];
        Check(ground.TowardBoss(camp.Anchor, excluded, center, site, 90, default) == null &&
            ground.TowardBoss(camp.Anchor, null, center, new(114,100), 90, default) == null,
            "return cannot cross exclusions or follow a spawn outside the soft boundary");
        Check(ground.TowardBoss(arena with { Station = new(30, 0, Mode: "normal") }, null, edge,
            arena.Position, face, default) == null, "ordinary encounters do not inherit the boss return");
        Check(camp.Done(5) && !camp.Done(4), "daily limit precedes stay");
        camp.ResumeWait(90000, 10000);
        Check(camp.ObserveAfter == 100000 && camp.Due == 140000, "resume remaining wait and early detection");
        Check(!camp.Expired(149999) && camp.Expired(150000), "ten second grace period");
        camp.ResumeWait(90000, 60000);
        Check(!camp.Waiting && !camp.Expired(150000), "expired cooldown cannot restart");

        var fast = area with { BossCampKills = 1, BossDailyLimit = 0, BossRespawnS = 5.2 };
        fast.Check(new(), center);
        var limited = new BossCamp(new(100,100,Station:fast), new(114,100), "b", 2);
        Check(limited.ReturnPoint().Position == center, "outside soft boundary return to center");
        Check(!limited.Done(100), "zero daily limit");
        limited.Kills = 1;
        Check(limited.Done(0), "stay target survives local midnight");
        limited.ResumeWait(90000, 0);
        Check(limited.ObserveAfter == 92600 && limited.Due == 95200, "fractional short cooldown");
    }
}
