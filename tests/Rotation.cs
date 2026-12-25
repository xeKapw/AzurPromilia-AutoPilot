using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void TeleportRotation()
    {
        var arrival = new PatrolRotation(true, 3, "1,2,3");
        arrival.BeginTeleport(100);
        Check(arrival.RefreshArrival(1099, 1099, 1, 1, out var early) == RefreshState.Wait && early == null &&
            arrival.RefreshArrival(1100, 1099, 1, 1, out var stale) == RefreshState.Wait && stale == null &&
            arrival.RefreshArrival(1100, 1100, 2, 1, out var tapAtTp) == RefreshState.Wait &&
            tapAtTp is { Key: "2", ForegroundOnly: true }, "one second after a measured landing and a current frame");
        Check(arrival.RefreshArrival(1200, 1200, 3, 2, out _) == RefreshState.Wait &&
            arrival.RefreshArrival(1300, 1300, 4, 2, out _) == RefreshState.Wait &&
            arrival.RefreshArrival(2050, 2050, 5, 2, out _) == RefreshState.Wait &&
            arrival.RefreshArrival(2051, 2051, 6, 2, out var second) == RefreshState.Ready && second == null &&
            arrival.NextFlight(4099, 7, 2) == null, "confirm a new slot and let the map settle before scanning or moving");
        arrival.BeginTeleport(5000);
        Check(arrival.RefreshArrival(6000, 6000, 8, 0, out var dim) == RefreshState.Wait && dim?.Key == "3" &&
            arrival.RefreshArrival(7200, 7200, 9, 3, out _) == RefreshState.Wait &&
            arrival.RefreshArrival(8999, 8999, 10, 3, out var retry) == RefreshState.Wait && retry == null &&
            arrival.RefreshArrival(9000, 9000, 11, 3, out var skip) == RefreshState.Deferred && skip == null &&
            arrival.RefreshArrival(9300, 9300, 12, 1, out var late) == RefreshState.Deferred && late == null &&
            arrival.RefreshArrival(10100, 10100, 13, 1, out _) == RefreshState.Ready,
            "an unreadable landing still tries once, then moves after three seconds and waits for a real change");
        var hidden = new PatrolRotation(true, 3, "1,2,3");
        hidden.BeginTeleport(0);
        Check(hidden.RefreshArrival(1000, 1000, 1, 0, out var attempt) == RefreshState.Wait && attempt?.Key == "1" &&
            hidden.RefreshArrival(1250, 1250, 2, 1, out _, maxHealthChanged: true) == RefreshState.Wait &&
            hidden.RefreshArrival(2100, 2100, 3, 1, out _, maxHealthChanged: true) == RefreshState.Ready,
            "a changed maximum HP label corroborates the new badge when all initial badges were dim");
        var manual = new PatrolRotation(false, 3, "1,2,3");
        manual.BeginTeleport(20);
        Check(manual.RefreshArrival(20, 20, 1, 1, out var disabled) == RefreshState.Wait && disabled == null &&
            manual.RefreshArrival(3019, 3019, 2, 1, out _) == RefreshState.Wait &&
            manual.RefreshArrival(3020, 3020, 3, 1, out var afterWait) == RefreshState.Deferred && afterWait == null &&
            manual.RefreshArrival(3500, 3500, 4, 2, out _) == RefreshState.Deferred &&
            manual.RefreshArrival(4300, 4300, 5, 2, out _) == RefreshState.Ready,
            "manual mode leaves after three seconds, but review starts only after an observed manual change");
        manual.BeginTeleport(5000);
        Check(manual.RefreshArrival(5000, 5000, 6, 1, out _) == RefreshState.Wait &&
            manual.RefreshArrival(5200, 5200, 7, 2, out _) == RefreshState.Wait &&
            manual.RefreshArrival(6800, 6800, 8, 2, out _) == RefreshState.Wait &&
            manual.RefreshArrival(8000, 8000, 9, 2, out _) == RefreshState.Ready,
            "even a successful manual change respects the three-second landing wait");
        arrival.BeginTeleport(12000);
        Check(arrival.RefreshArrival(13000, 13000, 15, 2, out var background, foreground: false) == RefreshState.Wait &&
            background == null && arrival.RefreshArrival(15000, 15000, 16, 2, out var timeout) == RefreshState.Deferred &&
            timeout == null && arrival.RefreshArrival(18000, 18000, 17, 2, out var noLateTap) == RefreshState.Deferred &&
            noLateTap == null, "focus loss cannot send a background or delayed startup tap");
    }

    private static void PartyRotation()
    {
        TeleportRotation();
        Check(PatrolRotation.NormalizeKeys(" 4，1, 1\u30002 0,X") == "4,1,2", "ordered valid party slots");
        Check(PatrolRotation.NormalizeKeys("1,1") == "1,2,3", "single slot cannot rotate");
        Check(PatrolRotation.NormalizeSeconds(.1) == 1.8 && PatrolRotation.NormalizeSeconds(20) == 12,
            "rotation interval limits");
        var travel = new PatrolRotation(true, 3, "1,2");
        Check(!travel.SprintWindow(100, true, default, 9) &&
            new PatrolRotation(false, 3, "1,2").SprintWindow(100, true, default, 9), "wait only for enabled rotation");
        travel.NextFlight(100, 1, 1);
        travel.ObserveSlot(400, 2);
        Check(!travel.SprintWindow(950, true, default, 9) && travel.SprintWindow(1200, true, default, 9) &&
            !travel.SprintWindow(2700, true, default, 9), "avoid both sides of flight switches");
        var rotation = new PatrolRotation(true, 3, "4,2");
        var flight = new PatrolRotation(true, 3, "1,2,3");
        Check(flight.NextFlight(100, 1, 1)?.Key == "2" && flight.ObserveSlot(400, 2) == ChangeResult.Confirmed &&
            flight.NextFlight(2599, 2, 2) == null,
            "a flight starting on slot one requests a real change");
        flight.BeginLanding();
        Check(flight.Landing(2750, 2750, 3, 2, true, out var skip) && skip == null,
            "a recent flight scan does not start another landing cycle");
        flight.BeginLanding();
        Check(!flight.Landing(3600, 3600, 4, 3, true, out var single) && single?.Key == "1" &&
            flight.ObserveSlot(4100, 1) == ChangeResult.Confirmed &&
            !flight.Landing(4100, 4100, 5, 1, true, out _) &&
            flight.Landing(4500, 4500, 6, 1, true, out var last) && last == null,
            "one overdue refresh with a fresh observation before dismount");
        flight.BeginLanding();
        Check(!flight.Landing(9000, 9000, 7, 1, false, out _) &&
            flight.Landing(10800, 10800, 8, 1, false, out var missing) && missing == null,
            "an obscured scan does not hang landing or trigger a blind tap");
        var tp = new PatrolRotation(true, 3, "1,2,3");
        tp.BeginLanding();
        Check(!tp.Landing(100, 100, 1, 0, true, out var unknown) && unknown == null &&
            !tp.Landing(300, 300, 2, 1, true, out var refresh) && refresh?.Key == "2",
            "wait for a readable badge at TP and skip the current slot");
        tp.CancelPending();
        Check(tp.Landing(5000, 5000, 3, 2, true, out var again) && again == null,
            "resuming after the pulse cannot restart the scan at this stop");
        tp.BeginLanding();
        Check(!tp.Landing(6000, 6000, 4, 0, true, out _) &&
            tp.Landing(7800, 7800, 5, 0, true, out var expired) && expired == null,
            "an unreadable TP badge times out without pressing a party key");
        var change = new PartyChange();
        change.Request(1000, 1, 2);
        Check(change.Observe(999, 2) == ChangeResult.Wait && change.Observe(1180, 1) == ChangeResult.Wait &&
            change.Observe(1320, 2) == ChangeResult.Confirmed && !change.Pending, "only fresh target badge confirms");
        change.Request(3000, 2, 3);
        Check(change.Observe(4199, 2) == ChangeResult.Wait && change.Observe(4200, 2) == ChangeResult.Missed,
            "old badge is a missed switch only after animation time");
        Check(!change.RetryDue(4999) && change.RetryDue(5000), "retry is timed from the original key request");
        change.Cancel();
        Check(!change.RetryDue(6000), "pause discards a missed opener");
        change.Request(5000, 2, 3);
        Check(change.Observe(6250, 0) == ChangeResult.Unknown, "hidden badge is not a successful switch");
        change.Request(7000, 0, 2);
        Check(change.Observe(8200, 2) == ChangeResult.Unknown, "an unknown starting slot cannot prove a change");
        var fast = new PatrolRotation(true, 1.8, "1,2,3");
        fast.BeginLanding();
        Check(fast.NextFlight(100, 1, 1)?.Key == "2" && fast.ObserveSlot(1300, 1) == ChangeResult.Missed &&
            !fast.Landing(1900, 1900, 2, 1, true, out var early) && early == null &&
            !fast.Landing(2100, 2100, 3, 1, true, out var retry) && retry?.Key == "2" &&
            fast.ObserveSlot(3300, 1) == ChangeResult.Missed &&
            fast.Landing(3300, 3300, 4, 1, true, out var extra) && extra == null,
            "a short patrol interval still allows exactly one landing retry after two seconds");
        foreach (var active in new[] { 2, 3 })
        {
            var late = new PatrolRotation(true, 3, "1,2,3");
            late.NextFlight(0, 1, 1);
            late.ObserveSlot(1200, 1);
            late.BeginLanding();
            Check(late.Landing(3000, 3000, 2, active, true, out var cancelled) && cancelled == null,
                "a late success or manual switch cancels the pending landing retry");
        }
        var walking = new PatrolRotation(true, 1.8, "1,2,3");
        var hidden = new PatrolRotation(true, 3, "1,2,3");
        hidden.NextFlight(0, 1, 1);
        hidden.ObserveSlot(1200, 1);
        hidden.BeginLanding();
        Check(!hidden.Landing(2400, 2400, 2, 0, true, out _) &&
            hidden.Landing(4200, 4200, 3, 0, true, out var blind) && blind == null &&
            hidden.NextFlight(4300, 4, 1)?.Key == "3", "a timed-out landing cannot carry a stale retry into the next flight");
        walking.GroundFix(new(0, 0), 100);
        walking.GroundFix(new(12, 0), 200);
        Check(walking.GroundTap(15099, 1, new(20, 28), 15000, 1) == null &&
            walking.GroundTap(15100, 2, new(21, 28), 15000, 1) is { Key: "2", ForegroundOnly: true },
            "ground refresh uses displacement from the first fix, skips active slot and combines both triggers");
        Check(walking.GroundTap(15101, 3, new(21, 28), 15000, 2) == null &&
            walking.GroundTap(15202, 4, new(21, 63), 100, 2) == null &&
            walking.GroundTap(16900, 5, new(21, 63), 0, 2)?.Key == "3",
            "timed and distance refreshes share a cooldown and a position");
        Check(walking.GroundTap(60000, 6, new(21, 63), 0, 3) == null &&
            walking.GroundTap(60000, 6, new(21, 63), 15000, 3)?.Key == "1",
            "timed refresh is optional during patrol");
        walking.ResetGround();
        Check(!walking.GroundDue(100000, new(900, 900), 15000), "teleport is not walking distance");
        Check(rotation.Next(100, 4)?.Key == "4" && rotation.Next(3099, 5) == null, "party interval");
        Check(rotation.Next(3200, 4) == null && rotation.Next(20000, 6)?.Key == "2" &&
              rotation.Next(20001, 7) == null && rotation.Next(23000, 8)?.Key == "4", "no duplicate observation or catch-up burst");
        Check(!rotation.Finish(24000, 24000, 9, new(10, 12), true, out var wait) && wait == null,
            "arrival respects rotation cooldown");
        Check(!rotation.Finish(26000, 26000, 10, new(10, 12), true, out var tap) &&
            tap is { Key: "2", ForegroundOnly: true }, "one final foreground-only tap");
        Check(rotation.ObserveSlot(26400, 2) == ChangeResult.Wait &&
              rotation.ObserveSlot(27200, 2) == ChangeResult.Unknown &&
              !rotation.Finish(27200, 26500, 11, new(10, 12), true, out var stale) && stale == null &&
              !rotation.Finish(27300, 27300, 12, new(10, 12), false, out _) &&
              rotation.Finish(27400, 27310, 13, new(10, 12), true, out var done) && done == null,
            "final scan needs a fresh frame after the effect");
        Check(rotation.Finish(28000, 28000, 14, new(10, 12), false, out var end) && end == null &&
            new PatrolRotation(false, 3, "1,2").Finish(100, 100, 1, new(10, 12), false, out var off) && off == null,
            "a missing frame cannot hang a route or enable disabled rotation");
    }
}
