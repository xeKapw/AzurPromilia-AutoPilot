namespace Apap.Patrol;

public sealed record Waypoint(string Id, double X, double Y, double ArrivalRadiusMeters)
{
    public string? Name { get; init; }
    public bool MustReach { get; init; }
    public TravelMode ArrivalMode { get; init; }
    public IReadOnlyList<RouteAction> Actions { get; init; } = Array.Empty<RouteAction>();
}

public sealed class RoutePlan
{
    public RoutePlan(string id, string mapId, double unitsPerMeter, IEnumerable<Waypoint> waypoints,
        string? name = null, DepartureReference? departure = null)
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
        var actionIds = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            if (point is null || string.IsNullOrWhiteSpace(point.Id))
                throw new ArgumentException("Each waypoint must have an ID.", nameof(waypoints));

            if (!ids.Add(point.Id))
                throw new ArgumentException($"Duplicate waypoint ID '{point.Id}'.", nameof(waypoints));

            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y))
                throw new ArgumentException($"Waypoint '{point.Id}' must have finite coordinates.", nameof(waypoints));

            var radius = point.ArrivalRadiusMeters * unitsPerMeter;
            if (!double.IsFinite(radius) || radius <= 0)
                throw new ArgumentException($"Waypoint '{point.Id}' must have a finite and positive arrival radius in map units.", nameof(waypoints));

            if (!Enum.IsDefined(point.ArrivalMode) || i == 0 && point.ArrivalMode != TravelMode.Flight)
                throw new ArgumentException($"Invalid arrival mode at waypoint '{point.Id}'.", nameof(waypoints));

            var actions = point.Actions.ToArray();
            foreach (var action in actions)
            {
                if (action is null)
                    throw new ArgumentException($"Missing action at waypoint '{point.Id}'.", nameof(waypoints));
                action.Validate();
                if (!actionIds.Add(action.Id) || actionIds.Count > 4096)
                    throw new ArgumentException($"Duplicate action '{action.Id}' or route action limit exceeded.", nameof(waypoints));
            }
            points[i] = point with { Actions = actions.Length == 0 ? Array.Empty<RouteAction>() : Array.AsReadOnly(actions) };
        }

        if (departure is not null && (!Enum.IsDefined(departure.Kind) || points[0].MustReach
                || departure.X != points[0].X || departure.Y != points[0].Y))
            throw new ArgumentException("Departure must match the coordinates of the first non-mandatory waypoint.", nameof(departure));

        Id = id;
        MapId = mapId;
        Name = string.IsNullOrWhiteSpace(name) ? id : name;
        Departure = departure;
        UnitsPerMeter = unitsPerMeter;
        Waypoints = Array.AsReadOnly(points);
        RequiresFlightExecution = departure is not null || points.Any(point => point.ArrivalMode == TravelMode.Ground || point.Actions.Count > 0);
    }

    public string Id { get; }
    public string MapId { get; }
    public string Name { get; }
    public DepartureReference? Departure { get; }
    public double UnitsPerMeter { get; }
    public IReadOnlyList<Waypoint> Waypoints { get; }
    public bool RequiresFlightExecution { get; }
}
