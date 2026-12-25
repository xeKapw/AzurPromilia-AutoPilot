using System.Text.Json;
using System.Reflection;

namespace Apap.Core;

public sealed record AppRelease(string Version, string Published, string Notes, long Size, string Digest, string Tag, bool Preview = false)
{
    public string FileName => $"APAP-NEXT-{Version}-win-x64.zip";
    public string Url => $"{AppUpdate.Repository}/releases/download/{Tag}/{FileName}";
}

public sealed partial class AppUpdate
{
    private const string RepositoryPath = "xeKapw/AzurPromilia-AutoPilot";
    public const string Repository = "https://github.com/" + RepositoryPath;
    private static readonly string[] Stages = ["alpha", "beta", "rc", "stable"];
    private static readonly string BuildStage = typeof(AppUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "ReleaseStage").Value!;
    public static string BuildTag(Version version) => (BuildStage == "stable" ? "v" : BuildStage + "-v") + version.ToString(3);
    private readonly object _gate = new();
    private AppRelease? _release;
    private CancellationTokenSource? _download;
    private long _bytes;
    private string _state = "idle";
    private string? _zip;
    private readonly string? _previewFile;
    private bool _allowPreview;
    private readonly string? _disableAutoFile;
    private bool _autoCheck = true;
    private bool _startupChecked;

    public AppUpdate() { }

    public AppUpdate(string root)
    {
        _proxyFile = Path.Combine(root, "update-proxy.json");
        _proxy = LoadProxy(_proxyFile);
        _previewFile = Path.Combine(root, "allow-preview-updates.flag");
        _allowPreview = File.Exists(_previewFile);
        _disableAutoFile = Path.Combine(root, "disable-update-check.flag");
        _autoCheck = !File.Exists(_disableAutoFile);
    }

    public void SetAutoCheck(bool enabled)
    {
        lock (_gate)
        {
            if (_disableAutoFile != null)
            {
                if (enabled) File.Delete(_disableAutoFile);
                else JsonFile.Save(_disableAutoFile, true);
            }
            _autoCheck = enabled;
        }
    }

    public void SetPreview(bool enabled)
    {
        lock (_gate)
        {
            if (_state is "checking" or "downloading" or "installing") throw new DataError("update.busy");
            if (_allowPreview == enabled) return;
            if (_previewFile != null)
            {
                if (enabled) JsonFile.Save(_previewFile, true);
                else File.Delete(_previewFile);
            }
            _allowPreview = enabled;
            _release = null;
            _zip = null;
            _state = "idle";
        }
    }

    public object Status()
    {
        lock (_gate) return new { State = _state, AllowPreview = _allowPreview, AutoCheck = _autoCheck, Release = _release, Bytes = Interlocked.Read(ref _bytes),
            Proxy = _proxy, Sources, Source = _source, LatencyMs = _latency, BytesPerSecond = _speed, Switches = _switches };
    }

