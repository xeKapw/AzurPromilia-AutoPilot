using Apap.Games.AzurPromilia;
using Apap.Plugins.EggThief;
using Apap.Plugins.JapaneseClient;
using Apap.Plugins.Patrol;
using static Apap.Plugins.EggThief.EggResult;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private sealed record CleanupPlan(Guid Id, string Scope, DateTimeOffset Cutoff, RunJournal.HistorySize? History,
        HashSet<KiboResources.ReviewFile>? Images, HashSet<StorageFiles.Item>? Files, EggResult[]? Eggs, bool Japanese,
        string FileRoot);
    private CleanupPlan? _cleanup;

    private static bool Stable(string id) => PackFiles.ValidName(id) && id == id.ToLowerInvariant();

    // Caller supplies host identifiers, never a path from content. Existing ledgers stay in place.
    internal static string ToolDirectory(string root, bool japanese, string tool, string? pack = null)
    {
        if (!Stable(tool) || pack != null && !Stable(pack)) throw new DataError("pack.path");
        string relative = pack != null ? Path.Combine("tools", "workshop", pack, tool) : tool switch
        {
            "egg" => "eggs",
            "daily-chests" => "daily-chests",
            _ => Path.Combine("tools", "builtin", tool)
        };
        string path = ProfileFile(root, japanese, relative);
        CheckToolDirectory(path);
        return path;
    }

    private static void CheckToolDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new DataError("storage.access");
    }

    private sealed class ToolUsage(bool japanese, string pack, string tool)
    {
        public bool Japanese => japanese;
        public string Pack => pack;
        public string Tool => tool;
        public long State { get; set; }
        public long Evidence { get; set; }
        public long Cache { get; set; }
        public long CacheFiles { get; set; }
        public long Unknown { get; set; }
    }

    // The two historical built-ins have no private cache in tools/.
    private static bool PrivateTool(string pack, string tool) => Stable(tool) &&
        (pack.Length == 0 ? tool is not ("egg" or "daily-chests") : Stable(pack));

    // Both clients share this data root. A size estimate never authorizes deletion.
    private async Task<object> StorageUsage(string root, CancellationToken cancel)
    {
        var groups = new Dictionary<string, (long Count, long Bytes)>();
        var toolData = new Dictionary<(bool, string, string), ToolUsage>();
        var eggs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var japanese = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool partial = false;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        while (pending.TryPop(out var folder))
        {
            cancel.ThrowIfCancellationRequested();
            try
            {
                if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint)) { partial = true; continue; }
                foreach (var item in folder.EnumerateFileSystemInfos())
                {
                    cancel.ThrowIfCancellationRequested();
                    if (item.Attributes.HasFlag(FileAttributes.ReparsePoint)) { partial = true; continue; }
                    if (item is DirectoryInfo child)
                    {
                        pending.Push(child);
                        continue;
                    }
                    var file = (FileInfo)item;
                    string path = Path.GetRelativePath(root, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    string category = Category(path.ToLowerInvariant(), file.Extension.ToLowerInvariant());
                    if (category == "tools") CountTool(path, file.Length);
                    if (category == "eggImages") eggs.Add(file.Name);
                    if (category == "eggJaImages") japanese.Add(file.Name);
                    var total = groups.GetValueOrDefault(category);
                    groups[category] = (total.Count + 1, total.Bytes + file.Length);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { partial = true; }
        }
        var eggDetails = new { eggImages = Details(false, eggs), eggJaImages = Details(true, japanese) };
        var toolRuns = await _journal.ToolRunsAsync(Patrol.Spec.Id, cancel).ConfigureAwait(false);
        return new { partial, eggDetails, toolRuns, toolData = toolData.Values.OrderBy(t => t.Japanese)
            .ThenBy(t => t.Pack, StringComparer.Ordinal).ThenBy(t => t.Tool, StringComparer.Ordinal).ToArray(),
            groups = groups.ToDictionary(pair => pair.Key, pair => new { pair.Value.Count, pair.Value.Bytes }) };

        void CountTool(string path, long bytes)
        {
            bool ja = path.StartsWith("ja-JP/", StringComparison.Ordinal);
            string local = ja ? path[6..] : path;
            var parts = local.Split('/');
            bool ledger = local.StartsWith("daily-chests/ledger-", StringComparison.Ordinal);
            var (pack, tool, index) = parts switch
            {
                ["tools", "builtin", var id, _, ..] => ("", id, 3),
                ["tools", "workshop", var source, var id, _, ..] => (source, id, 4),
                _ when ledger => ("", "daily-chests", 1),
                _ => ("", "", 0)
            };
            if (!ledger && !PrivateTool(pack, tool)) return;
            var key = (ja, pack, tool);
            if (!toolData.TryGetValue(key, out var usage)) toolData[key] = usage = new(ja, pack, tool);
            if (ledger) { usage.State += bytes; return; }
            switch (parts[index])
            {
                case "state" when parts.Length > index + 1: usage.State += bytes; break;
                case "evidence" when parts.Length > index + 1: usage.Evidence += bytes; break;
                case "cache" when parts.Length == index + 2 && StorageFiles.ToolCacheFile(parts[^1]):
                    usage.Cache += bytes;
                    usage.CacheFiles++;
                    break;
                default: usage.Unknown += bytes; break;
            }
        }

        object Details(bool ja, HashSet<string> photos)
        {
            try
            {
                string file = EggLedger(root, ja);
                var rows = ReadEggs(file);
                var references = rows.Where(r => ValidEvidence(r.Evidence)).Select(r => r.Evidence!).ToHashSet(StringComparer.OrdinalIgnoreCase);
                bool unavailable;
                lock (_eggLock) unavailable = _unsavedEggs.Contains(file);
                return new { missing = references.Count(name => !photos.Contains(name)),
                    orphan = photos.Count(name => !references.Contains(name)), unavailable };
            }
            catch (DataError) { return new { missing = 0, orphan = 0, unavailable = true }; }
        }

        static string Category(string path, string extension)
        {
            if (path.StartsWith("workshop/")) return "workshop";
            bool ja = path.StartsWith("ja-jp/");
            string local = ja ? path[6..] : path;
            if (local == "eggs/results.json") return ja ? "eggJaState" : "eggState";
            if (local.StartsWith("eggs/") && ValidEvidence(local[5..])) return ja ? "eggJaImages" : "eggImages";
            if (local.StartsWith("tools/") || local.StartsWith("daily-chests/ledger-")) return "tools";
            if (path.StartsWith("calibration/") || path is "turn-calibration.json" or "flight-speed.json" or
                "ja-jp/turn-calibration.json" or "ja-jp/flight-speed.json") return "calibration";
            if (path.StartsWith("records/backups/") || path.StartsWith("data/backups/")) return "backups";
            if (path.StartsWith("webview2/")) return "webview";
            if (path.StartsWith("cache/")) return "cache";
            if (path.StartsWith("records/exports/")) return "exports";
            if (path.StartsWith("records/logs/") || path.StartsWith("diagnostics/events-") || extension == ".log") return "logs";
            if (path is "records/runs.sqlite3" or "records/runs.sqlite3-wal" or "records/runs.sqlite3-shm"
                or "records/runs.sqlite3-journal") return "database";
            if ((path.StartsWith("maps/") || path.StartsWith("data/maps/")) && extension == ".png") return "maps";
            if (path.StartsWith("minimap-review/") && extension is ".jpg" or ".png")
                return extension == ".jpg" ? "review" : "legacy";
            if (extension is ".jpg" or ".png" && (path.StartsWith("screenshots/") || path.StartsWith("found/") ||
                path.StartsWith("diagnostics/") || local.StartsWith("daily-chests/captures/"))) return "shots";
            return "other";
        }
    }

    // Invoked under _changes. Only the last preview can be consumed, exactly once.
    private async Task<object> ManageStorage(string command, JsonElement body, CancellationToken cancel)
    {
        var plan = _cleanup;
        _cleanup = null;
        if (command == "previewStorage")
        {
            int days = body.GetProperty("days").GetInt32();
            string scope = ReadString(body, "scope");
            if (scope == "cache")
                lock (_control) if (_mapDownload != null) throw new DataError("atlas.busy");
            bool review = scope is "images" or "legacy";
            bool files = scope is "logs" or "exports" or "shots" or "cache" or "toolCache";
            bool eggs = scope is "eggImages" or "eggJaImages";
            bool allPatrol = scope == "allPatrol" && days == 0;
            if (!allPatrol && (!(review || files || eggs || scope == "history") ||
                !(review && days == 0) && days is not (1 or 3 or 7 or 15 or 30)))
                throw new DataError("error.json");
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToLocalTime();
            var history = allPatrol || scope == "history" ? await _journal.HistoryAsync(Patrol.Spec.Id, KiboResources.ScanKinds,
                cutoff, JapaneseClient.Locale, cancel, allPatrol: allPatrol).ConfigureAwait(false) : null;
            var images = review ? KiboResources.ReviewFiles(_root, cutoff, cancel, scope == "legacy") : null;
            string fileRoot = _root;
            if (scope == "toolCache")
            {
                string pack = body.GetProperty("pack").GetString() ?? throw new DataError("pack.path"), tool = ReadString(body, "tool");
                if (!PrivateTool(pack, tool)) throw new DataError("pack.path");
                fileRoot = ToolDirectory(_root, body.GetProperty("japanese").GetBoolean(), tool, pack == "" ? null : pack);
            }
            var items = files ? StorageFiles.Preview(fileRoot, scope, cutoff, _log.SessionId, cancel) : null;
            EggResult[]? rows = null;
            if (eggs) (rows, items) = await PreviewEggs(scope, cutoff, cancel).ConfigureAwait(false);
            _cleanup = new(Guid.NewGuid(), scope, cutoff, history, images, items, rows, IsJapanese, fileRoot);
            return new
            {
                _cleanup.Id, cutoff, count = images?.Count ?? items?.Count ?? 0,
                bytes = images?.Sum(item => item.Bytes) ?? items?.Sum(item => item.Bytes) ?? 0,
                history = history == null ? null : new
                {
                    history.Batches, history.Runs, history.DefaultRuns, japaneseRuns = history.ProfileRuns,
                    history.Samples, history.Discoveries, history.Reviewed, history.ModuleLogs
                }
            };
        }
        if (command != "cleanStorage" || plan == null || plan.Id != body.GetProperty("id").GetGuid())
            throw new DataError("storage.stale");
        if (plan.History != null)
        {
            await _journal.HistoryAsync(Patrol.Spec.Id, KiboResources.ScanKinds, plan.Cutoff,
                JapaneseClient.Locale, cancel, plan.History, allPatrol: plan.Scope == "allPatrol").ConfigureAwait(false);
            return new { count = 0, bytes = 0L, skipped = 0 };
        }
        if (plan.Scope == "cache")
            lock (_control) if (_mapDownload != null) throw new DataError("atlas.busy");
        if (plan.Scope == "toolCache" && plan.Japanese != IsJapanese) throw new DataError("storage.stale");
        if (plan.Eggs != null)
        {
            var (rows, items) = await PreviewEggs(plan.Scope, plan.Cutoff, cancel).ConfigureAwait(false);
            if (plan.Japanese != IsJapanese || !rows.SequenceEqual(plan.Eggs) || !items.SetEquals(plan.Files!))
                throw new DataError("storage.stale");
            string file = EggLedger(_root, plan.Scope == "eggJaImages");
            var names = items.Select(i => Path.GetFileName(i.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var updated = rows.Select(r => r.Evidence != null && names.Contains(r.Evidence) ? r with { Evidence = null } : r).ToArray();
            cancel.ThrowIfCancellationRequested();
            // Task starts are excluded by _changes. A gallery OCR write invalidates the preview.
            lock (_eggLock)
            {
                if (!_eggWriter.IsCompletedSuccessfully || _unsavedEggs.Contains(file) ||
                    _eggHistory.TryGetValue(file, out var latest) && !latest.SequenceEqual(rows) || !ReadEggs(file).SequenceEqual(rows))
                    throw new DataError("storage.stale");
                if (names.Count != 0)
                {
                    JsonFile.Save(file, updated);
                    _eggHistory[file] = _eggSaved[file] = updated;
                }
            }
            // Once the references are committed finish this bounded batch, even on UI cancellation.
            cancel = CancellationToken.None;
        }
        var removed = plan.Files != null
            ? StorageFiles.Remove(plan.FileRoot, plan.Scope, plan.Cutoff, _log.SessionId, plan.Files, cancel)
            : _kiboResources.RemoveReviews(_root, plan.Cutoff, plan.Images!, cancel, plan.Scope == "legacy");
        int total = plan.Files?.Count ?? plan.Images!.Count;
        int skipped = total - removed.Count;
        _log.Add(skipped == 0 ? "storage.filesRemoved" : "storage.filesSkipped",
            $"{plan.Scope} {removed.Count}/{total} bytes={removed.Bytes}");
        return new { removed.Count, removed.Bytes, skipped };
    }

    private async Task<(EggResult[], HashSet<StorageFiles.Item>)> PreviewEggs(string scope, DateTimeOffset cutoff,
        CancellationToken cancel)
    {
        string file = EggLedger(_root, scope == "eggJaImages");
        Task pending;
        lock (_eggLock) pending = _eggWriter;
        await pending.WaitAsync(cancel).ConfigureAwait(false);
        var rows = ReadEggs(file);
        lock (_eggLock)
            if (_unsavedEggs.Contains(file) || _eggHistory.TryGetValue(file, out var latest) && !latest.SequenceEqual(rows))
                throw new DataError("storage.stale");
        var day = DiscoverySnapshot.ScanDay(DateTimeOffset.UtcNow);
        var paths = ExpiredEvidence(rows, cutoff, day).Select(name => Path.Combine(Path.GetDirectoryName(file)!, name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (rows, StorageFiles.Preview(_root, scope, cutoff, _log.SessionId, cancel, paths));
    }
}
