using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.EggThief;
using OpenCvSharp;

namespace Apap.Desktop;

internal sealed class Diagnostics(RecentLog log, Func<long, DateTimeOffset?, bool, (EggResult? Last, bool? Unsaved)> eggHistory)
{
    internal static (string? Level, string? Hint) Classify(string key) => key switch
    {
        "storage.exportConflict" => ("error", "hint.exportConflict"),
        "storage.settings" => ("warning", "hint.settings"),
        "notify.network" or "notify.challenge" or "notify.failed" or "notify.mailConnection" => ("warning", "hint.network"),
        "notify.storage" or "notify.revoked" or "notify.mailAuth" or "notify.mailTls" or "notify.mailRejected" => ("warning", "hint.settings"),
        "device.captureInitFailed" or "device.captureTimeout" or "device.captureError" or "device.captureStalled"
            or "device.captureBlack" or "device.captureStale" or "device.captureSwitch" => ("warning", "hint.capture"),
        "device.missing" or "device.minimized" or "device.noFrame" or "device.black" => ("warning", "hint.capture"),
        "atlas.required" or "atlas.invalid" or "atlas.digest" or "vision.mapImage" => ("error", "hint.map"),
        "route.version" => ("error", "hint.routeVersion"),
        "nav.locationFailed" or "nav.ambiguous" or "farmShiny.locationLost" => ("warning", "hint.locate"),
        "nav.stallDetected" or "nav.stalled" or "nav.flightTimeout" or "patrol.skipped" or "nav.gap" => ("warning", "hint.stall"),
        "nav.heightUnavailable" => ("warning", "hint.height"),
        "nav.pinMiss" or "nav.pinMissing" or "nav.pinRetained" or "nav.pinError" or "nav.pinBusy" => ("warning", "hint.pin"),
        "nav.returnManual" => ("warning", "hint.returnManual"),
        _ when key.StartsWith("nav.returnManual.", StringComparison.Ordinal) => ("warning", "hint.returnManual"),
        "farm.bossLost" or "farm.timeout" => ("warning", "hint.task"),
        "duel.map.noEntry" or "duel.map.noList" => ("error", "hint.duelMap"),
        "duel.map.noName" or "duel.map.noTeleport" => ("error", "hint.duelDetail"),
        "duel.map.noNpc" => ("error", "hint.duelNpc"),
        "duel.map.teleportUnconfirmed" => ("error", "hint.duelTravel"),
        "duel.map.noClaim" => ("error", "hint.duelClaim"),
        "duel.missedResult" => ("error", "hint.duelResult"),
        "nav.flightLost" or "nav.launchFailed" or "nav.stillMounted" => ("warning", "hint.flight"),
        "dailyChests.review" => ("warning", "hint.check"),
        "session.blackTimeout" => ("warning", "hint.capture"),
        "cloud.browserStart" or "cloud.browserMissing" or "cloud.scriptMissing"
            or "cloud.keyUnsupported" or "cloud.notEnabled" => ("error", "hint.check"),
        "cloud.pumpStopped"
            => ("warning", "hint.network"),
        "cloud.sendError" or "cloud.sendRefused" or "cloud.releaseError" or "cloud.releaseAll"
            => ("warning", "hint.capture"),
        "session.blocked" or "session.unknownTimeout" or "session.needsReview" or "nav.menuBlocked" => ("warning", "hint.page"),
        "cloud.notConnected" => ("error", "hint.page"),
        "ocr.required" or "ocr.installFailed" or "vision.ocr" or "vision.model" => ("error", "hint.ocr"),
        "session.stop.disconnect" or "error.network" or "atlas.network" or "session.reconnectFailed" or "ocr.network" => ("warning", "hint.network"),
        "storage.backlog" => ("error", "hint.backlog"),
        "storage.locked" or "storage.access" or "storage.writeFailed" or "storage.io" or "diagnostics.exportFailed"
            or "discovery.archiveFailed" or "discovery.cleanupFailed" or "egg.historyError" => ("error", "hint.storage"),
        "discovery.disabled" => ("error", "hint.detector"),
        "app.error" => ("error", "hint.check"),
        "task.exception" or "task.interrupted" => ("error", "hint.task"),
        "task.partial" or "task.retry" or "task.exhausted" => ("warning", "hint.task"),
        "storage.stale" => ("warning", "hint.stale"),
        "storage.filesSkipped" or "storage.picturesSkipped" => ("warning", "hint.filesSkipped"),
        "diagnostics.logOnly" or "diagnostics.markFailed" => ("warning", "hint.attachments"),
        "diagnostics.incomplete" => ("warning", "hint.incomplete"),
        _ when key.EndsWith("Failed", StringComparison.Ordinal) || key.EndsWith("Timeout", StringComparison.Ordinal)
            || key.StartsWith("error.", StringComparison.Ordinal) && key != "error.cancelled" => ("warning", "hint.check"),
        _ => default
    };

