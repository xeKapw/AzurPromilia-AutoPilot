using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Windows;

namespace Apap.Desktop;

// 云游戏模式的接线：设备选择、连接/断开/状态与登录窗口。
// 运行模式只在构造期选一次（CreateDevice），其余调用点拿到的是同一个 IGameDevice 门面。
internal sealed partial class Workbench
{
    private CloudDevice? _cloud;
    private GameDevice? _hotkeys;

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

    internal object CloudStatus()
    {
        var phase = _cloud?.Phase ?? CloudPhase.Unknown;
        return new
        {
            Enabled = _cloud is not null,
            Connected = _cloud?.Connected ?? false,
            Phase = phase.ToString(),
            PhaseKey = CloudBrowser.Key(phase),
            Profile = _settings.Cloud?.ProfileDirectory ?? CloudSettings.DefaultProfile,
            Browser = _settings.Cloud?.BrowserPath ?? "",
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

    internal bool CloudLoginWindow()
    {
        if (_settings.Cloud is not { Enabled: true } cloud) throw new DataError("cloud.notEnabled");
        return CloudBrowser.OpenLoginWindow(cloud.ProfileDirectory, cloud.BrowserPath);
    }

    // 停机序列里排在设备 Dispose 之前：先确认放键并关掉自己起的浏览器。
    private async Task CloudShutdownAsync()
    {
        if (_cloud is not null) await _cloud.DisconnectAsync().ConfigureAwait(false);
        _hotkeys?.Dispose();
    }
}
