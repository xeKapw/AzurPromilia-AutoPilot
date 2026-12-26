using System.Globalization;
using System.Threading.Channels;
using Apap.Plugins.DailyChests;
using OpenCvSharp;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private readonly Channel<(bool Japanese, DateOnly Day, Guid Set, int Direction, Frame Frame)> _chestViews =
        Channel.CreateBounded<(bool, DateOnly, Guid, int, Frame)>(new BoundedChannelOptions(4) { SingleReader = true });
    private Task _chestViewWriter = Task.CompletedTask;
    private long _chestViewRevision;

    private bool QueueChestView(bool japanese, DateOnly day, Guid set, int direction, Frame frame)
    {
        if (day != GameDay.Today || frame.Retain() is not { } owned) return false;
        if (_chestViews.Writer.TryWrite((japanese, day, set, direction, owned))) return true;
        owned.Dispose();
        _log.Add("dailyChests.viewFailed", "queue");
        return false;
    }

    private static string ViewName(Guid set, int direction) => $"view-{set:N}-{direction}.jpg";

    private static bool ParseViewName(string name, out Guid id)
    {
        id = default;
        return name.Length == 43 && name.StartsWith("view-", StringComparison.Ordinal) &&
            name.EndsWith(".jpg", StringComparison.Ordinal) && name[37] == '-' && name[38] is >= '0' and <= '3' &&
            Guid.TryParseExact(name.AsSpan(5, 32), "N", out id);
    }

    private string ChestViewFolder(bool japanese, DateOnly day)
    {
        var path = Path.Combine(ToolDirectory(_root, japanese, "daily-chests"), "captures", day.ToString("O"));
        CheckToolDirectory(path);
        return path;
    }

    private async Task WriteChestViewsAsync()
    {
        await foreach (var item in _chestViews.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            using var frame = item.Frame;
            try
            {
                if (item.Day != GameDay.Today) continue;
                byte[] bytes = Diagnostics.EncodePixels(frame, lossless: false);
                var folder = ChestViewFolder(item.Japanese, item.Day);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, ViewName(item.Set, item.Direction));
                string temp = path + ".tmp";
                try
                {
                    await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        65536, FileOptions.Asynchronous))
                        await stream.WriteAsync(bytes).ConfigureAwait(false);
                    if (item.Day != GameDay.Today) continue;
                    File.Move(temp, path);
                    if (item.Day != GameDay.Today) File.Delete(path);
                    else if (_chestLedger.HasViews(item.Day, item.Set)) Interlocked.Increment(ref _chestViewRevision);
                }
                finally { File.Delete(temp); }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataError or OpenCVException)
            {
                _log.Add("dailyChests.viewFailed", e.GetType().Name);
            }
        }
    }

    // Requests can name only a frame referenced by today's ledger in the active profile.
    internal string? ChestImagePath(string name)
    {
        var day = GameDay.Today;
        if (!ParseViewName(name, out var set) || !_chestLedger.HasViews(day, set)) return null;
        try
        {
            var file = new FileInfo(Path.Combine(ChestViewFolder(IsJapanese, day), name));
            return file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint) ? file.FullName : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataError) { return null; }
    }

    private object? ChestImages(DateOnly day, ChestViewSet? set)
    {
        if (set == null || day != GameDay.Today) return null;
        return Enumerable.Range(0, 4).Select(index =>
        {
            int direction = (index + 1) % 4;
            string name = ViewName(set.Id, direction);
            return new
            {
                direction, estimated = (set.Estimated & (1 << direction)) != 0,
                url = ChestImagePath(name) == null ? null : $"https://atlas.next.invalid/chest.jpg?name={name}"
            };
        }).ToArray();
    }

    private async Task ExpireChestViewsAsync(CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var today = GameDay.Today;
                bool finished = true;
                foreach (bool japanese in new[] { false, true })
                {
                    try { finished &= ExpireChestViews(japanese, today, cancel); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataError)
                    {
                        finished = false;
                        _log.Add("dailyChests.viewCleanupFailed", e.GetType().Name);
                    }
                }
                var wait = GameDay.Start(today.AddDays(1)) - DateTimeOffset.UtcNow;
                if (!finished && wait > TimeSpan.FromMinutes(1)) wait = TimeSpan.FromMinutes(1);
                if (wait > TimeSpan.Zero) await Task.Delay(wait, cancel).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    }

    private bool ExpireChestViews(bool japanese, DateOnly today, CancellationToken cancel)
    {
        string root = Path.Combine(ToolDirectory(_root, japanese, "daily-chests"), "captures");
        if (!Directory.Exists(root)) return true;
        CheckToolDirectory(root);
        bool finished = true;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var folder in Directory.EnumerateDirectories(root, "*", options))
        {
            if (!DateOnly.TryParseExact(Path.GetFileName(folder), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var day) || day >= today) continue;
            foreach (var path in Directory.EnumerateFiles(folder, "view-*", options))
            {
                cancel.ThrowIfCancellationRequested();
                string name = Path.GetFileName(path);
                if (name.EndsWith(".tmp", StringComparison.Ordinal)) name = name[..^4];
                if (!ParseViewName(name, out _)) continue;
                try { File.Delete(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (finished) _log.Add("dailyChests.viewCleanupFailed", e.GetType().Name);
                    finished = false;
                }
            }
            if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
        }
        return finished;
    }
}