    internal const int MaxIncidentSnapshots = 15;
    private const int MaxPreviewThumbs = 3;
    private const int HdJpegQuality = 85;
    private const long LogCaptureCooldownMs = 1500;

    internal sealed record IncidentSnapshot(
        string Reason,
        string Detail,
        DateTimeOffset CapturedAt,
        long StartId,
        long RunId,
        long CaptureId,
        long FrameSequence,
        int Width,
        int Height,
        string Plugin,
        string RouteId,
        string MapId,
        string Status,
        string Page,
        string Overlay,
        WorldPoint? Pose,
        WorldPoint? Target,
        double? PoseMapX,
        double? PoseMapY,
        double? TargetMapX,
        double? TargetMapY,
        double? HeadingDeg,
        double? CameraDeg,
        bool Mounted,
        bool Flying,
        double? FlightSpeed,
        byte[] Image,
        HeightObservation? HeightObservation = null);

    private readonly Lock _gate = new();
    private readonly Queue<(long CaptureId, long Sequence, byte[] Image)> _thumbs = new(MaxPreviewThumbs);
    private readonly Queue<IncidentSnapshot> _incidents = new(MaxIncidentSnapshots);
    internal sealed record MarkResult(int Index, string Detail, IncidentSnapshot? Shot, string? Error = null);
    private readonly Queue<Task<MarkResult>> _marks = new(MaxIncidentSnapshots);
    private readonly Lock _markGate = new();
    private long _markStart;
    private readonly Dictionary<string, long> _lastReasonMs = new(StringComparer.Ordinal);
    private IncidentSnapshot? _pendingSweepCenter;
    private IncidentSnapshot? _lastSweepEmpty;
    private long _blockedStart;
    private Task<IncidentSnapshot?>? _blockedFrame;
    private long _lastPreview, _previewStart, _incidentStart;
    private (long CaptureId, long Sequence)? _lastHdFrame, _lastPreviewFrame;

    public (int Incidents, bool HasSweepEmpty) IncidentStats(long startId)
    {
        int count;
        lock (_markGate) count = _markStart == startId ? _marks.Count(m => m.IsCompletedSuccessfully && m.Result.Shot != null) : 0;
        lock (_gate) return (_incidents.Count(s => s.StartId == startId) + count,
            _lastSweepEmpty?.StartId == startId);
    }

    public Task FinishBlockedFrame()
    {
        lock (_gate) return _blockedFrame ?? Task.CompletedTask;
    }

