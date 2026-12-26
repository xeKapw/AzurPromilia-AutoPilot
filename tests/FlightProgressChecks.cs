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
        var creeping = new FlightProgress();
        for (int i = 0; i <= 8; ++i)
            Check(Sample(creeping, i * 3000, new(40 - i * 2, 0)) == (i == 8 ? FlightAction.Timeout : FlightAction.Continue),
                "small gains cannot postpone the waypoint deadline indefinitely");
    }
}
