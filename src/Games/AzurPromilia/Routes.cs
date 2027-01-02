using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Apap.Core;

namespace Apap.Games.AzurPromilia;

public sealed record AtlasInfo(
    string Id = "sprout-valley", string Version = "1", int Width = 8192, int Height = 8192,
    double MetersPerPixel = 0.256348, bool HasImage = false, string Revision = "0", bool StandardBounds = false)
{
    // Preserve saved XY. One scene metre spans this many legacy map units.
    public double UnitsPerMeter
    {
        get
        {
            if (Width != 8192 || Height != 8192 || !NavMeshPack.TryGetTransform(Id, out var scale, out _, out _)) return 1;
            double units = MetersPerPixel * scale;
            return double.IsFinite(units) && units > 0 && Math.Abs(units - 1) > .00001 ? units : 1;
        }
    }

    public double DistanceMeters(WorldPoint a, WorldPoint b) => a.DistanceTo(b) / UnitsPerMeter;

    public bool Contains(WorldPoint p) =>
        p.X >= 0 && p.Y >= 0 && p.X < Width * MetersPerPixel && p.Y < Height * MetersPerPixel;
}

public enum WaypointKind { Stop, Pass, Interact, Takeoff, Land }
public enum Travel { Ground, Air }
public enum AltitudeMode { Stop, Smooth }
public enum RouteSource { Local, Builtin, Workshop }

/// <summary>Exactly one height reference. Tolerance is the half-width in metres.</summary>
public sealed record VerticalTarget(double Tolerance, double? Z = null, double? AboveGround = null)
{
    internal bool Valid => (Z.HasValue != AboveGround.HasValue) && double.IsFinite(Tolerance) && Tolerance > 0 &&
        (Z is null or >= -2000 and <= 5000) && (AboveGround is null or >= 0 and <= 5000);

    public double? Absolute(double? groundZ) => Valid && (Z ?? (groundZ + AboveGround)) is double z &&
        double.IsFinite(z) ? z : null;
}

public enum StationLimit { Inside, Soft, Excluded }

