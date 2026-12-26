using System.Text.Json;

namespace Apap.Windows;

// 云游戏页面（外置 Edge 或 APAP 内嵌 WebView2）暴露给设备/取帧层的最小契约。
public interface ICloudPage
{
    bool IsOpen { get; }
    Task<JsonElement?> SendAsync(string method, object? parameters = null, int timeoutMs = 10000, CancellationToken cancel = default);
    Task<JsonElement?> EvaluateAsync(string expression, int timeoutMs = 10000, CancellationToken cancel = default);
    Task<string> CaptureScreenshotAsync(int quality = 80, int timeoutMs = 15000, CloudSurface? surface = null, CancellationToken cancel = default);
}

public interface ICloudBrowser : IAsyncDisposable
{
    ICloudPage Page { get; }
    bool IsOpen { get; }
    Task<CloudSurface?> SurfaceAsync(CancellationToken cancel = default);
    event Action? InputFocusLost;
}

// 内嵌云游戏视图在 APAP 主窗口网页中的物理像素屏幕矩形；Width/Height<=0 表示隐藏。
public readonly record struct CloudViewPlacement(int X, int Y, int Width, int Height, bool Interactive, bool Muted)
{
    public bool Visible => Width > 0 && Height > 0;
}