    // Keep only the first failure per task start, including all retries and workflow steps.
    public void QueueBlockedFrame(Frame frame, RunView task, AtlasInfo atlas, string folder)
    {
        lock (_gate)
        {
            if (task.StartId <= _blockedStart) return;
            var at = DateTimeOffset.Now;
            string detail = $"run={task.RunId} {frame.Source} capture={frame.CaptureId} frame={frame.Sequence} {frame.Width}x{frame.Height} {task.Live.Page}/{task.Live.Overlay}";
            if (frame.Retain() is not { } retained) return;
            IncidentSnapshot? Encode()
            {
                using var owned = retained;
                try
                {
                    var snapshot = EncodeIncident(task.Live.Status, detail, at, owned, task, atlas, null, lossless: true);
                    try
                    {
                        Directory.CreateDirectory(folder);
                        string temp = Path.Combine(folder, Path.GetRandomFileName());
                        try
                        {
                            File.WriteAllBytes(temp, snapshot.Image);
                            File.Move(temp, Path.Combine(folder, "session-blocked.png"), true);
                        }
                        finally { if (File.Exists(temp)) File.Delete(temp); }
                        log.Add("diagnostics.blockedFrame", detail);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        log.Add("diagnostics.blockedFileFailed", $"{detail} {ex.GetType().Name}");
                    }
                    return snapshot;
                }
                catch (Exception ex)
                {
                    log.Add("diagnostics.blockedFrameFailed", $"{detail} {ex.GetType().Name}");
                    return null;
                }
            }

            try
            {
                var previous = _blockedFrame;
                _blockedFrame = Task.Run(async () =>
                {
                    if (previous != null) await previous.ConfigureAwait(false);
                    return Encode();
                });
                _blockedStart = task.StartId;
            }
            catch (Exception ex)
            {
                retained.Dispose();
                log.Add("diagnostics.blockedFrameFailed", $"{detail} {ex.GetType().Name}");
            }
        }
    }

