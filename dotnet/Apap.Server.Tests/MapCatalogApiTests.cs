using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Apap.Patrol;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Apap.Server.Tests;

public sealed class MapCatalogApiTests
{
    [Fact]
    public async Task ServesCalibratedMapsAndMapScopedReadOnlyRoutes()
    {
        var sprout = new RoutePlan("main", "sprout_valley", 3.900952,
            [new("start", 2, 3, 12) { Actions = [new("up", RouteActionKind.Ascend, 2.5, AltitudeMode.Smooth)] },
                new("end", 4, 5, 6) { ArrivalMode = TravelMode.Ground, MustReach = true }],
            "演示航线", new DepartureReference(DepartureKind.Teleport, 2, 3));
        var outdated = new RoutePlan("old", "sprout_valley", 3.2768, [new("same", 0, 0, 12)]);
        var felis = new RoutePlan("main", "felis", 3.2768, [new("other", 6, 7, 12)]);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var app = PatrolHost.Build(builder, new RouteCatalog([sprout, outdated, felis]), "fixture-token", 0);
        await app.StartAsync(timeout.Token);
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false })
        {
            BaseAddress = new Uri(Assert.Single(app.Urls)),
        };

        var maps = (await http.GetFromJsonAsync<JsonNode>("/api/maps", timeout.Token))!["maps"]!.AsArray();
        Assert.Equal(new[] { "sprout_valley", "felis" }, maps.Select(map => map!["id"]!.GetValue<string>()));
        Assert.Equal(3.900952, maps[0]!["units_per_meter"]!.GetValue<double>());
        Assert.Equal(3.2768, maps[1]!["units_per_meter"]!.GetValue<double>());

        var geometry = (await http.GetFromJsonAsync<JsonNode>("/api/maps/sprout_valley/geometry", timeout.Token))!["map"]!;
        Assert.Equal(8192, geometry["world_size"]![0]!.GetValue<double>());
        Assert.Empty(geometry["boundary"]!.AsArray());
        Assert.False(geometry["image_available"]!.GetValue<bool>());
        var tiles = await http.GetFromJsonAsync<JsonNode>("/api/maps/sprout_valley/tiles", timeout.Token);
        Assert.Equal("unavailable", tiles!["state"]!.GetValue<string>());
        using var unknown = await http.GetAsync("/api/maps/unknown/geometry", timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var catalog = (await http.GetFromJsonAsync<JsonNode>("/api/maps/sprout_valley/routes", timeout.Token))!;
        Assert.True(catalog["readonly"]!.GetValue<bool>());
        var route = catalog["route_store"]!["routes"]![0]!;
        var points = route["waypoints"]!.AsArray();
        Assert.Equal(1, route["actions_version"]!.GetValue<int>());
        Assert.Equal("演示航线", route["name"]!.GetValue<string>());
        Assert.Equal("ascend", points[0]!["actions"]![0]!["kind"]!.GetValue<string>());
        Assert.Equal("sprout_valley", points[0]!["departure_ref"]!["map_id"]!.GetValue<string>());
        Assert.True(points[1]!["ground_arrival"]!.GetValue<bool>());
        Assert.True(points[1]!["must_reach"]!.GetValue<bool>());

        var otherCatalog = (await http.GetFromJsonAsync<JsonNode>("/api/maps/felis/routes", timeout.Token))!;
        var otherRoute = Assert.Single(otherCatalog["route_store"]!["routes"]!.AsArray());
        Assert.Equal("other", otherRoute!["waypoints"]![0]!["id"]!.GetValue<string>());
        Assert.False(otherRoute.AsObject().ContainsKey("actions_version"));
        Assert.False(otherRoute["waypoints"]![0]!.AsObject().ContainsKey("actions"));

        http.DefaultRequestHeaders.Add("X-Kibo-Token", "fixture-token");
        using var refused = await http.PostAsJsonAsync("/api/maps/sprout_valley/patrol/selection",
            new { route_ids = new[] { "old" } }, timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("比例", await refused.Content.ReadAsStringAsync(timeout.Token));
        await app.StopAsync(timeout.Token);
    }
}