public sealed record FarmStation(int Seconds, int Soft, string Mode = "auto",
    WorldPoint[]? Inner = null, WorldPoint[]? Sweep = null, int Laps = 1,
    int BossCampKills = 5, double BossRespawnS = 60, int BossDailyLimit = 5,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ClosedSweep = false,
    string? Search = null, string? Combat = null)
{
    // Clockwise from north. Zero is an authored north-facing view, not "unset".
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LockYawDeg { get; init; }

    public static string BossSubject(string map, string id) => $"farm/{map}/{id}";
    public bool DailyFull(int today) => BossDailyLimit > 0 && today >= BossDailyLimit;

    public WorldPoint? ResolveBoss(WorldPoint center, IEnumerable<WorldPoint> sites)
    {
        if (Mode == "normal") return null;
        double limit = Mode == "boss" ? Math.Max(80, Soft + 35) : Math.Max(35, Soft + 15);
        WorldPoint? nearest = null;
        foreach (var site in sites)
        {
            double distance = center.DistanceTo(site);
            if (distance > limit || nearest.HasValue && distance == limit) continue;
            nearest = site;
            limit = distance;
        }
        return nearest;
    }

    public static bool Outside(WorldPoint[]? vertices, int radius, WorldPoint center, WorldPoint position) =>
        vertices is { Length: >= 3 } ? !Geometry.Inside(position, vertices) :
        radius > 0 && center.DistanceTo(position) > radius;

    public StationLimit Limit(WorldPoint center, WorldPoint here, WorldPoint[][]? fences)
    {
        if (fences != null)
            foreach (var polygon in fences)
                if (Geometry.Inside(here, polygon)) return StationLimit.Excluded;
        return Outside(Inner, Soft, center, here) ? StationLimit.Soft : StationLimit.Inside;
    }

    // The main waypoint can have a wide arrival tolerance. A return must
    // actually enter the station, including when its polygon is concave.
    public double CenterRadius(WorldPoint center, double radius)
    {
        double Fit(WorldPoint[]? polygon, int metres)
        {
            if (polygon is not { Length: >= 3 }) return metres > 0 ? metres : radius;
            double distance = radius;
            var previous = polygon[^1];
            foreach (var p in polygon)
            {
                distance = Math.Min(distance, Geometry.Distance(center, previous, p));
                previous = p;
            }
            return distance;
        }
        return Math.Clamp(Fit(Inner, Soft), .5, radius);
    }

    // Check the whole segment for concave boundaries and narrow exclusions.
    // Rejecting a proposed step does not report a measured violation.
    internal bool CanStep(WorldPoint center, WorldPoint here, WorldPoint to, WorldPoint[][]? fences)
    {
        bool Crosses(WorldPoint[]? polygon) => Geometry.Crosses(here, to, polygon);
        if (Limit(center, to, fences) != StationLimit.Inside || Crosses(Inner)) return false;
        if (fences != null)
            foreach (var polygon in fences)
                if (Crosses(polygon)) return false;
        return true;
    }

    public bool AtBoss(WorldPoint position, WorldPoint boss, WorldPoint[] sites) =>
        ResolveBoss(position, sites) == boss;

    public bool HasCircuit() => Search != "rotate" && Laps > 0 && Sweep is { Length: >= 2 } ring &&
        (!ClosedSweep && Combat != "s" || ring.Any(p => p.DistanceTo(ring[0]) > 1e-6));

    // A completed ordinary circuit already searched the station. Only a stationary
    // visit or a boss uses the mixed line's default observation time.
    public int StationarySeconds(bool mixed, bool boundBoss) =>
        !boundBoss && Mode != "boss" && Combat != "s" && HasCircuit() ? 0 :
        mixed && Seconds == 0 ? 45 : Seconds;

    public bool TurnsWhileWaiting() => Mode != "boss" && Combat != "s" &&
        (Search == "rotate" || Laps > 0 && !HasCircuit());

    // A saved S draft can have the old default "sweep" without a path.
    // Explicit zero laps still request one stationary probe without turning.
    public string SearchStep() => Search == "rotate" ? "rotate" : Laps == 0 ? "hold" :
        Combat == "s" && !HasCircuit() ? "rotate" : "sweep";

    internal WorldPoint[] DistinctVertices()
    {
        var path = Sweep!;
        var ring = new List<WorldPoint>(path.Length) { path[0] };
        for (int i = 1; i < path.Length; i++)
            if (path[i].DistanceTo(ring[^1]) > 1e-6) ring.Add(path[i]);
        if (ClosedSweep && ring.Count > 1 && ring[^1].DistanceTo(ring[0]) <= 1e-6) ring.RemoveAt(ring.Count - 1);
        return [.. ring];
    }

    // v92 closes the polygon at its first vertex. Older NEXT rings include the centre on every lap.
    public IEnumerable<WorldPoint> Circuit(WorldPoint center)
    {
        if (!HasCircuit()) yield break;
        var path = Sweep!;
        if (ClosedSweep) yield return path[0];
        for (int lap = 0; lap < Laps; lap++)
        {
            for (int i = ClosedSweep ? 1 : 0; i < path.Length; i++) yield return path[i];
            yield return ClosedSweep ? path[0] : center;
        }
        if (ClosedSweep) yield return center;
    }

    public void Check(AtlasInfo atlas, WorldPoint center, bool mixed = false)
    {
        if (BossCampKills is < 1 or > 20 || BossDailyLimit is < 0 or > 50 ||
            !double.IsFinite(BossRespawnS) || BossRespawnS is < 5 or > 600)
            throw new DataError("farm.badCamp");
        if (Mode is not ("auto" or "normal" or "boss") || Laps < (mixed ? 0 : 1) || Laps > 20 ||
            Sweep is { Length: < 2 or > 128 }) throw new DataError("farm.badZone");
        if (Inner is { } path && (path.Length is < 3 or > 128 || !path.All(atlas.Contains) ||
            !Geometry.Inside(center, path))) throw new DataError("farm.badZone");
        // Retain the unused path when editing a stationary search. Recheck it
        // against the current fences as soon as the author enables it again.
        bool active = !mixed || HasCircuit();
        foreach (var p in Sweep ?? [])
        {
            if (!atlas.Contains(p)) throw new DataError("farm.badZone");
            if (active && Outside(Inner, Soft, center, p))
                throw new DataError("farm.sweepOutside");
        }
    }
}

