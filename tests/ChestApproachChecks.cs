using System.Text.Json;
using System.Text.Json.Nodes;
using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void ChestApproachChecks(string directDrop, RouteRoutine dropRules)
    {
        var withApproaches = JsonNode.Parse(directDrop)!;
        const string routeKey = "chest-101-102005>chest-101-102002";
        const string approachJson = """
            {"chest-101-102005>chest-101-102002":{"via":[{"east":64,"north":9},{"east":15,"north":9}],"extraM":10,"entryM":6},
             "tp-03>chest-101-102008":{"via":[{"east":-58,"north":158}],"extraM":18,"entryM":0}}
            """;
        RouteRoutine WithRoutes(string json)
        {
            withApproaches["routine"]!["approaches"] = JsonNode.Parse(json);
            return CommunityProgram.Parse(JsonElement.Parse(withApproaches.ToJsonString())).Routine!;
        }
        var configured = WithRoutes(approachJson);
        Check(configured.ApproachFrom("chest-101-102005", "chest-101-102002") is { ExtraM: 10, EntryM: 6 } city &&
            city.Via.SequenceEqual([(64, 9), (15, 9)]) &&
            configured.ApproachFrom("tp-03", "chest-101-102008")?.Via.Single() == (-58, 158) &&
            configured.ApproachFrom("tp-03", "chest-101-102002") == null &&
            configured.ApproachFrom("chest-101-102002", "chest-101-102005") == null &&
            dropRules.ApproachFrom("tp-03", "chest-101-102008") == null, "detours match exactly one directed leg");
        foreach (var (old, bad) in new[] { (routeKey, "*>chest-101-102002"), ("-58", "-201"), ("158", "201"),
            ("extraM\":10", "extraM\":31"), ("entryM\":6", "entryM\":9"), ("north", "execute") })
            InvalidCommunity(() => WithRoutes(approachJson.Replace(old, bad)), "invalid route approach " + bad);

        var lid = new WorldPoint(731.13, 1344.19);
        Check(ChestRequest.DropTarget(1.07, 1.02, 0, 273.40, 238.823) == null &&
            ChestRequest.DropTarget(1.07, 1.02, 1, 273.40, 238.823) == 238.823 &&
            ChestRequest.DropTarget(1.11, 1.02, 7, 276, 244.725) == 244.725,
            "only corrected approaches can relax the braking margin");
        Check(ChestRequest.DropTarget(.88, .81, 2, 232, 202.653) == 207.153 &&
            ChestRequest.DropTarget(.69, .66, 2, 285, 244.838) == 249.338 &&
            ChestRequest.DropTarget(.69, .66, 3, 249.338, 244.838) == null &&
            ChestRequest.DropTarget(1.04, .99, 4, 249.338, 244.838) == 244.838 &&
            ChestRequest.DropTarget(1.07, .87, 4, 249.338, 244.838) == null &&
            ChestRequest.DropTarget(3, 2.9, 3, 285, 244.838) == null, "stage, recheck clearance, finish downward only");
        Check(ChestRequest.OffsetPulse(.81, 1.45, 12, true, .8, 80) == 125 &&
            ChestRequest.OffsetPulse(.81, 1.45, 12, false, .8, 120) == 120 &&
            ChestRequest.OffsetPulse(.81, 1.45, 12, true, .8, 190) == 210 &&
            dropRules.Decide("blocked", "connected") == "rescue" && dropRules.Decide("blocked") == "review",
            "adapt blocked taps and distinguish connected rescue from teleport failure");
        var west = new WorldPoint(730.72342, 1344.31087);
        int outward = ChestRequest.OffsetAxis(lid, new(729.97, 1344.55), west, .51, 338, 1.45);
        Check(!ChestRequest.ClearOfLid(.51, false) && !ChestRequest.ClearOfLid(.97, true) &&
            ApproachWindow.Keys(outward).SequenceEqual(["left"]) &&
            new[] { -1, 1 }.All(side => {
                int axis = ChestRequest.OffsetAxis(lid, new(729.97, 1344.55), west, .51, 338, 1.45, side);
                var moved = Geometry.Offset(west, 338 + axis * 45, .2);
                return axis == outward + side && moved.DistanceTo(lid) > west.DistanceTo(lid);
            }), "102209 stalled lid exit stays outward on either adjacent diagonal");
    }
}
