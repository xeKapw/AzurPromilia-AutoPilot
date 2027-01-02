using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.EggThief;
using Apap.Windows;
using System.Text.Json.Nodes;

namespace Apap.Desktop;

internal sealed record CombatDisplay(bool Enabled = false, bool Regions = true, bool Names = false, bool Unpaired = false);
internal sealed record OverlayOptions(bool Enabled = false, bool Mini = true, bool Large = true,
    bool Locked = true, bool Special = true, bool Egg = true, int Size = 320, int Range = 400,
    int Opacity = 95, int Icon = 32, int Left = 20, int Bottom = 20,
    string[]? MiniLayers = null, string[]? LargeLayers = null, string Species = "", bool HideCollected = true,
    bool Planned = true, bool Trail = true, bool? LargeSpecial = null, bool? LargeEgg = null,
    string[]? SpeciesSlots = null, bool ShowAllSpecies = true, string[]? TrackedLayers = null,
    string CaptureKey = "Alt+V", string CycleTargetKey = "Alt+O", string TargetMode = "special",
    CombatDisplay? Combat = null, string[]? CustomTargets = null, bool CustomMini = false, bool CustomLarge = false,
    string ToggleKey = "Alt+M", string[]? SusuRoutes = null, bool SusuDefaultsApplied = false,
    SusuSegmentSelection[]? SusuSegments = null, OverlayOptions? SusuProfile = null, bool IsSusuProfile = false)
{
    internal OverlayOptions WithSusuDefaults() => this with
    {
        Enabled = true, Mini = true, Large = true, Special = true, Egg = true, LargeSpecial = true, LargeEgg = true,
        TargetMode = "none", Size = 360, Range = 200, Opacity = 85, Icon = 32,
        Planned = true, Trail = true, Locked = true,
        MiniLayers = ["astraxiom", "wumi", "challenge", "kibo_puzzle", "repair", "altar_part", "other_play"],
        LargeLayers = [], IsSusuProfile = true
    };

    internal OverlayOptions WithSharedSettings(OverlayOptions source) => this with
    {
        ToggleKey = source.ToggleKey, CaptureKey = source.CaptureKey, CycleTargetKey = source.CycleTargetKey,
        Combat = source.Combat
    };

    internal OverlayOptions WithEditedView(OverlayOptions edited, SusuSegmentSelection[]? segments) =>
        (edited.IsSusuProfile ? WithSharedSettings(edited) : edited) with
        {
            SusuSegments = segments ?? SusuSegments,
            SusuProfile = edited.IsSusuProfile ? edited : SusuProfile?.WithSharedSettings(edited)
        };

    internal OverlayOptions LoadProfiles()
    {
        var normal = Normalize() with { SusuDefaultsApplied = false, IsSusuProfile = false };
        if (SusuProfile is { } saved)
            return normal with { SusuProfile = saved.Normalize().WithSharedSettings(normal) with
                { IsSusuProfile = true, SusuSegments = null, SusuProfile = null, SusuDefaultsApplied = false } };
        if (!SusuDefaultsApplied) return normal;

        // The previous preset overwrote these normal fields. Keep the saved view as the Susu profile.
        var defaults = new OverlayOptions();
        return normal with
        {
            SusuProfile = normal with { IsSusuProfile = true, SusuSegments = null },
            Enabled = defaults.Enabled, Mini = defaults.Mini, Large = defaults.Large,
            TargetMode = defaults.TargetMode, Size = defaults.Size, Range = defaults.Range, Opacity = defaults.Opacity, Icon = defaults.Icon,
            Locked = defaults.Locked, Planned = defaults.Planned, Trail = defaults.Trail,
            Special = defaults.Special, Egg = defaults.Egg, LargeSpecial = defaults.LargeSpecial, LargeEgg = defaults.LargeEgg,
            MiniLayers = defaults.MiniLayers, LargeLayers = defaults.LargeLayers
        };
    }

    internal OverlayOptions View(AtlasInfo atlas, SusuCatalog? catalog) =>
        SusuProfile is { } profile && atlas.StandardBounds && SusuSegments is { Length: > 0 } segments &&
        catalog?.Routes.Any(r => r.MapId == atlas.Id &&
            segments.Any(s => s.RouteId == r.Id && s.Segment >= 0 && s.Segment < r.SegmentCount)) == true ? profile : this;

    internal OverlayOptions ApplyPatch(JsonElement patch)
    {
        var merged = JsonSerializer.SerializeToNode(this with { SusuProfile = null, SusuSegments = null }, JsonFile.Options)!.AsObject();
        foreach (var field in patch.EnumerateObject()) merged[field.Name] = JsonNode.Parse(field.Value.GetRawText());
        return merged.Deserialize<OverlayOptions>(JsonFile.Options)! with { IsSusuProfile = IsSusuProfile };
    }

    internal bool ViewEnabled => Enabled || SusuSegments is { Length: > 0 } && SusuProfile?.Enabled == true;
    internal string[] Shortcuts => [ToggleKey, CaptureKey, CycleTargetKey];
    internal string[] ActiveShortcuts => ViewEnabled ? Shortcuts : [ToggleKey];

    public OverlayOptions Normalize() => this with { Size = Math.Clamp(Size, 160, 640), Range = Math.Clamp(Range, 100, 1200),
        Icon = Math.Clamp(Icon, 16, 48), Opacity = Math.Clamp(Opacity, 30, 100), Species = "", SpeciesSlots = WikiMap.Slots(SpeciesSlots),
        CustomTargets = OverlayPin.NormalizeTargets(CustomTargets),
        SusuRoutes = null,
        SusuSegments = (SusuSegments ?? SusuRoutes?.Select(id => new SusuSegmentSelection(id, 0)) ?? [])
            .Where(s => s.RouteId is { Length: > 0 and <= 64 } && s.Segment is >= 0 and < 20000).Distinct().Take(20000).ToArray(),
        TargetMode = TargetMode is "special" or "egg" or "both" or "custom" or "none" ? TargetMode : "special" };
}