/// <summary>
/// Height is an estimate of the floor for layered ground routes. Altitude is different: the world
/// height a point was recorded at, kept only for tasks that climb and descend by the difference
/// between points. The editor does not estimate it and the patrol ignores it.
/// At a calibration stop, Vertical is the arrival target before touchdown. The next leg starts with takeoff.
/// </summary>
public sealed record Waypoint(double X, double Y, WaypointKind Kind = WaypointKind.Stop,
    double Radius = 3, int Layer = 0, Travel Travel = Travel.Ground, string Interaction = "",
    WorldPoint? Teleport = null, double? Height = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double AltitudeSeconds = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] AltitudeMode AltitudeMode = AltitudeMode.Stop,
    string? BossName = null, string? BossLocale = null,
    double? Altitude = null, FarmStation? Station = null, VerticalTarget? Vertical = null, double? DwellSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool CalibrateGround = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StationaryAltitude = false,
    string? PointId = null, FarmAction[]? Actions = null, JsonObject? V92Options = null)
{
    [JsonIgnore]
    public WorldPoint Position => new(X, Y);

    // Explicit displacement and fixed targets share a 900-speed fallback for older readers.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? HoldMeters { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public VerticalTarget? HoldTarget { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoHold { get; init; }

    // Only an untouched intermediate pass may be replaced when regenerating a profile.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AutoPass { get; init; }

    // Incoming mixed ground leg only. Local returns always use the planner.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DirectGround { get; init; }

    // A private return owns no teleport, interaction or departure action.
    public Waypoint CenterStop() => new(X, Y, Layer: Layer, Height: Height, Station: Station,
        Radius: Station?.CenterRadius(Position, Radius) ?? Radius);
}

public sealed record FarmPreset(bool Smart, string[]? Axis, int Delay, int DeathRetryCount, int Rounds,
    JsonObject? Rotation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PatrolLanding = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ShinyAxis = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RequireWorld = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PauseOnFind = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double MinimapScore = 0);

public sealed record FlightDefaults(double AboveGround, double Radius, double Tolerance);

