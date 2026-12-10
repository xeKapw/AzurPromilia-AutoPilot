using System.Text.Json;
using Apap.Patrol;

namespace Apap.Server;

public sealed class RouteCatalog
{
    private readonly Dictionary<(string MapId, string RouteId), RoutePlan> _routes = [];

    public RouteCatalog(IEnumerable<RoutePlan> routes)
    {
        foreach (var route in routes)
        {
            if (!_routes.TryAdd((route.MapId, route.Id), route))
                throw new ArgumentException($"Duplicate route '{route.MapId}/{route.Id}'.", nameof(routes));
        }
    }

    public RoutePlan? Find(string mapId, string routeId) => _routes.GetValueOrDefault((mapId, routeId));

    public IEnumerable<RoutePlan> List(string mapId) => _routes.Values
        .Where(route => string.Equals(route.MapId, mapId, StringComparison.Ordinal))
        .OrderBy(route => route.Id, StringComparer.Ordinal);

    public static RouteCatalog Load(string directory) => new(Directory.EnumerateFiles(directory, "*.json").Select(Read));

    private static RoutePlan Read(string path)
    {
        try
        {
            return RouteJson.Read(File.ReadAllText(path));
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid route file '{Path.GetFileName(path)}'", error);
        }
    }
}
