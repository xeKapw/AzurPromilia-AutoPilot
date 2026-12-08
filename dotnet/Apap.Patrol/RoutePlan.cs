namespace Apap.Patrol;

public sealed record Waypoint(string Id, double X, double Y, double ArrivalRadiusMeters);

public sealed class RoutePlan
{
    public RoutePlan(string id, string mapId, double unitsPerMeter, IEnumerable<Waypoint> waypoints)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(mapId);
        ArgumentNullException.ThrowIfNull(waypoints);

        if (!double.IsFinite(unitsPerMeter) || unitsPerMeter <= 0)
            throw new ArgumentOutOfRangeException(nameof(unitsPerMeter), "Map units per meter must be finite and positive.");

        var points = waypoints.ToArray();
        if (points.Length == 0)
            throw new ArgumentException("A route must contain at least one waypoint.", nameof(waypoints));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var point in points)
        {
            if (point is null || string.IsNullOrWhiteSpace(point.Id))
                throw new ArgumentException("Each waypoint must have an ID.", nameof(waypoints));

            if (!ids.Add(point.Id))
                throw new ArgumentException($"Duplicate waypoint ID '{point.Id}'.", nameof(waypoints));

            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new ArgumentException($"Waypoint '{point.Id}' must have finite coordinates.", nameof(waypoints));

            var radius = point.ArrivalRadiusMeters * unitsPerMeter;
            if (!double.IsFinite(radius) || radius <= 0)
                throw new ArgumentException($"Waypoint '{point.Id}' must have a finite and positive arrival radius in map units.", nameof(waypoints));
        }

        Id = id;
        MapId = mapId;
        UnitsPerMeter = unitsPerMeter;
        Waypoints = Array.AsReadOnly(points);
    }

    public string Id { get; }
    public string MapId { get; }
    public double UnitsPerMeter { get; }
    public IReadOnlyList<Waypoint> Waypoints { get; }
}