// Keep a border around the visible square so movement normally only translates an immutable bitmap.
internal sealed class TerrainCache
{
    private GameAssets? _assets;
    private int _size, _range;
    private System.Windows.Media.Imaging.BitmapSource? _image;
    public WorldPoint Center { get; private set; }

    public System.Windows.Media.Imaging.BitmapSource? Read(AtlasTiles tiles, GameAssets assets, WorldPoint player, int range, int size)
    {
        int margin = size / 8;
        double step = (double)range / size;
        if (_image != null && ReferenceEquals(assets, _assets) && _size == size && _range == range &&
            Math.Max(Math.Abs(player.X - Center.X), Math.Abs(player.Y - Center.Y)) <= (margin - 1) * step)
        {
            tiles.TouchMiniMap(assets);
            return _image;
        }
        int edge = size + 2 * margin;
        _image = tiles.MiniMap(assets, player, step * edge, edge);
        Center = player;
        _size = size;
        _range = range;
        _assets = assets;
        return _image;
    }
}

internal sealed record OverlaySample(long Window, long Capture, int Width, int Height, PixelRect Content, CaptureMode Source,
    OverlayView View, System.Windows.Media.Imaging.BitmapSource? Terrain, OverlayPin[] Pins, OverlayOptions Options,
    RoutePlan? Plan = null, WorldPoint[]? Trail = null, WorldPoint? Target = null,
    IReadOnlyDictionary<string, System.Windows.Media.Imaging.BitmapSource>? Icons = null, WorldPoint? TerrainCenter = null,
    WorldPoint[]? CombatStops = null, OverlayPin[]? CapturePins = null, OverlayPin? Nearest = null, bool PreferTeleport = false,
    string MapId = "", long Gesture = 0, WorldPoint[]? RejoinAreas = null, HashSet<string>? WikiMarks = null,
    bool Japanese = false, (KiboMap Map, AtlasInfo Atlas, string? File)? Eggs = null,
    AtlasInfo? Atlas = null, SusuLayer? Susu = null);

internal sealed partial class Workbench
{
    private volatile GameDisplaySize? _idleSize;
    private long _nextSizeCheck;

    private void MeasureIdleClient()
    {
        if (_cloud != null || _local.Status.State != "device.idle")
        {
            _idleSize = null;
            _nextSizeCheck = 0;
            return;
        }
        if (Environment.TickCount64 < _nextSizeCheck) return;
        _nextSizeCheck = Environment.TickCount64 + 3000;
        _idleSize = OverlayWindow.IdleClientSize(_settings.Device);
    }

    private readonly CancellationTokenSource _overlayStop = new();
    private Task _overlayTask = Task.CompletedTask;
    private volatile OverlayOptions _overlayOptions = new();
    private sealed record OverlayMapObservation(GameLibrary Library, long Capture, AtlasInfo Atlas);
    private volatile OverlayMapObservation? _overlayRegion;
    private int _overlayAtlasRevision;
    private volatile OverlaySample? _sample;
    private readonly SemaphoreSlim _overlayWake = new(0, 1);
    private readonly object _mapGate = new();
    private long _gestureUntil;
    internal long GestureUntil => Volatile.Read(ref _gestureUntil);

