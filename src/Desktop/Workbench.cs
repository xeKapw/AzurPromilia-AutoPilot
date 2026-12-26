using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Farm;
using Apap.Plugins.Patrol;
using Apap.Plugins.JapaneseClient;
using Apap.Plugins.Farm;
using Apap.Plugins.Rewards;
using Apap.Plugins.Home;
using Apap.Plugins.DailyChests;
using Apap.Plugins.EggThief;
using Apap.Plugins.ShinyFarm;
using Apap.Windows;

namespace Apap.Desktop;

internal sealed partial class Workbench : IAsyncDisposable
{
    private static readonly Version Build = typeof(Workbench).Assembly.GetName().Version!;
    internal static readonly string VersionText = Build.ToString(3);
    private readonly string _root;
    private readonly bool _child;
    private readonly HomeSchedule _homeSchedule = new();
    private readonly HatchAlarm _hatchAlarm = new();
    private HomeIndex? _savedIndex;
    private readonly Lock _progress = new();
    private string IndexFile => ProfileFile(_root, IsJapanese, "home-index.json");
    private DailyChestLedger _chestLedger = new();
    private readonly Dictionary<DateOnly, string?> _savedChests = new();
    private readonly HashSet<DateOnly> _chestConflicts = new();
    private string ChestLedgerFile(DateOnly cycle) =>
        Path.Combine(ToolDirectory(_root, IsJapanese, "daily-chests"), $"ledger-{cycle:yyyy-MM-dd}.json");
    private string TurnFile => ProfileFile(_root, IsJapanese, "turn-calibration.json");
    private string FlightFile => ProfileFile(_root, IsJapanese, "flight-speed.json");
    private volatile FlightSpeed _flightSpeed;
    private FlightEstimate? _savedFlight;
    private volatile TurnCalibration _turn;
    private TurnEstimate? _savedTurn;
    private long _nextTurnSave;
    private readonly Lock _turnSave = new();
    private readonly string _content;
    private readonly RecentLog _log;
    private readonly Diagnostics _diagnostics;
    private readonly AtlasTiles _tiles = new();
    private readonly RunJournal _journal;
    private readonly Task _recordCleanup;
    private readonly FarmShots _shots;
    private readonly List<(WorldPoint At, string MapId, long Until)> _cleared = [];
    private readonly Dictionary<string, (WorldPoint At, string MapId, FarmStation Area)> _bossPins = [];

    private void RegisterBossPins(Route[] lines, KiboSite[] bosses)
    {
        var positions = bosses.Select(b => new WorldPoint(b.X, b.Y)).ToArray();
        lock (_control)
        foreach (var line in lines)
        foreach (var point in line.Points)
        {
            if (point.Station is not { } area || area.ResolveBoss(point.Position, positions) is not { } site) continue;
            var boss = bosses[Array.IndexOf(positions, site)];
            _bossPins[FarmStation.BossSubject(line.MapId, boss.Id)] = (site, line.MapId, area);
        }
    }
    private readonly IGameDevice _device;
    private readonly GameProcessTuning _processTuning;
    private readonly Engine _engine;
    private volatile Exploration? _exploration;
    private readonly SemaphoreSlim _changes = new(1, 1);
    private readonly Lock _control = new();
    private readonly Func<string, string> _text;
    private volatile Settings _settings;
    private volatile GameLibrary _library;
    private int _intent;
    private bool _deviceBound;
    private bool _previewRequested;
    private volatile bool _closed;
    private bool _maintaining;

    internal void SessionEmergency(bool feedback, string source) => Emergency(feedback, source);

    internal void LaunchSessionGame(Action admitLaunch)
    {
        if (_cloud is not null) return;
        if (!_child) throw new DataError("error.command");
        if (!_changes.Wait(0)) throw new DataError("session.guard.busy");
        try
        {
            lock (_control)
                if (!SessionIdle) throw new DataError("session.guard.busy");
            var settings = _settings;
            GameDevice.StartLauncher(settings.GameExe, settings.LauncherExe, admitLaunch);
        }
        catch (InvalidOperationException ex) when (ex.Message == "device.clientRunning")
        {
            throw new DataError("device.clientRunning", ex);
        }
        finally { _changes.Release(); }
    }

    public string? AtlasPath(string? id) => AtlasAsset(id)?.Path;

    private (string Path, AtlasInfo Atlas)? AtlasAsset(string? id)
    {
        try
        {
            var assets = string.IsNullOrEmpty(id) ? _library.Assets()
                : GameLibrary.Supported(id) ? _library.AssetsFor(id) : null;
            return assets?.MapPath != null ? (assets.MapPath, assets.Atlas) : null;
        }
        catch (Exception e) when (e is JsonException or DataError or IOException) { return null; }
    }

    public (byte[] Bytes, string ContentType)? AtlasTile(string? id, int z, int x, int y)
    {
        var asset = AtlasAsset(id);
        return asset == null ? null : _tiles.RenderTile(asset.Value.Path, asset.Value.Atlas, z, x, y);
    }

