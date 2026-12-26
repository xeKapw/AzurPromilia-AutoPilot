using Apap.Games.AzurPromilia;
using Apap.Plugins.DailyChests;
using Apap.Plugins.JapaneseClient;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private sealed record ChestDisplay(string Map, string Id, string Title, DateOnly Cycle, Route? Segment = null,
        long RunId = 0, long TrailStart = 0, string? SegmentTitle = null);
    private volatile ChestDisplay? _chestDisplay;
    private volatile string _lastChestTarget = "";

    private AtlasInfo ResolveDiagnosticAtlas(string mapId)
    {
        if (!string.IsNullOrWhiteSpace(mapId) && GameLibrary.Supported(mapId))
        {
            try { return _library.AssetsFor(mapId).Atlas; }
            catch (Exception) { }
        }
        return _library.Atlas;
    }

    private void OnLogAdded(LogLine entry)
    {
        if (entry.Key is "dailyChests.target" or "dailyChests.handoff" or "dailyChests.result" or
            "dailyChests.sweepEmpty" or "dailyChests.review" &&
            !string.IsNullOrWhiteSpace(entry.Detail))
            _lastChestTarget = $"{entry.Key}: {entry.Detail}";

        if (!_settings.Developer || _closed || _engine == null || _device == null) return;

        string? reason = entry.Key switch
        {
            "nav.regionPause" => "region_pause",
            "nav.reanchor" or "nav.flightLost" or "nav.stallDetected" => "nav_anomaly",
            "dailyChests.bossEscape" => "boss_escape",
            "dailyChests.review" => "chest_review",
            "dailyChests.sweepCenter" => "sweep_center",
            "dailyChests.sweepEmpty" => "sweep_empty",
            _ => null
        };
        if (reason == null) return;

        var (state, map, _) = ResolveMark(_engine.View(false, false));
        if (reason == "sweep_empty" && _diagnostics.TryCommitPendingSweepEmpty(state, entry.Detail)) return;
        var frame = _device.Acquire();
        if (frame == null) return;
        double? speed = _flightSpeed.Estimate == null ? null : _flightSpeed.Effective(Environment.TickCount64);
        _diagnostics.QueueIncidentSnapshot(reason, entry.Detail, frame, state, ResolveDiagnosticAtlas(map), speed,
            bypassThrottle: reason is "sweep_center" or "sweep_empty");
    }

    private object? BuildDailyChestsDiagnosticSummary(MarkContext context, DeviceStatus device)
    {
        var state = context.State;
        if (state.Plugin != DailyChestsActivity.Spec.Id) return null;
        var cycle = context.Chest?.Cycle ?? _chestLedger.ResolveCycleDate(DateTimeOffset.UtcNow);
        // Capture only the running activity's in-memory ledger. Never load another cycle on F11.
        var completed = _chestLedger.CompletedChestIds(cycle).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        var (incidents, hasEmpty) = _diagnostics.IncidentStats(state.StartId);
        return new
        {
            cycleDate = cycle.ToString("yyyy-MM-dd"),
            mapId = context.MapId,
            activeSegmentId = state.RouteId,
            activeSegmentTitle = context.Chest?.SegmentTitle ?? context.Chest?.Title ?? "",
            lastChestEvent = _lastChestTarget,
            completedCount = completed.Length,
            completedChestIds = completed,
            flightSpeed = _flightSpeed.Estimate == null ? (double?)null : Math.Round(_flightSpeed.Effective(Environment.TickCount64), 2),
            clientResolution = device.Width > 0 ? $"{device.Width}x{device.Height}" : "unknown",
            developerMode = _settings.Developer,
            inMemoryIncidentSnapshots = incidents,
            hasLastSweepEmptySnapshot = hasEmpty
        };
    }

    private string ChestTitle(DailyChestsFactory.Plan plan, PlannedChestSegment segment, int index)
    {
        string label = plan.Labels.GetValueOrDefault(segment.Route.Points[0].Position, segment.SegmentId);
        string title = $"{index + 1:D2} {label.Split('·')[0].Trim()}";
        return segment.TouchdownResetsByWaypointIndex == null ? title : title + " · " + _text("dailyChests.cave");
    }

    private Dictionary<string, string> ChestRuns(string mapId, DateOnly cycle)
    {
        var latest = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int page = 1; ; page++)
        {
            var history = _journal.History(page, 100, DailyChestsActivity.Spec.Id, ProgressProfile);
            foreach (var row in history.Items)
            {
                if (_chestLedger.ResolveCycleDate(row.Time) < cycle) return latest;
                if ((row.MapId == mapId || row.MapId.Length == 0) && row.RouteId.Length > 0 &&
                    _chestLedger.ResolveCycleDate(row.Time) == cycle)
                    latest.TryAdd(row.RouteId, row.Status);
            }
            if (page * 100 >= history.Total) return latest;
        }
    }

    private object DailyChestsPlan(JsonElement body)
    {
        string? requested = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("mapId", out var id)
            ? id.GetString() : null;
        string mapId = string.IsNullOrWhiteSpace(requested) ? _library.Atlas.Id : requested;
        var cycleDate = _chestLedger.ResolveCycleDate(DateTimeOffset.UtcNow);
        object Empty() => new { mapId, configured = false, cycleDate, segments = Array.Empty<object>() };
        if (!GameLibrary.Supported(mapId)) return Empty();
        DailyChestsFactory.Plan plan;
        AtlasInfo atlas;
        try
        {
            var target = _library.AssetsFor(mapId);
            atlas = target.Atlas;
            if (target.MapPath == null || target.NavMesh == null && !DailyChestsFactory.HasBakedStaticNav(target.Atlas.Id, _content, _root)) return Empty();
            plan = ReadChestPlan(target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError or JsonException or KeyNotFoundException)
        {
            return Empty();
        }

        var runs = ChestRuns(mapId, cycleDate);
        lock (_progress)
        {
            LoadChestLedger(cycleDate);
            var segments = plan.Segments.Select((segment, index) =>
            {
                var points = segment.Route.Points.Select(p => p.Position).ToArray();
                var chests = segment.CheckpointsByWaypointIndex
                    .OrderBy(kv => kv.Key)
                    .Select(kv =>
                    {
                        var chest = kv.Value;
                        var entry = _chestLedger.GetEntry(chest.ChestId, cycleDate);
                        return new
                        {
                            id = chest.ChestId, x = chest.ChestPosition.X, y = chest.ChestPosition.Y,
                            done = entry != null && DailyChestLedger.IsCollectedStatus(entry.Status),
                            record = entry == null ? null : new
                            {
                                status = entry.Status.ToString(), entry.Unopened, entry.Attempts, entry.ElapsedSeconds, entry.RecordedAtUtc,
                                views = ChestImages(cycleDate, entry.Views)
                            }
                        };
                    }).ToArray();
                double distanceMeters = 0;
                for (int i = 1; i < points.Length; i++) distanceMeters += atlas.DistanceMeters(points[i - 1], points[i]);
                return new
                {
                    id = segment.SegmentId, title = ChestTitle(plan, segment, index), mapId,
                    chestCount = segment.CheckpointsByWaypointIndex.Count, waypointCount = points.Length,
                    distanceMeters, isCave = segment.TouchdownResetsByWaypointIndex != null,
                    status = _chestLedger.SegmentStatus(cycleDate, segment, runs.GetValueOrDefault(segment.SegmentId)),
                    points, chests
                };
            }).ToArray();
            return new { mapId, configured = true, cycleDate, segments };
        }
    }

    private DailyChestsFactory.Plan ReadChestPlan(GameAssets target)
    {
        var names = IsJapanese ? ReadJapaneseNames() : null;
        return DailyChestsFactory.ReadPlan(target.Atlas, target.NavMesh, _content, _root,
            names == null ? null : name => JapaneseClient.BossName(name, names), _settings.GameLocale);
    }

    private DailyChestsFactory.Plan PrepareChests(Job job, GameAssets target, DateOnly cycle)
    {
        _chestDisplay = null;
        _lastChestTarget = "";
        lock (_progress)
        {
            LoadChestLedger(cycle);
            if (!_savedChests.ContainsKey(cycle))
                throw new DataError("dailyChests.corruptLedger");
        }
        if (target.NavMesh == null && !DailyChestsFactory.HasBakedStaticNav(target.Atlas.Id, _content, _root) && !string.IsNullOrWhiteSpace(job.RouteId)) throw new DataError("atlas.required");
        var plan = ReadChestPlan(target);
        var selected = string.IsNullOrWhiteSpace(job.RouteId) ? null : DailyChestSelection.Find(plan.Segments, job.RouteId);
        if (!job.Resume)
        {
            lock (_progress)
            {
                if (selected == null) _chestLedger.ClearCycle(cycle);
                else _chestLedger.ClearChests(cycle, DailyChestSelection.ChestIds(selected));
                SaveChestLedger();
            }
        }
        string title = selected == null ? _text("task.dailyChests") :
            ChestTitle(plan, selected, plan.Segments.TakeWhile(s => s != selected).Count());
        _chestDisplay = new(target.Atlas.Id, job.RouteId, title, cycle);
        return plan;
    }
}
