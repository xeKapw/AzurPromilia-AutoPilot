using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Windows;

namespace Apap.Desktop;

// 云游戏模式的接线：设备选择、连接/断开/状态与登录窗口。
// 运行模式只在构造期选一次（CreateDevice），其余调用点拿到的是同一个 IGameDevice 门面。
internal sealed partial class Workbench
{
    private const int CloudStatusProbeMs = 900;
    // 初始观察窗：实机进入 Play 后数秒内标题页才稳定，原 5s 会误判无 title。
    private const int CloudEnterObserveMs = 30000;
    // 识别标题并点击后等 ap.world 的预算：实机冷启动加载约 29s，原 25s 会先抛 cloud.phase.unknown。
    private const int CloudEnterBudgetMs = 60000;
    private const int CloudEnterPollMs = 400;
    private const int CloudEnterClickGapMs = 3000;
    private const int CloudEnterMaxClicks = 3;
    private const int CloudEnterClickMs = 80;
    private const int CloudEnterClickMinMs = 1000;
    private const int CloudEnterClickMaxMs = 2500;
    private const int CloudEnterClickPollMs = 50;
    private CloudDevice? _cloud;
    private GameDevice? _hotkeys;
    private int _cloudStatusProbing;
    private volatile CloudWebHost? _cloudWeb;
    private System.Windows.Controls.Canvas? _cloudLayer;
    private CloudViewPlacement _cloudView;
    private readonly Lock _cloudViewGate = new();

    private CloudViewPlacement CloudViewSnapshot()
    {
        lock (_cloudViewGate) return _cloudView;
    }

    internal void AttachCloudLayer(System.Windows.Controls.Canvas? layer)
    {
        var previous = _cloudLayer;
        _cloudLayer = layer;
        if (ReferenceEquals(previous, layer)) return;
        var host = _cloudWeb;
        _cloudWeb = null;
        if (host is not null) _ = DisposeCloudHostAsync(host);
    }

    private static async Task DisposeCloudHostAsync(CloudWebHost host)
    {
        try { await host.DisposeAsync().ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private IGameDevice CreateDevice(bool child)
    {
        if (_settings.Cloud is not { Enabled: true } cloud)
            return new GameDevice(Emergency, ScreenshotShortcut, QuickCaptureShortcut, globalHotkeys: !child, onAnomalyMark: MarkAnomaly);
        _cloud = new CloudDevice(cloud.ProfileDirectory, cloud.BrowserPath, null,
            cancel => StartCloudBrowserAsync(cloud.ProfileDirectory, cancel));
        if (!child)
        {
            // Global stop/export hotkeys only: no window binding, no capture, no input of its own.
            _hotkeys = new GameDevice(CloudEmergency, ScreenshotShortcut, QuickCaptureShortcut, onAnomalyMark: MarkAnomaly);
            _hotkeys.Configure(new DeviceOptions(StopKey: _settings.Device.StopKey));
        }
        return _cloud;
    }

    private async Task<ICloudBrowser> StartCloudBrowserAsync(string profileDirectory, CancellationToken cancel)
    {
        if (_cloudWeb is { IsOpen: true } existing) return existing;
        var previous = _cloudWeb;
        var placement = CloudViewSnapshot();
        var host = await CloudWebHost.StartAsync(profileDirectory, placement, false, _cloudLayer, cancel).ConfigureAwait(false);
        _cloudWeb = host;
        if (previous is not null && !ReferenceEquals(previous, host))
            await previous.DisposeAsync().ConfigureAwait(false);
        var latest = CloudViewSnapshot();
        if (latest != placement) host.Place(latest);
        return host;
    }

    private void CloudEmergency()
    {
        _cloud?.EmergencyRelease();
        Emergency();
    }

    internal object CloudStatus() => CloudStatusSnapshot(null, acquireFrame: false);

    internal async Task<object> CloudStatusAsync(CancellationToken cancel)
    {
        var cloud = _cloud;
        if (cloud is null || !cloud.Connected) return CloudStatus();
        if (Interlocked.CompareExchange(ref _cloudStatusProbing, 1, 0) != 0) return CloudStatus();
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(CloudStatusProbeMs);
            CloudPhase phase;
            try { phase = await cloud.ProbeAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                cancel.ThrowIfCancellationRequested();
                return CloudStatusSnapshot(CloudPhase.Unknown, acquireFrame: false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                return CloudStatusSnapshot(CloudPhase.Unknown, acquireFrame: false);
            }

            // ConnectAsync is the only public operation that applies a probe to CloudDevice's cached phase/status.
            // Start/Resume can click the page, so status polling never invokes those transitions.
            if (phase is not (CloudPhase.Start or CloudPhase.Resume) && cloud.Connected && !limit.IsCancellationRequested)
            {
                try
                {
                    await cloud.ConnectAsync(limit.Token).ConfigureAwait(false);
                    phase = cloud.Phase;
                }
                catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); }
                catch (Exception error) when (error is not OutOfMemoryException) { }
            }
            return CloudStatusSnapshot(phase, acquireFrame: true);
        }
        finally
        {
            Volatile.Write(ref _cloudStatusProbing, 0);
        }
    }

