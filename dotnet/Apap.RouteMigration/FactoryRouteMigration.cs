using System.Text.Json;
using System.Text.Json.Serialization;
using Apap.Maps;
using Apap.Patrol;

namespace Apap.RouteMigration;

public sealed record SkippedRoute(string MapId, string RouteId, string Reason);
public sealed record MigrationResult(IReadOnlyList<RoutePlan> Routes, IReadOnlyList<SkippedRoute> Skipped);

/// <summary>One-time conversion of the release baseline. The engine never loads this format.</summary>
public static class FactoryRouteMigration
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    public static MigrationResult Convert(string json)
    {
        var catalog = JsonSerializer.Deserialize<LegacyCatalog>(json, Options);
        if (catalog?.SchemaVersion != 1 || catalog.Maps is null)
            throw new JsonException("Expected an APAP factory route catalog with schema version 1.");

        var routes = new List<RoutePlan>();
        var skipped = new List<SkippedRoute>();
        foreach (var (mapId, map) in catalog.Maps)
        {
            if (map?.Routes is null)
                throw new JsonException($"Map '{mapId}' must contain a route collection.");

            var calibration = MapCatalog.Official.Find(mapId);
            foreach (var (routeId, document) in map.Routes)
            {
                try
                {
                    if (calibration is null)
                        throw new JsonException($"地图 '{mapId}' 缺少官方比例标定。");
                    routes.Add(ConvertRoute(calibration, routeId, document));
                }
                catch (Exception error) when (error is ArgumentException or JsonException)
                {
                    skipped.Add(new SkippedRoute(mapId, routeId, error.Message));
                }
            }
        }

        return new MigrationResult(routes.AsReadOnly(), skipped.AsReadOnly());
    }

    private static RoutePlan ConvertRoute(MapCalibration calibration, string routeId, JsonElement document)
    {
        var mapId = calibration.Id;
        var unitsPerMeter = calibration.UnitsPerMeter;
        var route = document.Deserialize<LegacyRoute>(Options)
            ?? throw new JsonException("Expected a route object.");
        if (route.FarmProfile is not null)
            throw new JsonException("刷怪／刷闪路线保留在原始航线库，等待对应任务迁移。");
        RequireSupportedFields(route.Extra);

        if (route.Id != routeId || route.Waypoints is not { Length: > 0 } points || route.ActionsVersion is not (null or 1))
            throw new JsonException("Invalid route identity, waypoint list or legacy action version.");

        foreach (var point in points)
        {
            if (point is null)
                throw new JsonException("Each waypoint must be an object.");
            RequireSupportedFields(point.Extra);
            if (!double.IsFinite(point.AltitudeSeconds) || Math.Abs(point.AltitudeSeconds) > 15
                || !double.IsFinite(point.LandingSeconds) || point.LandingSeconds is < 0 or > 10)
                throw new JsonException($"Invalid altitude or landing duration at waypoint '{point.Id}'.");
            if (route.ActionsVersion is null && point.Actions is not null
                || route.ActionsVersion == 1 && (point.AltitudeSeconds != 0 || point.LandingSeconds != 0 || point.AltitudeMode is not null))
                throw new JsonException($"Mixed legacy and independent actions at waypoint '{point.Id}'.");
        }

        var departure = points[0].DepartureRef;
        if (points.Skip(1).Any(point => point.DepartureRef is not null) || departure is not null && departure.MapId != mapId)
            throw new JsonException("A departure reference must belong to the first waypoint and its map.");

        var waypoints = new List<Waypoint>(points.Length);
        var airborne = false;
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var next = i + 1 < points.Length ? points[i + 1] : null;
            var actions = route.ActionsVersion == 1 ? ExplicitActions(point) : ProjectLegacyActions(point, next, i, ref airborne);
            waypoints.Add(new Waypoint(point.Id, point.X, point.Y, point.MustReach ? 26 / unitsPerMeter : 12)
            {
                Name = point.Name,
                MustReach = point.MustReach,
                ArrivalMode = i > 0 && point.GroundArrival ? TravelMode.Ground : TravelMode.Flight,
                Actions = actions,
            });
        }

        return new RoutePlan(routeId, mapId, unitsPerMeter, waypoints, route.Name,
            departure is null ? null : new DepartureReference(departure.Kind, departure.X, departure.Y));
    }

    private static IReadOnlyList<RouteAction> ExplicitActions(LegacyWaypoint point) => (point.Actions ?? [])
        .Select(action => action is null ? throw new JsonException("Expected an action object.")
            : action.Kind is RouteActionKind.Ascend or RouteActionKind.Descend && action.Mode is null
                ? action with { Mode = AltitudeMode.Stop }
                : action).ToArray();

    private static List<RouteAction> ProjectLegacyActions(LegacyWaypoint point, LegacyWaypoint? next, int index, ref bool airborne)
    {
        var actions = new List<RouteAction>();
        if ((index == 0 || point.GroundArrival) && next is { GroundArrival: false })
        {
            actions.Add(new RouteAction($"legacy-takeoff-{index}", RouteActionKind.Takeoff));
            airborne = true;
        }

        if (point.AltitudeSeconds != 0)
        {
            var seconds = Math.Abs(point.AltitudeSeconds);
            var kind = point.AltitudeSeconds > 0 ? RouteActionKind.Ascend : RouteActionKind.Descend;
            var mode = point.AltitudeMode ?? (seconds <= 3 ? AltitudeMode.Smooth : AltitudeMode.Stop);
            actions.Add(new RouteAction($"legacy-vertical-{index}", kind, seconds, mode));
        }

        if (airborne && next is { GroundArrival: true })
        {
            actions.Add(new RouteAction($"legacy-land-{index}", RouteActionKind.Land, next.LandingSeconds));
            airborne = false;
        }

        return actions;
    }

    private static void RequireSupportedFields(Dictionary<string, JsonElement>? extra)
    {
        if (extra is { Count: > 0 })
            throw new JsonException($"当前普通航线转换暂不支持字段：{string.Join(", ", extra.Keys)}。");
    }

    private sealed class LegacyCatalog
    {
        public required int SchemaVersion { get; init; }
        public required Dictionary<string, LegacyMap?>? Maps { get; init; }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Skip)]
    private sealed class LegacyMap
    {
        public required Dictionary<string, JsonElement>? Routes { get; init; }
    }

    private sealed class LegacyRoute
    {
        public required string Id { get; init; }
        public string? Name { get; init; }
        public int? ActionsVersion { get; init; }
        public JsonElement? FarmProfile { get; init; }
        public LegacyWaypoint[]? Waypoints { get; init; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed class LegacyWaypoint
    {
        public required string Id { get; init; }
        public required double X { get; init; }
        public required double Y { get; init; }
        public string? Name { get; init; }
        public bool MustReach { get; init; }
        public bool GroundArrival { get; init; }
        public double AltitudeSeconds { get; init; }
        public double LandingSeconds { get; init; }
        public AltitudeMode? AltitudeMode { get; init; }
        public LegacyDeparture? DepartureRef { get; init; }
        public RouteAction?[]? Actions { get; init; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    }

    private sealed record LegacyDeparture(string MapId, DepartureKind Kind, double X, double Y);
}
