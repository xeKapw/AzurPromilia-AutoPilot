using Apap.Core;

namespace Apap.Windows;

// 设备门面：本机窗口设备（GameDevice）与云游戏设备（CloudDevice）两个真实实现的公共出口。
// 只列 Workbench 侧实际用到的成员，让调用点不再按运行模式分叉。
public interface IGameDevice : IDisposable
{
    DeviceStatus Status { get; }
    bool ScreenshotKeyReady { get; }
    event Action<string, string>? CaptureLog;

    Frame? Acquire();
    Frame CaptureOnce(DeviceOptions options, CancellationToken cancel);
    void SetOverlayInterval(int interval);
    void Configure(DeviceOptions options, bool previewOnly = false, bool overlayOnly = false);
    bool FocusWindow();
    void ConfigureShortcuts(string[] names, Action<int, long> pressed);
    void Claim(long runId);
    void Revoke(long runId);
    void Send(long runId, InputAction action);
    void BeginStopInput();
    void StopInput();
    void EmergencyRelease();
    Task WaitForReleaseAsync(CancellationToken token);
    void BeginStopCapture();
    Task WaitForCaptureAsync();
}