    internal void MapMoved(bool dragging)
    {
        long until = dragging ? long.MaxValue : Environment.TickCount64 + OverlayStillness.DebounceMs;
        lock (_mapGate)
        {
            long previous = Interlocked.Exchange(ref _gestureUntil, until);
            if (dragging || previous <= Environment.TickCount64 || previous == long.MaxValue)
            {
                _device.SetOverlayInterval(dragging ? 400 : 60);
                if (_overlayWake.CurrentCount == 0) _overlayWake.Release();
            }
        }
    }
    private volatile string _overlayStatus = "";
    private string OverlayFile => Path.Combine(_root, "map-overlay.json");
    private bool ManualOverlay => !CodexActive && (!_engine.Active || _engine.ActivePlugin == "explore");
    private AtlasInfo OverlayAtlas
    {
        get
        {
            var library = _library;
            return _overlayRegion is { } region && region.Library == library && region.Capture == Capture
                ? region.Atlas : library.Atlas;
        }
    }
    internal OverlayOptions DisplayOptions => DisplayOverlay(_overlayOptions);
    private OverlayOptions DisplayOverlay(OverlayOptions options) =>
        ManualOverlay ? options.View(OverlayAtlas, _susu) : options;
    internal CommunityLayer[] CommunityLayers => _communityLayers;
    internal OverlaySample? Sample => _sample;
    internal long Capture => _device.Status.CaptureId;
    internal bool Automating => _engine.Active || CodexActive;
    private static bool UsesRouteOverlay(string? plugin) => plugin is "patrol" or "farm_shiny" or "daily-chests";
    private static WorldPoint[]? ReturnAreas(RunView run) => run.State == RunState.Paused &&
        run.Live.Status.StartsWith("nav.returnManual", StringComparison.Ordinal) &&
        run.Live.RejoinAreas is { Length: > 0 } areas ? areas : null;
    internal bool Patrolling => UsesRouteOverlay(_engine.ActivePlugin);
    private string WikiFile => Path.Combine(_root, "cache", "wiki-map.json");
    private volatile WikiMap? _wiki;
    internal string[] SpeciesNames() => _wiki?.SpeciesNames() ?? [];
    private int _downloadingWiki;

    private Discovery[] EffectiveScans(DiscoverySnapshot snapshot, Discovery[] rows,
        (KiboMap Map, AtlasInfo Atlas, string? File) eggs)
    {
        if (eggs.File == null) return rows;
        EggResult[] history;
        lock (_eggLock) history = _eggHistory.GetValueOrDefault(eggs.File) ?? [];
        return EggTargets.Effective(snapshot, rows, history, eggs.Map, eggs.Atlas);
    }

    internal bool CollectPin(OverlayPin pin, OverlaySample sample, bool toggle = false)
    {
        lock (_control)
        {
            if (sample.Japanese != IsJapanese) return false;
            if (pin.Scan is { } scan)
            {
                if (sample.Eggs is not { } eggs || scan.MapId != sample.MapId) return false;
                var snapshot = Discoveries();
                var row = snapshot.Rows.FirstOrDefault(d => d.Id == scan.Id && d.MapId == scan.MapId);
                return row != null && pin.ReviewChange(EffectiveScans(snapshot, [row], eggs)[0], toggle) is { } change &&
                    _journal.ReviewDiscovery(scan.Id, scan.MapId, change);
            }
            if (pin.Wiki == null) return false;
            var active = Collected;
            if (sample.WikiMarks != active || active.Contains(pin.Wiki.Id) != pin.Done) return false;
            if (pin.Done) SaveWikiMarks(active, [pin.Wiki.Id]);
            else SaveWikiMarks(active, [], pin.Wiki.Id);
            if (_customUndo?.Pin.Wiki?.Id == pin.Wiki.Id) _customUndo = null;
            return true;
        }
    }

    private (OverlayPin Pin, long PressedAt, long Capture, string Map, bool Susu)? _customUndo;

    private void MarkCustom(OverlaySample sample, WorldPoint player, long pressedAt)
    {
        var last = _customUndo;
        if (last?.Capture != sample.Capture || last?.Map != sample.MapId || last?.Susu != sample.Options.IsSusuProfile) last = null;
        var pin = OverlayPin.CustomMark(sample.Nearest, last?.Pin, pressedAt - (last?.PressedAt ?? pressedAt),
            sample.View.Player!.Value, player);
        if (pin == null) return;
        // A second press can precede the first redraw; undo refers to the confirmed mark.
        if (CollectPin(pin, pin.Done ? sample with { WikiMarks = Collected } : sample))
            _customUndo = pin.Done ? null : (pin, pressedAt, sample.Capture, sample.MapId, sample.Options.IsSusuProfile);
    }

