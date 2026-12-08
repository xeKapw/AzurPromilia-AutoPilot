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
    };

    public static RoutePlan Read(string json)
    {
        var file = JsonSerializer.Deserialize<RouteFile>(json, Options)
            ?? throw new JsonException("A route must be a JSON object.");

        if (file.Format != "apap.route" || file.SchemaVersion != 1)
            throw new JsonException("Expected route format 'apap.route' with schema version 1.");

        if (file.Waypoints is null)
            throw new JsonException("A route must contain a waypoint array.");

        var waypoints = file.Waypoints.Select(point => point is null
            ? throw new JsonException("Each waypoint must be a JSON object.")
            : new Waypoint(point.Id, point.X, point.Y, point.ArrivalRadiusMeters));

        try
        {
            return new RoutePlan(file.Id, file.MapId, file.UnitsPerMeter, waypoints);
        }
        catch (ArgumentException error)
        {
            throw new JsonException(error.Message, error);
        }
    }

    private sealed class RouteFile
    {
        public required string Format { get; init; }
        public required int SchemaVersion { get; init; }
        public required string Id { get; init; }
        public required string MapId { get; init; }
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
    }
}
