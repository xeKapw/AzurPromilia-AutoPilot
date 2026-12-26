using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Windows;

namespace Apap.Desktop;

// 云游戏模式的接线：设备选择、连接/断开/状态与登录窗口。
// 运行模式只在构造期选一次（CreateDevice），其余调用点拿到的是同一个 IGameDevice 门面。
internal sealed partial class Workbench
{
    private const int CloudStatusProbeMs = 900;
    private CloudDevice? _cloud;
    private GameDevice? _hotkeys;
    private int _cloudStatusProbing;

    private IGameDevice CreateDevice(bool child)
    {
        if (_settings.Cloud is not { Enabled: true } cloud)
            return new GameDevice(Emergency, ScreenshotShortcut, QuickCaptureShortcut, globalHotkeys: !child, onAnomalyMark: MarkAnomaly);
        _cloud = new CloudDevice(cloud.ProfileDirectory, cloud.BrowserPath);
        if (!child)
        {
            // Global stop/export hotkeys only: no window binding, no capture, no input of its own.
            _hotkeys = new GameDevice(CloudEmergency, ScreenshotShortcut, QuickCaptureShortcut, onAnomalyMark: MarkAnomaly);
            _hotkeys.Configure(new DeviceOptions(StopKey: _settings.Device.StopKey));
        }
        return _cloud;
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
        return CloudStatus();
    }

    internal async Task<object> CloudDisconnectAsync()
    {
        if (_cloud is null) return CloudStatus();
        await _cloud.DisconnectAsync().ConfigureAwait(false);
        return CloudStatus();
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
                if (_cloud.Ready && _cloud.Status.State == "device.live" && frame is { CaptureId: not 0 }) return;
                if (Environment.TickCount64 >= frameDeadline)
                    throw new DataError("cloud.phase.unknown");
            }
            else if (Environment.TickCount64 >= connectDeadline)
                throw new DataError("cloud.phase.unknown");
            await Task.Delay(250, cancel).ConfigureAwait(false);
        }
    }

    internal bool CloudLoginWindow()
    {
        if (_settings.Cloud is not { Enabled: true } cloud) throw new DataError("cloud.notEnabled");
        return CloudBrowser.OpenLoginWindow(cloud.ProfileDirectory, cloud.BrowserPath);
    }

    // 停机序列里排在设备 Dispose 之前：先确认放键并关掉自己起的浏览器。
    private async Task CloudShutdownAsync()
    {
        _hotkeys?.Dispose();
        if (_cloud is not null) await _cloud.DisconnectAsync().ConfigureAwait(false);
    }
}