    private void OverlayShortcut(int action, long capture)
    {
        long pressedAt = Environment.TickCount64;
        var sample = _sample;
        _ = Task.Run(() =>
        {
            try
            {
                lock (_control)
                {
                    if (_closed || _child) return;
                    var options = DisplayOptions;
                    if (action == 0)
                    {
                        if (GameDevice.IsGameForeground(_settings.Device))
                            SaveOverlay(options with { Enabled = !options.Enabled });
                        return;
                    }
                    if (sample?.Capture != capture ||
                        sample.View is not { Large: false, Player: not null, Located: true, Dim: false }) return;
                    var state = _device.Status;
                    var current = _sample;
                    if (!options.Enabled || !state.Foreground || state.CaptureId != capture ||
                        current?.Capture != capture || current.MapId != sample.MapId || sample.Japanese != IsJapanese ||
                        current.View is not { Large: false, Player: not null, Located: true, Dim: false }) return;
                    if (action == 2) SaveOverlay(options with { TargetMode = OverlayPin.NextMode(options.TargetMode,
                        options.CustomTargets?.Any(t => t.Length > 0) == true) });
                    else if (current.Options != options || sample.Options != current.Options) return;
                    else if (current.Options.TargetMode == "custom") MarkCustom(sample, current.View.Player.Value, pressedAt);
                    else if (OverlayPin.Nearest(current.CapturePins ?? [], current.View.Player.Value, maxMeters: 75) is { Scan: not null } pin)
                        CollectPin(pin, current, toggle: true);
                }
            }
            catch (Exception error) { NoteFault(error); }
        });
    }