    public (byte[] Bytes, string ContentType)? AtlasOverview(string? id)
    {
        var asset = AtlasAsset(id);
        return asset == null ? null : _tiles.RenderOverview(asset.Value.Path, asset.Value.Atlas);
    }
    private volatile Dictionary<string, string> _runMaps = [];
    private volatile Dictionary<string, Route> _patrolRoutes = [];
    public string Root => _root;

    public string? IconPath(string name)
    {
        string local = Path.Combine(_root, "icons", name);
        if (File.Exists(local)) return local;
        string bundled = Path.Combine(_content, "games", GameLibrary.GameId, "icons", name);
        return File.Exists(bundled) ? bundled : null;
    }

    public Workbench(string root, string content, Func<string, string> text, bool child = false, string? logSession = null)
    {
        _child = child;
        _root = Directory.CreateDirectory(root).FullName;
        _update = child ? new AppUpdate() : new AppUpdate(_root);
        if (child) _update.SetAutoCheck(false);
        _shots = new(root);
        _log = new RecentLog(Path.Combine(_root, "records", "logs"), logSession) {
            Classify = Diagnostics.Classify,
            SessionFilter = key => key is "session.event" or "session.stop.disconnect" or "session.blocked" or "session.blackTimeout" or "session.unknownTimeout" || key.StartsWith("device.capture", StringComparison.Ordinal)
                || key.StartsWith("diagnostics.blocked", StringComparison.Ordinal) || key.StartsWith("cloud.", StringComparison.Ordinal)
        };
        _log.Add("diagnostics.started", $"{VersionText} session={_log.SessionId} child={child} backend={_log.BackendId}");
        if (!child && !UpdateInstaller.SyncInstalledVersion(VersionText)) _log.Add("update.registryFailed");
        LogRetention.Clean(_root, DateTimeOffset.UtcNow, _log.SessionId);
        bool japanese = JapaneseEnabled(root);
        string settingsFile = ProfileFile(root, japanese, "settings.json");
        _content = content;
        _text = text;
        _settings = japanese ? JapaneseClient.Defaults(Settings.Defaults()) : Settings.Defaults();
        if (japanese || File.Exists(settingsFile))
        {
            try
            {
                if (File.Exists(settingsFile)) _settings = ReadProfile(settingsFile, japanese);
                if (japanese)
                {
                    string primary = ProfileFile(root, false, "settings.json");
                    var shared = File.Exists(primary) ? ReadProfile(primary, false) : Settings.Defaults();
                    _settings = _settings with { PatrolRetentionDays = shared.PatrolRetentionDays };
                }
            }
            catch (Exception ex) when (ex is JsonException or DataError or IOException or ArgumentException)
            {
                _log.Add("storage.settings", $"settings.json {RecentLog.ExceptionDetail(ex)}");
                _settings = _settings with { PatrolRetentionDays = 0 };
                _log.Add("storage.retentionPaused");
            }
        }
        _savedIndex = _homeSchedule.Index = ReadHomeIndex(IndexFile);
        if (File.Exists(TurnFile))
        {
            try { _savedTurn = JsonFile.Read<TurnEstimate>(TurnFile); }
            catch (Exception ex) when (ex is IOException or JsonException or DataError or UnauthorizedAccessException)
            {
                NoteFault(ex);
            }
        }
        _turn = new(_settings.TurnProfile(), _savedTurn);
        _savedTurn = _turn.Estimate;
        if (File.Exists(FlightFile))
        {
            try { _savedFlight = JsonFile.Read<FlightEstimate>(FlightFile); }
            catch (Exception ex) when (ex is IOException or JsonException or DataError or UnauthorizedAccessException)
            {
                NoteFault(ex);
            }
        }
        _flightSpeed = new(_savedFlight);
        _library = OpenLibrary(_settings.GameLocale);
        _diagnostics = new(_log, EggHistoryAtExport);
        _journal = new(Path.Combine(_root, "records"), _log)
        {
            CurrentProfile = () => ProgressProfile,
            IsNewDiscovery = IsNewDiscovery,
            HoldSinceMs = scope => scope == FarmBatch.Id ? DiscoverySnapshot.ScanStartMs(DateTimeOffset.Now) : 0
        };
        _device = CreateDevice(child);
        _device.CaptureLog += (key, detail) => _log.Add(key, detail);
        _processTuning = new(_log);
        _engine = new(_journal, _log, _device.Acquire, _device.Claim, _device.Revoke, _device.Send);
        if (_cloud is null) _processTuning.Configure(_settings.Device, _settings.ExcludeFirstCore, _settings.GamePriority);
        _device.Configure(new DeviceOptions(StopKey: _settings.Device.StopKey));
        _log.OnAdded = OnLogAdded;
        StartQuickCaptureWriter();
        LoadOverlay();
        ExpirePatrolHistory();
        _recordCleanup = Task.WhenAll(
            Task.Run(() => _kiboResources.ExpireReviewsAsync(_root, _log, _shotStop.Token)),
            MaintainHistoryAsync(_shotStop.Token));
    }

