using System.Text.Json;
using Apap.RouteMigration;

namespace Apap.Patrol.Tests;

public sealed class RouteActionTests
{
    private const string ActionRoute = """
        {
          "format": "apap.route", "schema_version": 2, "id": "flight", "map_id": "valley", "units_per_meter": 2,
          "name": "林地巡航", "departure": {"kind":"boss","x":5,"y":10},
          "waypoints": [
            {"id":"start","x":5,"y":10,"arrival_radius_m":3,
             "actions":[{"id":"lift","kind":"takeoff"},{"id":"up","kind":"ascend","seconds":2.14,"mode":"smooth"}]},
            {"id":"end","x":20,"y":30,"arrival_radius_m":2,"arrival_mode":"ground","must_reach":true}
          ]
        }
        """;

    [Fact]
    public void RoundTripsTypedRouteActionsInOrder()
    {
        var route = RouteJson.Read(RouteJson.Write(RouteJson.Read(ActionRoute)));

        Assert.Equal("林地巡航", route.Name);
        Assert.Equal(new DepartureReference(DepartureKind.Boss, 5, 10), route.Departure);
        Assert.Equal([new RouteAction("lift", RouteActionKind.Takeoff), new RouteAction("up", RouteActionKind.Ascend, 2.14, AltitudeMode.Smooth)],
            route.Waypoints[0].Actions);
        Assert.Equal(TravelMode.Ground, route.Waypoints[1].ArrivalMode);
        Assert.True(route.Waypoints[1].MustReach);
    }

    [Theory]
    [InlineData("\"schema_version\": 2", "\"schema_version\": 1")]
    [InlineData("\"kind\":\"boss\"", "\"kind\":\"unknown\"")]
    [InlineData("\"kind\":\"boss\",\"x\":5", "\"kind\":\"boss\",\"x\":6")]
    [InlineData("\"kind\":\"ascend\"", "\"kind\":20")]
    [InlineData(",\"kind\":\"takeoff\"", "")]
    [InlineData("\"seconds\":2.14", "\"seconds\":0")]
    [InlineData("\"seconds\":2.14", "\"seconds\":16")]
    [InlineData("\"id\":\"up\"", "\"id\":\"lift\"")]
    [InlineData("\"kind\":\"takeoff\"", "\"kind\":\"takeoff\",\"seconds\":2")]
    public void RejectsInvalidActionRoutes(string before, string after)
    {
        Assert.Throws<JsonException>(() => RouteJson.Read(ActionRoute.Replace(before, after)));
    }

    [Fact]
    public void SimulationCannotSilentlySkipActions()
    {
        var route = RouteJson.Read(ActionRoute);
        var runtime = new PatrolRuntime(TimeProvider.System);
        Assert.True(runtime.Select(route).Ok);

        Assert.False(runtime.Start().Ok);
        Assert.False(new PatrolSession(route).Start());
        Assert.Equal(PatrolPhase.Ready, runtime.State.Patrol.Phase);
        Assert.Null(runtime.CaptureScope);
    }

    [Fact]
    public void ConvertsLegacyActionsAndReportsUnsupportedTasks()
    {
        const string catalog = """
            {"schema_version":1,"maps":{"sprout_valley":{"routes":{
              "normal":{"id":"normal","name":"旧航线","waypoints":[
                {"id":"a","x":1,"y":2,"altitude_seconds":-1.25,"departure_ref":{"map_id":"sprout_valley","kind":"teleport","x":1,"y":2}},
                {"id":"b","x":10,"y":4,"altitude_seconds":3.5},
                {"id":"c","x":20,"y":4,"ground_arrival":true,"landing_seconds":1},
                {"id":"d","x":30,"y":4,"must_reach":true}]},
              "shiny":{"id":"shiny","farm_profile":{"purpose":"shiny"}},
              "sprint":{"id":"sprint","waypoints":[{"id":"x","x":0,"y":0,"sprint_intervals":[{"start_s":0,"end_s":1}]}]}
            }}}}
            """;
        var result = FactoryRouteMigration.Convert(catalog);
        var route = Assert.Single(result.Routes);

        Assert.Equal("旧航线", route.Name);
        Assert.Equal(new DepartureReference(DepartureKind.Teleport, 1, 2), route.Departure);
        Assert.Equal([RouteActionKind.Takeoff, RouteActionKind.Descend], route.Waypoints[0].Actions.Select(a => a.Kind));
        Assert.Equal(1.25, route.Waypoints[0].Actions[1].Seconds);
        Assert.Equal(AltitudeMode.Smooth, route.Waypoints[0].Actions[1].Mode);
        Assert.Equal([RouteActionKind.Ascend, RouteActionKind.Land], route.Waypoints[1].Actions.Select(a => a.Kind));
        Assert.Equal(AltitudeMode.Stop, route.Waypoints[1].Actions[0].Mode);
        Assert.Equal(1, route.Waypoints[1].Actions[1].Seconds);
        Assert.Equal(TravelMode.Ground, route.Waypoints[2].ArrivalMode);
        Assert.Equal(RouteActionKind.Takeoff, Assert.Single(route.Waypoints[2].Actions).Kind);
        Assert.True(route.Waypoints[3].MustReach);
        Assert.Equal(3.900952, route.UnitsPerMeter);
        Assert.Equal(12, route.Waypoints[0].ArrivalRadiusMeters);
        Assert.Equal(26, route.Waypoints[3].ArrivalRadiusMeters * route.UnitsPerMeter, precision: 9);
        Assert.Equal(["shiny", "sprint"], result.Skipped.Select(item => item.RouteId));
    }

    [Fact]
    public void UsesFelisCalibrationAndRejectsUnknownMapEntries()
    {
        const string catalog = """
            {"schema_version":1,"maps":{
              "felis":{"routes":{"known":{"id":"known","waypoints":[{"id":"a","x":1,"y":2}]}}},
              "unknown":{"routes":{"other":{"id":"other","waypoints":[{"id":"a","x":1,"y":2}]}}}
            }}
            """;
        var result = FactoryRouteMigration.Convert(catalog);
        Assert.Equal(3.2768, Assert.Single(result.Routes).UnitsPerMeter);
        var skipped = Assert.Single(result.Skipped);
        Assert.Equal("unknown", skipped.MapId);
        Assert.Contains("标定", skipped.Reason);
    }
}