    private object CloudStatusSnapshot(CloudPhase? observed, bool acquireFrame)
    {
        var cloud = _cloud;
        var status = cloud?.Status;
        var phase = observed ?? cloud?.Phase ?? CloudPhase.Unknown;
        using var frame = acquireFrame && phase == CloudPhase.Play && cloud is { Connected: true, Ready: true }
            ? cloud.Acquire()
            : null;
        long captureId = frame?.CaptureId ?? status?.CaptureId ?? 0;
        bool connected = cloud?.Connected ?? false;
        bool ready = connected && phase == CloudPhase.Play && captureId != 0 &&
            (!acquireFrame || frame is { CaptureId: not 0 });
        return new
        {
            Enabled = cloud is not null,
            Connected = connected,
            Ready = ready,
            CaptureId = captureId,
            Fps = status?.Fps ?? 0,
            State = connected ? ready ? "device.live" : "device.starting" : "device.idle",
            Phase = phase.ToString(),
            PhaseKey = CloudBrowser.Key(phase),
            Profile = cloud?.ProfileDirectory ?? _settings.Cloud?.ProfileDirectory ?? CloudSettings.DefaultProfile,
            Browser = cloud?.BrowserPath ?? "",
        };
    }

    internal async Task<object> CloudConnectAsync(CancellationToken cancel)
    {
        if (_cloud is null) throw new DataError("cloud.notEnabled");
        await _cloud.ConnectAsync(cancel).ConfigureAwait(false);
        _log.Add("cloud.phaseProbe", $"{_cloud.Phase} {CloudBrowser.Key(_cloud.Phase)}");
        await EnterWorldAsync(cancel).ConfigureAwait(false);
        return CloudStatus();
    }

    internal async Task<object> CloudDisconnectAsync()
    {
        if (_cloud is null) return CloudStatus();
        await _cloud.DisconnectAsync().ConfigureAwait(false);
        _cloudWeb = null;
        return CloudStatus();
    }

    internal Task CloudViewAsync(int x, int y, int width, int height, bool interactive)
    {
        var placement = new CloudViewPlacement(x, y, width, height, interactive);
        lock (_cloudViewGate) _cloudView = placement;
        if (_cloudWeb is { } host) host.Place(placement);
        return Task.CompletedTask;
    }