public sealed record Route(
    string Id, string Name, string MapId, string MapVersion, int Revision, Waypoint[] Points,
    WorldPoint[][]? Fences = null, WorldPoint[][]? Roads = null, bool Loop = false, string? BaseHash = null,
    bool Flight = false, bool PreviewOnly = false, string Purpose = RoutePurpose.Patrol, FarmPreset? FarmOptions = null,
    string? SourceId = null, int? SpatialVersion = null, FlightDefaults? Defaults = null,
    int? FarmVersion = null, string? FarmOrigin = null, JsonObject? V92Profile = null)
{
    // Execution-only choice. A downloaded route cannot opt out of protection.
    [JsonIgnore] public string FindAction { get; init; } = FarmOptions?.PauseOnFind == true ? "pause" : "skip";
    [JsonIgnore] internal FarmAxis? BossAxis { get; init; }
    [JsonIgnore] internal bool UseRouteAxis { get; init; }

    // Reject retired calibration files before either legacy migration or mixed route conversion.
    [JsonInclude, JsonPropertyName("flightSurvey")]
    internal bool LegacySurvey { init { if (value) throw new DataError("route.invalid"); } }

    /// <summary>
    /// What the line was before it was stored here: the identifier it has where it was made. It does not
    /// change with the file name, so two copies of one line, a personal one and a shipped one, share it
    /// even after one of them was corrected. A line made in the editor has none.
    /// </summary>
    public string Identity => SourceId is { Length: > 0 } source ? "id:" + source : "name:" + Name;

    public bool CombatStop(Waypoint point) => Purpose == RoutePurpose.Mixed ? point.Station != null :
        Purpose == RoutePurpose.FarmShiny && point.Kind == WaypointKind.Stop;

    // Shared patrol actions are signed seconds at 900. Local HUD speed never belongs in a route.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FlightReference { get; init; }
    [JsonIgnore] internal string? MigrationError { get; init; }

    // Checked XYZ files carry a compatibility flag for older, timed-only clients.
    public string? PreviewReason(Func<(string Version, TerrainGrid? Terrain)>? terrain = null)
    {
        if (Purpose == RoutePurpose.Mixed)
        {
            var reason = MixedRoute.PreviewReason(this);
            if (reason != null || terrain == null || !MixedRoute.SpatialFlight(this)) return reason;
            var assets = terrain();
            if (MapVersion != assets.Version) return "route.version";
            return HasFlightTerrain(assets.Terrain) ? null : "route.flightTerrain";
        }
        if (MigrationError != null) return MigrationError;
        if (SpatialVersion == null) return PreviewOnly ? "route.previewOnly" : Flight ? "route.spatialVersion" : null;
        if (SpatialVersion != 1 || Points.Length < 2) return "route.spatialVersion";
        if (Points[0].Teleport == null) return "route.flightOrigin";
        if (Points.Any(point => point.CalibrateGround)) return "route.flightCalibration";
        if (terrain == null) return null;
        var map = terrain();
        if (MapVersion != map.Version) return "route.version";
        return FlightReference != null || HasFlightTerrain(map.Terrain) ? null : "route.flightTerrain";
    }

    public bool HasFlightTerrain(TerrainGrid? terrain) => terrain != null && Points.All(point =>
        point.Vertical?.AboveGround == null || terrain.Elevation(point.Position) != null);

    /// <summary>
    /// What a line holds, without the three fields that only tell which copy it is: its id, its revision
    /// and the hash of the file it was edited from. Two lines with one key hold the same points.
    /// </summary>
    public string ContentKey()
    {
        Route content = this with { Id = "", BaseHash = null, Revision = 0, SourceId = null };
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(content, JsonFile.Options)));
    }

    // Existing imported boss names predate language tags and were calibrated on the Simplified Chinese client.
    [System.Text.Json.Serialization.JsonIgnore]
    public string ClientLocale => Points.FirstOrDefault() is { BossName: { Length: > 0 } } first
        ? first.BossLocale ?? "zh-CN" : "common";

    public WorldPoint? HealingPin(WorldPoint? here, KiboSite[]? nodes = null, double metersPerPixel = 1)
    {
        if (Points.FirstOrDefault() is not { Teleport: { } start } first) return null;
        if (string.IsNullOrWhiteSpace(first.BossName)) return start;
        // Mixed lines only store their departure. The map's TP catalogue uses
        // image pixels, while the player's position and the line use metres.
        if (Purpose == RoutePurpose.Mixed)
            return nodes?.Where(n => n is { Kind: "tp", Teleportable: true, Label.Length: > 0 })
                .Select(n => new WorldPoint(n.X * metersPerPixel, n.Y * metersPerPixel))
                .Where(pin => pin.DistanceTo(start) > 1)
                .OrderBy(pin => pin.DistanceTo(here ?? first.Position)).Select(pin => (WorldPoint?)pin).FirstOrDefault();
        return Points.Where(p => string.IsNullOrWhiteSpace(p.BossName) && p.Teleport.HasValue && p.Teleport != start)
            .OrderBy(p => p.Teleport!.Value.DistanceTo(here ?? first.Position))
            .Select(p => p.Teleport).FirstOrDefault();
    }

    public static bool GroundLeg(Waypoint? from, Waypoint to, int layer) =>
        to.Layer == layer && to.Travel == Travel.Ground && to.Kind is not (WaypointKind.Takeoff or WaypointKind.Land)
        && (from == null || from.Layer == layer && from.Kind != WaypointKind.Takeoff && from.Travel == Travel.Ground);

    // A supervised flight starts at a measured origin. Timed vertical inputs must be explicit.
    public static bool LevelFlightLeg(Waypoint? from, Waypoint to, int layer) =>
        to.Layer == layer && to.Height is null &&
        (to.Kind == WaypointKind.Takeoff && to.Travel == Travel.Ground && from is null ||
         to.Kind is WaypointKind.Pass or WaypointKind.Stop && to.Travel == Travel.Air && to.Teleport is null &&
         from != null && from.Layer == layer && (from.Kind == WaypointKind.Takeoff || from.Travel == Travel.Air));

    public bool CanContinueMoving(int index)
    {
        if (index <= 0 || index >= Points.Length || (index + 1 == Points.Length && !Loop)) return false;
        var here = Points[index];
        var next = Points[(index + 1) % Points.Length];
        if (here.Kind != WaypointKind.Pass || here.Teleport != null || next.Teleport != null ||
            ((here.AltitudeSeconds != 0 || here.HoldTarget != null) && here.AltitudeMode == AltitudeMode.Stop) ||
            !(GroundLeg(here, next, Points[0].Layer) ||
              Flight && LevelFlightLeg(here, next, Points[0].Layer))) return false;
        return GentleBend(Points[index - 1].Position, here.Position, next.Position);
    }

    internal static bool GentleBend(WorldPoint from, WorldPoint here, WorldPoint to) =>
        Math.Abs(Geometry.Turn(Geometry.Bearing(from, here), Geometry.Bearing(here, to))) <= 32;

    public Route Checked(AtlasInfo atlas, bool editing = false)
    {
        if (MapId != atlas.Id || MapVersion != atlas.Version) throw new DataError("route.version");
        // A line of an unknown purpose, or a farm line that is not flown, is run by no task.
        if (FlightReference != null && (FlightReference != FlightSpeed.ReferencePanel || SpatialVersion != 1 ||
            Purpose != RoutePurpose.Patrol)) throw new DataError("route.flight");
        if (!RoutePurpose.Known(Purpose) || Purpose == RoutePurpose.FarmShiny && !Flight) throw new DataError("route.purpose");
        if (Points == null || (!editing && Points.Length == 0) || Points.Length > 4096)
            throw new DataError("route.pointCount");
        if (SpatialVersion != null && (SpatialVersion != 1 || !Flight || !editing && Points.Length < 2))
            throw new DataError("route.spatialVersion");
        bool mixed = Purpose == RoutePurpose.Mixed;
        if (mixed) MixedRoute.Check(this);
        else if (FarmVersion != null || FarmOrigin != null || V92Profile != null)
            throw new DataError("route.purpose");
        if (Defaults is { } d && (!mixed && SpatialVersion == null || !(d.Radius is >= .5 and <= 60) ||
            !new VerticalTarget(d.Tolerance, AboveGround: d.AboveGround).Valid))
            throw new DataError("route.verticalTarget");
        if (!editing && (string.IsNullOrWhiteSpace(Name) || Name.Length > 100))
            throw new DataError("route.name");
        if (FarmOptions is { MinimapScore: not (>= 0 and <= 1) }) throw new DataError("route.minimapScore");
        if (FarmOptions is { } preset && (preset.Axis != null && !BattleSequence.Valid(preset.Axis) ||
            preset.Delay < (mixed ? 0 : 180) || preset.Delay > 5000 || preset.DeathRetryCount is < 0 or > 2 || preset.Rounds is < 1 or > 999))
            throw new DataError("convert.axis");
        int planned = Points.Length;
        var points = new Waypoint[Points.Length];
        for (int i = 0; i < points.Length; i++)
        {
            var point = Points[i];
            if (point == null || !atlas.Contains(point.Position) ||
                (point.Teleport is { } anchor && !atlas.Contains(anchor)))
                throw new DataError("route.bounds");
            if (!mixed && (point.Actions != null || point.PointId != null || point.V92Options != null ||
                point.Station is { Search: not null } or { Combat: not null } or { ClosedSweep: true }))
                throw new DataError("route.purpose");
            if (point.DwellSeconds is { } dwell && (!mixed && (SpatialVersion == null || Purpose != RoutePurpose.Patrol) ||
                point.Kind != WaypointKind.Stop || i == 0 || !(dwell is >= 0 and <= 600)))
                throw new DataError("route.dwell");
            if (point.AutoHold && point.HoldTarget == null) throw new DataError("route.verticalTarget");
            if (point.HoldMeters is double amount && (FlightReference == null || point.HoldTarget != null ||
                !FlightSpeed.MatchesMeters(amount, point.AltitudeSeconds, point.AltitudeMode)))
                throw new DataError("route.verticalTarget");
            if (point.HoldTarget != null && (FlightReference == null || !point.HoldTarget.Valid ||
                i == Points.Length - 1 && point.AltitudeMode == AltitudeMode.Smooth))
                throw new DataError("route.verticalTarget");
            if (point.StationaryAltitude && !mixed && (SpatialVersion == null || Purpose != RoutePurpose.Patrol || i == 0))
                throw new DataError("route.verticalTarget");
            if (point.CalibrateGround && (!mixed && SpatialVersion == null || i == 0 ||
                point.Kind != WaypointKind.Stop || point.Travel != Travel.Air))
                throw new DataError("route.calibrateGround");
            if (SpatialVersion == null ? (mixed ? point.Vertical is { Valid: false } : point.Vertical != null) :
                FlightReference != null ?
                point.Vertical != null || point.Altitude != null || point.Height != null || point.StationaryAltitude ||
                point.CalibrateGround || !(point.Radius is >= .5 and <= 60) ||
                point.AltitudeMode is not (AltitudeMode.Stop or AltitudeMode.Smooth) :
                point.Altitude != null || point.AltitudeSeconds != 0 || point.AltitudeMode != AltitudeMode.Stop ||
                point.Height != null || point.Vertical is { Valid: false } ||
                (!editing && i > 0 && point.Vertical == null) || !(point.Radius is >= .5 and <= 60))
                throw new DataError("route.verticalTarget");
            if (point.Station is { } area)
            {
                area.Check(atlas, point.Position, mixed);
                if (area.Sweep != null && area.HasCircuit())
                    planned += area.ClosedSweep ? area.Sweep.Length * area.Laps + 2 : (area.Sweep.Length + 1) * area.Laps;
                if (planned > 4096) throw new DataError("farm.badZone");
            }
            if (point.Station is { } site &&
                (point.Kind != WaypointKind.Stop || !mixed && point.Travel != Travel.Ground ||
                site.Seconds < (mixed ? 0 : 1) || site.Seconds > 600
                || site.Soft is < 0 or > 500))
                throw new DataError("farm.zoneError");
            if (!double.IsFinite(point.AltitudeSeconds) || Math.Abs(point.AltitudeSeconds) > FlightSpeed.MaxReferenceSeconds ||
                (point.AltitudeSeconds != 0 && !Flight)) throw new DataError("route.flight");
            if (point.Altitude is { } altitude && (!double.IsFinite(altitude) || altitude < -2000 || altitude > 5000))
                throw new DataError("route.altitude");
            if (!editing && Flight && (Loop || !LevelFlightLeg(i > 0 ? points[i-1] : null, point, Points[0].Layer)))
                throw new DataError("route.flight");
            points[i] = point with
            {
                DirectGround = mixed && i > 0 && point.Travel == Travel.Ground && point.DirectGround,
                Radius = Math.Clamp(point.Radius, .5, 60),
                Interaction = (point.Interaction ?? "").Trim(),
                BossName = i == 0 && point.Travel == Travel.Ground && point.Teleport.HasValue
                    ? point.BossName?.Trim() : null,
                Layer = Math.Clamp(point.Layer, -128, 128)
            };
        }
        var fences = Lines(Fences, 3, atlas, editing);
        var roads = Lines(Roads, 2, atlas, editing);
        // Persist previewOnly as well: timed controllers must never interpret XYZ as level flight.
        return this with { Points = points, Fences = fences, Roads = roads, Name = Name?.Trim() ?? "",
            PreviewOnly = mixed || PreviewOnly || SpatialVersion != null };
    }

    private static WorldPoint[][] Lines(WorldPoint[][]? lines, int minCount, AtlasInfo atlas, bool editing)
    {
        if (lines == null) return [];
        if (lines.Length > 1024 || lines.Any(line => line == null ||
            (!editing && line.Length < minCount) || line.Any(p => !atlas.Contains(p))) ||
            lines.Sum(line => (long)line.Length) > 30000)
            throw new DataError("route.geometry");
        return lines.Where(line => line.Length >= minCount).ToArray();
    }
}