    private async Task UpdateWiki(CancellationToken cancel)
    {
        if (Interlocked.Exchange(ref _downloadingWiki, 1) != 0) throw new DataError("atlas.busy");
        try
        {
            var map = await WikiDownload.Fetch(cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            JsonFile.Save(WikiFile, map);
            lock (_control)
            {
                _wiki = map;
                RefreshWikiMarks(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
        }
        catch (Exception e) when (!cancel.IsCancellationRequested)
        {
            NoteFault(e);
            throw new DataError("hud.downloadError", e);
        }
        finally { Interlocked.Exchange(ref _downloadingWiki, 0); }
    }

    private static Dictionary<string, System.Windows.Media.Imaging.BitmapSource>? DecodeIcons(WikiMap map)
    {
        if (map.Icons == null) return null;
        var icons = new Dictionary<string, System.Windows.Media.Imaging.BitmapSource>();
        foreach (var (key, bytes) in map.Icons)
        {
            using var mat = OpenCvSharp.Cv2.ImDecode(bytes, OpenCvSharp.ImreadModes.Unchanged);
            if (mat.Empty() || mat.Width > 512 || mat.Height > 512 || mat.Channels() is not (3 or 4)) continue;
            int stride = (int)mat.Step();
            var image = System.Windows.Media.Imaging.BitmapSource.Create(mat.Width, mat.Height, 96, 96,
                mat.Channels() == 4 ? System.Windows.Media.PixelFormats.Bgra32 : System.Windows.Media.PixelFormats.Bgr24,
                null, mat.Data, stride * mat.Height, stride);
            image.Freeze();
            icons.Add(key, image);
        }
        return icons;
    }

    private void BindIdle()
    {
        var settings = _settings;
        var options = _overlayOptions;
        bool overlayCapture = options.ViewEnabled || options.Combat?.Enabled == true;
        if (!_previewRequested && !overlayCapture && ChildGame is { } game)
        {
            _local.SetOverlayInterval(500);
            _device.Configure(settings.Device with
            {
                WindowId = game.WindowId, ProcessName = Path.GetFileNameWithoutExtension(game.Path)
            }, previewOnly: true, overlayOnly: true);
            return;
        }
        _device.Configure(overlayCapture || _previewRequested ? settings.Device : new DeviceOptions(StopKey: settings.Device.StopKey),
            previewOnly: _previewRequested && !overlayCapture,
            overlayOnly: !_previewRequested && !Automating && options.ViewEnabled && options.Combat?.Enabled != true);
    }

    private void LoadOverlay()
    {
        try
        {
            if (File.Exists(WikiFile)) _wiki = JsonFile.Read<WikiMap>(WikiFile);
        }
        catch (Exception e) when (e is IOException or DataError or JsonException or UnauthorizedAccessException or OpenCvSharp.OpenCVException) { NoteFault(e); }
        LoadWikiMarks();
        LoadSusu();
        if (_child) { BindIdle(); return; }
        try
        {
            if (File.Exists(OverlayFile))
            {
                var saved = JsonFile.Read<OverlayOptions>(OverlayFile);
                if (saved.SpeciesSlots == null && !string.IsNullOrWhiteSpace(saved.Species))
                {
                    var names = WikiMap.Suggestions(SpeciesNames(), saved.Species, []).Take(WikiMap.SlotCount).ToArray();
                    saved = saved with { ShowAllSpecies = false, SpeciesSlots = names.Length > 0 ? names : [saved.Species] };
                }
                _overlayOptions = saved.LoadProfiles();
            }
            GameDevice.CheckShortcuts(_overlayOptions.Shortcuts, _settings.Device.StopKey);
            _device.ConfigureShortcuts(_overlayOptions.ActiveShortcuts, OverlayShortcut);
        }
        catch (Exception e) when (e is IOException or DataError or JsonException or UnauthorizedAccessException) { NoteFault(e); }
        BindIdle();
        if (_overlayOptions.ViewEnabled) _overlayTask = Task.Run(ObserveOverlay);
        if (_overlayOptions.Combat?.Enabled == true) _combatTask = Task.Run(ObserveCombat);
    }

    internal void EditOverlay(bool susu, Func<OverlayOptions, OverlayOptions> edit, bool reset = false)
    {
        lock (_control)
        {
            var prior = susu ? _overlayOptions.SusuProfile ?? throw new DataError("susu.reload") : _overlayOptions;
            SaveOverlay(edit(prior), reset);
        }
    }

    internal void SaveOverlay(OverlayOptions options, bool reset = false, Pixel? offset = null, CombatDisplay? combat = null,
        SusuSegmentSelection[]? susuSegments = null)
    {
        if (_child) throw new DataError("session.guard.overlay");
        lock (_control)
        {
            if (_closed) return;
            var old = _overlayOptions;
            bool susu = options.IsSusuProfile && (old.SusuProfile != null || susuSegments != null);
            var prior = susu ? old.SusuProfile ?? old : old;
            if (offset.HasValue || combat != null) options = prior;
            var edited = options.Normalize() with { Left = reset ? 20 : offset?.X ?? prior.Left,
                Bottom = reset ? 20 : offset?.Y ?? prior.Bottom, Combat = combat ?? old.Combat,
                IsSusuProfile = susu, SusuSegments = null, SusuProfile = null, SusuDefaultsApplied = false };
            var next = old.WithEditedView(edited, susuSegments);
            GameDevice.CheckShortcuts(next.Shortcuts, _settings.Device.StopKey);
            JsonFile.Save(OverlayFile, next);
            if (!edited.Enabled || edited.TargetMode != "custom" || !(prior.CustomTargets ?? []).SequenceEqual(edited.CustomTargets ?? []))
                _customUndo = null;
            _overlayOptions = next;
            _device.ConfigureShortcuts(next.ActiveShortcuts, OverlayShortcut);
            if (!Automating) BindIdle();
            if (next.ViewEnabled && _overlayTask.IsCompleted) _overlayTask = Task.Run(ObserveOverlay);
            else if (!_overlayTask.IsCompleted)
                lock (_mapGate) if (_overlayWake.CurrentCount == 0) _overlayWake.Release();
            if (next.Combat?.Enabled == true && _combatTask.IsCompleted) _combatTask = Task.Run(ObserveCombat);
        }
    }

    private static bool SameLayers(OverlayOptions a, OverlayOptions b, bool large) =>
        ReferenceEquals(a, b) || a.TargetMode == b.TargetMode && a.CustomTargets == b.CustomTargets &&
        (large ? a.CustomLarge == b.CustomLarge : a.CustomMini == b.CustomMini) &&
        a.TrackedLayers == b.TrackedLayers && a.ShowAllSpecies == b.ShowAllSpecies && a.SpeciesSlots == b.SpeciesSlots && a.HideCollected == b.HideCollected &&
        (large ? (a.LargeEgg ?? a.Egg) == (b.LargeEgg ?? b.Egg) && (a.LargeSpecial ?? a.Special) == (b.LargeSpecial ?? b.Special) &&
            a.LargeLayers == b.LargeLayers : a.Egg == b.Egg && a.Special == b.Special && a.MiniLayers == b.MiniLayers);

    private async Task ObserveOverlay()
    {
        var token = _overlayStop.Token;
        OverlayReader? reader = null;
        GameAssets? assets = null;
        int atlasRevision = -1;
        SusuLayer? susu = null;
        Settings? settings = null;
        long sequence = -1, capture = -1, revision = -1;
        OverlayPin[] pins = [];
        OverlayPin[] capturePins = [];
        Dictionary<string, KiboMap> eggMaps = [];
        string? eggFile = null;
        string? pinRegion = null;
        DateTime pinDay = default;
        WikiMap? lastMap = null;
        WikiMap? decoded = null;
        Dictionary<string, System.Windows.Media.Imaging.BitmapSource>? icons = null;
        HashSet<string>? lastDone = null;
        bool wasLarge = false;
        bool wasPatrol = false;
        RunState lastState = default;
        var trail = new PatrolTrail();
        var terrainCache = new TerrainCache();
        Route? planned = null;
        RoutePlan? plan = null;
        WorldPoint[]? combatStops = null;
        OverlaySource? pinSource = null;
        string? lastLine = null;
        ChestDisplay? lastChest = null;
        long lastRun = -1, lastCount = -1, lastPose = -1;
        OverlayView? view = null;
        OverlayOptions? prior = null;
        (bool Mini, bool Large) lastReadViews = default;
        int delay = 0;
        long handledGesture = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (delay != 0) await _overlayWake.WaitAsync(delay, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var profiles = _overlayOptions;
                var catalog = _susu;
                var selection = profiles.SusuSegments;
                bool manual = ManualOverlay;
                var options = manual ? profiles.View(OverlayAtlas, catalog) : profiles;
                // Keep locating the map if either profile could become active on the next region.
                bool trackRegion = manual && profiles.SusuProfile != null && catalog != null &&
                    selection is { Length: > 0 } && profiles.ViewEnabled;
                bool observing = options.Enabled || trackRegion;
                delay = options.Enabled ? 120 : profiles.ViewEnabled ? 400 : Timeout.Infinite;
                try
                {
                    var state = _device.Status;
                    long gesture = GestureUntil;
                    if (options.Enabled && options.Large && state.Foreground && !Automating && gesture > Environment.TickCount64)
                    {
                        delay = (int)Math.Clamp(gesture - Environment.TickCount64, 1, 400);
                        continue;
                    }
                    if (gesture != handledGesture)
                    {
                        handledGesture = gesture;
                        reader?.ResetPose();
                        sequence = -1;
                    }
                    using var frame = observing && state.Foreground ? _device.Acquire() : null;
                    if (!observing || !state.Foreground || frame == null ||
                        frame.CaptureId != state.CaptureId)
                    {
                        _sample = null;
                        _device.SetOverlayInterval(observing && !state.Foreground ? 400 : 0);
                        reader?.ResetPose();
                        if (!options.Enabled) _overlayStatus = "";
                        else if (!(options.Mini || options.Large)) _overlayStatus = "hud.none";
                        else if (!state.Foreground && _overlayStatus is not ("hud.error" or "atlas.required")) _overlayStatus = "hud.wait";
                        sequence = -1;
                        if (!observing && (reader != null || assets != null))
                        {
                            reader?.Dispose(); reader = null;
                            decoded = null; icons = null; lastCount = -1;
                            terrainCache = new();
                            pins = []; capturePins = []; view = null; assets = null; lastMap = null; lastDone = null;
                            planned = null; plan = null; combatStops = null; trail = new();
                        }
                        continue;
                    }
                    // WindowPrint can deliver a pending frame from before the last gesture.
                    if (options.Large && !Automating && !OverlayStillness.FreshAfterGesture(frame.CapturedMs, gesture))
                    {
                        delay = Environment.TickCount64 - gesture < 500 ? 60 : 350;
                        lock (_mapGate) if (gesture == GestureUntil) _device.SetOverlayInterval(delay);
                        continue;
                    }
                    var run = _engine.View(includeQueue: false, includeTrack: options.Trail && Patrolling,
                        knownCount: lastCount, knownRun: lastRun);
                    var library = _library;
                    bool japanese = IsJapanese;
                    bool active = run.State is RunState.Running or RunState.Paused;
                    bool shiny = active && run.Plugin == "farm_shiny";
                    bool patrol = active && UsesRouteOverlay(run.Plugin);
                    var areas = patrol ? ReturnAreas(run) : null;
                    bool daily = active && run.Plugin == "daily-chests";
                    var chest = daily && _chestDisplay is { } current && current.Id == run.RouteId &&
                        current.RunId == run.RunId ? current : null;
                    bool scanning = active && run.Plugin == "explore" && _exploration?.Options.Scan == true;
                    var source = shiny ? OverlaySource.Shiny : patrol || scanning ? OverlaySource.Patrol : OverlaySource.Both;
                    var line = shiny ? run.Live.ActiveLine ?? run.RouteId : run.RouteId;
                    var id = daily ? chest?.Map : active ? _runMaps.GetValueOrDefault(line) : null;
                    if (patrol != wasPatrol || lastLine != line || lastRun != run.RunId || !ReferenceEquals(lastChest, chest))
                    {
                        revision = -1;
                        lastChest = chest;
                        reader?.ResetPose();
                        lastLine = line;
                        trail = new();
                        wasPatrol = patrol;
                        _sample = null;
                        sequence = -1;
                    }
                    if (patrol && !options.Mini)
                    {
                        _sample = null;
                        _overlayStatus = "hud.suspended";
                        continue;
                    }
                    var route = daily ? chest?.Segment : patrol ? _patrolRoutes.GetValueOrDefault(line) : null;
                    if (string.IsNullOrEmpty(id)) id = library.Atlas.Id;
                    int currentAtlasRevision = Volatile.Read(ref _overlayAtlasRevision);
                    if (reader == null || atlasRevision != currentAtlasRevision || settings != _settings || capture != frame.CaptureId || assets?.Atlas.Id != id ||
                        (library.Atlas.Id == id && (library.Atlas != assets.Atlas || library.MapPath != assets.MapPath)))
                    {
                        _sample = null;
                        reader?.Dispose(); reader = null;
                        settings = _settings;
                        await _changes.WaitAsync(token).ConfigureAwait(false);
                        GameAssets? other = null;
                        try
                        {
                            if (library != _library || japanese != IsJapanese) continue;
                            assets = library.AssetsFor(id);
                            try { other = library.AssetsFor(id == "felis" ? "sprout-valley" : "felis"); }
                            catch (Exception e) when (e is DataError or IOException or JsonException or UnauthorizedAccessException) { NoteFault(e); }
                            // Load once with the reader; pin invalidation must only consult memory.
                            DiscoveryReceipts(japanese, out eggFile);
                            eggMaps.Clear();
                            eggMaps[id] = KiboCatalog(id);
                            if (other != null) eggMaps[other.Atlas.Id] = KiboCatalog(other.Atlas.Id);
                        }
                        finally { _changes.Release(); }
                        reader = new(assets, settings, GameDevice.ReadTextAsync, other);
                        reader.RegionChanging += () => _sample = null;
                        capture = frame.CaptureId;
                        atlasRevision = currentAtlasRevision;
                        sequence = revision = -1;
                    }
                    var map = _wiki;
                    if (map != null && !ReferenceEquals(decoded, map))
                    {
                        icons = DecodeIcons(map);
                        decoded = map;
                    }
                    var done = Collected;
                    var scanDay = DiscoverySnapshot.ScanDay(DateTimeOffset.Now);
                    var readViews = (Mini: options.Mini || trackRegion, Large: !patrol && (trackRegion
                        ? profiles is { Enabled: true, Large: true } || profiles.SusuProfile is { Enabled: true, Large: true }
                        : options.Large));
                    bool read = sequence != frame.Sequence || reader.NeedsUpdate || readViews != lastReadViews ||
                        (patrol || scanning) && view?.Player != null && Environment.TickCount64 - run.Live.PoseMs >= (view.Dim ? 1000 : 500) ||
                        lastState != run.State || lastRun != run.RunId || lastPose != run.Live.PoseMs || lastCount != run.MeasuredCount;
                    if (read)
                    {
                        // During manual return the task no longer updates its position. Use the
                        // normal read-only mini-map locator while the player looks for a pad.
                        view = await reader.Read(frame, active && areas == null ? run.Live : null,
                            readViews.Mini, readViews.Large, token, (patrol && areas == null) || scanning && run.Live.Page == "ap.world").ConfigureAwait(false);
                        lastReadViews = readViews;
                        sequence = frame.Sequence;
                        lastState = run.State;
                        lastRun = run.RunId;
                        lastPose = run.Live.PoseMs;
                    }
                    bool large = view?.Large == true;
                    var display = reader.DisplayAssets;
                    if (read && view is { Player: not null, Located: true } or { Large: true })
                    {
                        if (library != _library || frame.CaptureId != Capture) continue;
                        var region = _overlayRegion;
                        if (region?.Library != library || region.Capture != capture || region.Atlas != display.Atlas)
                            _overlayRegion = new(library, capture, display.Atlas);
                        if (manual) options = profiles.View(display.Atlas, catalog);
                    }
                    delay = large ? (reader.Settling ? 80 : 350) : route != null ? 65 : view?.Player != null ? 85 : 150;
                    bool hidden = !options.Enabled || !large && !options.Mini;
                    lock (_mapGate)
                    {
                        if (gesture != GestureUntil) continue;
                        _device.SetOverlayInterval(hidden ? 250 : large ? (reader.Settling ? 60 : 320) : 0);
                    }
                    if (hidden)
                    {
                        _sample = null;
                        _overlayStatus = options.Enabled ? options.Large ? "hud.wait" : "hud.none" : "";
                        lastCount = run.MeasuredCount;
                        delay = 250;
                        continue;
                    }
                    long currentRevision = DiscoveryRevision;
                    if (large || !manual || CodexActive || !display.Atlas.StandardBounds || catalog == null || selection is not { Length: > 0 }) susu = null;
                    else if (susu == null || susu.Catalog != catalog || susu.Selection != selection || susu.Atlas != display.Atlas)
                        susu = new(catalog, display.Atlas, selection);
                    if (!read && pinSource == source && pinDay == scanDay && revision == currentRevision && prior == options &&
                        lastMap == map && lastDone == done && _sample?.Susu == susu) continue;
                    var receiptScope = (eggMaps[display.Atlas.Id], display.Atlas, eggFile);
                    if (pinSource != source || pinDay != scanDay || pinRegion != display.Atlas.Id || prior == null || !SameLayers(prior, options, large) ||
                        revision != currentRevision || lastMap != map || lastDone != done || wasLarge != large)
                    {
                        revision = currentRevision;
                        var discoveries = Discoveries();
                        var rows = discoveries.OverlayPins(display.Atlas, true, true, scanDay, source, includeCaught: true);
                        rows = EffectiveScans(discoveries, rows, receiptScope);
                        capturePins = rows.Select(d => new OverlayPin(d.Position, d.Kind, d, Done: d.Review == "caught")).ToArray();
                        bool eggs = large ? options.LargeEgg ?? options.Egg : options.Egg;
                        bool special = large ? options.LargeSpecial ?? options.Special : options.Special;
                        IEnumerable<OverlayPin> scans = capturePins;
                        if (active && run.Plugin == "patrol" && run.RunId > 0)
                            scans = scans.Concat(discoveries.PatrolPreviews(display.Atlas, scanDay, run.RunId));
                        var extra = options.TargetMode == "custom" && (large ? options.CustomLarge : options.CustomMini)
                            ? options.CustomTargets ?? [] : [];
                        if (!large && options.TargetMode == "custom")
                            capturePins = OverlayPin.CustomPins(capturePins, map, display.Atlas, options.CustomTargets ?? [], done);
                        var layers = (large ? options.LargeLayers : options.MiniLayers) ?? [];
                        var resources = map?.Select(display.Atlas, layers, options.ShowAllSpecies ? null : options.SpeciesSlots ?? [], done, options.HideCollected, extra)
                            .Where(p => icons?.ContainsKey(WikiMap.Icon(p.Layer)) == true) ?? [];
                        pins = [.. scans.Where(p => !p.Done && ((p.Egg ? eggs : special) || extra.Contains(p.Layer))),
                            .. resources.Select(p => new OverlayPin(p.Position(display.Atlas), p.Layer, null, p, done.Contains(p.Id)))];
                        pinRegion = display.Atlas.Id;
                        pinSource = source;
                        pinDay = scanDay;
                        lastMap = map;
                        lastDone = done;
                        wasLarge = large;
                    }
                    prior = options;
                    var previous = _sample;
                    var terrain = view?.Player is not { } center ? null :
                        terrainCache.Read(_tiles, display, center, options.Range, options.Size);
                    if (planned != route)
                    {
                        planned = null;
                        plan = null;
                        combatStops = null;
                    }
                    bool show = route != null && view?.Player != null;
                    if (show && options.Planned && planned == null)
                    {
                        planned = route;
                        if (shiny || daily)
                        {
                            WorldPoint[] points = [.. route!.Points.Select(p => p.Position)];
                            plan = new([new Leg(0, points.Length - 1, points, false, 0, Travel.Air)], 0);
                            if (shiny) combatStops = [.. route.Points.Where(route.CombatStop).Select(p => p.Position)];
                        }
                        else try { plan = new GroundPlanner(assets.Atlas, route!, assets.NavMesh).Plan(route!, token); }
                        catch (DataError error) { NoteFault(error); }
                    }
                    // Replanned chest segments share a run; exclude measurements before this departure.
                    var count = Math.Max(0, run.MeasuredCount - (chest?.TrailStart ?? 0));
                    var path = route != null && options.Trail ? trail.Read(run.RunId, run.Round, count, run.Measured) : null;
                    lastCount = run.MeasuredCount;
                    bool registering = view?.Map != null && previous?.View.Map != view.Map;
                    if (registering || Environment.TickCount64 - frame.CapturedMs > 500)
                    {
                        // A new drag may have started during registration. Check the latest frame before revealing pins.
                        using var latest = _device.Acquire();
                        if (latest == null || latest.Sequence != frame.Sequence && (!registering || !reader.StillCurrent(latest)))
                        {
                            _sample = null;
                            sequence = -1;
                            delay = 0;
                            continue;
                        }
                    }
                    if (gesture != GestureUntil) continue;
                    var nearest = view is { Large: false, Player: { } position, Located: true, Dim: false }
                        ? OverlayPin.Nearest(capturePins, position, options.TargetMode) : null;
                    var visibleView = large && !options.Large ? new OverlayView(null, null, null, SettingsOnly: true) : view;
                    var next = visibleView == null ? null : new OverlaySample(frame.WindowId, capture, frame.Width, frame.Height,
                        frame.Content, frame.Source, visibleView, terrain, pins, options, show && options.Planned ? plan : null, show ? path : null,
                        show && options.Planned ? run.Live.Target : null, icons, terrain == null ? null : terrainCache.Center,
                        show && shiny && options.Planned ? combatStops : null, capturePins, nearest,
                        nearest != null && nearest.PreferTeleport(view!.Player!.Value, display.Teleports, display.Atlas.MetersPerPixel),
                        display.Atlas.Id, gesture, display.Atlas.Id == id ? areas : null, done, japanese, receiptScope, display.Atlas, susu);
                    if (previous != next)
                    {
                        lock (_control)
                        {
                            if (library != _library || japanese != IsJapanese || done != _wikiActive || map != _wiki ||
                                profiles != _overlayOptions || options != DisplayOptions) continue;
                            _sample = next;
                        }
                    }
                    _overlayStatus = display.MapPath == null ? "atlas.required" : patrol && options.Large ? "hud.suspended" :
                        !options.Mini && !options.Large ? "hud.none" : visibleView == null || visibleView.SettingsOnly ? "hud.wait" :
                        visibleView.Map != null ? "hud.large" : visibleView.Player != null ? "hud.mini" : "nav.searching";
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    _device.SetOverlayInterval(0);
                    _sample = null;
                    if (_overlayStatus != "hud.error") NoteFault(e);
                    _overlayStatus = "hud.error";
                    reader?.Dispose(); reader = null;
                    delay = 1500;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { reader?.Dispose(); }
    }
}
