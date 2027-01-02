using Apap.Core;

namespace Apap.Games.AzurPromilia;

/// <summary>A plugin owns the waypoint cursor, activity result and game session.</summary>
public interface IRouteTravel
{
    void Target(int index, WorldPoint? lastMeasured, bool continuous, bool lastPoint);
    ValueTask<Arrival> AdvanceAsync(Frame? frame, RunContext run, CancellationToken token);
    void Resume(long releasedAt, WorldPoint? checkpoint, bool targetSet);
}

public static partial class RouteMovement
{
    // Known landing height from a verified TP or from a completed ground interaction.
    public static IRouteTravel Depart(GameSession game, AtlasInfo atlas, Route route, double originZ,
        Func<int, WorldPoint, bool>? readyForAlignment = null, bool verifyDepartureHeight = false,
        bool preferLocalDeparture = false)
    {
        if (!double.IsFinite(originZ) || route.MapId != atlas.Id || !route.Flight ||
            route.FlightReference != FlightSpeed.ReferencePanel || route.Points is not [{ Kind: WaypointKind.Takeoff }, ..])
            throw new DataError("route.invalid");
        return new TimedFlight(game, atlas, route, originZ)
        {
            ReadyForAlignment = readyForAlignment,
            PreferLocalDeparture = preferLocalDeparture,
            VerifyDepartureHeight = verifyDepartureHeight && game.Settings.CalibrateFlight
        };
    }

    /// <summary>Open an ordinary checked route. Mixed visits and chest commands have dedicated entry points.</summary>
    public static IRouteTravel Open(GameSession game, AtlasInfo atlas, Route route)
    {
        if (route.Purpose != RoutePurpose.Patrol) throw new DataError("route.purpose");
        return route.FlightReference != null
            ? new TimedFlight(game, atlas, route) : new GroundTravel(game, atlas, route);
    }
}

public static partial class FlightPlanner
{
    public static FlightPlan? Generate(Route route, GameAssets assets, double clearance,
        bool preserveManual = true, CancellationToken cancel = default, bool flyOver = false)
    {
        if (assets.Terrain is not { } terrain || route.Points is not [{ } first, ..]) return null;
        return GenerateCore(route, assets.Atlas, terrain.Elevation, clearance, preserveManual,
            Landing(first, assets), cancel, Layers(assets), flyOver);
    }

    private static double? Landing(Waypoint first, GameAssets assets)
    {
        if (first.Teleport is { } pin && string.IsNullOrWhiteSpace(first.BossName))
        {
            var nodes = assets.Teleports.Select(t => TeleportNode.Project(t, assets.Atlas.MetersPerPixel)).ToArray();
            if (TeleportNode.Find(nodes, pin) is { Landing: { } at } node && at.DistanceTo(first.Position) < 2)
                return node.LandingAltitude;
        }
        return null;
    }

    private static FlightLayers? Layers(GameAssets assets)
    {
        var atlas = assets.Atlas;
        return assets.NavMesh is { Layers: { } grid } mesh && mesh.MapId == atlas.Id && grid.Matches(atlas)
            ? new(p => mesh.WorldToScene(atlas, p), p => mesh.TerrainAt(atlas, p, grid)) : null;
    }

    public static FlightBand[] Profile(Route route, GameAssets assets, CancellationToken cancel)
    {
        if (route.Purpose != RoutePurpose.Patrol || route.Points is not { Length: >= 2 and <= MaxPoints } ||
            Layers(assets) is not { } layers) return [];
        var points = route.Checked(assets.Atlas, editing: true).Points;
        var landing = Landing(points[0], assets);
        var origin = landing ?? assets.Terrain?.Elevation(points[0].Position);
        layers.Scan(points, assets.Atlas, route.Defaults?.AboveGround ?? 30, landing,
            origin == null || route.FlightReference == null, cancel);
        if (origin is double z) layers.RejectConflicts(points, assets.Atlas, z, cancel);
        return layers.Export();
    }
}