    public static AppRelease? SelectRelease(JsonElement releases, Version current, bool allowPreview = false, string currentStage = "stable")
    {
        AppRelease? best = null;
        var highest = (new Version(current.ToString(3)), Array.IndexOf(Stages, currentStage));
        if (highest.Item2 < 0) throw new DataError("update.invalid");
        IEnumerable<JsonElement> items = releases.ValueKind == JsonValueKind.Array ? releases.EnumerateArray() : [releases];
        foreach (var item in items)
        {
            if (item.GetProperty("draft").GetBoolean()) continue;
            if (!item.TryGetProperty("tag_name", out var tagName) || tagName.GetString() is not string tag) continue;
            int stage = Array.FindIndex(Stages, s => s != "stable" && tag.StartsWith(s + "-v", StringComparison.OrdinalIgnoreCase));
            bool preview = stage >= 0;
            if (preview ? !allowPreview : item.GetProperty("prerelease").GetBoolean()) continue;
            var text = preview ? tag[(Stages[stage].Length + 2)..] : tag.StartsWith('v') ? tag[1..] : tag;
            if (!Version.TryParse(text, out var version) || version.Build < 0 || version.ToString(3) != text) continue;
            var rank = (version, preview ? stage : Stages.Length - 1);
            if (rank.CompareTo(highest) <= 0) continue;
            var name = $"APAP-NEXT-{text}-win-x64.zip";
            var assets = item.GetProperty("assets");
            var zip = assets.EnumerateArray().FirstOrDefault(a => a.GetProperty("name").GetString() == name);
            if (zip.ValueKind == JsonValueKind.Undefined || zip.GetProperty("size").GetInt64() <= 0) continue;
            var digest = zip.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
            var sha = digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true ? digest[7..] : "";
            if (sha == "" && !assets.EnumerateArray().Any(a => a.GetProperty("name").GetString() == name + ".sha256")) continue;
            best = new(text, item.GetProperty("published_at").GetString() ?? "", item.GetProperty("body").GetString() ?? "",
                zip.GetProperty("size").GetInt64(), sha, tag, preview);
            highest = rank;
        }
        return best;
    }

    public async Task CheckAsync(Version current, CancellationToken cancel, bool startup = false)
    {
        lock (_gate)
        {
            if (startup)
            {
                if (_startupChecked) return;
                _startupChecked = true;
                if (!_autoCheck || _state != "idle") return;
            }
            if (_state is "checking" or "downloading" or "installing") throw new DataError("update.busy");
            _state = "checking";
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var client = _proxy.Open();
            var latest = await FindReleaseAsync(client, current, _allowPreview, timeout.Token);
            lock (_gate)
            {
                _release = latest;
                _zip = null;
                _state = latest == null ? "current" : "available";
            }
        }
        catch (Exception ex)
        {
            string key = ex is HttpRequestException or OperationCanceledException ? _proxy.Failure(ex, "update.checkFailed") : "update.checkFailed";
            lock (_gate) _state = _zip != null ? "ready" : _release != null ? "available" : "idle";
            if (ex is DataError) throw;
            throw new DataError(key, ex);
        }
    }

    public void Cancel()
    {
        lock (_gate) _download?.Cancel();
    }

    public async Task DownloadAsync(string root, CancellationToken cancel, string source = "auto")
    {
        source = CheckedSource(source);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        AppRelease release;
        lock (_gate)
        {
            if (_state != "available" || _release == null) throw new DataError("update.busy");
            release = _release;
            _download = stop;
            _bytes = 0;
            _source = null;
            _latency = null;
            _speed = _switches = 0;
            _state = "downloading";
        }
        var zip = Path.Combine(root, "downloads", release.FileName);
        var part = zip + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(zip))!);
            if (drive.IsReady && drive.AvailableFreeSpace - 16 * 1024 * 1024 < release.Size) throw new DataError("update.space");
            var token = stop.Token;
            using var client = _proxy.Open();
            var digest = await ReadDigestAsync(client, release, token);
            await TransferAsync(client, release with { Digest = digest }, source, part, token);
            token.ThrowIfCancellationRequested();
            File.Move(part, zip, true);
            lock (_gate)
            {
                _release = release with { Digest = digest };
                _zip = zip;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new DataError(_proxy.Failure(ex, "update.hashMissing"), ex);
        }
        finally
        {
            try { if (_zip == null && Directory.Exists(Path.GetDirectoryName(part))) File.Delete(part); }
            finally
            {
                lock (_gate)
                {
                    _download = null;
                    _state = _zip == null ? "available" : "ready";
                }
            }
        }
    }

    public void Install(Action<string, AppRelease> install)
    {
        lock (_gate)
        {
            if (_state != "ready" || _zip == null || _release == null) throw new DataError("update.busy");
            _state = "installing";
        }
        try { install(_zip, _release); }
        catch
        {
            lock (_gate) _state = "ready";
            throw;
        }
    }
}
