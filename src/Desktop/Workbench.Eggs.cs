using System.Text.Json;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.EggThief;
using Apap.Plugins.JapaneseClient;
using static Apap.Plugins.EggThief.EggResult;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private volatile WeakReference<EggActivity>? _eggs;
    private EggActivity? CurrentEggs => _eggs != null && _eggs.TryGetTarget(out var active) ? active : null;
    private readonly Lock _eggLock = new();
    private readonly Dictionary<string, EggResult[]> _eggHistory = [];
    private long _receiptRevision;
    private long DiscoveryRevision => _journal.DiscoveryRevision + Volatile.Read(ref _receiptRevision);
    private readonly Dictionary<string, EggResult[]> _eggSaved = [];
    private Task _eggWriter = Task.CompletedTask;
    private readonly HashSet<string> _unsavedEggs = [];
    private string EggFile => EggLedger(_root, IsJapanese);
    private static string EggLedger(string root, bool japanese) => Path.Combine(ToolDirectory(root, japanese, "egg"), "results.json");

    private static EggResult[] ReadEggs(string file)
    {
        try
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
            // A storage scan may overlap the writer's atomic replacement on Windows.
            using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            var rows = JsonSerializer.Deserialize<EggResult[]>(stream, JsonFile.Options) ?? throw new DataError("error.json");
            if (rows.Any(r => r == null || r.Time == default || r.Time > DateTimeOffset.MaxValue.AddHours(-8) ||
                string.IsNullOrWhiteSpace(r.Map) || string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.Reason) ||
                r.Evidence != null && !ValidEvidence(r.Evidence))) throw new DataError("egg.historyError");
            return rows;
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or DataError)
        {
            throw new DataError("egg.historyError", e);
        }
    }

    private EggResult[] HistoryFor(string file)
    {
        lock (_eggLock)
        {
            if (_eggHistory.TryGetValue(file, out var rows)) return rows;
            rows = _eggHistory[file] = _eggSaved[file] = ReadEggs(file);
            if (rows.Length != 0) Interlocked.Increment(ref _receiptRevision);
            return rows;
        }
    }

    private void RecordEgg(string file, EggResult result, byte[]? image)
    {
        // Update the daily filter immediately, then write ordered snapshots off the input loop.
        lock (_eggLock)
        {
            var old = _eggHistory[file];
            var prior = old.FirstOrDefault(result.SameReceipt);
            var rows = prior == null ? EggTargets.Retain(old.Prepend(result), DiscoverySnapshot.ScanDay(result.Time))
                : result.EggName == null || prior.EggName == result.EggName ? old
                : old.Select(r => r.SameReceipt(result) ? r with { EggName = result.EggName } : r).ToArray();
            SaveEggs(file, rows, image, result);
            // Even a failed attempt can evict a retained success. OCR and photos cannot.
            if (prior == null) Interlocked.Increment(ref _receiptRevision);
        }
    }

    // Called under _eggLock so historical OCR updates and live receipts cannot overwrite one another.
    private void SaveEggs(string file, EggResult[] rows, byte[]? image = null, EggResult? receipt = null)
    {
        _eggHistory[file] = rows;
        var prior = _eggWriter;
        _eggWriter = Task.Run(async () =>
        {
            await prior.ConfigureAwait(false);
            string stage = "save";
            string context = receipt == null ? "ocr" : $"run={receipt.AttemptId} nest={receipt.Id}";
            string folder = Path.GetDirectoryName(file)!;
            void Commit(EggResult[] snapshot)
            {
                CheckToolDirectory(folder);
                EggResult[] saved;
                lock (_eggLock) saved = _eggSaved[file];
                if (ReferenceEquals(snapshot, saved)) return;
                if (!ReadEggs(file).SequenceEqual(saved)) throw new DataError("storage.stale");
                JsonFile.Save(file, snapshot);
                lock (_eggLock)
                {
                    _eggSaved[file] = snapshot;
                    _unsavedEggs.Remove(file);
                }
                stage = "prune";
                foreach (var name in saved.Select(r => r.Evidence).Except(snapshot.Select(r => r.Evidence), StringComparer.OrdinalIgnoreCase))
                {
                    if (!ValidEvidence(name)) continue;
                    var photo = new FileInfo(Path.Combine(folder, name!));
                    try { if (StorageFiles.Regular(photo)) photo.Delete(); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        _log.Add("egg.historyError", $"prune {context} {e.GetType().Name}");
                    }
                }
            }
            try
            {
                // Never publish a queued snapshot from before an earlier photo or OCR update.
                var current = HistoryFor(file);
                Commit(current);
                if (image == null || receipt == null || current.FirstOrDefault(receipt.SameReceipt) is not { Evidence: null }) return;
                stage = "photo";
                string photoName = Guid.NewGuid().ToString("N") + ".jpg";
                string path = Path.Combine(folder, photoName);
                try
                {
                    await File.WriteAllBytesAsync(path + ".tmp", image).ConfigureAwait(false);
                    File.Move(path + ".tmp", path);
                }
                finally { File.Delete(path + ".tmp"); }
                lock (_eggLock)
                {
                    var latest = _eggHistory[file];
                    if (!latest.Any(receipt.SameReceipt)) return;
                    current = _eggHistory[file] = latest.Select(r => r.SameReceipt(receipt) ? r with { Evidence = photoName } : r).ToArray();
                }
                stage = "reference";
                Commit(current);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or DataError)
            {
                if (stage is "save" or "reference") lock (_eggLock) _unsavedEggs.Add(file);
                _log.Add("egg.historyError", $"{stage} {context} {e.GetType().Name}", failure: true);
            }
        });
    }

    private async Task<Dictionary<string, EggPhoto>> EggGallery(JsonElement body, CancellationToken cancel)
    {
        var names = body.GetProperty("names").Deserialize<string[]>();
        if (names is not { Length: > 0 and <= 16 } || names.Any(n => !ValidEvidence(n)))
            throw new DataError("error.job");
        var file = EggFile;
        Task pending;
        lock (_eggLock) pending = _eggWriter;
        await pending.WaitAsync(cancel).ConfigureAwait(false);
        var rows = HistoryFor(file);
        using var photos = new EggPhotos(BundledGameContent, _settings.GameLocale, _library.ModelsPath);
        Dictionary<string, EggPhoto> gallery = [];
        bool learned = false;
        foreach (var name in names.Distinct())
        {
            if (rows.FirstOrDefault(r => r.Evidence == name) is not { } row) continue;
            var path = Path.Combine(Path.GetDirectoryName(file)!, name);
            try
            {
                if (!ReadablePhoto(path)) continue;
                var bytes = await File.ReadAllBytesAsync(path, cancel).ConfigureAwait(false);
                var photo = gallery[name] = photos.Read(bytes, row.EggName, cancel);
                learned |= row.EggName == null && photo.EggName != null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _log.Add("egg.historyError", $"read run={row.AttemptId} {e.GetType().Name}", failure: true);
            }
        }
        if (learned)
        {
            lock (_eggLock)
            {
                var latest = _eggHistory[file];
                var updated = latest.Select(r => r.EggName == null && r.Evidence is { } key &&
                    gallery.TryGetValue(key, out var photo) && photo.EggName != null
                    ? r with { EggName = photo.EggName } : r).ToArray();
                if (!updated.SequenceEqual(latest)) SaveEggs(file, updated);
            }
        }
        return gallery;
    }

    private static bool ReadablePhoto(string path) => new FileInfo(path) is { Exists: true, Length: > 0 and <= 2000000 } info &&
        !info.Attributes.HasFlag(FileAttributes.ReparsePoint);

    private string EggEvidence(JsonElement body)
    {
        string file = EggFile;
        var name = ReadString(body, "name");
        if (!ValidEvidence(name) || !HistoryFor(file).Any(r => r.Evidence == name)) throw new DataError("error.job");
        var path = Path.Combine(Path.GetDirectoryName(file)!, name);
        if (!ReadablePhoto(path)) throw new DataError("egg.historyError");
        return "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(path));
    }

    private bool SkipEgg(JsonElement body)
    {
        var view = _engine.View(false, false);
        if (view.Plugin != EggActivity.Spec.Id || view.State != RunState.Running ||
            view.RunId != body.GetProperty("runId").GetInt64() || view.Live.ActiveLine is not { } id ||
            id != ReadString(body, "id") || CurrentEggs is not { } activity) return false;
        activity.SkipCurrent(view.RunId, id);
        return true;
    }

    private (Nest[] Sites, EggResult[] History, DateTime Day, HashSet<string> Done, HashSet<string> Failed,
        HashSet<string> Marked) EggCandidates(GameAssets assets, string file)
    {
        var map = KiboCatalog(assets.Atlas.Id);
        var day = DiscoverySnapshot.ScanDay(DateTimeOffset.UtcNow);
        var history = HistoryFor(file).Where(r => r.Map == map.MapId).ToArray();
        var (done, failed) = EggTargets.Daily(history, day);
        var (sites, marked) = EggTargets.Today(map, assets.Atlas, Discoveries(), day);
        return (sites.Where(s => !done.Contains(s.Id)).ToArray(), history, day, done, failed, marked);
    }

    // Only rank the first transfer. A previous receipt cannot authorize flight or replace a fix.
    private WorldPoint? RecentEggPosition(string file, string mapId) =>
        HistoryFor(file).FirstOrDefault() is { Reason: "egg.taken", Error: <= 1.5 } last &&
        last.Map == mapId && (DateTimeOffset.UtcNow - last.Time).TotalSeconds is >= 0 and < 90 ? last.Measured : null;

    private EggResult[] DiscoveryReceipts(bool japanese, out string? file)
    {
        file = null;
        try
        {
            file = EggLedger(_root, japanese);
            return HistoryFor(file);
        }
        catch (DataError) { return []; } // A damaged gallery must not hide discoveries.
    }

    private ResultPage<MappedDiscovery> WithEggReceipts(ResultPage<MappedDiscovery> page)
    {
        if (!page.Items.Any(EggTargets.CanAssociate)) return page;
        var history = DiscoveryReceipts(IsJapanese, out _);
        if (history.Length == 0) return page;
        Dictionary<long, EggResult> receipts = [];
        foreach (var group in page.Items.Where(EggTargets.CanAssociate).GroupBy(d => d.MapId))
        {
            var map = KiboCatalog(group.Key);
            if (map.Sites.Length == 0) continue;
            foreach (var (key, receipt) in EggTargets.Receipts(group, history, map, _library.AssetsFor(group.Key).Atlas))
                receipts[key] = receipt;
        }
        return receipts.Count == 0 ? page : page with { Items = page.Items.Select(d => receipts.TryGetValue(d.Id, out var r)
            ? d with { Review = "caught", EggThief = true, EggNestId = r.Id, EggTakenAt = r.Time } : d).ToArray() };
    }

    private object EggPreview(JsonElement body)
    {
        string id = ReadString(body, "mapId");
        if (!GameLibrary.Supported(id)) throw new DataError("error.job");
        var target = _library.AssetsFor(id);
        var file = EggFile;
        bool unsaved, saving;
        lock (_eggLock)
        {
            unsaved = _unsavedEggs.Contains(file);
            saving = !_eggWriter.IsCompleted;
        }
        var (sites, history, day, done, failed, marked) = EggCandidates(target, file);
        var nest = body.TryGetProperty("nestId", out var nestId) ? nestId.GetString() : null;
        DateTimeOffset? takenAt = body.TryGetProperty("takenAt", out var time) && time.TryGetDateTimeOffset(out var at) ? at : null;
        var ids = body.TryGetProperty("targets", out var values) ? values.Deserialize<string[]>()?.ToHashSet() : null;
        var selected = sites.Where(n => ids?.Contains(n.Id) ?? !n.Suspect).ToArray();
        var state = _engine.View(false, false);
        var plan = state is { Plugin: "egg", State: RunState.Running or RunState.Paused } &&
            CurrentEggs is { } active && active.MapId == id ?
            active.Stops.Where(p => sites.Any(s => s.Id == p.Nest.Id)).ToArray() :
            EggPlanner.Plan(target, selected, RecentEggPosition(file, id));
        return new
        {
            mapId = id, day = day.ToString("yyyy-MM-dd"), sites, profile = IsJapanese ? JapaneseClient.Locale : "default",
            todayCount = done.Count, retryIds = sites.Where(n => failed.Contains(n.Id)).Select(n => n.Id), unsaved, saving,
            taken = EggTargets.Sites(KiboCatalog(id)).Where(n => done.Contains(n.Id) || marked.Contains(n.Id))
                .Select(n => new { n.Id, n.At, manual = !done.Contains(n.Id) }),
            history = EggTargets.PreviewHistory(history, day, nest, takenAt)
                .Select(r => new { result = r, today = DiscoverySnapshot.ScanDay(r.Time) == day }),
            stops = plan.Select(p => new
            {
                p.Nest.Id, p.Preferred.Seconds, p.Direct.Narrow, p.Direct.SideEntry, connect = p.Connection != null,
                path = p.Preferred.Route.Points.Select(w => w.Position).Distinct(),
                walk = p.Preferred.WalkFrom is { } start ? new[] { start, p.Nest.At } : null
            })
        };
    }

    private IActivity StartEggs(Job job, GameSession game, GameAssets target)
    {
        string file = EggFile;
        var (sites, _, day, _, _, _) = EggCandidates(target, file);
        if (job.Targets != null && job.Targets.Except(EggTargets.Sites(KiboCatalog(job.Category)).Select(n => n.Id)).Any())
            throw new DataError("error.job");
        var selected = sites.Where(s => (!s.Suspect || job.Rescan) && (job.Targets == null || job.Targets.Contains(s.Id)));
        var rank = EggPlanner.Prepare(target, selected.ToArray());
        var names = IsJapanese ? ReadJapaneseNames() : null;
        EggStop[] Plan(WorldPoint? from)
        {
            var plan = rank(from);
            if (names == null) return plan;
            EggLeg Localize(EggLeg leg) => leg with { Route = JapaneseClient.ForPatrol(leg.Route, names) };
            return [.. plan.Select(stop => stop with { Direct = Localize(stop.Direct),
                Alternate = stop.Alternate == null ? null : Localize(stop.Alternate) })];
        }
        var activity = new EggActivity(game, target.Atlas, Plan(RecentEggPosition(file, job.Category)), day,
            _text("task.egg"), BundledGameContent, (row, image) => RecordEgg(file, row, image), Plan);
        _eggs = new(activity);
        return activity;
    }
}
