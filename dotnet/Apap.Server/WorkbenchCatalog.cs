using System.Text.Json.Serialization;
using Apap.Maps;
using Apap.Patrol;

namespace Apap.Server;

internal static class WorkbenchCatalog
{
    public static void MapEndpoints(WebApplication app, MapOverviewCatalog? maps)
    {
        app.MapGet("/api/maps", () => Results.Ok(new { ok = true, maps = MapCatalog.Official.Maps.Select(Summary) }));
        app.MapGet("/api/layers", () => Results.Ok(new
        {
            rainbow = Array.Empty<string>(),
            layers = new[]
            {
                new { key = "origin", label = "坐标原点", color = "#64748b", @default = true, swatch = "solid" },
                new { key = "planned", label = "计划航线", color = "#2563eb", @default = true, swatch = "solid" },
            },
        }));
        app.MapGet("/api/maps/{mapId}/geometry", Geometry);
        app.MapGet("/api/maps/{mapId}/tiles", (string mapId) => Tiles(mapId, maps));
        app.MapGet("/api/maps/{mapId}/tiles/{z:int}/{x:int}/{y:int}",
            (string mapId, int z, int x, int y, string? v) => Tile(mapId, z, x, y, v, maps));
        app.MapGet("/api/maps/{mapId}/routes", Routes);
    }

    private static object Summary(MapCalibration map) => new
    {
        map.Id, map.Name, map.UnitsPerMeter,
        world_size = new[] { map.WidthUnits, map.HeightUnits },
        spawns = 0, teleports = 0,
    };

    private static IResult Geometry(string mapId) => MapCatalog.Official.Find(mapId) is { } map
        ? Results.Ok(new
        {
            ok = true,
            map = new
            {
                map.Id, map.Name, map.UnitsPerMeter,
                world_size = new[] { map.WidthUnits, map.HeightUnits },
                // This contract describes the separate image-region API used by 3D terrain.
                image_available = false,
                boundary = Array.Empty<double[]>(), holes = Array.Empty<double[][]>(),
                teleports = Array.Empty<object>(), bosses = Array.Empty<object>(), spawns = Array.Empty<object>(),
            },
        }) : UnknownMap();

    private static IResult Tiles(string mapId, MapOverviewCatalog? maps)
    {
        if (MapCatalog.Official.Find(mapId) is not { } map)
            return UnknownMap();

        var status = maps?.Status(map) ?? new MapOverviewStatus("unavailable");
        return Results.Ok(new
        {
            ok = true, mid = mapId, status.Available, status.State, status.DisplayRevision, status.Error,
            refresh_interval_ms = maps is not null ? (int?)3000 : null,
            tile = MapOverviewCatalog.OverviewSize, min_z = 0, max_z = 0, ext = "png",
            world_size = new[] { map.WidthUnits, map.HeightUnits },
        });
    }

    private static IResult Tile(string mapId, int z, int x, int y, string? revision, MapOverviewCatalog? maps)
    {
        if (z != 0 || x != 0 || y != 0 || MapCatalog.Official.Find(mapId) is not { } map)
            return Results.NotFound();

        return maps?.ReadTile(map, revision) is { } bytes ? Results.File(bytes, "image/png") : Results.NotFound();
    }

    private static IResult Routes(string mapId, RouteCatalog catalog) => MapCatalog.Official.Find(mapId) is not null
        ? Results.Ok(new
        {
            ok = true, @readonly = true,
            route_store = new { active_route_id = (string?)null, folders = Array.Empty<string>(), routes = catalog.List(mapId).Select(Project) },
        }) : UnknownMap();

    private static RouteView Project(RoutePlan route) => new(route.Id, route.Name,
        route.Waypoints.Any(point => point.Actions.Count > 0) ? 1 : null,
        route.Waypoints.Select((point, index) => new WaypointView(point.Id, point.Name ?? "", point.X, point.Y,
            point.MustReach, point.ArrivalMode == TravelMode.Ground, 0,
            point.Actions.Count == 0 ? null : point.Actions.Select(action => new ActionView(action.Id,
                action.Kind.ToString().ToLowerInvariant(), action.Seconds, action.Mode?.ToString().ToLowerInvariant())).ToArray(),
            index == 0 && route.Departure is { } departure
                ? new DepartureView(route.MapId, departure.Kind.ToString().ToLowerInvariant(), departure.X, departure.Y)
                : null)).ToArray());

    private static IResult UnknownMap() => Results.NotFound(new { ok = false, error = "未找到地图标定。" });

    private sealed record RouteView(string Id, string Name,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ActionsVersion,
        WaypointView[] Waypoints);

    private sealed record WaypointView(string Id, string Name, double X, double Y, bool MustReach,
        bool GroundArrival, double AltitudeSeconds,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ActionView[]? Actions,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DepartureView? DepartureRef);

    private sealed record ActionView(string Id, string Kind,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Seconds,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode);

    private sealed record DepartureView(string MapId, string Kind, double X, double Y);
}
