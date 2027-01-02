using System.Security.Cryptography;
using System.Text.Json;
using Apap.Core;
using Apap.Games.AzurPromilia.Vision;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia;

public sealed class GameLibrary
{
    public const string GameId = "azur-promilia";
    // Only resource lookup shares Simplified Chinese. Windows OCR uses the client locale.
    public static string ResourceLocale(string locale) => locale is "zh-TW" or "ja-JP" ? "zh-CN" : locale;
    public static bool Supported(string? id) => MapCatalog.Game.Find(id) != null;
    private string _localMap = "sprout-valley";
    private string SelectedFile => Path.Combine(_home, "maps", "selected.json");
    private string _atlasDirectory => Path.Combine(_home, "maps", _localMap);
    public string? PreferredRoute { get; private set; }
    private readonly string _home;
    private readonly string _content;
    private readonly string _routes;
    private readonly RecentLog _log;
    private readonly Action<Job> _validateJob;
    private readonly PageGraph _graph;
    private readonly string _locale;
    private readonly string _clientLocale;
    private bool AcceptsLocale(string locale) => locale == _locale || locale == _clientLocale;
    private readonly Version _version;
    private readonly Dictionary<string, (Route Route, RouteSource Source, string Path, string Hash)> _library = [];
    private readonly Dictionary<string, NavMeshPack?> _navMeshes = [];
    private string AtlasConfig => Path.Combine(_atlasDirectory, "active.json");
    internal sealed record LocalAtlas(AtlasInfo Data, string Image, string? PreferredRoute = null);

    public Workshop Workshop { get; }
    public AtlasInfo Atlas { get; private set; } = new();
    public string? MapPath { get; private set; }
    public string ModelsPath => Path.Combine(_home, "models");
    public string VisualRoot { get; private set; } = "";
    private readonly Lock _ocrProbe = new();
    private (string Root, OcrFiles Files, DateTime[] Stamps, bool Available)? _verifiedOcr;

