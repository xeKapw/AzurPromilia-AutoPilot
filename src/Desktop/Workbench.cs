using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Games.AzurPromilia.Base;
using Apap.Games.AzurPromilia.Farm;
using Apap.Plugins.Patrol;
using Apap.Plugins.JapaneseClient;
using Apap.Plugins.Farm;
using Apap.Plugins.Rewards;
using Apap.Plugins.WorldLevel;
using Apap.Plugins.KiboDuel;
using Apap.Plugins.KiboRelease;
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
    private readonly HomeAlarm _homeAlarm = new();
    private HomeIndex? _savedIndex;
    private readonly Lock _progress = new();
    private string IndexFile => ProfileFile(_root, IsJapanese, "home-index.json");
    private DailyChestLedger _chestLedger = new();
    private readonly Dictionary<DateOnly, string?> _savedChests = new();
    private readonly HashSet<DateOnly> _chestConflicts = new();
    private string ChestLedgerFile(DateOnly cycle) =>
        Path.Combine(ToolDirectory(_root, IsJapanese, "daily-chests"), $"ledger-{cycle:yyyy-MM-dd}.json");
    private volatile CalibrationCache _calibration;
    private FlightSpeed _flightSpeed => _calibration.Speed;
    private readonly Lock _turnSave = new();
    private readonly string _content;
    private readonly RecentLog _log;
    private readonly Diagnostics _diagnostics;
    private readonly AtlasTiles _tiles = new();
    private readonly RunJournal _journal;
    private readonly Task _recordCleanup;
    private readonly FarmShots _shots;
    private readonly FarmNotifications _notifications;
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
    private readonly GameDevice _local;
    private IGameDevice _device => (IGameDevice?)_cloud ?? _local;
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
        _homeSuspended = child; // The first viewer handoff releases the startup reservation.
        _root = Directory.CreateDirectory(root).FullName;
        _update = child ? new AppUpdate() : new AppUpdate(_root);
        if (child) _update.SetAutoCheck(false);
        _shots = new(root);
        _log = new RecentLog(Path.Combine(_root, "records", "logs"), logSession) {
            Classify = Diagnostics.Classify,
            SessionFilter = key => key is "session.event" or "session.stop.disconnect" or "session.blocked" or "session.blackTimeout" or "session.unknownTimeout" ||
                key.StartsWith("device.capture", StringComparison.Ordinal) || key.StartsWith("game.letterbox", StringComparison.Ordinal)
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
        UidMask.Enabled = _settings.MaskUid;
        RestoreVisits(_savedIndex);
        _calibration = LoadCalibration(_settings);
        _library = OpenLibrary(_settings.GameLocale);
        _diagnostics = new(_log, EggHistoryAtExport);
        _journal = new(Path.Combine(_root, "records"), _log)
        {
            CurrentProfile = () => ProgressProfile,
            IsNewDiscovery = IsNewDiscovery,
            HoldSinceMs = scope => scope == FarmBatch.Id ? DiscoverySnapshot.ScanStartMs(DateTimeOffset.Now) : 0
        };
        _local = new GameDevice(Emergency, ScreenshotShortcut, QuickCaptureShortcut, globalHotkeys: !child, onAnomalyMark: MarkAnomaly);
        _local.CaptureLog += (key, detail) => _log.Add(key, detail);
        _processTuning = new(_log);
        if (child && _settings.NormalizeSessionPriority) _processTuning.NormalizeWorkerPriority();
        _engine = new(_journal, _log, () => _device.Acquire(), id =>
            {
                if (_cloud is { } cloud) cloud.Claim(id, recover: true);
                else _local.Claim(id);
            },
            id => _device.Revoke(id), (id, action) => _device.Send(id, action))
        {
            RecoverInput = (id, cancel) => _cloud is { RecoveringInput: true } cloud
                ? cloud.RecoverInputAsync(id, cancel, _settings.RestartFrozenGame) : null
        };
        _cloud = CreateCloud(_settings);
        ConfigureLocalDevice();
        _log.OnAdded = OnLogAdded;
        _notifications = new(_root, _log);
        _log.OnAdded += ObserveSpecialAlert;
        StartQuickCaptureWriter();
        _chestViewWriter = Task.Run(WriteChestViewsAsync);
        LoadCommunityLayers();
        LoadOverlay();
        ExpirePatrolHistory();
        _recordCleanup = Task.WhenAll(
            Task.Run(() => ExpireChestViewsAsync(_shotStop.Token)),
            Task.Run(() => _kiboResources.ExpireReviewsAsync(_root, _log, _shotStop.Token)),
            MaintainHistoryAsync(_shotStop.Token));
    }

    private void Emergency() => Emergency(false);

    private void Emergency(bool export, string? source = null)
    {
        _cloud?.EmergencyRelease();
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
            _homeAlarm.Cancel();
            _codexStop?.Cancel();
            _communityStop?.Cancel();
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
            double? speed = _calibration.Panel;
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
        if (!_deviceBound || Automating) return;
        _exploration = null;
        BindIdle();
        _deviceBound = false;
    }

    public object Snapshot(bool withPreview) => Snapshot(withPreview, null, out _);

    internal sealed record CoverageSnapshot(long RunId, WorldPoint[] Points, long Tick);

    public object Snapshot(bool withPreview, CoverageSnapshot? priorCoverage, out CoverageSnapshot? coverage,
        bool fullLogs = false, long tick = 0)
    {
        DateTimeOffset? hatchVisit;
        HomeVisit[] visits;
        lock (_control) { hatchVisit = _homeAlarm.Due; visits = _homeAlarm.Visits; }
        var logs = _log.Live(withPreview && !fullLogs);
        var state = _engine.View();
        ReadMarkContext(state);
        var chest = state.Plugin == DailyChestsActivity.Spec.Id && _chestDisplay is { } display &&
            display.Id == state.RouteId ? display : null;
        var exploration = state.Plugin == Exploration.Spec.Id && state.State is RunState.Running or RunState.Paused
            ? _exploration : null;
        var options = exploration?.Options;
        var points = options?.Scan == true ? exploration!.Coverage() : null;
        bool reuse = priorCoverage?.RunId == state.RunId && priorCoverage.Points == points;
        coverage = points == null ? null : reuse ? priorCoverage : new CoverageSnapshot(state.RunId, points, tick);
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
        var collected = Collected;
        var cache = _calibration;
        return new
        {
            CommunityRun = _communityRun, CodexActive, TakenNests = _takenNests, ChestRevision = _chestLedger.Revision + Volatile.Read(ref _chestViewRevision),
            Cleared = cleared, Screenshot = _shot, FeedbackMark = _feedbackMark, ScreenshotKeyReady = _device.ScreenshotKeyReady,
            live.ActiveLine, DiscoveryRevision,
            RetentionRevision = _journal.RetentionRevision,
            LearnedTurn = cache.Turn.Estimate.Learned,
            FlightSpeed = cache.Panel,
            Nests = _homeSchedule.Index.Nests ?? [], HatchVisit = hatchVisit,
            HomeVisits = visits.Select(v => new { v.Module, v.Number, v.At, v.Estimated }).ToArray(),
            HomeBuildings = _homeSchedule.Index.Buildings ?? [],
            SeedBought = _homeSchedule.Index.SeedDay == GameDay.Today, _homeSchedule.Index.SeedAdded,
            SeedPartial = _homeSchedule.Index.SeedPurchaseDay == GameDay.Today,
            OverlayOptions = _overlayOptions, OverlayStatus = _overlayStatus, UidOverlayFailed,
            Wiki = _wiki is { } wiki ? new { wiki.Version, wiki.Updated, Count = wiki.Points.Length, Done = collected.Count } : null,
            state.SnapshotSequence, state.RunId, state.State, state.Workflow, StoppedFlow = withPreview && !fullLogs ? null : state.StoppedFlow,
            state.Plugin, state.RouteId, MapId = state.Plugin == EggActivity.Spec.Id ? CurrentEggs?.MapId ?? "" : chest?.Map ?? (state.Plugin == DailyChestsActivity.Spec.Id ? _communityRun?.MapId : null) ?? _runMaps.GetValueOrDefault(state.RouteId, ""),
            Explore = options, Coverage = reuse ? null : points, FarmRecording = _farmTape?.Stats,
            RouteName = chest?.Title ?? (state.Plugin is "rewards" or "home" or "daily-chests" or "explore" or "worldLevel" or "kiboRelease" or "duel" or FarmRecorder.Plugin ? _text(state.RouteName) : state.RouteName),
            state.GoalCount, state.Round, state.Rounds, state.Queue, live.Status, live.Page, live.CompletedActions, live.MillProgress,
            state.ReadOnly, live.DuelObservation,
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
            DisplaySize = device.Capture == CaptureMode.Cloud ? _cloud?.StreamSize :
                device.State == "device.idle" ? _idleSize :
                device.Width > 0 && device.Height > 0 ? new GameDisplaySize(device.Width, device.Height) : null,
            Device = device, ChildLetterbox = ChildGame is { Letterboxed: true } game && device.WindowId == game.WindowId,
            FrameAgeMs = frame == null ? -1 : Math.Max(0, Environment.TickCount64 - frame.CapturedMs),
            Cloud = _cloud is null ? null : CloudStatus(),
            CloudDelay = DelayStatus(state),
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
        {
            string detail = key == "notify.challenge" && error.Data["notify.detail"] is string trace
                ? trace : RecentLog.ExceptionDetail(error);
            _log.Add(key, $"{command} {detail}".TrimStart(), failure: error is not DataError);
        }
        return key;
    }

    public void Maintain(bool preview)
    {
        lock (_control)
        {
            if (_closed || _maintaining) return;
            _previewRequested = preview && _settings.ShowPreview || _cloud is null && HomeVisitDue;
            if (_communityStop == null && (_previewRequested || ChildGame != null) && !Automating)
            {
                if (_cloud is null) BindIdle();
                _deviceBound = true;
                _exploration = null;
            }
            else if (_communityStop == null) UnbindIdle();
            _maintaining = true;
        }
        try
        {
            TryHomeVisit();
            MeasureIdleClient();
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

    private string CalibrationFolder(Settings settings) => CalibrationCache.FolderFor(
        ProfileFile(_root, settings.GameLocale == JapaneseClient.Locale, ""), _child, settings.Cloud?.Enabled == true);

    private CalibrationCache LoadCalibration(Settings settings) =>
        CalibrationCache.Load(CalibrationFolder(settings), settings.TurnProfile(), ex => NoteFault(ex), !_child && settings.Cloud?.Enabled == true);

    private void SaveTurn(bool flush = false)
    {
        lock (_turnSave) _calibration.Save(flush, SaveFault);
    }

    private void ResetTurn()
    {
        lock (_turnSave)
        {
            _calibration.ResetTurn(_settings.TurnProfile());
            _calibration.Save(true, SaveFault);
        }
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

    private static readonly PluginSpec[] Plugins = [FarmBatch.Spec, Patrol.Spec, Farm.Spec, Rewards.Spec, WorldLevel.Spec, DuelActivity.Spec, HomeHub.Spec, DailyChestsActivity.Spec, EggActivity.Spec, KiboRelease.Spec];

    private GameLibrary OpenLibrary(string locale) => new(_root, _content, Build, locale, _log, job => ValidateJob(job, false),
        pack => PackFiles.ValidateState(pack, Plugins.Select(p => p.Id), ProfileStateVersions(pack.Id)));

    private static void ValidateJob(Job job, bool observing)
    {
        if (job == null || job.Rounds is < 0 or > 999 || job.IntervalSec is < 0 or > 86400 ||
            job.Rounds == 0 && job.Plugin != FarmBatch.Spec.Id) throw new DataError("error.job");
        if (DuelActivity.Observing(job) != observing) throw new DataError("error.job");
        if (job.Targets != null && job.Plugin != EggActivity.Spec.Id && job.Plugin != KiboRelease.Spec.Id) throw new DataError("error.job");
        if (job.Duel != null && job.Plugin != DuelActivity.Spec.Id) throw new DataError("error.job");
        if (job.Lines != null && job.Plugin != FarmBatch.Spec.Id) throw new DataError("error.job");
        if (job.FarmSettings != null && job.Plugin != Farm.Spec.Id && job.Plugin != FarmBatch.Spec.Id)
            throw new DataError("error.job");
        if (job.Party != null && job.Plugin != FarmBatch.Spec.Id) throw new DataError("error.job");
        if (job.AutoVisit || job.MillUntilEmpty || job.Orders != null || job.Home != null && job.Plugin != HomeHub.Spec.Id) throw new DataError("error.job");
        bool valid = job.Plugin == Farm.Spec.Id ? Farm.Accepts(job) :
            job.Plugin == FarmBatch.Spec.Id ? FarmBatch.Accepts(job) :
            job.Plugin == Patrol.Spec.Id ? Patrol.Accepts(job) :
            job.Plugin == Rewards.Spec.Id ? Rewards.Accepts(job) :
            job.Plugin == WorldLevel.Spec.Id ? WorldLevel.Accepts(job) :
            job.Plugin == DuelActivity.Spec.Id ? DuelActivity.Accepts(job) :
            job.Plugin == KiboRelease.Spec.Id ? KiboRelease.Accepts(job) :
            job.Plugin == HomeHub.Spec.Id ? HomeHub.Accepts(job) :
            job.Plugin == EggActivity.Spec.Id ? EggActivity.Accepts(job) :
            job.Plugin == DailyChestsActivity.Spec.Id ? DailyChestsActivity.Accepts(job) :
            throw new DataError("error.plugin");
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
            if (CodexActive) throw new DataError("settings.running");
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
            var activity = new Exploration(settings, assets, GameDevice.ReadTextAsync, () => _device.Status, mode, KiboCatalog(assets.Atlas.Id));
            _exploration = activity;
            if (_cloud is null) _device.Configure(settings.Device);
            _deviceBound = true;
            _runMaps = new() { [""] = mapId };
            _engine.Start([new Job(Exploration.Spec.Id)], _ => activity, gameLocale: settings.GameLocale);
        }
    }

    private void Start(Job[] jobs, int intent, Workflow? workflow, bool revisit = false, CommunityLaunch? community = null)
    {
        bool observing = jobs.Any(DuelActivity.Observing);
        if (observing && (workflow != null || revisit || community != null ||
            jobs is not [{ Community: null, SourcePack: null }])) throw new DataError("error.job");
        bool destination = community?.Offer.Destination == true;
        bool limited = observing || destination || community?.Offer.Chests != null || community?.Job.Plugin == Rewards.Spec.Id;
        var settings = limited ? _settings with { SwitchParty = false, AutoRestart = false } : _settings;
        bool cloud = _cloud is not null;
        if (cloud) settings = settings with { AutoRestart = false, GameExe = "", LauncherExe = "" };
        if (community != null || revisit || observing) settings = settings with { AutoStartGame = false, RestartFrozenGame = false };
        bool bindClient = !cloud && (settings.AutoStartGame || settings.AutoRestart || settings.RestartFrozenGame);
        if (bindClient && jobs.Length != 0) ValidateGamePaths(settings);
        Func<bool>? sprint = cloud ? null : GameDevice.ShiftDown;
        bool denoiseMini = settings.UsePatrolDenoise(_child);
        Func<string, RegionDecision?>? navigation = IsJapanese ? JapaneseClient.Navigation : null;
        Dictionary<string, string>? names = null;
        if (jobs.Length > 0 && !revisit) RequireOcr(settings);
        if (jobs.Length > 0 && !cloud && !observing && GameDevice.RequiresElevation(settings.Device)) throw new DataError("device.elevation");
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
            // Idle visits were checked individually before waking the device.
            if (job.Community != null && !revisit)
            {
                if (workflow == null) throw new DataError("community.permission");
                jobs[i] = job = VerifyCommunityPlan(job);
            }
            ValidateJob(job, observing);
            if (workflow != null && job.Loop) throw new DataError("error.job");
            try
            {
                jobs[i] = _library.CheckPlaylistSource(job);
                string? map = null;
                foreach (string id in RoutePurpose.Named(job))
                {
                    var stored = community?.Route ?? _library.Get(id);
                    if (!byMap.TryGetValue(stored.MapId, out var atlas))
                        byMap[stored.MapId] = atlas = _library.AssetsFor(stored.MapId);
                    if (atlas.MapPath == null) throw new DataError("atlas.required");
                    if (community != null && (id != stored.Id || atlas.Atlas != community.Offer.Atlas))
                        throw new DataError("community.expired");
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
        workflow?.ValidateRounds(jobs);
        workflow?.ValidateRules(jobs, Plugins);
        // A plain queue in which nothing can start reports its first reason instead of starting.
        if (workflow == null && jobs.All(job => job.StartError != null)) throw jobs[0].StartError!;
        var cache = _calibration;
        var calibration = cache.Turn;
        var farmCooldowns = new Dictionary<string[], StationCooldowns>();
        var buildings = new HomeBuildings();
        buildings.Restore(_homeSchedule.Index, DateTimeOffset.UtcNow);
        long generation = 0;
        void ArmVisit(HomeVisit visit)
        {
            lock (_control)
            {
                if (!_closed && !(workflow?.Shutdown > 0)) _homeAlarm.Schedule(generation, visit);
            }
        }
        IActivity Create(Job job)
        {
            bool patrol = job.Plugin == Patrol.Spec.Id || job.Plugin == Farm.Spec.Id;
            bool egg = job.Plugin == EggActivity.Spec.Id;
            bool dailyChests = job.Plugin == DailyChestsActivity.Spec.Id;
            if (job.StartError is { } error) throw error;
            if (job.Community != null) VerifyCommunityPlan(job);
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
                    () => _device.Status, true,
                    calibration: calibration, speed: cache.Speed, sprint: sprint, fight: true, navigation: navigation,
                    farmSettings: job.FarmSettings)
                    { CloudDelay = NewCloudDelay(), OnFarmFind = ReportFarmFind,
                        OnBlockedFrame = (run, frame) => CaptureBlockedFrame(run, frame, byMap[map].Atlas) },
                    _journal, _shots, byMap[map].Atlas,
                    (game, route, index, travel, circuit) => Farm.AtStation(game, byMap[map].Atlas, route, index, travel, bosses, circuit, job.Party),
                    cooldowns, (at, until) => SpotCleared(at, map, until), job.Faults);
            }
            var target = patrol ? byMap[routes[job.RouteId].MapId] :
                (dailyChests || egg) && GameLibrary.Supported(job.Category) ? _library.AssetsFor(job.Category) : assets;
            if ((dailyChests || egg) && target.MapPath == null) throw new DataError("atlas.required");
            var combatBridge = dailyChests ? new DailyChestsCombatBridge() : null;
            var session = new GameSession(egg ? settings with { SwitchParty = false, TravelSprint = false,
                RejoinFlight = false, CalibrateFlight = false } : settings, target, GameDevice.ReadTextAsync,
                () => _device.Status, patrol || dailyChests || egg,
                combat: combatBridge != null ? combatBridge.OnGameSessionCombat : null,
                calibration: calibration, speed: cache.Speed, sprint: sprint,
                fight: job.Plugin == Farm.Spec.Id, enableScanner: !dailyChests && !egg && !limited,
                navigation: navigation) { CloudDelay = patrol || dailyChests || egg ? NewCloudDelay() : null,
                    OnFarmFind = job.Plugin == Farm.Spec.Id ? ReportFarmFind : null,
                    OnBlockedFrame = (run, frame) => CaptureBlockedFrame(run, frame, target.Atlas) };
            try
            {
                if (egg) return StartEggs(job, session, target);
                if (dailyChests && community?.Offer.Chests != null)
                    return StartChestBoard(community.Offer, session, target, combatBridge!);
                if (dailyChests)
                {
                    var now = DateTimeOffset.UtcNow;
                    var cycle = _chestLedger.ResolveCycleDate(now);
                    var plan = PrepareChests(job, target, cycle);
                    bool japanese = IsJapanese;
                    var activity = DailyChestsFactory.Create(session, target.Atlas, _content, _root, _chestLedger, combatBridge!,
                        calibration, now, job.RouteId, plan,
                        session.ReadHudText,
                        settings.GameLocale,
                        japanese ? JapaneseClient.ChestRules(_content) : null,
                        settings.DailyChestsCaptureViews
                            ? (set, direction, frame) => QueueChestView(japanese, cycle, set, direction, frame)
                            : null);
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
                if (job.Home is { } home && job.Building == 0 && job.Category != "immediate")
                    lock (_control) _homeAlarm.ApplyOptions(generation, home, job.Community);
                if (job.Plugin == Farm.Spec.Id) return new Farm(session, target.Atlas, routes[job.RouteId], job,
                    KiboCatalog(target.Atlas.Id).Sites.Where(s => s.Kind == "boss").ToArray());
                return patrol ? new Patrol(session, target.Atlas, routes[job.RouteId],
                                  levelFlight: routes[job.RouteId].Flight, catalog: destination ? null : KiboCatalog(target.Atlas.Id), denoiseMini: denoiseMini)
                              : job.Plugin == Rewards.Spec.Id ? new Rewards(session, job.Category)
                              : job.Plugin == WorldLevel.Spec.Id ? new WorldLevel(session, job.Category, job.Quantity)
                              : job.Plugin == DuelActivity.Spec.Id ? new DuelActivity(session, job, _journal)
                              : job.Plugin == KiboRelease.Spec.Id ? new KiboRelease(session, job.Quantity, dryRun: job.Rounds == 0, whitelist: job.Targets)
                              : CreateHome(session, job, buildings, ArmVisit, generation);
            }
            catch { session.Dispose(); throw; }
        }
        var queue = jobs.Select(job => PrepareHistory(job, routes, denoiseMini, destination)).ToArray();
        if (observing) queue[0] = queue[0] with { ReadOnly = true };
        lock (_control)
        {
            if (CodexActive) throw new DataError("settings.running");
            if (_interactive) throw new DataError("session.hideFirst");
            if (intent != _intent || _closed) throw new DataError("error.cancelled");
            if (community != null && (community.Offer.Request != _communityRequest || !SessionIdle))
                throw new DataError("community.expired");
            if ((revisit || observing) && _engine.Active) throw new DataError("settings.running");
            if ((revisit || observing) && _cloud is { Ready: false }) throw new DataError("cloud.notConnected");
            if (_engine.Active && _exploration == null && (workflow != null || _engine.View().Workflow != null))
                throw new DataError("settings.running");
            _engine.Stop();
            _exploration = null;
            if (jobs.Length > 0)
            {
                if (_cloud is null) _local.Configure(settings.Device, bindClient ? settings.GameExe : null);
                _deviceBound = true;
            }
            else UnbindIdle();
            _runMaps = routes.ToDictionary(p => p.Key, p => p.Value.MapId);
            _patrolRoutes = routes;
            if (workflow?.Shutdown > 0) _homeAlarm.Cancel();
            generation = _homeAlarm.NewRun();
            _communityRun = community?.Board;
            var prepare = observing ? null : PrepareGame(settings, assets, revisit ? null : PrepareMainDesktop);
            if (community != null) StartCommunity(community, queue, Create, settings.GameLocale, prepare);
            else _engine.Start(queue, Create, workflow, _child ? null : GameDevice.RequestShutdown, settings.GameLocale,
                workflow?.Shutdown > 0 || observing ? null : () => DueHomeVisits(generation), ReportPatrol,
                prepareDevice: prepare);
        }
        if (!observing && jobs.Length > 0 && _device.FocusWindow()) _log.Add("device.focused");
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

    private async Task<Settings> SaveSettingsAsync(Settings candidate, CancellationToken cancel)
    {
        if (Automating) throw new DataError("settings.running");
        var next = ReadSettings(candidate) with { PpOcrV6Migrated = true };
        if ((next.GameLocale == JapaneseClient.Locale) != IsJapanese) throw new DataError("settings.locale");
        if (!_child) GameDevice.CheckShortcuts(_overlayOptions.Shortcuts, next.Device.StopKey);
        ValidateGamePaths(next);
        var library = _library;
        if (next.GameLocale != _settings.GameLocale)
        {
            string localeDir = Path.Combine(_content, "games", GameLibrary.GameId, "visual", GameLibrary.ResourceLocale(next.GameLocale));
            if (!File.Exists(Path.Combine(localeDir, "screens.json"))) throw new DataError("settings.locale");
            library = OpenLibrary(next.GameLocale);
        }
        if (IsJapanese) next = next with { PatrolRetentionDays = _settings.PatrolRetentionDays };
        bool retentionChanged = next.PatrolRetentionDays != _settings.PatrolRetentionDays;
        await _engine.WhenStopped().WaitAsync(cancel).ConfigureAwait(false);
        JsonFile.Save(ProfileFile(_root, IsJapanese, "settings.json"), next);
        _library = library;
        lock (_turnSave)
        {
            if (_calibration.Folder != CalibrationFolder(next))
            {
                _calibration.Save(true, SaveFault);
                _calibration = LoadCalibration(next);
            }
            _settings = next;
            UidMask.Enabled = next.MaskUid;
            if (_calibration.Turn.Estimate.Profile != next.TurnProfile()) ResetTurn();
        }
        if (retentionChanged) ExpirePatrolHistory();
        await UpdateCloudAsync().ConfigureAwait(false);
        BindIdle();
        _log.Add("settings.saved");
        return next;
    }
}