/// <summary>
/// What a stored line is for. An ordinary line states no purpose: it runs with the patrol and with the
/// farm task, which sets its stations on it. A line of the farm batch states its own purpose and runs
/// with that task only. Lines of different purposes are kept apart everywhere: each page lists its own.
/// <see cref="Accepts"/> is the single gate.
/// </summary>
public static class RoutePurpose
{
    public const string Patrol = "patrol", FarmShiny = "farm_shiny", Mixed = "farm_mixed";

    public static bool Known(string? purpose) => purpose is Patrol or FarmShiny or Mixed;

    public static string[] Named(Job job) => job.Plugin switch
    {
        FarmShiny => job.Lines ?? [],
        Patrol or "farm" => [job.RouteId],
        _ => []
    };

    /// <summary>Whether the task named by its plugin identifier may run this line.</summary>
    public static bool Accepts(Route route, string plugin) => plugin switch
    {
        Patrol => route.Purpose == Patrol,
        "farm" => route.Purpose == Patrol && !route.Flight,
        FarmShiny => route.Purpose == FarmShiny || MixedRoute.GroundStations(route) || route.Purpose == Mixed && MixedRoute.PreviewReason(route) == null,
        _ => false,
    };
}

/// <summary>
/// What a line contains, without the two fields that only identify the copy: its id and its revision.
/// Two lines with the same key are the same line.
/// </summary>
public sealed record RouteSummary(string Id, string Name, int Revision, RouteSource Source,
    int PointCount, string MapVersion, string MapId, bool Flight, bool PreviewOnly, bool ManualStart,
    string Purpose = RoutePurpose.Patrol, int? SpatialVersion = null, string? PreviewReason = null, PartySlots? LineParty = null,
    bool FarmStations = false, Waypoint? BossStart = null, bool HasRouteAxis = false);
public sealed record Leg(int From, int To, WorldPoint[] Path, bool Gap, int Layer, Travel Travel, bool Circuit = false);
public sealed record RoutePlan(Leg[] Legs, double Distance, FarmAction[][]? Steps = null, Leg[]? Circuits = null,
    int? HeightIssue = null);
