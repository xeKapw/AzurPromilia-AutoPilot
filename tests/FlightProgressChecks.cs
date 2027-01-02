using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void FlightProgressChecks()
    {
        static FlightAction Sample(FlightProgress flight, long ms, WorldPoint p)
        {
            flight.Measure(ms);
            return flight.Observe(p, p.DistanceTo(new(0, 0)), 10);
        }

        var steady = new LiftWatch();
        for (long now = 300; now <= 15000; now += 300)
            steady.Observe(now, now - 300, true, false);
        Check(!steady.Pending && !steady.CheckSite(16000), "continuous long descent needs no flag");

        for (long now = 15300; now <= 18000; now += 300)
            steady.Observe(now, 15000, true, false);
        Check(!steady.Pending, "a stale pulse is not evidence of capture loss");
        Check(steady.Observe(20500, 18000, true, false), "a real capture interruption still requests verification");
        var obstacle = new FlightObstacle();
        Check(!obstacle.Attempt(new(131.6, 0), true), "first side near a distant obstacle");
        obstacle.Track(new(23.1, 0), 1);
        Check(!obstacle.Attempt(new(23.1, 0), true), "new obstacle starts with side movement");
        obstacle.Track(new(21, 0), 1);
        Check(!obstacle.Attempt(new(21, 0), true) && obstacle.BeforeFallback(FlightAction.Reanchor, true), "2.1m gain cannot erase two local stalls");
        Check(!obstacle.BeforeFallback(FlightAction.Replan, true) &&
            !obstacle.BeforeFallback(FlightAction.Timeout, false) && !obstacle.Attempt(new(21, 0), false) &&
            obstacle.BeforeFallback(FlightAction.Timeout, true), "only escalate before fallback when enabled");
        Check(obstacle.Attempt(new(21.9, 0), true), "third stall or impending reanchor escalates");
        Check(!obstacle.Attempt(new(23, 0), true) && !obstacle.BeforeFallback(FlightAction.Reanchor, true), "no repeated climb after local rejoin");
        obstacle.Track(new(60, 0), 2);
        Check(!obstacle.BeforeFallback(FlightAction.Reanchor, true) && !obstacle.Attempt(new(60, 0), true), "leaving scaled obstacle radius resets ladder");
        obstacle.Clear();
        Check(!obstacle.Attempt(new(60, 0), true) && !obstacle.BeforeFallback(FlightAction.Reanchor, true), "new waypoint resets ladder");

        var watch = new LiftWatch();
        Check(!watch.Observe(5000, null, true, false), "idle gap without lift is harmless");
        Check(!watch.Observe(5300, 5000, true, false), "ordinary lift pulse");
        Check(!watch.Observe(5500, 5300, false, false) && watch.Observe(7400, null, true, false),
            "capture loss during lift survives release until next observation");
        Check(watch.CheckSite(7400) && !watch.CheckSite(8000) && watch.CheckSite(8900),
            "retry unavailable altitude sites at bounded frequency");
        watch.Clear();
        Check(!watch.CheckSite(10000) && !watch.Observe(13000, 9000, true, true) &&
            watch.Observe(20000, 13000, true, true), "cloud sampling uses a wider gap threshold");
        var holding = new FlightProgress();
        holding.Measure(0);
        holding.Measure(-100);
        holding.Measure(0);
        Check(holding.ActiveMs == 0, "a repeated or late timestamp cannot add flight time");
        for (int i = 0; i < 20; ++i)
            Check(Sample(holding, i * 400, new(5, i % 2)) == FlightAction.Continue, "brake jitter is not progress");
        Check(Sample(holding, 8000, new(5, 0)) == FlightAction.Replan, "brake cycles cannot renew the window");
        holding.Suspend();
        Check(Sample(holding, 90000, new(6, 0)) == FlightAction.Continue && holding.ActiveMs == 8000,
            "review, map, elevation and pause time do not count");
        Check(Sample(holding, 98000, new(5, 0)) == FlightAction.Reanchor, "second stall needs a fresh fix");
        holding.Suspend();
        Sample(holding, 103000, new(5, 0));
        Check(Sample(holding, 111000, new(5, 0)) == FlightAction.Timeout, "relocalizing does not renew the leg");

        var orbit = new FlightProgress();
        for (int i = 0; i <= 12; ++i)
        {
            double a = i * Math.PI / 6;
            var result = Sample(orbit, i * 400, new(9 * Math.Cos(a), 9 * Math.Sin(a)));
            Check(result == (i == 12 ? FlightAction.Replan : FlightAction.Continue), "closed lap before eight seconds");
        }
        Sample(orbit, 5400, new(6, 0));
        Check(Sample(orbit, 13400, new(6, 0)) == FlightAction.Replan, "a new best restores local recovery");

        var approach = new FlightProgress();
        for (int i = 0; i <= 12; i++)
            Check(Sample(approach, i * 400, new(10 + (i <= 6 ? i : 12 - i), 0)) == FlightAction.Continue,
                "a small correction near a bend is not a closed lap");

        var detour = new PathCursor([new(5, 0), new(25, 0), new(25, 10), new(0, 10)]);
        var shallow = new PathCursor([new(0, 0), new(10, 0), new(20, 3)]);
        Check(shallow.Aim(new(6, 0), 9, 1, (_, to) => to.Y == 0) == new WorldPoint(10, 0),
            "flight lookahead keeps a shallow bend when the shortcut lacks clearance");
        var moving = new FlightProgress();
        for (int i = 0; i <= 10; i++)
        {
            var point = new WorldPoint(5 + i * 2, 0);
            detour.Aim(point, 5, 2);
            moving.Measure(i * 1000);
            Check(moving.Observe(point, detour.Remaining(point), 10) == FlightAction.Continue,
                "following a planned bend can increase direct distance");
        }
        var longLeg = new FlightProgress();
        for (int i = 0; i <= 10; ++i)
            Check(Sample(longLeg, i * 3000, new(400 - i * 25, 0)) == FlightAction.Continue, "long flight has distance allowance");
        var cloud = new FlightProgress();
        for (int i = 0; i <= 8; ++i)
        {
            cloud.Measure(i * 3000);
            Check(cloud.Observe(new(36 - i * 3, 0), 36 - i * 3, 10, cloudFlight: true) == FlightAction.Continue,
                "cloud flight with measured gains can finish the approach");
        }
        cloud.Measure(36000);
        Check(cloud.Observe(new(7, 0), 7, 10, cloudFlight: true) == FlightAction.Timeout,
            "cloud final approach extension is bounded");
        var stuck = new FlightProgress();
        Sample(stuck, 0, new(12, 0));
        stuck.Measure(24000);
        Check(stuck.Observe(new(12, 0), 12, 10, cloudFlight: true) == FlightAction.Timeout,
            "no extra approach time without recent gains");
        Check(stuck.Observe(new(12, 0), 12, 10, seekingPad: true) == FlightAction.Continue,
            "post-climb movement can seek a pin site even after timeout");
        stuck.Measure(30000);
        Check(stuck.Observe(new(11, 0), 11, 10, seekingPad: true) == FlightAction.Timeout,
            "pad search cannot renew its own deadline");
        var creeping = new FlightProgress();
        for (int i = 0; i <= 8; ++i)
            Check(Sample(creeping, i * 3000, new(40 - i * 2, 0)) == (i == 8 ? FlightAction.Timeout : FlightAction.Continue),
                "small gains cannot postpone the waypoint deadline indefinitely");
    }
}
