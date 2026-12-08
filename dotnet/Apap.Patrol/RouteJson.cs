using System.Text.Json;
using System.Text.Json.Serialization;

namespace Apap.Patrol;

public static class RouteJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
    };

    public static RoutePlan Read(string json)
    {
        var file = JsonSerializer.Deserialize<RouteFile>(json, Options)
            ?? throw new JsonException("A route must be a JSON object.");

        if (file.Format != "apap.route" || file.SchemaVersion is not (1 or 2))
            throw new JsonException("Expected route format 'apap.route' with schema version 1 or 2.");

        if (file.Waypoints is null)
            throw new JsonException("A route must contain a waypoint array.");

        if (file.SchemaVersion == 1 && (file.Name is not null || file.Departure is not null
            || file.Waypoints.Any(point => point is not null && (point.Name is not null || point.MustReach is not null
                || point.ArrivalMode is not null || point.Actions is not null))))
            throw new JsonException("Route actions, names, arrival modes and departure require schema version 2.");

        try
        {
            return new RoutePlan(file.Id, file.MapId, file.UnitsPerMeter, file.Waypoints.Select(ReadWaypoint),
                file.Name, file.Departure);
        }
        catch (ArgumentException error)
        {
            throw new JsonException(error.Message, error);
        }
    }

    public static string Write(RoutePlan route) => JsonSerializer.Serialize(new RouteFile
    {
        Format = "apap.route",
        SchemaVersion = 2,
        Id = route.Id,
        MapId = route.MapId,
        Name = route.Name,
        Departure = route.Departure,
        UnitsPerMeter = route.UnitsPerMeter,
        Waypoints = route.Waypoints.Select(point => new WaypointFile
        {
            Id = point.Id,
            X = point.X,
            Y = point.Y,
            ArrivalRadiusMeters = point.ArrivalRadiusMeters,
            Name = point.Name,
            MustReach = point.MustReach ? true : null,
            ArrivalMode = point.ArrivalMode == TravelMode.Ground ? point.ArrivalMode : null,
            Actions = point.Actions.Count > 0 ? point.Actions : null,
        }).ToArray(),
    }, Options);

    private static Waypoint ReadWaypoint(WaypointFile? point)
    {
        if (point is null)
            throw new JsonException("Each waypoint must be a JSON object.");

        return new Waypoint(point.Id, point.X, point.Y, point.ArrivalRadiusMeters)
        {
            Name = point.Name,
            MustReach = point.MustReach ?? false,
            ArrivalMode = point.ArrivalMode ?? TravelMode.Flight,
            Actions = point.Actions ?? Array.Empty<RouteAction>(),
        };
    }

    private sealed class RouteFile
    {
        public required string Format { get; init; }
        public required int SchemaVersion { get; init; }
        public required string Id { get; init; }
        public required string MapId { get; init; }
        public string? Name { get; init; }
        public DepartureReference? Departure { get; init; }
        public required double UnitsPerMeter { get; init; }
        public required WaypointFile?[]? Waypoints { get; init; }
    }

    private sealed class WaypointFile
    {
        public required string Id { get; init; }
        public required double X { get; init; }
        public required double Y { get; init; }

        [JsonPropertyName("arrival_radius_m")]
        public required double ArrivalRadiusMeters { get; init; }
        public string? Name { get; init; }
        public bool? MustReach { get; init; }
        public TravelMode? ArrivalMode { get; init; }
        public IReadOnlyList<RouteAction>? Actions { get; init; }
    }
}
