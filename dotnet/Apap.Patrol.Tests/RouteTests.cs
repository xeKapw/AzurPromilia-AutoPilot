using System.Text.Json;

namespace Apap.Patrol.Tests;

public sealed class RouteTests
{
    private const string ValidRoute = """
        {
          "format": "apap.route",
          "schema_version": 1,
          "id": "forest-flight",
          "map_id": "sprout-valley",
          "units_per_meter": 2.5,
          "waypoints": [
            { "id": "start", "x": 0, "y": 0, "arrival_radius_m": 2 },
            { "id": "end", "x": 25, "y": -5, "arrival_radius_m": 1 }
          ]
        }
        """;

    [Fact]
    public void ReadsVersionedRouteInOriginalOrder()
    {
        var route = RouteJson.Read(ValidRoute);

        Assert.Equal("forest-flight", route.Id);
        Assert.Equal("sprout-valley", route.MapId);
        Assert.Equal(2.5, route.UnitsPerMeter);
        Assert.Equal(["start", "end"], route.Waypoints.Select(point => point.Id));
        Assert.Equal(new Waypoint("end", 25, -5, 1), route.Waypoints[1]);
    }

    [Theory]
    [InlineData("apap.route", "legacy.route")]
    [InlineData("\"schema_version\": 1", "\"schema_version\": 2")]
    [InlineData("\"id\": \"end\"", "\"id\": \"start\"")]
    [InlineData("\"arrival_radius_m\": 2", "\"arrival_radius_m\": 0")]
    [InlineData("\"arrival_radius_m\": 2", "\"arrival_radius_m\": 1e308")]
    [InlineData("\"units_per_meter\": 2.5", "\"units_per_meter\": -1")]
    [InlineData("\"x\": 0, ", "")]
    [InlineData("\"x\": 0", "\"x\": 0, \"altitude_seconds\": 3")]
    public void RejectsInvalidRouteFiles(string original, string replacement)
    {
        Assert.Throws<JsonException>(() => RouteJson.Read(ValidRoute.Replace(original, replacement)));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData("null")]
    public void RejectsMissingOrInvalidRoutePoints(string waypoints)
    {
        var route = ValidRoute[..ValidRoute.IndexOf('[')] + waypoints + "}";

        Assert.Throws<JsonException>(() => RouteJson.Read(route));
    }

    [Fact]
    public void OwnsItsWaypointCollection()
    {
        Waypoint[] source = [new("start", 0, 0, 2)];
        var route = new RoutePlan("forest-flight", "sprout-valley", 2.5, source);

        source[0] = new Waypoint("changed", 9, 9, 1);

        Assert.Equal("start", route.Waypoints[0].Id);
    }
}
