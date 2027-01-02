using Apap.Games.AzurPromilia;
using Apap.Plugins.Patrol;
using Apap.Plugins.Rewards;
using Apap.Plugins.Home;
using Apap.Plugins.ShinyFarm;
using Apap.Windows;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    // Imported by the x64 inference runtime. Accept both app-local and system deployment.
    private static readonly string[] RuntimeFiles = ["msvcp140.dll", "msvcp140_1.dll", "vcruntime140.dll", "vcruntime140_1.dll"];
    private string? _chosenExe;
    private string? _chosenLauncher;
    private CancellationTokenSource? _preview;
    private CancellationTokenSource? _mapDownload;
    private volatile AtlasProgress? _mapProgress;
    private readonly AppUpdate _update;
    private bool _updating;
    private volatile bool _installingOcr;

    private readonly HashSet<string> _ocrRestart = [];

    private bool OcrRestartPending(string locale, bool available, bool requested = false)
    {
        if (locale is not ("zh-CN" or "zh-TW")) return false;
        string marker = Path.Combine(_root, $"ocr-restart-{locale}.flag");
        lock (_ocrRestart)
        {
            if (available) _ocrRestart.Remove(locale);
            else if (requested) _ocrRestart.Add(locale);
            try
            {
                if (requested && !available) File.WriteAllText(marker, "");
                else if (File.Exists(marker))
                {
                    // DISM 3010 requires a Windows reboot, not an application restart.
                    var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(marker);
                    if (!available && age.TotalMilliseconds < Environment.TickCount64) return true;
                    File.Delete(marker);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Add("ocr.installFailed", ex.GetType().Name);
            }
            return _ocrRestart.Contains(locale);
        }
    }

    private OcrReadiness CheckOcr(Settings settings)
    {
        string locale = settings.GameLocale;
        if (locale == "ja-JP") return new(locale, settings.OcrEngine, false, _library.OcrModelAvailable(), false);
        bool windows = OcrResources.Available(locale);
        bool restart = OcrRestartPending(locale, windows);
        return new(locale, settings.OcrEngine, windows,
            settings.OcrEngine != "windows" && _library.OcrModelAvailable(), _installingOcr, restart);
    }

    private void RequireOcr(Settings settings)
    {
        if (_installingOcr) throw new DataError("ocr.busy");
        if (CheckOcr(settings).Blocked) throw new DataError(settings.GameLocale == "ja-JP" ? "jp.resources" : "ocr.required");
    }

    private async Task<object> InstallOcr(string locale, CancellationToken cancel)
    {
        // Serialize admission with start/settings, but never hold the workspace lock across UAC or downloads.
        await _changes.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_updating) throw new DataError("update.busy");
            if (Automating) throw new DataError("settings.running");
            if (_installingOcr) throw new DataError("ocr.busy");
            if (locale != _settings.GameLocale) throw new DataError("error.cancelled");
            if (OcrRestartPending(locale, OcrResources.Available(locale)))
                return new { Restart = true, Available = false };
            _installingOcr = true;
        }
        finally { _changes.Release(); }
        try
        {
            bool restart = await OcrResources.InstallAsync(locale).ConfigureAwait(false);
            bool available = OcrResources.Available(locale);
            return new { Restart = OcrRestartPending(locale, available, restart), Available = available };
        }
        finally { _installingOcr = false; }
    }

    private async Task<bool> DownloadMap(string id, string source, CancellationToken cancel)
    {
        using var local = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        // Serialize admission with cache removal without holding the gate across network I/O.
        await _changes.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            lock (_control)
            {
                if (_mapDownload != null) throw new DataError("atlas.busy");
                _mapDownload = local;
            }
        }
        finally { _changes.Release(); }
        try
        {
            if (Automating) throw new DataError("settings.running");
            if (_library.Workshop.Active("map").Any()) throw new DataError("atlas.workshop");
            var png = await AtlasDownload.FetchAsync(_root, id, source, value => _mapProgress = value, local.Token);
            await _changes.WaitAsync(local.Token);
            try
            {
                local.Token.ThrowIfCancellationRequested();
                if (Automating) throw new DataError("settings.running");
                _library.InstallDownload(id, png);
                Interlocked.Increment(ref _overlayAtlasRevision);
                return true;
            }
            finally { _changes.Release(); }
        }
        catch (OperationCanceledException) when (local.IsCancellationRequested) { return false; }
        finally
        {
            lock (_control)
            {
                _mapProgress = null;
                _mapDownload = null;
            }
        }
    }

    private static T Body<T>(JsonElement value) => value.Deserialize<T>(JsonFile.Options) ?? throw new DataError("error.json");
    private static string ReadString(JsonElement obj, string field) => obj.GetProperty(field).GetString() ?? "";

    private async Task<RoutePlan> PlanPreviewAsync(Route input, CancellationToken cancel)
    {
        var (route, planner) = await PlannerAsync(input, cancel).ConfigureAwait(false);
        return planner.Plan(route, cancel);
    }

    private async Task<(Route, GroundPlanner)> PlannerAsync(Route input, CancellationToken cancel)
    {
        // Capture a consistent atlas and navigation mesh, then let edits proceed during planning.
        GameAssets assets;
        await _changes.WaitAsync(cancel).ConfigureAwait(false);
        try { assets = _library.AssetsFor(input.MapId); }
        finally { _changes.Release(); }
        cancel.ThrowIfCancellationRequested();
        var route = input.Checked(assets.Atlas, editing: true);
        return (route, new GroundPlanner(assets.Atlas, route, assets.NavMesh));
    }

    private int _commands;

    public async Task<object?> InvokeAsync(string command, JsonElement body, string? file, int intent, CancellationToken cancel)
    {
        string? tool = command switch
        {
            "workshop" when body.ValueKind == JsonValueKind.Object && body.TryGetProperty("refresh", out var refresh)
                && refresh.ValueKind == JsonValueKind.True => "workshop",
            "install" or "activate" or "unsubscribe" or "rollback" or "importPack" or "exportPack" or "playlist" => "workshop",
            "community" or "importCommunity" or "communityRun" => "community",
            "start" when body.ValueKind == JsonValueKind.Object && body.TryGetProperty("communityTask", out _) => "community",
            "importRoute" or "importShared" or "exportRoute" or "shareRoute" => "route",
            "exportWorkflow" or "exportPlaylist" => "workflow",
            "updateSusuRoutes" => "workshop",
            "selectSusuRoutes" or "mapOverlay" or "combatOverlay" or "updateWiki" or "wikiRestore" => "overlay",
            _ => null
        };
        var operation = tool == null ? null : new ToolOperation(tool, command == "workshop" ? "refresh" : command);
        // Downloads, update checks and queued edits can outlive the _changes critical section.
        lock (_control)
        {
            if (_closed) throw new DataError("error.cancelled");
            _commands++;
        }
        try
        {
            object? value;
            try { value = await ExecuteAsync(command, body, file, intent, cancel, operation).ConfigureAwait(false); }
            catch (Exception error) when (operation != null) { operation.Finish(_log, FaultKey(error, command)); throw; }
            if (command != "playlist") operation?.Finish(_log, value == null ? "error.cancelled" : "ok",
                command == "wikiRestore" && value is int count ? count : null);
            return value;
        }
        finally { FinishCommand(command, intent); }
    }

    private async Task<object?> ExecuteAsync(string command, JsonElement body, string? file, int intent, CancellationToken cancel,
        ToolOperation? operation)
    {
        if (_child && command is "setAutoCheck" or "setPreviewUpdates" or "setUpdateProxy" or "downloadUpdate"
            or "testUpdateSource" or "cancelUpdate" or "applyUpdate" or "openReleases" or "openAboutLink" or "installOcr" or "downloadRuntime")
            throw new DataError("session.guard.install");
        if (command is "explorationArchive" or "history" or "flowLogs" or "batches" or "track" or "dailyChestsPlan" or "patrolEstimates")
        {
            await _engine.WhenStopped(retiringOnly: true).WaitAsync(TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
            await _journal.FlushAsync(cancel).ConfigureAwait(false);
        }
        switch (command)
        {
            case "confirmUpdate":
                if (!_child) UpdateInstaller.ConfirmStartup();
                return !_child;
            case "setUpdateProxy":
                _update.SetProxy(Body<UpdateProxy>(body));
                return _update.Status();
            case "storageUsage": return await StorageUsage(_root, cancel).ConfigureAwait(false);
            case "logHistory":
                return LogHistory.Read(_root, _log.SessionId, body.GetProperty("session").GetString(), body.GetProperty("before").GetInt64());
            // Only the converter sees the whole selection, including unreadable files and skipped rows.
            case "conversionResult":
            {
                string action = ReadString(body, "action");
                if (action is not ("preview" or "save")) throw new DataError("error.json");
                int succeeded = body.GetProperty("succeeded").GetInt32(), failed = body.GetProperty("failed").GetInt32();
                int skipped = body.GetProperty("skipped").GetInt32(), readFailed = body.GetProperty("readFailed").GetInt32();
                string result = succeeded == 0 ? (failed > 0 ? "failed" : "skipped")
                    : failed > 0 || skipped > 0 ? "partial" : "ok";
                new ToolOperation("convert", action).Finish(_log, result, succeeded + failed + skipped,
                    body.GetProperty("durationMs").GetInt64(), $" succeeded={succeeded} failed={failed} skipped={skipped} readFailed={readFailed}");
                return true;
            }
            case "workflowResult":
            {
                var result = ReadString(body, "result");
                if (result is not ("ok" or "memoryOnly" or "wf.badFile" or "wf.tooLarge" or "storage.io" or
                    "wf.missingRoutes" or "wf.exportSimple" or "pack.routeUnavailable")) result = "failed";
                string action = body.TryGetProperty("action", out var value) && value.GetString() is "exportPlaylist" or "exportWorkflow"
                    ? value.GetString()! : "importWorkflow";
                var receipt = body.TryGetProperty("sourcePack", out var sourcePack)
                    ? new ToolOperation("workshop", "playlist") { PackId = ReadString(sourcePack, "id"), Version = ReadString(sourcePack, "version") }
                    : new ToolOperation("workflow", action);
                receipt.Finish(_log, result, count: body.GetProperty("count").GetInt32(), durationMs: body.GetProperty("durationMs").GetInt64());
                return true;
            }
            case "setAutoCheck":
                _update.SetAutoCheck(body.GetProperty("enabled").GetBoolean());
                return _update.Status();
            case "setPreviewUpdates":
                _update.SetPreview(body.GetProperty("enabled").GetBoolean());
                return _update.Status();
            case "checkUpdate":
                bool startup = body.TryGetProperty("startup", out var automatic) && automatic.GetBoolean();
                if (_child) return startup ? _update.Status() : throw new DataError("session.guard.install");
                try { await _update.CheckAsync(Build, cancel, startup); }
                catch (DataError ex) when (startup) { _log.Add(ex.Key, ex.InnerException?.GetType().Name ?? ""); }
                return _update.Status();
            case "downloadUpdate":
                await _update.DownloadAsync(_root, cancel, body.GetProperty("source").GetString() ?? "auto");
                return _update.Status();
            case "testUpdateSource":
                return await _update.TestSourceAsync(body.GetProperty("source").GetString() ?? "auto", cancel);
            case "cancelUpdate": _update.Cancel(); return true;
            case "updateStatus": return _update.Status();
            case "openReleases":
            case "openAboutLink":
                var url = command == "openReleases" ? AppUpdate.Repository + "/releases" : ReadString(body, "target") switch
                {
                    "project" => AppUpdate.Repository,
                    "issues" => AppUpdate.Repository + "/issues",
                    "group" => "https://qm.qq.com/q/CRAQ5MlAXK",
                    "license" => AppUpdate.Repository + "/blob/NEXT-main/LICENSE",
                    "bwiki" => "https://wiki.biligame.com/ap/",
                    "promilia" => "https://promilia.wiki/",
                    "susu" => "https://lsxy.ffsusu.com/",
                    "susuLicense" => "https://creativecommons.org/licenses/by-nc/4.0/deed.zh-hans",
                    _ => throw new DataError("error.command")
                };
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
                    { UseShellExecute = true })) return true;
            case "farmNotifications" or "notifySettings" or "setNotify" or "testNotify": return await NotifyCommand(command, body, cancel).ConfigureAwait(false);
            case "wikiSpecies": return SpeciesNames();
            case "susuRoutes": return _susu;
            case "updateSusuRoutes": return await UpdateSusu(cancel).ConfigureAwait(false);
            case "updateWiki":
                await UpdateWiki(cancel).ConfigureAwait(false);
                return Snapshot(false);
            case "downloadMap": return await DownloadMap(ReadString(body, "id"), ReadString(body, "source"), cancel);
            case "mapProgress": return _mapProgress;
            case "cancelMap":
                lock (_control) _mapDownload?.Cancel();
                return true;
            case "pause":
            case "stop":
            case "resume":
            case "ping": return Snapshot(false);
            case "readiness":
                bool runtime = RuntimeFiles.All(name => File.Exists(Path.Combine(AppContext.BaseDirectory, name)) ||
                    File.Exists(Path.Combine(Environment.SystemDirectory, name)));
                if (_cloud is { } cloudDevice)
                    return new
                    {
                        Runtime = runtime,
                        Display = cloudDevice.Ready ? true : (bool?)null,
                        Ocr = CheckOcr(_settings),
                        Cloud = CloudStatus()
                    };
                return new
                {
                    Runtime = runtime,
                    Display = OverlayWindow.MeetsDisplayRequirement(_settings.Device, _device.Status.WindowId),
                    Ocr = CheckOcr(_settings)
                };
            case "installOcr": return await InstallOcr(ReadString(body, "locale"), cancel);
            case "downloadRuntime":
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://aka.ms/vs/17/release/vc_redist.x64.exe") { UseShellExecute = true })) return true;
            case "windows": return GameDevice.Windows();
            case "cloudStatus": return await CloudStatusAsync(cancel).ConfigureAwait(false);
            case "watchPreview": return true;
            case "screenshot": return SaveScreenshot();
            case "feedbackMark": return true; // Already stopped and queued by ReceiveControl.
            case "openExports": GameDevice.OpenDirectory(Directory.CreateDirectory(ExportFolder).FullName); return true;
            case "copyScreenshot": return await CopyScreenshot(cancel).ConfigureAwait(false);
            case "openScreenshots": GameDevice.OpenDirectory(Directory.CreateDirectory(ShotFolder).FullName); return true;
            case "openData": GameDevice.OpenDirectory(_root); return true;
            case "chooseLauncher":
                if (file != null) _chosenLauncher = file;
                return file;
            case "chooseExe":
                if (file != null) _chosenExe = file;
                return file;
            case "cycles": return _journal.Cycles(GameDay.Today);
            case "lineEvents": return _journal.LineEvents(ReadString(body, "scope"),
                body.TryGetProperty("kind", out var kind) ? kind.GetString() : null);
            case "patrolResults": return _journal.RouteResults(Patrol.Spec.Id);
            case "patrolEstimates": break;
            case "lastPatrol": return _journal.LastFinished(Patrol.Spec.Id);
            case "eggPlan": return EggPreview(body);
            case "eggPhotos": return await EggGallery(body, cancel).ConfigureAwait(false);
            case "eggEvidence": return EggEvidence(body);
            case "eggSkip": return SkipEgg(body);
            case "dailyChestsPlan": return DailyChestsPlan(body);
            case "flowLogs": return _journal.FlowLogs(body.GetProperty("id").GetGuid(), body.GetProperty("page").GetInt32());
            case "batches":
                var batchPlugin = ReadString(body, "plugin");
                return _journal.Batches(body.GetProperty("page").GetInt32(), body.GetProperty("size").GetInt32(),
                    batchPlugin, batchPlugin == Apap.Plugins.Farm.Farm.Spec.Id && body.TryGetProperty("combined", out var combined)
                        && combined.GetBoolean() ? FarmBatch.Id : null);
            case "batchPlan":
            {
                var json = _journal.PlanSnapshot(body.GetProperty("id").GetInt64(), body.GetProperty("slot").GetInt32());
                if (json == null) return null;
                using var snapshot = JsonDocument.Parse(json);
                var root = snapshot.RootElement;
                var entries = root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root];
                List<object> plans = [];
                foreach (var entry in entries)
                {
                    cancel.ThrowIfCancellationRequested();
                    try
                    {
                        var route = RouteConversion.ReadLocal(entry);
                        plans.Add(new { route, plan = await PlanPreviewAsync(route, cancel).ConfigureAwait(false) });
                    }
                    catch (Exception e) when (e is DataError or JsonException) { /* Keep the other historical lines. */ }
                }
                return new { plans, missing = entries.Length == 0 || plans.Count != entries.Length };
            }
            case "explorationArchive":
                var archiveFilter = Body<ArchiveFilter>(body);
                return await Task.Run(() => _kiboResources.Archive(_journal, archiveFilter, KiboCatalog, cancel), cancel).ConfigureAwait(false);
            case "history":
            {
                int page = body.GetProperty("page").GetInt32(), size = body.GetProperty("size").GetInt32();
                string? plugin = body.TryGetProperty("plugin", out var filter) ? filter.GetString() : null;
                return plugin == "other"
                    ? _journal.OtherHistory(page, size, Patrol.Spec.Id, Apap.Plugins.Farm.Farm.Spec.Id, FarmBatch.Id)
                    : _journal.History(page, size, plugin);
            }
            case "walkHeights":
            {
                string mapId = ReadString(body, "mapId");
                if (!GameLibrary.Supported(mapId)) return Array.Empty<double>();
                GameAssets assets;
                await _changes.WaitAsync(cancel).ConfigureAwait(false);
                try { assets = _library.AssetsFor(mapId); }
                finally { _changes.Release(); }
                return assets.NavMesh?.WalkHeights(assets.Atlas,
                    new(body.GetProperty("x").GetDouble(), body.GetProperty("y").GetDouble())) ?? [];
            }
            case "relief":
            {
                string mapId = ReadString(body, "mapId");
                if (!GameLibrary.Supported(mapId)) return null;
                string filePath = Path.Combine(BundledGameContent, "kibo", "v1", $"relief-{mapId}.json");
                if (!File.Exists(filePath)) return null;
                var data = JsonFile.Read<Dictionary<string, JsonElement>>(filePath);
                GameAssets assets;
                await _changes.WaitAsync(cancel).ConfigureAwait(false);
                try { assets = _library.AssetsFor(mapId); }
                finally { _changes.Release(); }
                if (assets.BossStarts.Length == 0) data.Remove("bossStarts");
                if (assets.NavMesh is { } mesh)
                {
                    try
                    {
                        var surface = await Task.Run(() => mesh.LocalSurface(assets.Atlas, cancel), cancel).ConfigureAwait(false);
                        if (surface != null) data["surface"] = JsonSerializer.SerializeToElement(surface);
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException) { /* Optional local grid. */ }
                }
                return data;
            }
            case "kiboCatalog": return KiboCatalog(ReadString(body, "mapId"));
            case "observedSites":
            {
                string area = ReadString(body, "mapId");
                return await Task.Run(() => _journal.ObservedSites(area, KiboCatalog(area).Version, GameDay.Today), cancel).ConfigureAwait(false);
            }
            case "visitedSites":
                return await Task.Run(() => VisitedSites(ReadString(body, "mapId"), cancel), cancel).ConfigureAwait(false);
            case "cursorCatalog":
                return await _kiboResources.CursorCatalog(_root, BundledGameContent, body.GetProperty("refresh").GetBoolean(), cancel);
            case "kiboDetail": return KiboDetail(ReadString(body, "mapId"), body.GetProperty("id").GetInt64());
            case "communityCancel": return true;
            case "codexList": return CodexState();
            case "codexSetSkill":
                return CodexSetSkill(ReadString(body, "id"), body.GetProperty("skillCount").GetInt32(),
                    body.TryGetProperty("owned", out var ownedEl) && ownedEl.GetBoolean(),
                    body.TryGetProperty("starBondRemaining", out var starEl) && starEl.ValueKind == JsonValueKind.Number ? starEl.GetInt32() : null);
            case "codexScanStop": return StopCodex(false);
            case "codexFarmStop": return StopCodex(true);
            case "discoveries":
                return MappedDiscoveries(body.GetProperty("page").GetInt32(), body.GetProperty("size").GetInt32());
            case "track":
                return _journal.Track(body.GetProperty("id").GetInt64(),
                    body.TryGetProperty("before", out var before) ? before.GetInt64() : null,
                    body.TryGetProperty("through", out var through) ? through.GetInt64() : null);
            case "flightLayers":
            case "planFlight":
            {
                var draft = Body<Route>(body.GetProperty("route"));
                GameAssets assets;
                await _changes.WaitAsync(cancel).ConfigureAwait(false);
                try { assets = _library.AssetsFor(draft.MapId); }
                finally { _changes.Release(); }
                if (command == "flightLayers")
                    return await Task.Run(() => FlightPlanner.Profile(draft, assets, cancel), cancel).ConfigureAwait(false);
                var clearance = body.GetProperty("clearance").GetDouble();
                var preserve = body.GetProperty("preserve").GetBoolean();
                bool flyOver = body.TryGetProperty("flyOver", out var upper) && upper.GetBoolean();
                return await Task.Run(() => FlightPlanner.Generate(draft, assets, clearance, preserve, cancel, flyOver),
                    cancel).ConfigureAwait(false);
            }
            case "planSpawns":
            {
                string mapId = ReadString(body, "mapId");
                var ids = Body<string[]>(body.GetProperty("ids"));
                bool nearest = body.GetProperty("nearest").GetBoolean();
                bool merge = body.TryGetProperty("merge", out var combine) ? combine.GetBoolean() : nearest;
                string travel = body.TryGetProperty("travel", out var mode) ? mode.GetString() ?? "auto" : "auto";
                string? start = body.TryGetProperty("start", out var chosen) ? chosen.GetString() : null;
                bool patrol = !body.TryGetProperty("patrol", out var sweep) || sweep.GetBoolean();
                var fences = Body<WorldPoint[][]>(body.GetProperty("fences"));
                var roads = Body<WorldPoint[][]>(body.GetProperty("roads"));
                GameAssets assets;
                KiboMap catalog;
                await _changes.WaitAsync(cancel).ConfigureAwait(false);
                try { assets = _library.AssetsFor(mapId); catalog = KiboCatalog(mapId); }
                finally { _changes.Release(); }
                return await Task.Run(() => SpawnRoute.Generate(assets.Atlas, assets.NavMesh, catalog,
                    [.. assets.Teleports, .. assets.BossStarts], ids, nearest, fences, roads, cancel, travel, patrol, start, assets.Terrain, merge),
                    cancel).ConfigureAwait(false);
            }
            case "suggestCircuit":
            {
                var (route, planner) = await PlannerAsync(Body<Route>(body.GetProperty("route")), cancel).ConfigureAwait(false);
                int index = body.GetProperty("index").GetInt32();
                if ((uint)index >= (uint)route.Points.Length) throw new DataError("route.pointCount");
                var point = route.Points[index];
                return route.Purpose == RoutePurpose.Mixed && point.Station is { Soft: 0, Inner: null }
                    ? planner.SuggestSpawnCircuit(point, cancel) : planner.SuggestCircuit(point, cancel);
            }
            case "preview":
                // Saved routes share the planner, but only successive draft edits supersede each other.
                var input = Body<Route>(body.GetProperty("route"));
                if (body.TryGetProperty("background", out var background) && background.GetBoolean())
                    return await PlanPreviewAsync(input, cancel).ConfigureAwait(false);
                using (var local = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                {
                    lock (_control)
                    {
                        _preview?.Cancel();
                        _preview = local;
                    }
                    try
                    {
                        return await PlanPreviewAsync(input, local.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        lock (_control) if (_preview == local) _preview = null;
                    }
                }
        }

        if (file != null && command is "exportRoute" or "exportPack" or "exportPlaylist" or "exportWorkflow" or "diagnostics" or "exportStorage")
        {
            string full = Path.GetFullPath(file);
            if (full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                full.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                throw new DataError("storage.invalidPath");
        }
        if (command == "exportStorage")
        {
            if (file == null) return null;
            CheckToolDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            CheckToolDirectory(_journal.DirectoryPath);
            return await StorageFiles.ExportAsync(_root, _journal, file, cancel).ConfigureAwait(false);
        }

        await _changes.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            cancel.ThrowIfCancellationRequested();
            string Id() => ReadString(body, "id");
            string Ver() => ReadString(body, "version");
            double Scale() => body.GetProperty("metersPerPixel").GetDouble();
            var workshop = _library.Workshop;
            if (command is "install" or "activate" or "unsubscribe" or "rollback" or "exportPack")
            {
                string id = Id();
                operation!.PackId = id;
                if (command == "install")
                {
                    var target = workshop.InstallTarget(id);
                    operation.Version = target.Version;
                    if (target.Update) operation.Action = "upgrade";
                }
                else operation.Version = command is "activate" or "exportPack" ? Ver() : workshop.ActiveVersion(id);
            }
            if (_updating) throw new DataError("update.busy");
            if (_installingOcr && command is "settings" or "applyUpdate") throw new DataError("ocr.busy");
            if (Automating && command is "chooseMap" or "selectMap" or "calibrate" or "install" or "activate" or "rollback"
                or "unsubscribe" or "importPack" or "settings" or "resetTurn" or "cloudConnect" or "cloudDisconnect")
                throw new DataError("settings.running");

            var confirmed = command == "start" && body.TryGetProperty("communityTask", out _)
                ? ConfirmCommunityTask(body, intent, operation!) : null;
            if (command is "start" or "explore" or "farmRecordStart")
                await _engine.WhenStopped(retiringOnly: true).WaitAsync(TimeSpan.FromSeconds(5), cancel).ConfigureAwait(false);
            if (_cloud is not null && command is ("start" or "explore" or "codexScanStart" or "codexFarmStart"))
                await PrepareCloudAsync(command, intent, cancel).ConfigureAwait(false);
            switch (command)
            {
                case "community" or "importCommunity" or "communityRun":
                    return await CommunityAsync(command, body, file, intent, operation!, cancel).ConfigureAwait(false);
                case "codexScanStart": return StartCodex(false, intent);
                case "codexFarmStart": return StartCodex(true, intent);
                case "applyUpdate":
                    if (Automating) throw new DataError("settings.running");
                    _update.Install((zip, release) => UpdateInstaller.Launch(zip, release, _root, Program.Text("update.failed"), cancel));
                    _updating = true;
                    return true;
                case "japaneseClient":
                    if (_installingOcr) throw new DataError("ocr.busy");
                    if (Automating) throw new DataError("settings.running");
                    await _engine.WhenStopped().WaitAsync(cancel).ConfigureAwait(false);
                    cancel.ThrowIfCancellationRequested();
                    SwitchJapanese(body.GetProperty("enabled").GetBoolean());
                    await UpdateCloudAsync().ConfigureAwait(false);
                    BindIdle();
                    goto case "init";
                case "init":
                    return new
                    {
                        Settings = _settings, _library.Atlas, Atlases = _library.Atlases(), _library.PreferredRoute, Routes = _library.Routes(),
                        Plugins, Snapshot = Snapshot(false),
                        Version = VersionText, ReleaseTag = AppUpdate.BuildTag(Build), AwaitingStartup = !_child && UpdateInstaller.AwaitingStartup,
                        DataRoot = _root, SessionChild = _child, SessionLogin = _child && Interlocked.Exchange(ref _loginPending, 0) == 1,
                        CanInstallUpdate = !_child && UpdateInstaller.Published,
                        Cycles = _journal.Cycles(GameDay.Today)
                    };
                case "resetTurn":
                    ResetTurn();
                    return Snapshot(false);
                case "cloudConnect":
                    await PrepareCloudAsync(command, intent, cancel).ConfigureAwait(false);
                    return await CloudStatusAsync(cancel).ConfigureAwait(false);
                case "cloudDisconnect": return await CloudDisconnectAsync().ConfigureAwait(false);
                case "settings":
                    var next = Body<Settings>(body.GetProperty("settings"));
                    if (!string.IsNullOrWhiteSpace(next.LauncherExe) && next.LauncherExe != _settings.LauncherExe && next.LauncherExe != _chosenLauncher)
                        throw new DataError("settings.exe");
                    if (!string.IsNullOrWhiteSpace(next.GameExe) && next.GameExe != _settings.GameExe && next.GameExe != _chosenExe)
                        throw new DataError("settings.exe");
                    return await SaveSettingsAsync(next, cancel).ConfigureAwait(false);
                case "selectMap":
                    _library.SelectMap(Id());
                    return new { _library.Atlas, Atlases = _library.Atlases(), _library.PreferredRoute, Routes = _library.Routes() };
                case "chooseMap": return file == null ? null : _library.ImportMap(file, Scale(), Ver());
                case "calibrate": return _library.Calibrate(Scale(), Ver());
                case "routes": return _library.Routes();
                case "patrolEstimates":
                {
                    var ids = Body<string[]>(body.GetProperty("ids"));
                    if (ids.Length > 257 || ids.Any(string.IsNullOrWhiteSpace)) throw new DataError("error.queue");
                    var history = _journal.RecentDurations(Patrol.Spec.Id);
                    var estimates = new Dictionary<string, PatrolDuration>();
                    var maps = new Dictionary<string, GameAssets>();
                    double panel = _flightSpeed.Effective(Environment.TickCount64);
                    foreach (string id in ids.Distinct())
                    {
                        var line = _library.Get(id);
                        if (!RoutePurpose.Accepts(line, Patrol.Spec.Id)) continue;
                        if (!maps.TryGetValue(line.MapId, out var assets)) maps[line.MapId] = assets = _library.AssetsFor(line.MapId);
                        if (line.PreviewReason(() => (assets.Atlas.Version, assets.Terrain)) != null) continue;
                        estimates[id] = PatrolDuration.For(line, history,
                            _settings.MoveMetersPerSecond, panel, line.SpatialVersion == null ? null : assets.Terrain);
                    }
                    return estimates;
                }
                case "route": return _library.Get(Id(), editing: true);
                case "shareRoute":
                    var shared = _library.Get(Id());
                    return shared with
                    {
                        Id = "", BaseHash = null, Revision = 1, SourceId = null, FarmOptions = null,
                        FarmOrigin = null, V92Profile = null,
                        Points = shared.Points.Select(point => point with { V92Options = null }).ToArray()
                    };
                case "importShared":
                    var received = Body<Route>(body.GetProperty("route"));
                    if (received.Points == null || received.Points.Any(point => point == null))
                        throw new DataError("route.invalid");
                    return _library.Save(received with
                    {
                        Id = "", BaseHash = null, SourceId = null, Revision = 1, FarmOptions = null,
                        FarmOrigin = null, V92Profile = null,
                        Points = received.Points.Select(point => point with { V92Options = null }).ToArray()
                    }, asCopy: true);
                case "saveRoute":
                    var route = Body<Route>(body.GetProperty("route"));
                    bool asCopy = body.GetProperty("asCopy").GetBoolean();
                    if (!asCopy && _engine.UsesRoute(route.Id)) throw new DataError("route.running");
                    return _library.Save(route, asCopy);
                case "deleteRoute":
                    if (_engine.UsesRoute(Id())) throw new DataError("route.running");
                    _library.Delete(Id(), body.TryGetProperty("baseHash", out var hash) ? hash.GetString() : null);
                    return true;
                case "convertRoutes":
                    return _library.ConvertRoutes(ReadString(body, "source"), ReadString(body, "mapId"), cancel,
                        body.TryGetProperty("mixed", out var mixed) && mixed.GetBoolean());
                case "importRoute":
                    if (file == null) return null;
                    return _library.ImportRoute(file, body.TryGetProperty("purpose", out var purpose) &&
                        purpose.GetString() == FarmBatch.Id ? FarmBatch.Id : null);
                case "exportWorkflow":
                    if (file == null) return null;
                    if (!string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase))
                        throw new DataError("wf.badFile");
                    JsonFile.Save(file, body);
                    return file;
                case "exportPlaylist":
                    if (file != null) _library.ExportPlaylist(Body<Job[]>(body.GetProperty("jobs")), file);
                    return file;
                case "exportRoute":
                    if (file != null) _library.Export(Id(), file);
                    return file;
                case "combatOverlay":
                    SaveOverlay(_overlayOptions, combat: Body<CombatDisplay>(body));
                    return Snapshot(false);
                case "wikiRestorePreview":
                    return PreviewWikiRestore(body.GetProperty("current").GetBoolean(), ReadString(body, "mode"),
                        Body<string[]>(body.GetProperty("layers")));
                case "wikiRestore":
                    return RestoreWiki(ReadString(body, "token"));
                case "selectSusuRoutes":
                    SelectSusu(ReadString(body, "mapId"), Body<SusuSegmentSelection[]>(body.GetProperty("segments")), body.GetProperty("show").GetBoolean());
                    return Snapshot(false);
                case "mapOverlay":
                    EditOverlay(body.TryGetProperty("isSusuProfile", out var susuProfile) && susuProfile.GetBoolean(),
                        options => options.ApplyPatch(body), body.TryGetProperty("reset", out var reset) && reset.GetBoolean());
                    return Snapshot(false);
                case "farmRecordStart": return StartFarmRecording(body, intent);
                case "farmRecordFinish": return await EndFarmRecording(body.GetProperty("discard").GetBoolean(), cancel).ConfigureAwait(false);
                case "explore":
                    Explore(ReadString(body, "mapId"), Body<ExploreOptions>(body.GetProperty("mode")), intent);
                    return Snapshot(false);
                case "start":
                    var workflow = body.TryGetProperty("workflow", out var flow) ? Body<Workflow>(flow) : null;
                    if (_child && workflow?.Shutdown > 0) throw new DataError("session.guard.shutdown");
                    if (workflow?.Shutdown > 0 && file != "confirmed") throw new DataError("wf.cancelledPower");
                    Start(confirmed == null ? Body<Job[]>(body.GetProperty("jobs")) : [confirmed.Job], intent, workflow,
                        community: confirmed);
                    return Snapshot(false);
                case "mark":
                    var position = Body<WorldPoint>(body.GetProperty("position"));
                    var markAtlas = body.TryGetProperty("mapId", out var map) && map.ValueKind == JsonValueKind.String
                        ? _library.AssetsFor(map.GetString()!).Atlas : _library.Atlas;
                    if (!markAtlas.Contains(position)) throw new DataError("route.bounds");
                    string note = ReadString(body, "detail").Trim();
                    return _journal.Mark("discovery.manual", position, markAtlas.Id, "local",
                        note[..Math.Min(note.Length, 512)]);
                case "previewStorage":
                case "cleanStorage":
                    if (Automating) throw new DataError("settings.running");
                    await _engine.WhenStopped().WaitAsync(cancel).ConfigureAwait(false);
                    return await ManageStorage(command, body, cancel).ConfigureAwait(false);
                case "selectArchive":
                    if (Automating) throw new DataError("settings.running");
                    await _engine.WhenStopped().WaitAsync(cancel).ConfigureAwait(false);
                    _journal.SelectArchive(ReadString(body, "name"));
                    lock (_visits) _visits.Clear();
                    return true;
                case "archiveAnnotation":
                    _journal.AnnotateArchive(body.GetProperty("id").GetInt64(), ReadString(body, "source"),
                        body.GetProperty("timestamp").GetInt64(), body.GetProperty("assign").GetBoolean(), body.GetProperty("missed").GetBoolean());
                    return true;
                case "reviewDiscovery":
                    return _journal.ReviewDiscovery(body.GetProperty("id").GetInt64(), ReadString(body, "mapId"),
                        ReadString(body, "state"));
                case "deleteMark":
                    return _journal.DeleteMark(body.GetProperty("id").GetInt64());
                case "resolveLine":
                    return _journal.ResolveLine(body.GetProperty("id").GetInt64(), ReadString(body, "state"));
                case "forgetLine":
                    return _journal.Forgetline(body.GetProperty("id").GetInt64());
                case "diagnostics":
                    if (file != null)
                    {
                        var packs = workshop.ActiveVersions();
                        var viewedAt = DateTimeOffset.UtcNow;
                        var runView = _engine.View();
                        int images = body.GetProperty("images").GetInt32();
                        using var frame = images > 0 && _child && !Automating ? _local.Acquire() : null;
                        var devStatus = _device.Status;
                        var idleFrame = frame != null && frame.CaptureId == devStatus.CaptureId && frame.WindowId == devStatus.WindowId &&
                            frame.WindowId == ChildGame?.WindowId ? frame : null;
                        if (idleFrame != null) devStatus = devStatus with { Capture = idleFrame.Source, Content = idleFrame.Content };
                        RecentLog.Snapshot snapshot;
                        Task<Diagnostics.MarkResult>[] marks;
                        lock (_markBoundary)
                        {
                            snapshot = _log.MarkSession();
                            marks = images > 0 ? _diagnostics.Marks(runView.StartId) : [];
                        }
                        var context = ResolveMark(runView);
                        var chests = BuildDailyChestsDiagnosticSummary(context, devStatus);
                        var atlas = ResolveDiagnosticAtlas(context.MapId);
                        var shots = await Task.WhenAll(marks).ConfigureAwait(false);
                        bool complete = _diagnostics.Export(file, images, context.State,
                            _settings, atlas, devStatus, VersionText, packs, _text, chests,
                            snapshot: snapshot, marks: shots, viewedAt: viewedAt, idleFrame: idleFrame);
                        return new { path = file, complete };
                    }
                    return null;
                case "workshop":
                    if (!body.GetProperty("refresh").GetBoolean()) return workshop.Items();
                    if (Automating) throw new DataError("settings.running");
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(35));
                        await workshop.RefreshAsync(_settings.CatalogUrl, timeout.Token).ConfigureAwait(false);
                    }
                    break;
                case "install":
                    using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                    {
                        timeout.CancelAfter(TimeSpan.FromSeconds(150));
                        await workshop.SubscribeAsync(Id(), timeout.Token).ConfigureAwait(false);
                    }
                    break;
                case "activate": workshop.Activate(Id(), Ver()); break;
                case "unsubscribe": workshop.Unsubscribe(Id()); break;
                case "rollback":
                    workshop.Rollback(Id());
                    operation!.Version = workshop.ActiveVersion(Id());
                    break;
                case "playlist":
                    // Attribute the copied jobs to the active manifest, never to fields in playlist.json.
                    string playlistId = Id();
                    operation!.PackId = playlistId;
                    var pack = new PackVersion(playlistId, workshop.ActiveVersion(playlistId) ?? throw new DataError("pack.missing"));
                    operation.Version = pack.Version;
                    var playlist = _library.Playlist(pack.Id);
                    if (playlist.Length == 0) throw new DataError("error.queue");
                    return playlist.Select(job => job with { SourcePack = pack }).ToArray();
                case "importPack":
                    if (file == null) return null;
                    workshop.Import(file, identified: imported =>
                    {
                        operation!.PackId = imported.Id;
                        operation.Version = imported.Version;
                    });
                    break;
                case "exportPack":
                    if (file != null) workshop.Export(Id(), Ver(), file);
                    return file;
                default: throw new DataError("error.command");
            }
            _library.Reload();
            return workshop.Items();
        }
        finally { _changes.Release(); }
    }
}