    private async Task EnsureCloudReadyAsync(CancellationToken cancel)
    {
        if (_cloud is null) return;
        long connectDeadline = Environment.TickCount64 +
            (long)(CloudBrowser.StartTimeout + CloudBrowser.StreamTimeout).TotalMilliseconds;
        long frameDeadline = 0;
        bool streamWait = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            if (!streamWait && (!_cloud.Connected || !_cloud.Ready || _cloud.Status.State != "device.live"))
            {
                var phase = await _cloud.ConnectAsync(cancel).ConfigureAwait(false);
                if (phase is CloudPhase.Login or CloudPhase.Error or CloudPhase.Ended or CloudPhase.Outside)
                    throw new DataError(CloudBrowser.Key(phase));
                if (phase == CloudPhase.Play || _cloud.Ready)
                {
                    streamWait = true;
                    frameDeadline = Environment.TickCount64 + (long)CloudBrowser.StartTimeout.TotalMilliseconds;
                }
            }
            if (!streamWait && _cloud.Ready && _cloud.Status.State == "device.live")
            {
                streamWait = true;
                frameDeadline = Environment.TickCount64 + (long)CloudBrowser.StartTimeout.TotalMilliseconds;
            }
            if (streamWait)
            {
                using var frame = _cloud.Acquire();
                if (_cloud.Ready && _cloud.Status.State == "device.live" && frame is { CaptureId: not 0 })
                {
                    await EnterWorldAsync(cancel).ConfigureAwait(false);
                    return;
                }
                if (Environment.TickCount64 >= frameDeadline)
                    throw new DataError("cloud.phase.unknown");
            }
            else if (Environment.TickCount64 >= connectDeadline)
                throw new DataError("cloud.phase.unknown");
            await Task.Delay(250, cancel).ConfigureAwait(false);
        }
    }

    // 云连接就绪后若停在标题页，用云设备受控点击 startJourney 并等待 ap.world。状态轮询不调用这里。
    private async Task EnterWorldAsync(CancellationToken cancel)
    {
        var cloud = _cloud;
        if (cloud is null || !cloud.Connected || cloud.Phase != CloudPhase.Play) return;
        if (_engine.Active) return;
        var assets = _library.Assets();
        var settings = _settings;
        using var vision = new GameVision(assets.VisualRoot, settings.GameLocale, GameDevice.ReadTextAsync,
            assets.ModelRoot, assets.Pages, settings.OcrEngine);
        long deadline = Environment.TickCount64 + CloudEnterObserveMs;
        long lastClick = 0;
        int clicks = 0;
        bool titleSeen = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            if (!cloud.Connected || cloud.Phase != CloudPhase.Play) break;
            if (Environment.TickCount64 >= deadline) break;
            using var frame = cloud.Acquire();
            if (frame is not { CaptureId: not 0 } current)
            {
                await Task.Delay(CloudEnterPollMs, cancel).ConfigureAwait(false);
                continue;
            }
            var scene = await vision.ObserveAsync(current, null, null, cancel).ConfigureAwait(false);
            long now = Environment.TickCount64;
            if (scene.Page == "ap.world")
            {
                if (titleSeen || clicks > 0) _log.Add("cloud.phaseProbe", "world reached");
                return;
            }
            if (scene.Page == "ap.title" || scene.Hits.ContainsKey("startJourney"))
            {
                if (!titleSeen)
                {
                    titleSeen = true;
                    deadline = now + CloudEnterBudgetMs;
                    _log.Add("cloud.phaseProbe", "title detected");
                }
                if (clicks >= CloudEnterMaxClicks && now - lastClick >= CloudEnterClickGapMs) break;
                if (scene.Hits.TryGetValue("startJourney", out var start) && clicks < CloudEnterMaxClicks &&
                    (clicks == 0 || now - lastClick >= CloudEnterClickGapMs))
                {
                    if (_engine.Active) return;
                    var point = start.Center;
                    clicks++;
                    lastClick = now;
                    _log.Add("cloud.phaseProbe", $"enter=title try={clicks} click={point.X},{point.Y}");
                    await CloudClickAsync(cloud, point, current.CaptureId, cancel).ConfigureAwait(false);
                }
            }
            else if (scene.Page != "ap.loading" && scene.Page != "ap.unknown")
            {
                return;
            }
            if (Environment.TickCount64 >= deadline) break;
            await Task.Delay(CloudEnterPollMs, cancel).ConfigureAwait(false);
        }
        if (titleSeen)
        {
            _log.Add("cloud.phaseProbe", $"title timeout clicks={clicks}");
            throw new DataError("cloud.phase.unknown");
        }
    }

    private static async Task CloudClickAsync(CloudDevice cloud, Pixel point, long captureId, CancellationToken cancel)
    {
        long runId = Math.Max(1, Environment.TickCount64);
        cloud.Claim(runId);
        try
        {
            cloud.Send(runId, new InputAction(InputKind.Click, From: point, DurationMs: CloudEnterClickMs, CaptureId: captureId));
            // 轮询确认按下并抬起；未看到按压时至少等 CloudEnterClickMinMs，给慢 CDP 留出派发时间。
            long started = Environment.TickCount64;
            bool sawPress = false;
            while (true)
            {
                bool held = cloud.Status.HeldCount > 0;
                if (held) sawPress = true;
                long elapsed = Environment.TickCount64 - started;
                if (sawPress && !held) break;
                if (!sawPress && elapsed >= CloudEnterClickMinMs) break;
                if (elapsed >= CloudEnterClickMaxMs) break;
                await Task.Delay(CloudEnterClickPollMs, cancel).ConfigureAwait(false);
            }
        }
        finally { cloud.Revoke(runId); }
    }

    internal bool CloudLoginWindow()
    {
        if (_settings.Cloud is not { Enabled: true } cloud) throw new DataError("cloud.notEnabled");
        if (_cloudWeb is { IsOpen: true } host)
        {
            host.ShowLogin();
            return true;
        }
        var previous = _cloudWeb;
        var placement = CloudViewSnapshot();
        _ = StartCloudLoginAsync(cloud.ProfileDirectory, placement, previous, _cloudLayer);
        return true;
    }

    private async Task StartCloudLoginAsync(string profileDirectory, CloudViewPlacement placement,
        CloudWebHost? previous, System.Windows.Controls.Canvas? layer)
    {
        try
        {
            var host = await CloudWebHost.StartAsync(profileDirectory, placement, true, layer, CancellationToken.None)
                .ConfigureAwait(false);
            if (_closed)
            {
                await host.DisposeAsync().ConfigureAwait(false);
                return;
            }
            _cloudWeb = host;
            if (previous is not null && !ReferenceEquals(previous, host))
                await previous.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _log.Add("cloud.browserStart", RecentLog.ExceptionDetail(error));
        }
    }

    // 停机序列里排在设备 Dispose 之前：先确认放键并关掉自己起的浏览器/内嵌视图。
    private async Task CloudShutdownAsync()
    {
        _hotkeys?.Dispose();
        try
        {
            if (_cloud is not null) await _cloud.DisconnectAsync().ConfigureAwait(false);
        }
        finally
        {
            // DisconnectAsync 已释放被设备持有（已 Dispose）的 host；这里补掉未接管的内嵌登录窗口。
            if (_cloudWeb is { Disposed: false } host) await host.DisposeAsync().ConfigureAwait(false);
            _cloudWeb = null;
        }
    }
}
