using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Apap.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Apap.Desktop;

// 内嵌在 APAP 主窗口网页 slot 上的云游戏 WebView2 控件。
// 控件挂在主窗口 dashboard 的 Canvas 上，由 WPF 布局随主窗口移动/缩放/裁剪；
// 页面通过 cloudView 命令发来相对 dashboard 内容区的物理像素矩形，这里换算成 DIP 定位。
internal sealed class CloudWebHost : ICloudBrowser, ICloudPage
{
    private const int GameWidth = 1920;
    private const int GameHeight = 1080;
    private const int Offscreen = -10000;
    private const string AdditionalArguments =
        "--force-device-scale-factor=1 --disable-background-timer-throttling --disable-renderer-backgrounding " +
        "--disable-backgrounding-occluded-windows --disable-features=CalculateNativeWinOcclusion";

    private readonly Dispatcher _dispatcher;
    private readonly Canvas _layer;
    private readonly WebView2 _view;
    private volatile CoreWebView2? _core;
    private volatile bool _closed;
    private int _disposed;
    private CloudViewPlacement _placement;
    private bool _placed;

    public bool IsOpen => Volatile.Read(ref _disposed) == 0 && !_closed && _core is not null;
    internal bool Disposed => Volatile.Read(ref _disposed) != 0;
    public ICloudPage Page => this;
    public event Action? InputFocusLost;

    private CloudWebHost(Dispatcher dispatcher, Canvas layer, WebView2 view)
    {
        _dispatcher = dispatcher;
        _layer = layer;
        _view = view;
    }