    // Encode full-resolution 85% JPEG on a worker thread so hotkeys and control loops never block.
    // The caller transfers ownership of 'frame' and this method always disposes it.
    public void QueueIncidentSnapshot(string reason, string detail, Frame frame, RunView task, AtlasInfo atlas,
        double? flightSpeed, bool bypassThrottle = false)
    {
        long nowMs = Environment.TickCount64;
        lock (_gate)
        {
            if (task.StartId > _incidentStart)
            {
                _incidentStart = task.StartId;
                _lastReasonMs.Clear();
                _lastHdFrame = null;
                _incidents.Clear();
                _pendingSweepCenter = _lastSweepEmpty = null;
            }
            var id = (frame.CaptureId, frame.Sequence);
            if (task.StartId < _incidentStart || _lastHdFrame == id ||
                !bypassThrottle && _lastReasonMs.TryGetValue(reason, out long prev) && nowMs - prev < LogCaptureCooldownMs)
            {
                frame.Dispose();
                return;
            }
            _lastReasonMs[reason] = nowMs;
            _lastHdFrame = id;
        }

        var capturedAt = DateTimeOffset.Now;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                var snapshot = EncodeIncident(reason, detail, capturedAt, frame, task, atlas, flightSpeed);
                lock (_gate)
                {
                    if (task.StartId != _incidentStart) return;
                    if (reason == "sweep_center")
                    {
                        _pendingSweepCenter = snapshot;
                    }
                    else if (reason == "sweep_empty")
                    {
                        _lastSweepEmpty = snapshot;
                    }
                    else
                    {
                        if (_incidents.Count >= MaxIncidentSnapshots) _incidents.Dequeue();
                        _incidents.Enqueue(snapshot);
                    }
                }
            }
            catch (Exception)
            {
                // Best-effort in-memory capture; never fault background diagnostics.
            }
            finally
            {
                frame.Dispose();
            }
        });
    }

    // Freeze pending encodes at the F11 boundary, even if a new task starts before ZIP creation.
    public void RegisterMark(long startId, Task<MarkResult> mark)
    {
        lock (_markGate)
        {
            if (startId < _markStart) return;
            if (startId != _markStart)
            {
                _markStart = startId;
                _marks.Clear();
            }
            if (_marks.Count == MaxIncidentSnapshots) _marks.Dequeue();
            _marks.Enqueue(mark);
        }
    }

    public Task<MarkResult>[] Marks(long startId)
    {
        lock (_markGate) return startId == _markStart ? _marks.Reverse().ToArray() : [];
    }

    public bool TryCommitPendingSweepEmpty(RunView task, string detail)
    {
        lock (_gate)
        {
            if (_pendingSweepCenter is not { } pending || pending.StartId != task.StartId ||
                pending.RunId != task.RunId || !detail.StartsWith(pending.Detail + " ", StringComparison.Ordinal)) return false;
            if ((DateTimeOffset.Now - pending.CapturedAt).TotalSeconds > 15) return false;
            _lastSweepEmpty = pending with { Reason = "sweep_empty", Detail = detail };
            _pendingSweepCenter = null;
            return true;
        }
    }

    internal static byte[] EncodePixels(Frame frame, bool lossless)
    {
        using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Pixels, frame.Stride);
        using var bgr = new Mat();
        Cv2.CvtColor(raw, bgr, ColorConversionCodes.BGRA2BGR);
        UidMask.Paint(bgr, frame.Content);
        return lossless
            ? bgr.ToBytes(".png", [new ImageEncodingParam(ImwriteFlags.PngCompression, 1)])
            : bgr.ToBytes(".jpg", [new ImageEncodingParam(ImwriteFlags.JpegQuality, HdJpegQuality)]);
    }

    internal static IncidentSnapshot EncodeIncident(string reason, string detail, DateTimeOffset capturedAt,
        Frame frame, RunView task, AtlasInfo atlas, double? flightSpeed, bool lossless = false)
    {
        var image = EncodePixels(frame, lossless);
        if (image.Length == 0) throw new InvalidDataException();
        var live = task.Live;
        double? poseMapX = live.Pose is { } p && atlas.MetersPerPixel > 0 ? Math.Round(p.X / atlas.MetersPerPixel - atlas.Width / 2.0, 2) : null;
        double? poseMapY = live.Pose is { } p2 && atlas.MetersPerPixel > 0 ? Math.Round(atlas.Height / 2.0 - p2.Y / atlas.MetersPerPixel, 2) : null;
        double? targetMapX = live.Target is { } t && atlas.MetersPerPixel > 0 ? Math.Round(t.X / atlas.MetersPerPixel - atlas.Width / 2.0, 2) : null;
        double? targetMapY = live.Target is { } t2 && atlas.MetersPerPixel > 0 ? Math.Round(atlas.Height / 2.0 - t2.Y / atlas.MetersPerPixel, 2) : null;

        return new IncidentSnapshot(
            reason, detail, capturedAt, task.StartId, task.RunId, frame.CaptureId, frame.Sequence, frame.Width, frame.Height,
            task.Plugin, task.RouteId, atlas.Id, live.Status, live.Page, live.Overlay,
            live.Pose, live.Target, poseMapX, poseMapY, targetMapX, targetMapY,
            live.HeadingDeg, live.CameraDeg, live.Mounted, live.Flying, flightSpeed, image,
            HeightAtView(task, frame.CaptureId));
    }

    public string? Preview(Frame? frame, long startId, bool enabled, double fps)
    {
        lock (_gate)
        {
            if (_previewStart != startId || !enabled)
            {
                _thumbs.Clear();
                _lastPreviewFrame = null;
                _previewStart = startId;
            }
            if (!enabled || frame == null || _lastPreviewFrame == (frame.CaptureId, frame.Sequence)) return null;
        }
        bool busy = fps is > 0 and < 12 || Environment.TickCount64 - frame.CapturedMs > 350;
        if (Environment.TickCount64 - _lastPreview < (busy ? 1800 : 600)) return null;
        _lastPreview = Environment.TickCount64;
        var jpeg = Thumbnail(frame);
        lock (_gate)
        {
            if (_previewStart != startId) return null;
            _lastPreviewFrame = (frame.CaptureId, frame.Sequence);
            if (_thumbs.Count == MaxPreviewThumbs) _thumbs.Dequeue();
            _thumbs.Enqueue((frame.CaptureId, frame.Sequence, jpeg));
        }
        return "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);
    }

    internal static byte[] Thumbnail(Frame frame, int maxWidth = 480, bool maskUid = false)
    {
        using var raw = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Pixels, frame.Stride);
        using var small = new Mat();
        int width = Math.Min(frame.Width, maxWidth);
        Cv2.Resize(raw, small, new Size(width, Math.Max(1, width * frame.Height / frame.Width)), 0, 0, InterpolationFlags.Area);
        using var bgr = new Mat();
        Cv2.CvtColor(small, bgr, ColorConversionCodes.BGRA2BGR);
        var content = frame.Content;
        UidMask.Paint(bgr, new(content.X * width / frame.Width, content.Y * bgr.Height / frame.Height,
            (int)Math.Ceiling(content.Width * (double)width / frame.Width),
            (int)Math.Ceiling(content.Height * (double)bgr.Height / frame.Height)), required: maskUid);
        return bgr.ToBytes(".jpg", [new ImageEncodingParam(ImwriteFlags.JpegQuality, 80)]);
    }

    public bool WritePackage(string path, RecentLog.Snapshot snapshot, Action<ZipArchive>? attachments = null)
    {
        var end = snapshot.End.GetAwaiter().GetResult();
        bool complete = end.Missing == 0;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var zip = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                List<int> failed;
                using (var session = zip.CreateEntry("logs/session.log").Open())
                    failed = log.CopySession(session, end);
                complete &= failed.Count == 0;
                if (!complete)
                {
                    using var writer = new StreamWriter(zip.CreateEntry("logs/INCOMPLETE-recent.log").Open());
                    writer.WriteLine($"[diagnostics.incomplete] droppedLines={end.Missing} unreadableParts={string.Join(',', failed)}");
                    foreach (var line in snapshot.Recent) writer.WriteLine($"{line.Time:O} [{line.Key}] {line.Detail}");
                }
                attachments?.Invoke(zip);
            }
            File.Move(temp, path, true);
            log.Add(complete ? "storage.export" : "diagnostics.incomplete");
            return complete;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    internal static HeightObservation? HeightAtView(RunView task, long capture) => task.State == RunState.Running
        ? task.Live.Height?.At(capture, task.ViewedMs, task.PageAfterMs) : null;

    private object? EggSummary(RunView task, RecentLog.Snapshot snapshot, DateTimeOffset? markedAt, bool japanese)
    {
        if (task.Plugin != EggActivity.Spec.Id || task.RunId == 0) return null;
        var (last, unsaved) = eggHistory(task.RunId, markedAt, japanese);
        var live = task.Live;
        string run = $"run={task.RunId}";
        bool Matches(LogLine line) => line.Detail.Split(' ').Contains(run);
        var events = snapshot.Recent.Where(line => line.Key.StartsWith("egg.", StringComparison.Ordinal) &&
            line.Key != "egg.historyError" && Matches(line)).ToArray();
        var error = snapshot.Issues.LastOrDefault(line => line.Key == "egg.historyError" && Matches(line));
        string? nest = live.ActiveLine ?? last?.Id;
        int? attempts = last != null && last.Id == nest ? last.Attempts : null;
        // Only depart counts approaches; the attempt in egg.check counts interactions.
        if (attempts == null && nest != null)
        {
            string prefix = $"{nest} attempt=";
            var depart = events.LastOrDefault(line => line.Key == "egg.depart" && line.Detail.StartsWith(prefix, StringComparison.Ordinal));
            if (depart != null && int.TryParse(depart.Detail[prefix.Length..].Split(' ', 2)[0], out int count)) attempts = count;
        }
        return new
        {
            attemptId = task.RunId, mapId = task.MapId.Length > 0 ? task.MapId : last?.Map ?? live.Spatial?.MapId ?? "unknown",
            currentNest = live.ActiveLine, lastNest = last?.Id ?? "unknown", attempts,
            stage = task.ActivityStatus,
            confirmed = live.CompletedActions, lastResult = last?.Reason, profileUnsavedAtExport = unsaved,
            historyError = error?.Detail ?? "unknown"
        };
    }

    public bool Export(string path, int images, RunView task, Settings settings, AtlasInfo atlas,
        DeviceStatus device, string version, object packs, Func<string, string> text, object? dailyChests = null,
        DateTimeOffset? markedAt = null, IncidentSnapshot? markedFrame = null, RecentLog.Snapshot? snapshot = null,
        string? imageReason = null, MarkResult[]? marks = null, DateTimeOffset? viewedAt = null, Frame? idleFrame = null)
    {
        snapshot ??= log.MarkSession();
        int budget = Math.Clamp(images, 0, MaxIncidentSnapshots);
        List<(string File, IncidentSnapshot Shot)> incidents = [];
        List<byte[]> thumbs = [];
        HashSet<(long, long)> seen = [];
        void Add(string file, IncidentSnapshot? shot)
        {
            if (seen.Count < budget && shot?.StartId == task.StartId && seen.Add((shot.CaptureId, shot.FrameSequence)))
                incidents.Add((file, shot));
        }
        if (markedAt != null)
        {
            Add("snapshots/hd-01-user_mark.jpg", markedFrame);
            foreach (var mark in marks ?? [])
                Add($"snapshots/hd-{incidents.Count + 1:D2}-user_mark.jpg", mark.Shot);
        }
        else if (budget > 0)
        {
            Task<IncidentSnapshot?>? pending;
            lock (_gate) pending = task.StartId == _blockedStart ? _blockedFrame : null;
            var blocked = pending?.GetAwaiter().GetResult();
            Add("snapshots/session-blocked.png", blocked);
            foreach (var mark in marks ?? [])
                Add($"snapshots/hd-{incidents.Count + 1:D2}-user_mark.jpg", mark.Shot);
            lock (_gate)
            {
                if (settings.Developer)
                {
                    Add("snapshots/hd-last-sweep-empty.jpg", _lastSweepEmpty);
                    foreach (var shot in _incidents.OrderByDescending(s => s.CapturedAt))
                        Add($"snapshots/hd-{incidents.Count + 1:D2}-{shot.Reason}.jpg", shot);
                }
            }
            if (seen.Count < budget && idleFrame != null && !seen.Contains((idleFrame.CaptureId, idleFrame.Sequence)))
            {
                try
                {
                    thumbs.Add(Thumbnail(idleFrame));
                    seen.Add((idleFrame.CaptureId, idleFrame.Sequence));
                }
                catch (OpenCVException)
                {
                    imageReason ??= "diagnostics.idlePreviewFailed";
                }
            }
            lock (_gate)
                if (settings.ShowPreview && _previewStart == task.StartId)
                    foreach (var thumb in _thumbs.Reverse())
                        if (seen.Count < budget && seen.Add((thumb.CaptureId, thumb.Sequence))) thumbs.Add(thumb.Image);
        }
        var lines = snapshot.Recent;
        var locale = task.GameLocale ?? settings.GameLocale;
        bool japanese = locale == Apap.Plugins.JapaneseClient.JapaneseClient.Locale;
        var body = new
        {
            version, japaneseClient = japanese ? Apap.Plugins.JapaneseClient.JapaneseClient.Version : null,
            log.SessionId, log.BackendId, when = DateTimeOffset.Now, atlas, task.StartId, task.RunId, task.State, task.Plugin, task.RouteId,
            task.RouteName, task.GoalCount, Live = task.Live with { Height = HeightAtView(task, device.CaptureId) },
            GameLocale = locale, settings.OcrEngine, settings.Device.Capture,
            settings.Device.Input, settings.MiniPixelsPerMeter, settings.MoveMetersPerSecond,
            settings.TurnPixelsPerDegree, settings.CalibrateFlight, settings.RejoinFlight,
            settings.SwitchParty, settings.SwitchSeconds, task.Round, task.Rounds, task.Workflow, task.MeasuredCount,
            task.Measured, markedAt, imageReason, device, packs, lines, snapshot.Focus, snapshot.Issues, snapshot.Context,
            egg = EggSummary(task, snapshot, markedAt ?? viewedAt, japanese),
            marks = marks?.Select(m => new { m.Index, m.Detail, m.Error })
        };
        return WritePackage(path, snapshot, zip =>
            {
                var pretty = new JsonSerializerOptions(JsonFile.Options) { WriteIndented = true };
                using (var data = zip.CreateEntry("summary.json").Open())
                    JsonSerializer.Serialize(data, body, pretty);
                if (dailyChests != null)
                {
                    using var chestData = zip.CreateEntry("daily-chests-summary.json").Open();
                    JsonSerializer.Serialize(chestData, dailyChests, pretty);
                }
                using (var writer = new StreamWriter(zip.CreateEntry("status.txt").Open(), Encoding.UTF8))
                {
                    writer.WriteLine($"APAP NEXT {version} · {atlas.Id} {atlas.Version}");
                    if (imageReason != null) writer.WriteLine($"[{imageReason}] {text(imageReason)}");
                    if (snapshot.Focus is { } issue)
                    {
                        writer.WriteLine($"{text("diagnostics." + issue.Level)} · {issue.Time:yyyy-MM-dd HH:mm:ss.fff}  {text(issue.Key)}  [{issue.Key}]  {issue.Detail}");
                        writer.WriteLine(text(issue.Hint ?? "hint.check"));
                        writer.WriteLine(text("diagnostics.context"));
                        foreach (var entry in snapshot.Context)
                            writer.WriteLine($"{entry.Time:HH:mm:ss.fff}  {text(entry.Key)}  {entry.Detail}");
                        writer.WriteLine(text("diagnostics.atExport"));
                    }
                    string label = task.RouteId == "" ? text(task.RouteName) : task.RouteName;
                    writer.WriteLine($"{label} {task.Live.GoalIndex}/{task.GoalCount}");
                    writer.WriteLine($"{text(task.Live.Page)} {text(task.Live.Overlay)} {text(task.Live.Status)}");
                    foreach (var line in lines) writer.WriteLine($"{line.Time:HH:mm:ss.fff}  {text(line.Key)}  {line.Detail}");
                }
                for (int i = 0; i < thumbs.Count; i++)
                {
                    using var dest = zip.CreateEntry($"preview-{i + 1}.jpg", CompressionLevel.NoCompression).Open();
                    dest.Write(thumbs[i]);
                }
                if (incidents.Count > 0)
                {
                    var manifest = new List<object>(incidents.Count);
                    foreach (var (entryName, snap) in incidents)
                    {
                        using var dest = zip.CreateEntry(entryName, CompressionLevel.NoCompression).Open();
                        dest.Write(snap.Image);
                        manifest.Add(ToManifestEntry(entryName, snap));
                    }
                    using var mStream = zip.CreateEntry("snapshots/hd-manifest.json").Open();
                    JsonSerializer.Serialize(mStream, manifest, pretty);
                }
            });
    }

    private static object ToManifestEntry(string file, IncidentSnapshot s) => new
    {
        file,
        reason = s.Reason,
        detail = s.Detail,
        capturedAt = s.CapturedAt.ToString("O"),
        s.StartId, s.RunId, s.CaptureId,
        frameSequence = s.FrameSequence,
        width = s.Width,
        height = s.Height,
        s.HeightObservation,
        bytes = s.Image.Length,
        plugin = s.Plugin,
        routeId = s.RouteId,
        mapId = s.MapId,
        status = s.Status,
        page = s.Page,
        overlay = s.Overlay,
        poseWorldX = s.Pose?.X,
        poseWorldY = s.Pose?.Y,
        poseMapX = s.PoseMapX,
        poseMapY = s.PoseMapY,
        targetWorldX = s.Target?.X,
        targetWorldY = s.Target?.Y,
        targetMapX = s.TargetMapX,
        targetMapY = s.TargetMapY,
        headingDeg = s.HeadingDeg,
        cameraDeg = s.CameraDeg,
        mounted = s.Mounted,
        flying = s.Flying,
        flightSpeed = s.FlightSpeed
    };
}