    // Use the same override order as runtime. Never reload ONNX sessions on each dashboard poll.
    public bool OcrModelAvailable()
    {
        try
        {
            lock (_ocrProbe)
            {
                string visual = VisualRoot, bundled = Path.Combine(_content, "models");
                using var rules = ScreenRules.Load(visual, _clientLocale, loadPatterns: false);
                if (rules.Ocr is not { } files) return false;
                string[] roots = [Path.Combine(ModelsPath, _clientLocale), Path.Combine(ModelsPath, _locale), Path.Combine(bundled, _locale)];
                var stamps = roots.SelectMany(root => new[] { files.Detection, files.Recognition, files.Alphabet }
                    .Select(name => File.GetLastWriteTimeUtc(Path.Combine(root, name!)))).ToArray();
                if (_verifiedOcr is { } prior && prior.Root == visual && prior.Files == files &&
                    stamps.SequenceEqual(prior.Stamps)) return prior.Available;
                using var reader = LineReader.Open(ModelsPath, rules, bundled);
                _verifiedOcr = (visual, files, stamps, reader != null);
                return reader != null;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                                   or DllNotFoundException or TypeInitializationException or OpenCVException)
        {
            return false;
        }
    }

    public GameLibrary(string home, string contentRoot, Version version, string locale, RecentLog log,
        Action<Job> validateJob, Action<PackManifest> checkState)
    {
        _home = home;
        _clientLocale = locale;
        _locale = ResourceLocale(locale);
        _version = version;
        _content = Path.Combine(contentRoot, "games", GameId);
        _log = log;
        _validateJob = validateJob;
        _routes = Directory.CreateDirectory(Path.Combine(home, "routes")).FullName;
        if (File.Exists(SelectedFile))
        {
            try
            {
                var id = JsonFile.Read<string>(SelectedFile);
                if (Supported(id)) _localMap = id;
                else _log.Add("atlas.invalid");
            }
            catch (Exception e) when (e is JsonException or DataError or IOException) { _log.Add("atlas.invalid"); }
        }
        Directory.CreateDirectory(_atlasDirectory);
        _graph = new PageGraph(JsonFile.Read<PageSet>(Path.Combine(_content, "navigation.json")));
        foreach (var id in _graph.Rejected) _log.Add("nav.invalidEdge", id);
        Workshop = new Workshop(Path.Combine(home, "workshop"), GameId, version, _locale, (pack, path) =>
        {
            try { Inspect(pack, path); }
            catch (OpenCVException e) { throw new DataError("pack.manifest", e); }
        }, log, checkState, _clientLocale);
        Reload();
    }

    private readonly Dictionary<string, (AtlasInfo Atlas, KiboSite[] Nodes, KiboSite[] Bosses, Lazy<TerrainGrid?>? Terrain)> _relief = [];

    public GameAssets Assets() => Assets(Atlas, MapPath);

    private GameAssets Assets(AtlasInfo atlas, string? image)
    {
        if (!_relief.TryGetValue(atlas.Id, out var relief) || relief.Atlas != atlas)
        {
            string path = Path.Combine(_content, "kibo", "v1", $"relief-{atlas.Id}.json");
            relief = (atlas, [], [], null);
            try
            {
                if (File.Exists(path))
                {
                    var data = JsonFile.Read<ReliefData>(path);
                    relief.Nodes = (data.Teleports ?? []).Where(n => n is { Teleportable: true, Label.Length: > 0 }).ToArray();
                    // The bundled v1 relief files have no explicit map version.
                    if (data.MapId == atlas.Id && (data.MapVersion ?? "1") == atlas.Version &&
                        data.Width == atlas.Width && data.Height == atlas.Height)
                    {
                        if (AcceptsLocale("zh-CN"))
                            relief.Bosses = (data.BossStarts ?? []).Where(n => n is
                                { Kind: "boss", Teleportable: true, Label.Length: > 0, Landing: not null }).ToArray();
                        var mesh = NavMeshFor(atlas.Id);
                        if (data.Decimeters != null) relief.Terrain = new(() => TerrainGrid.Decode(atlas, data.Cols, data.Rows, data.Decimeters)
                            ?.WithSurface(atlas, mesh));
                    }
                }
            }
            catch (Exception e) when (e is DataError or JsonException or IOException or UnauthorizedAccessException)
            {
                _log.Add("atlas.invalid", Path.GetFileName(path));
            }
            _relief[atlas.Id] = relief;
        }
        return new(VisualRoot, ModelsPath, _graph, atlas, image, NavMeshFor(atlas.Id))
        {
            Teleports = relief.Nodes, BossStarts = relief.Bosses, Relief = relief.Terrain, TerrainCache = Path.Combine(_home, "cache", "localization"),
            BundledLocalization = Path.Combine(_content, "localization")
        };
    }

    // Read-only lookup for queued jobs. Switching the editor never changes a running job's imagery.
    public GameAssets AssetsFor(string id)
    {
        if (!Supported(id)) throw new DataError("atlas.invalid");
        if (id == Atlas.Id) return Assets();
        var dir = Path.Combine(_home, "maps", id);
        var path = Path.Combine(dir, "active.json");
        if (!File.Exists(path)) return Assets(new(Id: id, StandardBounds: true), null);
        var local = JsonFile.Read<LocalAtlas>(path);
        if (local.Data?.Id != id) throw new DataError("atlas.invalid");
        var image = PackFiles.ValidName(local.Image) ? Path.Combine(dir, local.Image) : null;
        if (!File.Exists(image)) image = null;
        return Assets(ReadLocalAtlas(local, image != null), image);
    }

    public NavMeshPack? NavMeshFor(string id)
    {
        if (!Supported(id)) return null;
        if (_navMeshes.TryGetValue(id, out var cached)) return cached;
        NavMeshPack? loaded = null;
        try { loaded = NavMeshPack.Bundled(Path.Combine(_content, "terrain"), id); }
        catch (Exception e) when (e is DataError or IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _log.Add("nav.meshInvalid", id);
        }
        _navMeshes[id] = loaded;
        return loaded;
    }

    public AtlasInfo[] Atlases() => MapCatalog.Game.Maps.Select(map =>
    {
        string id = map.Id;
        try { return AssetsFor(id).Atlas; }
        catch (Exception e) when (e is JsonException or DataError or IOException)
        {
            _log.Add("atlas.invalid", id);
            return new AtlasInfo(Id: id, StandardBounds: true);
        }
    }).ToArray();

    private static AtlasInfo ReadAtlas(string directory, string hash)
    {
        var data = JsonFile.Read<AtlasInfo>(Path.Combine(directory, "atlas.json"));
        return ValidateAtlas(data) with { Revision = hash, HasImage = true };
    }

    private static AtlasInfo ReadLocalAtlas(LocalAtlas local, bool hasImage)
    {
        var atlas = ValidateAtlas(local.Data);
        return atlas with { HasImage = hasImage,
            StandardBounds = StandardBounds(atlas, Path.GetFileNameWithoutExtension(local.Image), atlas.StandardBounds) };
    }

    // An imported image can have the standard dimensions and still be cropped or rotated.
    private static bool StandardBounds(AtlasInfo atlas, string? digest, bool downloaded = false)
    {
        var standard = new AtlasInfo(Id: atlas.Id);
        return atlas.Width == standard.Width && atlas.Height == standard.Height &&
            (downloaded || (digest != null && AtlasDownload.IsStandardPng(atlas.Id, digest)));
    }

    private static AtlasInfo ValidateAtlas(AtlasInfo data)
    {
        if (data == null || !Supported(data.Id) || data.Width is <= 0 or > 32768 || data.Height is <= 0 or > 32768
            || data.MetersPerPixel <= 0 || string.IsNullOrWhiteSpace(data.Version)) throw new DataError("atlas.invalid");
        return data;
    }

    private void Inspect(PackManifest manifest, string directory)
    {
        if (!string.IsNullOrWhiteSpace(manifest.MapId) && !Supported(manifest.MapId)) throw new DataError("route.version");
        switch (manifest.Type)
        {
            case "route":
                foreach (string name in manifest.Files.Keys)
                {
                    _ = CheckStored(JsonFile.Read<Route>(Path.Combine(directory, name)));
                }
                break;
            case "map":
                var data = ReadAtlas(directory, "");
                if (!string.IsNullOrEmpty(manifest.MapId) && manifest.MapId != data.Id)
                    throw new DataError("route.version");
                using (var image = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(directory, "atlas.png")), ImreadModes.Color))
                {
                    if (image.Width != data.Width || image.Height != data.Height) throw new DataError("atlas.invalid");
                }
                break;
            case "visual":
                using (var rules = ScreenRules.Load(Path.Combine(directory, "visual"), _locale))
                    if (rules.Pages.Length == 0) throw new DataError("pack.manifest");
                break;
            case "playlist":
                var jobs = JsonFile.Read<Job[]>(Path.Combine(directory, "playlist.json"));
                if (jobs.Length is 0 or > 256) throw new DataError("error.queue");
                foreach (var job in jobs) _validateJob(job);
                var packaged = manifest.Files.Keys.Where(f => f != "playlist.json").ToDictionary(
                    f => f, f => CheckStored(JsonFile.Read<Route>(Path.Combine(directory, f))));
                PlaylistRoutes.Map(jobs, id => packaged.GetValueOrDefault(id) ?? throw new DataError("route.missing"),
                    embeddedOnly: true);
                break;
        }
    }

    public Job[] Playlist(string id)
    {
        foreach (var (item, directory) in Workshop.Active("playlist"))
        {
            if (item.Manifest.Id != id) continue;
            var jobs = JsonFile.Read<Job[]>(Path.Combine(directory, "playlist.json"));
            return jobs.Select(j => PlaylistRoutes.Open(j, id)).ToArray();
        }
        throw new DataError("pack.missing");
    }

    public Job CheckPlaylistSource(Job job)
    {
        if (job.SourcePack is not { } source) return job;
        if (Workshop.PlaylistManifest(source) is not { } manifest) return job with { SourcePack = null };
        PlaylistRoutes.CheckVersion(job, manifest, Workshop.ActiveVersion(source.Id));
        return job;
    }

    public void SelectMap(string id)
    {
        if (!Supported(id)) throw new DataError("atlas.invalid");
        if (Workshop.Active("map").Any()) throw new DataError("atlas.workshop");
        if (id == _localMap) return;
        var previous = _localMap;
        try
        {
            _localMap = id;
            Directory.CreateDirectory(_atlasDirectory);
            Reload();
            if (File.Exists(AtlasConfig) && MapPath == null) throw new DataError("atlas.invalid");
            JsonFile.Save(SelectedFile, id);
        }
        catch
        {
            _localMap = previous;
            Reload();
            throw;
        }
    }

    public void Reload()
    {
        _navMeshes.Clear();
        PreferredRoute = null;
        Atlas = new(Id: _localMap, StandardBounds: true);
        MapPath = null;
        var selected = Workshop.Active("map").LastOrDefault();
        if (selected.Item != null)
        {
            var atlas = ReadAtlas(selected.Directory, selected.Item.Hash);
            Atlas = atlas with { StandardBounds = StandardBounds(atlas, selected.Item.Manifest.Files.GetValueOrDefault("atlas.png")) };
            MapPath = Path.Combine(selected.Directory, "atlas.png");
        }
        else if (File.Exists(AtlasConfig))
        {
            try
            {
                var local = JsonFile.Read<LocalAtlas>(AtlasConfig);
                if (local.Data?.Id != _localMap) throw new DataError("atlas.invalid");
                PreferredRoute = local.PreferredRoute;
                string? path = PackFiles.ValidName(local.Image) ? Path.Combine(_atlasDirectory, local.Image) : null;
                MapPath = File.Exists(path) ? path : null;
                Atlas = ReadLocalAtlas(local, MapPath != null);
            }
            catch (Exception e) when (e is JsonException or DataError or IOException)
            {
                MapPath = null;
                _log.Add("atlas.invalid");
            }
        }
        var visual = Workshop.Active("visual").LastOrDefault();
        VisualRoot = Path.Combine(visual.Item != null && _clientLocale != "ja-JP" ? visual.Directory : _content, "visual");
        _library.Clear();
        LoadRoutes(Path.Combine(_content, "routes"), RouteSource.Builtin, "builtin");
        foreach (var (pack, directory) in Workshop.Active("route").Concat(Workshop.Active("playlist")))
            LoadRoutes(Path.Combine(directory, "routes"), RouteSource.Workshop, "workshop-" + pack.Manifest.Id);
        LoadRoutes(_routes, RouteSource.Local, "");
        foreach (var atlas in Atlases().Where(item => item.HasImage))
        {
            string folder = Path.Combine(_home, "maps", atlas.Id);
            string file = Path.Combine(folder, $"departures.{_clientLocale}.json");
            if (!File.Exists(file)) file = Path.Combine(folder, $"departures.{_locale}.json");
            if (_locale == "zh-CN" && !File.Exists(file)) file = Path.Combine(folder, "departures.json");
            if (!File.Exists(file)) continue;
            try
            {
                var origins = JsonFile.Read<BossDepartures>(file);
                if (!AcceptsLocale(origins.Locale ?? "zh-CN")) continue;
                foreach (var (id, item) in _library.Where(kv => kv.Value.Source == RouteSource.Local).ToArray())
                    _library[id] = (origins.Resolve(item.Route, atlas), item.Source, item.Path, item.Hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DataError)
            {
                _log.Add("nav.departuresInvalid", atlas.Id);
            }
        }
        // Resolve historical boss landing coordinates before sampling the launch terrain.
        var maps = new Dictionary<string, GameAssets>();
        foreach (var (id, item) in _library.Where(pair => pair.Value.Route is
            { Flight: true, SpatialVersion: null, PreviewOnly: false }).ToArray())
        {
            var route = item.Route;
            try
            {
                if (!maps.TryGetValue(route.MapId, out var assets)) maps[route.MapId] = assets = AssetsFor(route.MapId);
                route = TeleportNode.Resolve(route, assets.Teleports.Select(site =>
                    TeleportNode.Project(site, assets.Atlas.MetersPerPixel)).ToArray());
                route = FlightMigration.Upgrade(route, assets.Atlas, assets.Terrain);
            }
            catch (Exception e) when (e is DataError or IOException or UnauthorizedAccessException or JsonException)
            {
                route = route with { MigrationError = e is DataError error ? error.Key : "atlas.invalid" };
            }
            _library[id] = (route, item.Source, item.Path, item.Hash);
        }
        foreach (var (id, item) in _library.Where(pair => pair.Value.Route.Purpose == RoutePurpose.FarmShiny).ToArray())
            _library[id] = (MixedRoute.Upgrade(item.Route), item.Source, item.Path, item.Hash);
        LeaveOutCoveredCopies();
    }

    private void CheckLocale(Route route)
    {
        if (!string.IsNullOrEmpty(route.Points[0].BossName) && !AcceptsLocale(route.ClientLocale))
            throw new DataError("pack.compatibility");
    }

    private Route CheckStored(Route route)
    {
        if (!Supported(route.MapId) || string.IsNullOrWhiteSpace(route.MapVersion)) throw new DataError("route.version");
        // Stored routes may target a different revision. Exact dimensions are checked when selected for use.
        var valid = route.Checked(new(route.MapId, route.MapVersion, 32768, 32768, 100));
        CheckLocale(valid);
        return valid;
    }

    // Two copies of one line are one line. They are one line when what they hold is the same, or when
    // they were made from one line, which is how a personal copy that was corrected still matches the copy
    // that ships with the program. A line made by hand has neither going for it and is one line with
    // another only by name. The personal copy is the one used: it is the copy the user can correct. The
    // shipped file stays where it is and is listed again as soon as the personal copy is gone.
    private void LeaveOutCoveredCopies()
    {
        var content = new HashSet<string>(StringComparer.Ordinal);
        var identity = new HashSet<(string Map, string Purpose, string Key)>();
        var names = new HashSet<(string Map, string Purpose, string Name)>();
        foreach (var (route, source, _, _) in _library.Values)
            if (source == RouteSource.Local && route.MigrationError == null)
            {
                content.Add(route.ContentKey());
                identity.Add((route.MapId, route.Purpose, route.Identity));
                names.Add((route.MapId, route.Purpose, route.Name));
            }
        if (names.Count == 0) return;
        foreach (var (route, source, _, _) in _library.Values.ToArray())
            if (source == RouteSource.Builtin && (content.Contains(route.ContentKey()) ||
                    identity.Contains((route.MapId, route.Purpose, route.Identity)) ||
                    names.Contains((route.MapId, route.Purpose, route.Name))))
            {
                _library.Remove(route.Id);
                _log.Add("route.covered", route.Name);
            }
    }

    private void LoadRoutes(string folder, RouteSource source, string prefix)
    {
        if (!Directory.Exists(folder)) return;
        foreach (string path in Directory.EnumerateFiles(folder, "*.json", SearchOption.AllDirectories))
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                using var stream = new MemoryStream(bytes, writable: false);
                var raw = source == RouteSource.Local ? RouteConversion.ReadLocal(stream) :
                    JsonSerializer.Deserialize<Route>(stream, JsonFile.Options) ?? throw new DataError("route.invalid");
                var digest = source == RouteSource.Local ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : "";
                var id = source == RouteSource.Local ? Path.GetFileNameWithoutExtension(path)
                    : PlaylistRoutes.PackageKey(prefix, Path.GetRelativePath(folder, path));
                if (!PackFiles.ValidName(Path.GetFileNameWithoutExtension(path))) throw new DataError("route.invalid");
                var route = CheckStored(raw);
                // Low20 v1.2.1 shares valley 02's old takeoff through the tree. Apply the
                // bundled detour in memory only while every original waypoint still matches.
                if (source == RouteSource.Workshop && prefix == "workshop-apap-low20-20261220" &&
                    route is { MapId: "sprout-valley", Id: "egg99-100-02", Revision: 2, Flight: true, SpatialVersion: null } &&
                    _library.TryGetValue(PlaylistRoutes.PackageKey("builtin", "sprout-valley/egg99-100-02.json"), out var bundled) &&
                    bundled.Route is { Revision: 3, Points: [var start, _, _, ..] } &&
                    route.MapVersion == bundled.Route.MapVersion && route.Points[0] == start &&
                    route.Points.Skip(1).SequenceEqual(bundled.Route.Points.Skip(3)))
                    route = route with { Points = [.. bundled.Route.Points] };
                route = route with { Id = id, BaseHash = null };
                if (!_library.TryAdd(id, (route, source, path, digest))) _log.Add("route.duplicate", raw.Name);
            }
            catch (Exception ex) when (ex is DataError or JsonException or IOException)
            {
                _log.Add("route.invalid", Path.GetFileName(path));
            }
        }
    }

    private sealed record ReliefData(string MapId, int Width, int Height, int Cols, int Rows,
        string? Decimeters, KiboSite[]? Teleports, string? MapVersion = null, KiboSite[]? BossStarts = null);

    public List<ConvertedLine> ConvertRoutes(string source, string fallbackMap, CancellationToken cancel = default, bool mixed = false) =>
        RouteConversion.Read(source, fallbackMap, id =>
        {
            var assets = AssetsFor(id);
            var atlas = assets.Atlas;
            var origins = _library.Values.Where(v => v.Source == RouteSource.Builtin && v.Route.MapId == id &&
                    v.Route.MapVersion == atlas.Version && AcceptsLocale(v.Route.ClientLocale))
                .Select(v => v.Route.Points[0]).Where(p => p.BossName != null && p.Teleport.HasValue).ToArray();
            var nodes = assets.Teleports;
            return new(atlas, origins, nodes.Select(n => new WorldPoint(n.X * atlas.MetersPerPixel,
                n.Y * atlas.MetersPerPixel)).ToArray(), assets.Terrain, nodes.Select(n => n.Label).ToArray(), assets.NavMesh);
        }, cancel, mixed);

    public RouteSummary[] Routes()
    {
        var maps = new Dictionary<string, GameAssets>();
        (string, TerrainGrid?) Terrain(string id)
        {
            if (!maps.TryGetValue(id, out var map)) maps[id] = map = AssetsFor(id);
            return (map.Atlas.Version, map.Terrain);
        }
        return _library.Values.OrderBy(x => x.Route.Name).Select(x =>
        {
            var route = x.Route;
            string? reason;
            try { reason = route.PreviewReason(() => Terrain(route.MapId)); }
            catch (DataError error) { reason = error.Key; }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            { reason = "atlas.invalid"; }
            return new RouteSummary(route.Id, route.Name, route.Revision, x.Source, route.Points.Length,
                route.MapVersion, route.MapId, route.Flight, reason != null, route.Flight && route.Points[0].Teleport == null,
                route.Purpose, route.SpatialVersion, reason, BattlePlan.LineParty(route), MixedRoute.GroundStations(route),
                route.Points[0] is { BossName.Length: > 0, Teleport: not null } start ? start : null,
                BattlePlan.HasRouteAxis(route));
        }).ToArray();
    }

    // Offline author discovery only. The installed library and its active map remain authoritative on start.
    public static object[] BundledPatrols(string gameContent)
    {
        string folder = Path.Combine(gameContent, "routes");
        var result = new List<object>();
        foreach (var map in MapCatalog.Game.Maps)
        {
            string directory = Path.Combine(folder, map.Id);
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            {
                var route = JsonFile.Read<Route>(file);
                if (route.MapId != map.Id || !RoutePurpose.Accepts(route, RoutePurpose.Patrol) ||
                    route.PreviewReason() != null || route.Points.Length == 0) continue;
                var start = route.Points[0];
                result.Add(new { routeId = PlaylistRoutes.PackageKey("builtin", Path.GetRelativePath(folder, file)),
                    mapId = map.Id, mapVersion = route.MapVersion, name = route.Name,
                    start = new { x = start.X, y = start.Y }, points = route.Points.Length, flight = route.Flight,
                    teleport = start.Teleport != null });
            }
        }
        return [.. result];
    }

    public Route Get(string id, bool editing = false)
    {
        if (!_library.TryGetValue(id, out var item)) throw new DataError("route.missing");
        return editing && item.Source == RouteSource.Local ? item.Route with { BaseHash = item.Hash } : item.Route;
    }

    private void CheckUnchanged(string path, string hash)
    {
        if (File.Exists(path) && hash == PackFiles.Digest(path)) return;
        Reload();
        throw new DataError("route.revision");
    }

    public Route ImportRoute(string file, string? plugin)
    {
        using var stream = File.OpenRead(file);
        return Save(RouteConversion.ReadLocal(stream), asCopy: true, plugin: plugin);
    }

    public Route Save(Route route, bool asCopy, string? plugin = null)
    {
        var assets = AssetsFor(route.MapId);
        var valid = route.Checked(assets.Atlas);
        if (valid.Flight && valid.SpatialVersion == null)
            valid = FlightMigration.Upgrade(valid, assets.Atlas, assets.Terrain);
        if (valid.Purpose == RoutePurpose.FarmShiny) valid = MixedRoute.Upgrade(valid);
        CheckLocale(valid);
        if (plugin != null && !RoutePurpose.Accepts(valid, plugin)) throw new DataError("route.purpose");
        bool existing = _library.TryGetValue(valid.Id ?? "", out var item);
        bool updating = existing && item.Source == RouteSource.Local && !asCopy;
        if (updating && (valid.Purpose == RoutePurpose.Mixed) != (item.Route.Purpose == RoutePurpose.Mixed))
            throw new DataError("route.purpose");
        if (updating) CheckUnchanged(item.Path, item.Hash);
        if (updating && (valid.Revision != item.Route.Revision || valid.BaseHash != item.Hash))
            throw new DataError("route.revision");
        if (!existing && !asCopy && !string.IsNullOrWhiteSpace(valid.Id)) throw new DataError("route.missing");
        string key = updating ? item.Route.Id : Guid.NewGuid().ToString("N");
        string name = valid.Name;
        if (!updating)
        {
            var names = _library.Values.Select(v => v.Route.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int i = 2; names.Contains(name); i++) name = valid.Name[..Math.Min(90, valid.Name.Length)] + $" ({i})";
        }
        var saved = valid with { Id = key, Name = name, BaseHash = null, Revision = updating ? item.Route.Revision + 1 : 1 };
        string path = updating ? item.Path : Path.Combine(_routes, key + ".json");
        JsonFile.Save(path, saved);
        _library[key] = (saved, RouteSource.Local, path, PackFiles.Digest(path));
        return Get(key, editing: true);
    }

    public void Delete(string id, string? baseHash)
    {
        if (!_library.TryGetValue(id, out var selected) || selected.Source != RouteSource.Local)
            throw new DataError("route.readOnly");
        CheckUnchanged(selected.Path, selected.Hash);
        if (selected.Hash != baseHash) throw new DataError("route.revision");
        var trash = Directory.CreateDirectory(Path.Combine(_home, "trash")).FullName;
        File.Move(selected.Path, Path.Combine(trash, Guid.NewGuid().ToString("N") + ".json"));
        _library.Remove(id);
    }

    public void Export(string id, string destination)
    {
        var route = Get(id);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(route, JsonFile.Options);
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var spec = new PackManifest("route-" + Convert.ToHexStringLower(SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(id)))[..24], $"1.0.{route.Revision}", route.Name, "local",
            "route", GameId, _version.ToString(3), route.MapId, new() { ["routes/path.json"] = digest }, route.ClientLocale);
        PackFiles.Archive(destination, spec, _ => new MemoryStream(bytes, false));
    }

    public void ExportPlaylist(Job[] jobs, string destination)
    {
        if (jobs.Length is 0 or > 256) throw new DataError("error.queue");
        var members = new Dictionary<string, byte[]>();
        var names = new Dictionary<string, string>();
        foreach (var job in jobs)
        {
            _validateJob(job);
            CheckPlaylistSource(job);
        }
        string map = PlaylistRoutes.Map(jobs, id => Get(id));
        string locale = "common";
        // Every line goes into the pack once, under a name of its own.
        string Bind(string id)
        {
            if (!names.TryGetValue(id, out string? file))
            {
                file = $"routes/{names.Count + 1:D3}.json";
                names.Add(id, file);
                var route = Get(id) with { Id = Path.GetFileNameWithoutExtension(file) };
                if (route.ClientLocale != "common") locale = route.ClientLocale;
                members.Add(file, JsonSerializer.SerializeToUtf8Bytes(route, JsonFile.Options));
            }
            return file;
        }
        var bound = jobs.Select(job => PlaylistRoutes.Bind(job, Bind)).ToArray();
        members.Add("playlist.json", JsonSerializer.SerializeToUtf8Bytes(bound, JsonFile.Options));
        var hashes = members.ToDictionary(p => p.Key, p => Convert.ToHexStringLower(SHA256.HashData(p.Value)));
        string title = Path.GetFileNameWithoutExtension(destination);
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { title, hashes }, JsonFile.Options));
        var spec = new PackManifest("playlist-" + Convert.ToHexStringLower(digest)[..24], "1.0.0", title,
            "local", "playlist", GameId, _version.ToString(3), map, hashes, locale);
        PackFiles.Validate(spec, GameId, _version, _locale, _clientLocale);
        PackFiles.Archive(destination, spec, name => new MemoryStream(members[name], false));
    }

    public AtlasInfo ImportMap(string path, double metersPerPixel, string version)
    {
        if (Workshop.Active("map").Any()) throw new DataError("atlas.workshop");
        var bytes = File.ReadAllBytes(path);
        using var image = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (image.Empty() || image.Width > 32768 || image.Height > 32768) throw new DataError("atlas.invalid");
        return StoreImage(_localMap, bytes, image, metersPerPixel, version);
    }

    public void InstallDownload(string id, byte[] png)
    {
        if (!Supported(id)) throw new DataError("atlas.invalid");
        if (Workshop.Active("map").Any()) throw new DataError("atlas.workshop");
        var defaults = new AtlasInfo(Id: id);
        StoreImage(id, png, null, defaults.MetersPerPixel, defaults.Version);
    }

    private AtlasInfo StoreImage(string id, byte[] bytes, Mat? image, double metersPerPixel, string version)
    {
        var directory = Directory.CreateDirectory(Path.Combine(_home, "maps", id)).FullName;
        string imageName = Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".png";
        string destination = Path.Combine(directory, imageName);
        if (image == null || !File.Exists(destination))
        {
            string temp = destination + "." + Guid.NewGuid().ToString("N");
            try
            {
                if (image == null || bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    File.WriteAllBytes(temp, bytes);
                else File.WriteAllBytes(temp, image.ToBytes(".png"));
                File.Move(temp, destination, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        var info = new AtlasInfo(Id: id, HasImage: true);
        if (image != null) info = info with { Width = image.Width, Height = image.Height };
        info = info with { StandardBounds = StandardBounds(info, Path.GetFileNameWithoutExtension(imageName), image == null) };
        return SaveAtlas(info, imageName, metersPerPixel, version);
    }

    public AtlasInfo Calibrate(double metersPerPixel, string version)
    {
        if (Workshop.Active("map").Any()) throw new DataError("atlas.workshop");
        return SaveAtlas(Atlas, Path.GetFileName(MapPath) ?? "", metersPerPixel, version);
    }

    private AtlasInfo SaveAtlas(AtlasInfo atlas, string filename, double metersPerPixel, string version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 64 || !(metersPerPixel > 0))
            throw new DataError("atlas.invalid");
        var info = atlas with { Version = version.Trim(), MetersPerPixel = Math.Clamp(metersPerPixel, .001, 100),
            Revision = Guid.NewGuid().ToString("N") };
        if (info.Id != _localMap)
        {
            var config = Path.Combine(_home, "maps", info.Id, "active.json");
            var preferred = File.Exists(config) ? JsonFile.Read<LocalAtlas>(config).PreferredRoute : null;
            JsonFile.Save(config, new LocalAtlas(info, filename, preferred));
            Reload();
            return info;
        }
        JsonFile.Save(AtlasConfig, new LocalAtlas(info, filename, PreferredRoute));
        Reload();
        return Atlas;
    }
}