    private void ExpirePatrolHistory() =>
        _journal.ExpireHistory(Patrol.Spec.Id, KiboResources.ScanKinds, _settings.PatrolRetentionDays, DateTimeOffset.UtcNow);

    private async Task MaintainHistoryAsync(CancellationToken cancel)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancel).ConfigureAwait(false))
                if (!_engine.Active) ExpirePatrolHistory();
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    private void Emergency() => Emergency(false);

    private void Emergency(bool export, string? source = null)
    {
        var now = DateTimeOffset.Now;
        if (_device == null || _engine == null) return;
        var device = _device.Status;
        Frame? liveFrame;
        RunView state;
        lock (_control)
        {
            if (_closed) return;
            state = _engine.View(false, export);
            liveFrame = export || _settings.Developer ? _device.Acquire() : null;
            InvalidateControl();
            _hatchAlarm.Cancel();
            _engine.Stop();
            UnbindIdle();
            _log.Add("task.emergency", source ?? (export ? "F11" : _settings.Device.StopKey.ToString()));
            if (export)
            {
                TriggerFeedbackCapture(now, state, liveFrame, device);
                return;
            }
        }
        if (liveFrame != null)
        {
            double? speed = _flightSpeed.Estimate == null ? null : _flightSpeed.Effective(Environment.TickCount64);
            var actual = ResolveMark(state);
            _diagnostics.QueueIncidentSnapshot("emergency_stop", source ?? _settings.Device.StopKey.ToString(), liveFrame, actual.State,
                ResolveDiagnosticAtlas(actual.MapId), speed, bypassThrottle: true);
        }
    }

    private (EggResult? Last, bool? Unsaved) EggHistoryAtExport(long runId, DateTimeOffset? markedAt, bool japanese)
    {
        // Diagnostics must not open a ledger or include receipts recorded after F11.
        string file = ProfileFile(_root, japanese, Path.Combine("eggs", "results.json"));
        lock (_eggLock)
        {
            if (!_eggHistory.TryGetValue(file, out var rows)) return (null, null);
            return (rows.FirstOrDefault(r => r.AttemptId == runId && (markedAt == null || r.Time <= markedAt)),
                _unsavedEggs.Contains(file));
        }
    }

    private void UnbindIdle()
    {
        if (!_deviceBound || _engine.Active) return;
        _exploration = null;
        BindIdle();
        _deviceBound = false;
    }

    public object Snapshot(bool withPreview) => Snapshot(withPreview, null, out _);

    public object Snapshot(bool withPreview, WorldPoint[]? priorCoverage, out WorldPoint[]? coverage, bool fullLogs = false)
    {
        DateTimeOffset? hatchVisit;
        lock (_control) hatchVisit = _hatchAlarm.Due;
        var logs = _log.Live(withPreview && !fullLogs);
        var state = _engine.View();
        ReadMarkContext(state);
        var chest = state.Plugin == DailyChestsActivity.Spec.Id && _chestDisplay is { } display &&
            display.Id == state.RouteId ? display : null;
        var exploration = state.Plugin == Exploration.Spec.Id && state.State is RunState.Running or RunState.Paused
            ? _exploration : null;
        var options = exploration?.Options;
        coverage = options?.Scan == true ? exploration!.Coverage() : null;
        var live = state.Live;
        var settings = _settings;
        using var frame = _device.Acquire();
        bool include = withPreview && settings.ShowPreview;
        var device = _device.Status;
        string? preview = withPreview ? _diagnostics.Preview(frame, state.StartId, include, device.Fps) : null;
        var steering = state.State == RunState.Running && live.Steering is { } view &&
            view.CaptureId == device.CaptureId && Environment.TickCount64 - view.CapturedMs is >= 0 and <= 1000
            ? view : null;
        object[] cleared;
        lock (_control)
        {
            long now = Environment.TickCount64;
            _cleared.RemoveAll(spot => spot.Until <= now);
            var pins = _cleared.Select(spot => (object)new { spot.At.X, spot.At.Y, spot.MapId, RemainingMs = spot.Until - now }).ToList();
            var local = DateTimeOffset.Now;
            var day = GameDay.Of(local);
            foreach (var (subject, pin) in _bossPins)
            {
                var progress = _journal.Completions(subject, day);
                long left = progress.LastMs + (long)(pin.Area.BossRespawnS * 1000) - local.ToUnixTimeMilliseconds();
                if (progress.Count == 0 && left <= 0) continue;
                pins.Add(new { pin.At.X, pin.At.Y, pin.MapId, Kills = progress.Count, Limit = pin.Area.BossDailyLimit,
                    RemainingMs = pin.Area.DailyFull(progress.Count) ? 0 : Math.Max(0, left) });
            }
            cleared = pins.ToArray();
        }
        return new
        {
            Cleared = cleared, Screenshot = _shot, FeedbackMark = _feedbackMark, ScreenshotKeyReady = _device.ScreenshotKeyReady,
            live.ActiveLine, DiscoveryRevision,
            RetentionRevision = _journal.RetentionRevision,
            LearnedTurn = _turn.Estimate.Learned,
            FlightSpeed = _flightSpeed.Estimate == null ? (double?)null : _flightSpeed.Effective(Environment.TickCount64),
            Nests = _homeSchedule.Index.Nests ?? [], HatchVisit = hatchVisit,
            OverlayOptions = _overlayOptions, OverlayStatus = _overlayStatus,
            Wiki = _wiki is { } wiki ? new { wiki.Version, wiki.Updated, Count = wiki.Points.Length, Done = Collected.Count } : null,
            state.RunId, state.State, state.Workflow, StoppedFlow = withPreview && !fullLogs ? null : state.StoppedFlow,
            state.Plugin, state.RouteId, MapId = state.Plugin == EggActivity.Spec.Id ? CurrentEggs?.MapId ?? "" : chest?.Map ?? _runMaps.GetValueOrDefault(state.RouteId, ""),
            Explore = options, Coverage = coverage == priorCoverage ? null : coverage,
            RouteName = chest?.Title ?? (state.Plugin is "rewards" or "mill" or "hatch" or "harvest" or "smelt" or "daily-chests" or "explore" ? _text(state.RouteName) : state.RouteName),
            state.GoalCount, state.Round, state.Rounds, state.Queue, live.Status, live.Page, live.CompletedActions, live.MillProgress,
            PageCurrent = state.State == RunState.Running && live.PageCurrent(device, Environment.TickCount64, state.PageAfterMs),
            RemainingSeconds = Math.Max(0, live.WaitUntilMs - Environment.TickCount64 + 999) / 1000,
            live.Overlay, live.GoalIndex, live.Target, live.Pose, live.PoseMs,
            Spatial = state.State == RunState.Running && live.PoseCapture == device.CaptureId &&
                live.Spatial is { } fix && Environment.TickCount64 - fix.CapturedMs is >= 0 and <= 1000 ? fix : null,
            HeightObservation = state.State == RunState.Running ? live.Height?.At(device.CaptureId, Environment.TickCount64, state.PageAfterMs) : null,
            live.Mounted, live.Flying, live.HeadingDeg,
            CameraDeg = steering == null ? live.CameraDeg : steering.Degrees,
            CameraSource = steering?.Source ?? (live.CameraDeg.HasValue ? "raw" : null),
            live.Confidence, state.Measured, state.MeasuredCount, Prediction = live.Prediction ?? [], Rejoin = live.Rejoin ?? [], live.RejoinHeight,
            RejoinAreas = ReturnAreas(state),
            Device = device, FrameAgeMs = frame == null ? -1 : Math.Max(0, Environment.TickCount64 - frame.CapturedMs),
            Cloud = _cloud is null ? null : CloudStatus(),
            Logs = logs?.Lines, LogIssues = logs?.Issues, LogSession = logs?.Session, LogFocus = logs?.Focus, Preview = settings.ShowPreview && frame != null ? preview : ""
        };
    }

    private string FaultKey(Exception error, string command) =>
        error switch
        {
            IOException when command is "openExports" or "F11" && File.Exists(ExportFolder) => "storage.exportConflict",
            _ when command == "F11" => "diagnostics.exportFailed",
            DataError issue => issue.Key,
            InvalidDataException when error.Message.StartsWith("vision.", StringComparison.Ordinal) => error.Message,
            InvalidDataException => "pack.manifest",
            HttpRequestException => "error.network",
            UnauthorizedAccessException => "storage.access",
            IOException => "storage.io",
            JsonException or FormatException or KeyNotFoundException => "error.json",
            OperationCanceledException => "error.cancelled",
            ArgumentException when error.Message.StartsWith("device.", StringComparison.Ordinal) => error.Message,
            _ => "app.error"
        };

    public string NoteFault(Exception error, string command = "")
    {
        string key = FaultKey(error, command);
        if (error is not OperationCanceledException && key is not ("error.cancelled" or "ocr.cancelled"))
            _log.Add(key, $"{command} {RecentLog.ExceptionDetail(error)}".TrimStart(), failure: error is not DataError);
        return key;
    }

    public void Maintain(bool preview)
    {
        lock (_control)
        {
            if (_closed || _maintaining) return;
            _previewRequested = preview && _settings.ShowPreview;
            if (_previewRequested && !_engine.Active)
            {
                if (_cloud is null) _device.Configure(_settings.Device, previewOnly: !OverlayCapture);
                _deviceBound = true;
                _exploration = null;
            }
            else UnbindIdle();
            _maintaining = true;
        }
        try
        {
            TryHatchVisit();
            lock (_progress)
            {
                SaveHomeIndex();
                SaveChestLedger(maintenance: true);
            }
            SaveTurn();
            _tiles.TrimIdle();
        }
        finally { lock (_control) _maintaining = false; }
    }

    private long _nextHatchProbe;
    private void TryHatchVisit()
    {
        int intent;
        lock (_control)
        {
            if (_closed || _interactive || _installingOcr || _hatchAlarm.Due is not { } due || due > DateTimeOffset.UtcNow ||
                !_engine.WhenStopped().IsCompleted || Environment.TickCount64 < _nextHatchProbe || !_changes.Wait(0)) return;
            intent = _intent;
        }
        try
        {
            if (CheckOcr(_settings).Blocked)
            {
                _nextHatchProbe = Environment.TickCount64 + 15000;
                return;
            }
            lock (_control)
            {
                if (_closed || _updating || intent != _intent || !_hatchAlarm.Take(DateTimeOffset.UtcNow, _engine.Active)) return;
            }
            Start([new Job("hatch", AutoVisit: true)], intent, null, revisit: true);
            _log.Add("hatch.waking");
        }
        catch (Exception error) when (error is DataError or IOException or UnauthorizedAccessException)
        {
            _log.Add("hatch.wakeFailed", error.Message);
        }
        finally { _changes.Release(); }
    }

    private void SaveTurn(bool flush = false)
    {
        lock (_turnSave)
        {
            if (_flightSpeed.Estimate is { } flight && flight != _savedFlight)
            {
                try { JsonFile.Save(FlightFile, flight); _savedFlight = flight; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { SaveFault("flight", ex); }
            }
            var current = _turn.Estimate;
            if (current == _savedTurn || (!flush && Environment.TickCount64 < _nextTurnSave)) return;
            _nextTurnSave = Environment.TickCount64 + 10_000;
            try { JsonFile.Save(TurnFile, current); _savedTurn = current; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { SaveFault("turn", ex); }
        }
    }

    private void ResetTurn()
    {
        _turn = new(_settings.TurnProfile());
        SaveTurn(flush: true);
    }

    private void SaveHomeIndex()
    {
        var current = _homeSchedule.Index;
        if (ReferenceEquals(current, _savedIndex)) return;
        try { JsonFile.Save(IndexFile, current); _savedIndex = current; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { SaveFault("home", ex); }
    }

    private void LoadChestLedger(DateOnly cycle)
    {
        if (_savedChests.ContainsKey(cycle)) return;
        try
        {
            string path = ChestLedgerFile(cycle);
            string? json = File.Exists(path) ? File.ReadAllText(path) : null;
            if (json != null) _chestLedger.ImportJson(json, cycle);
            _savedChests[cycle] = json;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { NoteFault(ex); }
    }

    private void SaveChestLedger(bool maintenance = false)
    {
        foreach (var (cycle, revision) in _chestLedger.PendingWrites())
        {
            if (maintenance && _chestConflicts.Contains(cycle)) continue;
            try
            {
                string json = _chestLedger.ExportJson(cycle);
                JsonFile.SaveSerialized(ChestLedgerFile(cycle), json, _savedChests.GetValueOrDefault(cycle));
                _savedChests[cycle] = json;
                _chestConflicts.Remove(cycle);
                _chestLedger.MarkSaved(cycle, revision);
            }
            catch (DataError ex) when (ex.Key == "storage.changed") { _chestConflicts.Add(cycle); SaveFault("chests", ex); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { SaveFault("chests", ex); }
        }
    }

    private static readonly PluginSpec[] Plugins = [FarmBatch.Spec, Patrol.Spec, Farm.Spec, Rewards.Spec, Harvest.Spec, Smelt.Spec, HomeTask.Mill, HomeTask.Hatch, DailyChestsActivity.Spec, EggActivity.Spec];

    private GameLibrary OpenLibrary(string locale) => new(_root, _content, Build, locale, _log, ValidateJob,
        pack => PackFiles.ValidateState(pack, Plugins.Select(p => p.Id), ProfileStateVersions(pack.Id)));

    private static void ValidateJob(Job job)
    {
        if (job == null || job.Rounds is < 0 or > 999 || job.IntervalSec is < 0 or > 86400 ||
            job.Rounds == 0 && job.Plugin != FarmBatch.Spec.Id) throw new DataError("error.job");
        if (job.Targets != null && job.Plugin != EggActivity.Spec.Id) throw new DataError("error.job");
        if (job.Lines != null && job.Plugin != FarmBatch.Spec.Id) throw new DataError("error.job");
        if (job.FarmSettings != null && job.Plugin != Farm.Spec.Id && job.Plugin != FarmBatch.Spec.Id)
            throw new DataError("error.job");
        if (job.Party != null && job.Plugin != FarmBatch.Spec.Id) throw new DataError("error.job");
        if (job.AutoVisit && (job.Plugin != "hatch" || job.Loop)) throw new DataError("error.job");
        if (job.MillUntilEmpty && job.Plugin != "mill") throw new DataError("error.job");
        bool valid = job.Plugin == Farm.Spec.Id ? Farm.Accepts(job) :
            job.Plugin == FarmBatch.Spec.Id ? FarmBatch.Accepts(job) :
            job.Plugin == Patrol.Spec.Id ? Patrol.Accepts(job) :
            job.Plugin == Rewards.Spec.Id ? Rewards.Accepts(job) :
            job.Plugin == Harvest.Spec.Id ? Harvest.Accepts(job) :
            job.Plugin == Smelt.Spec.Id ? Smelt.Accepts(job) :
            job.Plugin == EggActivity.Spec.Id ? EggActivity.Accepts(job) :
            job.Plugin == DailyChestsActivity.Spec.Id ? DailyChestsActivity.Accepts(job) :
            job.Plugin is "mill" or "hatch" ? HomeTask.Accepts(job) : throw new DataError("error.plugin");
        if (!valid) throw new DataError("error.job");
    }

    private void Explore(string mapId, ExploreOptions mode, int intent)
    {
        var assets = _library.Assets();
        var settings = _settings;
        if (mapId != assets.Atlas.Id) throw new DataError("error.cancelled");
        if (mode.Scan && _exploration?.Options.Scan != true) RequireOcr(settings);
        if ((mode.Locate || mode.Scan) && assets.MapPath == null) throw new DataError("atlas.required");
        if (mode.Rotate)
        {
            var keys = settings.PartyKeys.Split(',');
            GameDevice.CheckBindings(settings.Device.StopKey, keys);
            if (keys.Intersect(settings.Bindings.Values).Any()) throw new DataError("settings.partyConflict");
            if (_cloud is null && GameDevice.RequiresElevation(settings.Device)) throw new DataError("device.elevation");
        }
        lock (_control)
        {
            if (_interactive) throw new DataError("session.hideFirst");
            if (_closed || intent != _intent) throw new DataError("error.cancelled");
            if (_engine.Active && _exploration == null) throw new DataError("settings.running");
            if (!mode.Locate && !mode.Scan && !mode.Rotate)
            {
                if (_exploration != null) Stop();
                return;
            }
            if (_engine.Active && _exploration is { } current)
            {
                current.Options = mode;
                _engine.RefreshControls();
                return;
            }
            var activity = new Exploration(settings, assets, GameDevice.ReadTextAsync, () => _device.Status, mode);
            _exploration = activity;
            if (_cloud is null) _device.Configure(settings.Device);
            _deviceBound = true;
            _runMaps = new() { [""] = mapId };
            _engine.Start([new Job(Exploration.Spec.Id)], _ => activity, gameLocale: settings.GameLocale);
        }
    }

    private void Start(Job[] jobs, int intent, Workflow? workflow, bool revisit = false)
    {
        var settings = _settings;
        bool cloud = _cloud is not null;
        if (cloud) settings = settings with { AutoRestart = false, GameExe = "", LauncherExe = "" };
        Action<string> startClient = cloud ? static _ => { } : path => GameDevice.StartClient(path, settings.Device.ProcessName);
        Func<bool>? sprint = cloud ? null : GameDevice.ShiftDown;
        Func<string, RegionDecision?>? navigation = IsJapanese ? JapaneseClient.Navigation : null;
        Dictionary<string, string>? names = null;
        if (jobs.Length > 0 && !revisit) RequireOcr(settings);
        if (jobs.Length > 0 && !cloud && GameDevice.RequiresElevation(settings.Device)) throw new DataError("device.elevation");
        var assets = _library.Assets();
        var routes = new Dictionary<string, Route>();
        var byMap = new Dictionary<string, GameAssets>();
        if (jobs.Length > 256 || jobs.Length == 0 && workflow == null) throw new DataError("error.queue");
        workflow?.Validate(jobs.Length);
        if (jobs.Any(job => job.Plugin == FarmBatch.Spec.Id))
        {
            string[] scanKeys = ["1", "2", "3"];
            GameDevice.CheckBindings(settings.Device.StopKey, scanKeys);
            if (scanKeys.Intersect(settings.Bindings.Values).Any()) throw new DataError("settings.partyConflict");
        }
        for (int i = 0; i < jobs.Length; i++)
        {
            var job = jobs[i];
            ValidateJob(job);
            if (workflow != null && (job.Loop || job.Plugin == FarmBatch.Spec.Id && job.Rounds == 0)) throw new DataError("error.job");
            try
            {
                jobs[i] = _library.CheckPlaylistSource(job);
                string? map = null;
                foreach (string id in RoutePurpose.Named(job))
                {
                    var stored = _library.Get(id);
                    if (!byMap.TryGetValue(stored.MapId, out var atlas))
                        byMap[stored.MapId] = atlas = _library.AssetsFor(stored.MapId);
                    if (atlas.MapPath == null) throw new DataError("atlas.required");
                    var route = stored.Checked(atlas.Atlas);
                    if (route.PreviewReason(() => (atlas.Atlas.Version, atlas.Terrain)) is { } reason)
                        throw new DataError(reason);
                    // The single gate that binds a task to a line: each task runs lines of its own purpose only.
                    if (!RoutePurpose.Accepts(route, job.Plugin)) throw new DataError("route.purpose");
                    if (map != null && map != route.MapId) throw new DataError("error.job");
                    map = route.MapId;
                    if (IsJapanese && route.Points[0].BossName != null)
                        route = JapaneseClient.ForPatrol(route, names ??= ReadJapaneseNames());
                    routes[route.Id] = route;
                }
            }
            catch (DataError error) { jobs[i] = jobs[i] with { StartError = error }; }
        }
        workflow?.ValidateRules(jobs, Plugins);
        // A plain queue in which nothing can start reports its first reason instead of starting.
        if (workflow == null && jobs.All(job => job.StartError != null)) throw jobs[0].StartError!;
        var calibration = _turn;
        var farmCooldowns = new Dictionary<string[], StationCooldowns>();
        var buildings = new HomeBuildings();
        buildings.Restore(_homeSchedule.Index, DateTimeOffset.UtcNow);
        long generation = 0;
        void ArmVisit(DateTimeOffset visit)
        {
            lock (_control)
            {
                if (!_closed && _hatchAlarm.Set(generation, visit))
                    _log.Add("hatch.armed", visit.ToLocalTime().ToString("MM-dd HH:mm:ss"));
            }
        }
        IActivity Create(Job job)
        {
            bool patrol = job.Plugin == Patrol.Spec.Id || job.Plugin == Farm.Spec.Id;
            bool egg = job.Plugin == EggActivity.Spec.Id;
            bool dailyChests = job.Plugin == DailyChestsActivity.Spec.Id;
            if (job.StartError is { } error) throw error;
            if (job.Plugin == FarmBatch.Spec.Id)
            {
                Route[] lines = [.. job.Lines!.Select(id => BattlePlan.Apply(MixedRoute.Upgrade(routes[id]), job.FarmSettings))];
                var map = lines[0].MapId;
                var bosses = lines.Any(l => l.Purpose == RoutePurpose.Mixed)
                    ? KiboCatalog(map).Sites.Where(s => s.Kind == "boss").ToArray() : [];
                RegisterBossPins(lines, bosses);
                if (!farmCooldowns.TryGetValue(job.Lines!, out var cooldowns))
                    farmCooldowns[job.Lines!] = cooldowns = new(job.FarmSettings?.StationSeconds ?? job.IntervalSec, bosses);
                return new FarmBatch(lines, () => new GameSession(settings, byMap[map], GameDevice.ReadTextAsync,
                    () => _device.Status, startClient, true,
                    calibration: calibration, speed: _flightSpeed, sprint: sprint, fight: true, navigation: navigation)
                    { OnBlockedFrame = (run, frame) => CaptureBlockedFrame(run, frame, byMap[map].Atlas) },
                    _journal, _shots, byMap[map].Atlas,
                    (game, route, index, travel, circuit) => Farm.AtStation(game, byMap[map].Atlas, route, index, travel, bosses, circuit, job.Party),
                    cooldowns, (at, until) => SpotCleared(at, map, until));
            }
            var target = patrol ? byMap[routes[job.RouteId].MapId] :
                (dailyChests || egg) && GameLibrary.Supported(job.Category) ? _library.AssetsFor(job.Category) : assets;
            if ((dailyChests || egg) && target.MapPath == null) throw new DataError("atlas.required");
            var combatBridge = dailyChests ? new DailyChestsCombatBridge() : null;
            var session = new GameSession(egg ? settings with { SwitchParty = false, TravelSprint = false,
                RejoinFlight = false, CalibrateFlight = false } : settings, target, GameDevice.ReadTextAsync,
                () => _device.Status, startClient, patrol || dailyChests || egg,
                combat: combatBridge != null ? combatBridge.OnGameSessionCombat : null,
                calibration: calibration, speed: _flightSpeed, sprint: sprint,
                fight: job.Plugin == Farm.Spec.Id, enableScanner: !dailyChests && !egg,
                navigation: navigation) { OnBlockedFrame = (run, frame) => CaptureBlockedFrame(run, frame, target.Atlas) };
            try
            {
                if (job.Plugin == "hatch")
                    lock (_control) _hatchAlarm.Set(generation, null);
                if (egg) return StartEggs(job, session, target);
                if (dailyChests)
                {
                    var now = DateTimeOffset.UtcNow;
                    var cycle = _chestLedger.ResolveCycleDate(now);
                    var plan = PrepareChests(job, target, cycle);
                    var activity = DailyChestsFactory.Create(session, target.Atlas, _content, _root, _chestLedger, combatBridge!,
                        calibration, now, job.RouteId, plan,
                        session.ReadHudText,
                        settings.GameLocale,
                        IsJapanese ? JapaneseClient.ChestRules(_content) : null);
                    if (activity is DailyChestsActivity chests && _chestDisplay is { } display)
                        chests.SegmentStarted += (run, segment) =>
                        {
                            var index = plan.Segments.TakeWhile(s => s.SegmentId != segment.Id).Count();
                            _chestDisplay = display with
                            {
                                Segment = segment, RunId = run.Id, TrailStart = run.MeasuredCount,
                                SegmentTitle = index < plan.Segments.Count ? ChestTitle(plan, plan.Segments[index], index) : segment.Name
                            };
                        };
                    return activity;
                }
                if (job.Plugin == Farm.Spec.Id) return new Farm(session, target.Atlas, routes[job.RouteId], job,
                    KiboCatalog(target.Atlas.Id).Sites.Where(s => s.Kind == "boss").ToArray());
                return patrol ? new Patrol(session, target.Atlas, routes[job.RouteId],
                                  levelFlight: routes[job.RouteId].Flight, catalog: KiboCatalog(target.Atlas.Id))
                              : job.Plugin == Rewards.Spec.Id ? new Rewards(session, job.Category)
                              : job.Plugin == Harvest.Spec.Id ? new Harvest(session, buildings, _homeSchedule)
                              : job.Plugin == Smelt.Spec.Id ? new Smelt(session, job.Orders!, buildings, _homeSchedule)
                              : new HomeTask(session, job, _homeSchedule, buildings, ArmVisit);
            }
            catch { session.Dispose(); throw; }
        }
        var queue = jobs.Select(job => PrepareHistory(job, routes)).ToArray();
        lock (_control)
        {
            if (_interactive) throw new DataError("session.hideFirst");
            if (intent != _intent || _closed) throw new DataError("error.cancelled");
            if (revisit && _engine.Active) throw new DataError("settings.running");
            if (_engine.Active && _exploration == null && (workflow != null || _engine.View().Workflow != null))
                throw new DataError("settings.running");
            _engine.Stop();
            _exploration = null;
            if (jobs.Length > 0)
            {
                if (_cloud is null) _device.Configure(settings.Device);
                _deviceBound = true;
            }
            else UnbindIdle();
            _runMaps = routes.ToDictionary(p => p.Key, p => p.Value.MapId);
            _patrolRoutes = routes;
            generation = _hatchAlarm.NewRun();
            _engine.Start(queue, Create, workflow, _child ? null : GameDevice.RequestShutdown, settings.GameLocale);
        }
        if (jobs.Length > 0 && _device.FocusWindow()) _log.Add("device.focused");
    }

    /// <summary>The full path of a picture kept when a special kibo was found, or null when there is none.</summary>
    public string? FoundImage(string name) => _shots.PathOf(name);

    private void SpotCleared(WorldPoint at, string mapId, long until)
    {
        lock (_control)
        {
            _cleared.RemoveAll(spot => spot.MapId == mapId && spot.At == at);
            _cleared.Add((at, mapId, until));
            if (_cleared.Count > 64) _cleared.RemoveAt(0);
        }
    }

    private static Settings ReadSettings(Settings candidate)
    {
        var normalized = candidate.Normalize();
        GameDevice.CheckBindings(normalized.Device.StopKey, normalized.Bindings
            .Where(pair => !(pair.Key is "attack" or "counter" && pair.Value is "LButton" or "RButton"))
            .Select(pair => pair.Value)
            .Concat(normalized.SwitchParty ? normalized.PartyKeys.Split(',') : Array.Empty<string>()));
        return normalized;
    }

    private Settings SaveSettings(Settings candidate)
    {
        if (_engine.Active) throw new DataError("settings.running");
        var next = ReadSettings(candidate);
        if ((next.GameLocale == JapaneseClient.Locale) != IsJapanese) throw new DataError("settings.locale");
        if (_overlayOptions.Enabled) GameDevice.CheckShortcuts([_overlayOptions.CaptureKey, _overlayOptions.CycleTargetKey], next.Device.StopKey);
        if (next.Cloud is not { Enabled: true })
        {
            if (next.GameExe.Length > 0 && next.GameExe.Equals(next.LauncherExe, StringComparison.OrdinalIgnoreCase))
                throw new DataError("settings.sameExe");
            if (next.AutoRestart && !GameDevice.IsClientPath(next.GameExe))
                throw new DataError("settings.exe");
        }
        var library = _library;
        if (next.GameLocale != _settings.GameLocale)
        {
            string localeDir = Path.Combine(_content, "games", GameLibrary.GameId, "visual", GameLibrary.ResourceLocale(next.GameLocale));
            if (!File.Exists(Path.Combine(localeDir, "screens.json"))) throw new DataError("settings.locale");
            library = OpenLibrary(next.GameLocale);
        }
        if (IsJapanese) next = next with { PatrolRetentionDays = _settings.PatrolRetentionDays };
        bool retentionChanged = next.PatrolRetentionDays != _settings.PatrolRetentionDays;
        JsonFile.Save(ProfileFile(_root, IsJapanese, "settings.json"), next);
        _library = library;
        _settings = next;
        if (retentionChanged) ExpirePatrolHistory();
        if (_cloud is null) _processTuning.Configure(next.Device, next.ExcludeFirstCore, next.GamePriority);
        if (_turn.Estimate.Profile != next.TurnProfile()) ResetTurn();
        BindIdle();
        _log.Add("settings.saved");
        return next;
    }
}