    public static async Task<CloudWebHost> StartAsync(string profileDirectory,
        Canvas? layer, CancellationToken cancel)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) throw new ArgumentException("profileDirectory", nameof(profileDirectory));
        if (layer is null) throw new DataError("cloud.browserStart");
        var app = Application.Current ?? throw new DataError("cloud.browserStart");
        var dispatcher = app.Dispatcher;
        if (dispatcher.CheckAccess())
            return await StartOnUiAsync(app, profileDirectory, layer, cancel);
        var operation = dispatcher.InvokeAsync<Task<CloudWebHost>>(() =>
        {
            Task<CloudWebHost> start = StartOnUiAsync(app, profileDirectory, layer, cancel);
            return start;
        }, DispatcherPriority.Normal, cancel);
        var task = await operation;
        return await task;
    }

    private static async Task<CloudWebHost> StartOnUiAsync(Application app, string profileDirectory,
        Canvas layer, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        CoreWebView2Environment environment;
        try
        {
            Directory.CreateDirectory(profileDirectory);
            environment = await CoreWebView2Environment.CreateAsync(null, profileDirectory,
                new CoreWebView2EnvironmentOptions(AdditionalArguments));
        }
        catch (WebView2RuntimeNotFoundException error)
        {
            throw new DataError("cloud.browserMissing", error);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new DataError("cloud.browserStart", error);
        }
        cancel.ThrowIfCancellationRequested();

        var view = new WebView2 { AllowExternalDrop = false };
        Canvas.SetLeft(view, Offscreen);
        Canvas.SetTop(view, Offscreen);
        view.Width = GameWidth;
        view.Height = GameHeight;
        view.Visibility = Visibility.Visible;
        layer.Children.Add(view);
        var host = new CloudWebHost(app.Dispatcher, layer, view);
        try
        {
            await view.EnsureCoreWebView2Async(environment);
            cancel.ThrowIfCancellationRequested();
            host.ApplyPlacement(default);
            var core = view.CoreWebView2 ?? throw new InvalidOperationException("WebView2 not initialized");
            host._core = core;
            var settings = core.Settings;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreHostObjectsAllowed = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            settings.IsPinchZoomEnabled = false;
            view.ZoomFactor = 1;
            settings.AreDevToolsEnabled = false;
            settings.IsWebMessageEnabled = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.PermissionRequested += (_, e) =>
            {
                bool allowed = e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead &&
                    Uri.TryCreate(e.Uri, UriKind.Absolute, out var origin) &&
                    origin.Scheme == Uri.UriSchemeHttps &&
                    string.Equals(origin.Host, "azurpromilia.manjuu.com", StringComparison.OrdinalIgnoreCase);
                e.State = allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            };
            core.WebMessageReceived += host.OnWebMessageReceived;
            core.NavigationStarting += (_, _) => Interlocked.Exchange(ref host._fallbackUntil, 0);
            core.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited)
                {
                    host._closed = true;
                    host.InputFocusLost?.Invoke();
                    Canvas.SetLeft(view, Offscreen);
                }
            };
            await core.AddScriptToExecuteOnDocumentCreatedAsync(Payload());
            await PrepareCdpAsync(core, cancel);
            cancel.ThrowIfCancellationRequested();
            core.Navigate(CloudBrowser.LobbyUrl);

            return host;
        }
        catch (Exception error)
        {
            try { await host.DisposeAsync(); }
            catch (Exception cleanup) when (cleanup is not OutOfMemoryException) { }
            if (error is OutOfMemoryException or OperationCanceledException or DataError) throw;
            if (error is WebView2RuntimeNotFoundException) throw new DataError("cloud.browserMissing", error);
            throw new DataError("cloud.browserStart", error);
        }
    }

    private static async Task PrepareCdpAsync(CoreWebView2 core, CancellationToken cancel)
    {
        await PrepareCallAsync(core, "Page.enable", "{}", cancel);
        await PrepareCallAsync(core, "Runtime.enable", "{}", cancel);
        await PrepareCallAsync(core, "Emulation.setFocusEmulationEnabled", "{\"enabled\":true}", cancel);
    }

    private static async Task PrepareCallAsync(CoreWebView2 core, string method, string json, CancellationToken cancel)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(5000);
        try
        {
            await core.CallDevToolsProtocolMethodAsync(method, json).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"CDP {method} timed out after 5000ms");
        }
    }

    private static string Payload() => Script("CloudGuard.js") + "\n" + Script("CloudState.js");

    private static string Script(string name)
    {
        using var stream = typeof(CloudBrowser).Assembly.GetManifestResourceStream(name)
            ?? throw new DataError("cloud.scriptMissing");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
    {
        try
        {
            using var doc = JsonDocument.Parse(args.WebMessageAsJson, new() { MaxDepth = 48 });
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("event", out var name) && name.ValueKind == JsonValueKind.String &&
                name.GetString() == "cloudFocusLost")
                InputFocusLost?.Invoke();
        }
        catch (JsonException) { }
    }

    // 定位到主窗口网页的 slot。placement 为相对 dashboard WebView2 内容区左上角的物理像素矩形。
    internal Task AttachAsync(Func<CloudViewPlacement> latest, CancellationToken cancel) =>
        _dispatcher.InvokeAsync(() => ApplyPlacement(latest()), DispatcherPriority.Normal, cancel).Task;

    public void Place(CloudViewPlacement placement)
    {
        _dispatcher.VerifyAccess();
        ApplyPlacement(placement);
    }

    private void ApplyPlacement(CloudViewPlacement placement)
    {
        if (Volatile.Read(ref _disposed) != 0 || _closed) return;
        var dpi = VisualTreeHelper.GetDpi(_layer);
        bool show = placement.Visible;
        // Task pages use the game's physical resolution, independent of the last preview size.
        double left = show ? placement.X / dpi.DpiScaleX : Offscreen;
        double top = show ? placement.Y / dpi.DpiScaleY : Offscreen;
        double width = (show ? placement.Width : GameWidth) / dpi.DpiScaleX;
        double height = (show ? placement.Height : GameHeight) / dpi.DpiScaleY;
        if (_placed && _placement == placement && _view.Width == width && _view.Height == height &&
            Canvas.GetLeft(_view) == left && Canvas.GetTop(_view) == top) return;
        if (_core is { } core && core.IsMuted != placement.Muted) core.IsMuted = placement.Muted;
        Canvas.SetLeft(_view, left);
        Canvas.SetTop(_view, top);
        _view.Width = width;
        _view.Height = height;
        var handle = _view.Handle;
        if (handle != 0)
        {
            // A LayoutUpdated -> SetWindowPos feedback loop can saturate the UI message queue.
            if (show && (!_placed || !_placement.Visible)) CloudViewNative.Raise(handle);
            CloudViewNative.SetInteractive(handle, show && placement.Interactive);
            _placed = true;
        }
        _placement = placement;
    }

    private CoreWebView2 RequireCore()
    {
        if (Volatile.Read(ref _disposed) != 0 || _closed) throw new ObjectDisposedException(nameof(CloudWebHost));
        return _core ?? throw new ObjectDisposedException(nameof(CloudWebHost));
    }

    private async Task<T> OnUiAsync<T>(Func<T> callback, CancellationToken cancel)
    {
        if (_dispatcher.CheckAccess())
        {
            cancel.ThrowIfCancellationRequested();
            return callback();
        }
        var operation = _dispatcher.InvokeAsync<T>(callback, DispatcherPriority.Normal, cancel);
        return await operation;
    }

    public async Task<JsonElement?> SendAsync(string method, object? parameters = null, int timeoutMs = 10000,
        CancellationToken cancel = default)
    {
        using var doc = await CallAsync(method, parameters, timeoutMs, cancel).ConfigureAwait(false);
        return doc.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? null : doc.RootElement.Clone();
    }

    private async Task<JsonDocument> CallAsync(string method, object? parameters, int timeoutMs, CancellationToken cancel)
    {
        if (string.IsNullOrEmpty(method)) throw new ArgumentException("method must not be empty", nameof(method));
        if (timeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        string json = parameters is null ? "{}" : JsonSerializer.Serialize(parameters);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(timeoutMs);
        try
        {
            Task<string> call = await OnUiAsync(() => RequireCore().CallDevToolsProtocolMethodAsync(method, json),
                limit.Token).ConfigureAwait(false);
            string raw = await call.WaitAsync(limit.Token).ConfigureAwait(false);
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "null" : raw);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new TimeoutException($"CDP {method} timed out after {timeoutMs}ms");
        }
    }

    public async Task<JsonElement?> EvaluateAsync(string expression, int timeoutMs = 10000, CancellationToken cancel = default)
    {
        if (string.IsNullOrEmpty(expression)) throw new ArgumentException("expression must not be empty", nameof(expression));
        var parameters = new Dictionary<string, object?>
        {
            ["expression"] = expression,
            ["returnByValue"] = true,
            ["awaitPromise"] = true,
        };
        var reply = await SendAsync("Runtime.evaluate", parameters, timeoutMs, cancel).ConfigureAwait(false);
        if (reply is not { } result) return null;
        if (result.TryGetProperty("exceptionDetails", out var exception))
        {
            string text = Text(exception, "text");
            string? description = null;
            if (exception.TryGetProperty("exception", out var detail) &&
                detail.TryGetProperty("description", out var d))
                description = d.GetString();
            throw new CloudCdpException(-32000, text.Length > 0 ? text : "page script threw",
                description ?? exception.GetRawText());
        }
        return result.TryGetProperty("result", out var remote) && remote.TryGetProperty("value", out var value)
            ? value.Clone()
            : null;
    }

    private long _fallbackUntil;
    private bool _nativeVideo;

    public async Task<string> CaptureScreenshotAsync(int quality = 80, int timeoutMs = 15000,
        CloudSurface? surface = null, CancellationToken cancel = default)
    {
        if (quality is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(quality));
        // Read the decoded video at source resolution. The page compositor and the
        // user's viewport are independent of the recognition frame rate and size.
        _nativeVideo = false;
        if (surface is { Width: < GameWidth - 1 } && Environment.TickCount64 >= Interlocked.Read(ref _fallbackUntil))
        {
            try
            {
                // Never let video encoding stall the screenshot path for a whole shot timeout.
                var encoded = await ReadVideoAsync(quality, Math.Min(1000, timeoutMs), cancel).ConfigureAwait(false);
                if (encoded is not null)
                {
                    _nativeVideo = true;
                    return encoded;
                }
            }
            catch (TimeoutException) when (!cancel.IsCancellationRequested) { }
            Interlocked.Exchange(ref _fallbackUntil, Environment.TickCount64 + 30000);
        }
        var parameters = new Dictionary<string, object?>
        {
            ["format"] = "jpeg",
            ["quality"] = quality,
            ["fromSurface"] = true,
        };
        if (surface is not null)
        {
            parameters["clip"] = new Dictionary<string, object?>
            {
                ["x"] = surface.X,
                ["y"] = surface.Y,
                ["width"] = surface.Width,
                ["height"] = surface.Height,
                ["scale"] = 1,
            };
            parameters["captureBeyondViewport"] = false;
            parameters["optimizeForSpeed"] = true;
        }
        using var reply = await CallAsync("Page.captureScreenshot", parameters, timeoutMs, cancel).ConfigureAwait(false);
        string? data = reply.RootElement.ValueKind == JsonValueKind.Object &&
            reply.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString()
            : null;
        return string.IsNullOrEmpty(data)
            ? throw new CloudCdpException(-32001, "Page.captureScreenshot returned no data")
            : data;
    }

    private async Task<string?> ReadVideoAsync(int quality, int timeoutMs, CancellationToken cancel)
    {
        // Consume the large result in place instead of cloning the JSON tree twice.
        using var video = await CallAsync("Runtime.evaluate", new
        {
            expression = $"window.__apapCloud?.videoFrame({quality})",
            returnByValue = true, awaitPromise = true,
        }, timeoutMs, cancel).ConfigureAwait(false);
        return video.RootElement.ValueKind == JsonValueKind.Object &&
            video.RootElement.TryGetProperty("result", out var remote) &&
            remote.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: > 0 } encoded ? encoded : null;
    }

    public async Task<CloudSurface?> SurfaceAsync(CancellationToken cancel = default)
    {
        var value = await EvaluateAsync("window.__apapCloud ? window.__apapCloud.surface() : null", 4000, cancel)
            .ConfigureAwait(false);
        if (value is not { ValueKind: JsonValueKind.Object } item ||
            !item.TryGetProperty("stamp", out var stamp) || stamp.ValueKind != JsonValueKind.Number ||
            !item.TryGetProperty("x", out var x) || x.ValueKind != JsonValueKind.Number ||
            !item.TryGetProperty("y", out var y) || y.ValueKind != JsonValueKind.Number ||
            !item.TryGetProperty("width", out var width) || width.ValueKind != JsonValueKind.Number ||
            !item.TryGetProperty("height", out var height) || height.ValueKind != JsonValueKind.Number)
            return null;
        double w = width.GetDouble(), h = height.GetDouble();
        if (w < 16 || h < 9) return null;
        int videoWidth = item.TryGetProperty("videoWidth", out var vw) && vw.ValueKind == JsonValueKind.Number
            ? (int)vw.GetDouble()
            : 0;
        int videoHeight = item.TryGetProperty("videoHeight", out var vh) && vh.ValueKind == JsonValueKind.Number
            ? (int)vh.GetDouble()
            : 0;
        return new CloudSurface(stamp.GetDouble(), x.GetDouble(), y.GetDouble(), w, h, videoWidth, videoHeight)
        {
            NativeVideo = _nativeVideo,
            TotalVideoFrames = item.TryGetProperty("total", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var n) ? n : null,
            DroppedVideoFrames = item.TryGetProperty("dropped", out var dropped) && dropped.ValueKind == JsonValueKind.Number && dropped.TryGetInt64(out var d) ? d : null,
        };
    }

    private static string Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            Task cleanup;
            if (_dispatcher.CheckAccess()) cleanup = DisposeOnUiAsync();
            else
            {
                var operation = _dispatcher.InvokeAsync<Task>(() => DisposeOnUiAsync(), DispatcherPriority.Normal);
                cleanup = await operation;
            }
            await cleanup.ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
    }

    private Task DisposeOnUiAsync()
    {
        var layer = _layer;
        var view = _view;
        var core = _core;
        _core = null;
        if (core is not null) core.WebMessageReceived -= OnWebMessageReceived;
        try { layer.Children.Remove(view); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        try { view.Dispose(); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        _closed = true;
        return Task.CompletedTask;
    }
}