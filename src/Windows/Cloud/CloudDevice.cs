using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Apap.Core;

namespace Apap.Windows;

// 一次输入派发的回执。只有三态进诊断，业务层不据此判失败（C1）；Ambiguous 的处置是「确认释放」而不是重按。
public enum CloudDelivery { Delivered, Refused, Ambiguous, Skipped }

// 云游戏设备门面：与 GameDevice 同形的入口，内部走 CloudGuard 的授权/回执协议。
// 没有窗口、没有前台概念：Foreground 表示「任务可驱动」，Send 忽略 ForegroundOnly。
public sealed class CloudDevice : IGameDevice
{
    private const int GameWidth = 1920, GameHeight = 1080;
    private const double ReleaseTimeoutSeconds = 2.0;
    private const double ReleaseRetrySeconds = 0.15;
    private const int MaxTurnStep = 450;
    private const double WheelTickSeconds = 0.04;

    private static readonly double TicksToSeconds = 1.0 / Stopwatch.Frequency;
    private static double Now => Stopwatch.GetTimestamp() * TicksToSeconds;

    private sealed class Press
    {
        public required string Control { get; init; }
        public required string Id { get; init; }
        public required double Stamp { get; init; }
        public required double Owner { get; init; }
        public required int X { get; init; }
        public required int Y { get; init; }
        public required bool IsKey { get; init; }
        public required string Button { get; init; }
        public CloudKey Key { get; init; }
        public double Expires { get; set; }
        public bool Releasing { get; set; }
        public bool Unconfirmed { get; set; }
        public bool Superseded { get; set; }
        public CancellationTokenSource? Timer { get; set; }
        public Task? ReleaseTask { get; set; }
        public Dictionary<string, object?>? Fields { get; init; }
    }

    private volatile CloudBrowser? _browser;
    private readonly Channel<InputAction> _queue = Channel.CreateUnbounded<InputAction>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _life = new();
    private readonly ConcurrentDictionary<string, Press> _held = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _grant = new(1, 1);
    private readonly Task _pump;
    private readonly Action<string, string>? _log;
    private DeviceOptions _options = new();
    private volatile DeviceStatus _status = new(State: "device.starting");
    private long _owner;
    private long _captureId;
    private long _generation;
    private long _errors;
    private long _refused;
    private volatile bool _closing;
    private int _disposed;

    public event Action<string, string>? CaptureLog;

    public string ProfileDirectory { get; }
    public string? BrowserPath { get; }
    public CloudPhase Phase { get; private set; } = CloudPhase.Unknown;
    public bool Connected => _browser is { IsOpen: true };

    // 就绪判据：有开始/继续按钮，或已经在串流里。lobby 只表示页面还在加载，不能当就绪。
    // 只用于显示、连接结果与启动任务前的检查：轮询期 phase 会短暂掉回 lobby，不能拿它当运行期门（Drivable 不看它）。
    public bool Ready => Phase is CloudPhase.Play or CloudPhase.Resume or CloudPhase.Start;

    // 连接由 ConnectAsync 建立（用户点「连接」或登录窗口关掉之后）；构造时只记住 profile 与浏览器路径。
    public CloudDevice(string profileDirectory, string? browserPath = null, Action<string, string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) throw new ArgumentException("profileDirectory", nameof(profileDirectory));
        ProfileDirectory = profileDirectory;
        BrowserPath = browserPath;
        _log = log;
        _pump = Task.Run(PumpAsync);
    }

    // 已经起好的浏览器（探针与测试用）。State 由 phase 决定，构造时不预设 device.live。
    public CloudDevice(CloudBrowser browser, Action<string, string>? log = null)
        : this(browser.ProfileDirectory, browser.ExecutablePath, log)
    {
        ArgumentNullException.ThrowIfNull(browser);
        _browser = browser;
    }

    private CloudBrowser Require => _browser ?? throw new InvalidOperationException("cloud.notConnected");

    // 起专用 Edge 并连上页面。同一 profile 已被占用时 StartAsync 抛 cloud.profileBusy。
    // 单次探针不能当结论（页面加载与登录控件渲染有先后），这里探到阶段稳定或超时为止；超时还停在 lobby 就 reload 一次再探。
    public async Task<CloudPhase> ConnectAsync(CancellationToken cancel = default)
    {
        if (_closing) throw new ObjectDisposedException(nameof(CloudDevice));
        if (_browser is not { IsOpen: true })
            _browser = await CloudBrowser.StartAsync(ProfileDirectory, BrowserPath, null, cancel).ConfigureAwait(false);

        var deadline = Now + CloudBrowser.ReadyTimeout.TotalSeconds;
        bool reloaded = false;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var phase = await ProbeAsync(cancel).ConfigureAwait(false);
            Apply(phase);
            // Login 也要等：页面刚打开时按钮还写着「登录」，账号信息回来才变成开始/继续游戏（实测差 4-6 秒）。
            // 所以未就绪三态（login/lobby/unknown）都继续探，直到超时才算结论。
            if (phase is not (CloudPhase.Login or CloudPhase.Lobby or CloudPhase.Unknown)) return phase;
            if (Now >= deadline)
            {
                if (reloaded) return phase;
                reloaded = true;
                // 页面还在加载且没人给结论：按 ok-ap 的做法刷一次再等一轮。
                await ReloadAsync(phase, cancel).ConfigureAwait(false);
                deadline = Now + CloudBrowser.ReadyTimeout.TotalSeconds;
            }
            await Task.Delay(1500, cancel).ConfigureAwait(false);
        }
    }

    // 只关自己起的那个浏览器；必须先确认按键都已放开（等待有界，关闭路径不重试）。
    public async Task DisconnectAsync()
    {
        Interlocked.Increment(ref _generation);
        while (_queue.Reader.TryRead(out _)) { }
        await ReleaseAllAsync(closing: true).ConfigureAwait(false);
        var browser = _browser;
        _browser = null;
        Phase = CloudPhase.Unknown;
        _status = _status with { State = "device.idle" };
        if (browser is not null) await browser.DisposeAsync().ConfigureAwait(false);
    }

    // 读注入脚本报的当前阶段（login/lobby/queue/play/...）。
    public async Task<CloudPhase> ProbeAsync(CancellationToken cancel = default)
    {
        var value = await Require.Page.EvaluateAsync(
            "window.__apapCloudState ? window.__apapCloudState({ action: 'probe' }) : null", 4000, cancel).ConfigureAwait(false);
        return value is { ValueKind: JsonValueKind.String } phase ? CloudBrowser.Parse(phase.GetString()) : CloudPhase.Unknown;
    }

    public async Task<CloudPhase> RefreshAsync(CancellationToken cancel = default)
    {
        if (!Connected) { Apply(CloudPhase.Outside); return Phase; }
        Apply(await ProbeAsync(cancel).ConfigureAwait(false));
        return Phase;
    }

    // device.live 是运行循环读的门（Execution.PageCurrent），只有真就绪时才置。
    private void Apply(CloudPhase phase)
    {
        Phase = phase;
        _status = _status with { State = Ready ? "device.live" : "device.starting" };
    }

    private async Task ReloadAsync(CloudPhase phase, CancellationToken cancel)
    {
        if (phase != CloudPhase.Lobby) return;
        await Require.Page.EvaluateAsync(
            "window.__apapCloudState ? window.__apapCloudState({ action: 'reload', phase: 'lobby' }) : null", 4000, cancel).ConfigureAwait(false);
    }

    private void Report(string key, string detail = "")
    {
        try { _log?.Invoke(key, detail); }
        catch (Exception error) { Debug.WriteLine(error); }
        try { CaptureLog?.Invoke(key, detail); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    public DeviceStatus Status => _status with
    {
        Capture = CaptureMode.Cloud,
        Width = GameWidth,
        Height = GameHeight,
        Foreground = Drivable,
        HeldCount = _held.Count,
        InputErrors = Interlocked.Read(ref _errors),
        CaptureId = Volatile.Read(ref _captureId),
        Fps = 0,
    };

    // 云模式没有窗口前台：用户切走窗口、Edge 在后台跑时任务必须照常推进。
    // 泵已经停了就不会再有任何动作发出去，此时必须自称不可驱动，让上层停在等待而不是空转。
    private bool Drivable => !_closing && Volatile.Read(ref _owner) != 0 && Connected && !_pump.IsCompleted;

    public bool FocusWindow() => false;

    public void Configure(DeviceOptions options, bool previewOnly = false, bool overlayOnly = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        // 云模式不使用 WindowId：窗口由 CloudBrowser 自己持有。
        _options = options;
        _status = _status with { State = "device.starting" };
    }

    public void ConfigureShortcuts(string[] names, Action<int, long> pressed) { }

    // 取帧（§5）在 M2 接入；云帧本身按 1920×1080 全幅给出。
    public Frame? Acquire() => null; // M2:

    // M2 的取帧循环按这个间隔做覆盖层节流（云帧全幅，不需要本机那种通道切换）。
    private int _overlayInterval;
    internal int OverlayInterval => Volatile.Read(ref _overlayInterval);

    public void SetOverlayInterval(int interval) => Volatile.Write(ref _overlayInterval, interval);

    // 云模式的单张截图也要走 WebRTC 取帧，M2 之前如实报「没有画面」，不假装成功。
    public Frame CaptureOnce(DeviceOptions options, CancellationToken cancel) => throw new DataError("device.noFrame"); // M2:

    // M2 之前没有取帧循环，等待它的收尾立即完成；接帧循环后换成它自己的完成信号。
    public Task WaitForCaptureAsync() => Task.CompletedTask; // M2:

    public void BeginStopCapture() { } // M2:

    // 云模式没有本机全局热键，截图快捷键由 Workbench 自己的窗口热键负责。
    public bool ScreenshotKeyReady => false; // M2:

    // 取帧循环发布新画面时登记 CaptureId：帧与动作的 CaptureId 必须同源，否则动作会被下面的门控丢掉。
    internal void BindCapture(long captureId) => Volatile.Write(ref _captureId, captureId);

    public void Claim(long runId)
    {
        if (_closing || runId <= 0) return;
        Volatile.Write(ref _owner, runId);
        Invalidate();
    }

    public void Revoke(long runId)
    {
        if (runId == 0 || Interlocked.Read(ref _owner) != runId) return;
        Volatile.Write(ref _owner, 0);
        Invalidate();
    }

    public void BeginStopInput() => Invalidate();

    public void StopInput() => Invalidate();

    public void Send(long runId, InputAction action)
    {
        if (_closing || runId == 0 || Interlocked.Read(ref _owner) != runId) return;
        if (action.Kind == InputKind.ReleaseAll) { Invalidate(); return; }
        // 上一帧画面识别出的动作不能驱动新画面；只有释放动作跨过这道边界。
        if (action.Kind != InputKind.Release && (Volatile.Read(ref _captureId) == 0 || action.CaptureId != Volatile.Read(ref _captureId))) return;
        _queue.Writer.TryWrite(action);
    }

    // 清空排队动作并让所有在按的东西走释放路径。急停与任务边界都走这里。
    private void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        while (_queue.Reader.TryRead(out _)) { }
        _ = Task.Run(() => ReleaseAllAsync(closing: false));
    }

    // 急停：同步返回，不排 UI、不等 CDP、不抢授权锁（C7）。
    public void EmergencyRelease()
    {
        Volatile.Write(ref _owner, 0);
        Interlocked.Increment(ref _generation);
        while (_queue.Reader.TryRead(out _)) { }
        _ = Task.Run(() => ReleaseAllAsync(closing: false));
    }

    public async Task WaitForReleaseAsync(CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(ReleaseTimeoutSeconds));
        while (!_held.IsEmpty) await Task.Delay(8, limit.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closing = true;
        Interlocked.Increment(ref _generation);
        _queue.Writer.TryComplete();
        try { ReleaseAllAsync(closing: true).Wait(TimeSpan.FromSeconds(ReleaseTimeoutSeconds)); }
        catch (AggregateException) { }
        _life.Cancel();
        _grant.Dispose();
        _life.Dispose();
    }

    private async Task PumpAsync()
    {
        var reader = _queue.Reader;
        try
        {
            while (await reader.WaitToReadAsync(_life.Token).ConfigureAwait(false))
            {
                while (reader.TryRead(out var action))
                {
                    long generation = Interlocked.Read(ref _generation);
                    try
                    {
                        var delivery = await DispatchAsync(action, generation).ConfigureAwait(false);
                        if (delivery is CloudDelivery.Refused or CloudDelivery.Ambiguous)
                        {
                            Interlocked.Increment(ref _refused);
                            Report("cloud.sendRefused", $"{action.Kind} {action.Key} {delivery}");
                        }
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception error)
                    {
                        // CDP 层还会抛 InvalidDataException / InvalidOperationException / ObjectDisposedException；
                        // 漏掉任何一种都会让这个泵静默停掉，而队列照旧收活，所以这里不按类型挑。
                        Interlocked.Increment(ref _errors);
                        Report("cloud.sendError", $"{action.Kind} {error.GetType().Name}");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally { Report("cloud.pumpStopped", _closing ? "closing" : "unexpected"); }
    }

    private async Task<CloudDelivery> DispatchAsync(InputAction action, long generation)
    {
        if (_closing || generation != Interlocked.Read(ref _generation)) return CloudDelivery.Skipped;
        return action.Kind switch
        {
            InputKind.Tap => await KeyPressAsync(action, hold: false).ConfigureAwait(false),
            InputKind.Hold => await KeyPressAsync(action, hold: true).ConfigureAwait(false),
            InputKind.Release => await KeyReleaseAsync(action).ConfigureAwait(false),
            InputKind.Press => await MouseClickAsync(action, move: false).ConfigureAwait(false),
            InputKind.Click => await MouseClickAsync(action, move: true).ConfigureAwait(false),
            InputKind.Drag => await MouseDragAsync(action).ConfigureAwait(false),
            InputKind.Scroll => await MouseScrollAsync(action).ConfigureAwait(false),
            InputKind.Turn => await TurnAsync(action).ConfigureAwait(false),
            _ => CloudDelivery.Skipped,
        };
    }

    private static int Duration(InputAction action, int fallback) => Math.Clamp(action.DurationMs <= 0 ? fallback : action.DurationMs, 1, 30000);

    private async Task<CloudDelivery> KeyPressAsync(InputAction action, bool hold)
    {
        if (!CloudKeys.TryResolve(action.Key, out var key))
        {
            Interlocked.Increment(ref _errors);
            Report("cloud.keyUnsupported", action.Key);
            return CloudDelivery.Refused;
        }
        var id = "key:" + key.Code;
        int duration = Duration(action, hold ? 300 : 45);
        double deadline = Now + duration / 1000.0;
        var press = await PressAsync(id, isKey: true, button: "", key: key, x: 0, y: 0, untilEpochMs: hold ? EpochMs(deadline) : null).ConfigureAwait(false);
        if (press is null) return CloudDelivery.Refused;
        if (!hold)
        {
            await Task.Delay(duration).ConfigureAwait(false);
            await ReleaseAsync(press, closing: false).ConfigureAwait(false);
        }
        return CloudDelivery.Delivered;
    }

    private async Task<CloudDelivery> KeyReleaseAsync(InputAction action)
    {
        if (CloudKeys.TryResolve(action.Key, out var key))
        {
            if (!_held.TryGetValue("key:" + key.Code, out var press)) return CloudDelivery.Delivered;
            return await ReleaseAsync(press, closing: false).ConfigureAwait(false) ? CloudDelivery.Delivered : CloudDelivery.Ambiguous;
        }
        var button = Button(action.Key);
        if (_held.TryGetValue("mouse:" + button, out var mouse)) return await ReleaseAsync(mouse, closing: false).ConfigureAwait(false) ? CloudDelivery.Delivered : CloudDelivery.Ambiguous;
        return CloudDelivery.Refused;
    }

    private static string Button(string? name) => name?.ToLowerInvariant() switch
    {
        "right" or "rbutton" => "right",
        "middle" or "mbutton" => "middle",
        _ => "left",
    };

    private async Task<CloudDelivery> MouseClickAsync(InputAction action, bool move)
    {
        var button = Button(action.Key);
        int x = move ? Clamp(action.From.X, GameWidth) : -1, y = move ? Clamp(action.From.Y, GameHeight) : -1;
        if (move && x < 0) x = GameWidth / 2;
        if (move && y < 0) y = GameHeight / 2;
        if (!move && _pointer is { } cursor) { x = cursor.X; y = cursor.Y; }
        if (x < 0 || y < 0) return CloudDelivery.Refused;
        int hold = Duration(action, action.Kind == InputKind.Press ? 55 : 80);
        var press = await PressAsync("mouse:" + button, isKey: false, button: button, key: default, x: x, y: y, untilEpochMs: null).ConfigureAwait(false);
        if (press is null) return CloudDelivery.Refused;
        await Task.Delay(hold).ConfigureAwait(false);
        await ReleaseAsync(press, closing: false).ConfigureAwait(false);
        return CloudDelivery.Delivered;
    }

    private async Task<CloudDelivery> MouseDragAsync(InputAction action)
    {
        var button = Button(action.Key);
        int x0 = Clamp(action.From.X, GameWidth), y0 = Clamp(action.From.Y, GameHeight);
        int x1 = Clamp(action.To.X, GameWidth), y1 = Clamp(action.To.Y, GameHeight);
        if (x0 < 0 || y0 < 0 || x1 < 0 || y1 < 0) return CloudDelivery.Refused;
        if (await MoveAsync(x0, y0).ConfigureAwait(false) is null) return CloudDelivery.Refused;
        var press = await PressAsync("mouse:" + button, isKey: false, button: button, key: default, x: x0, y: y0, untilEpochMs: null).ConfigureAwait(false);
        if (press is null) return CloudDelivery.Refused;
        int ms = Duration(action, 280);
        int steps = Math.Max(1, (int)Math.Ceiling(ms / 1000.0 * 45));
        var watch = Stopwatch.StartNew();
        for (int i = 1; i <= steps; i++)
        {
            double t = i / (double)steps;
            int x = x0 + (int)Math.Round((x1 - x0) * t), y = y0 + (int)Math.Round((y1 - y0) * t);
            int wait = (int)(ms * t - watch.ElapsedMilliseconds);
            if (wait > 0) await Task.Delay(wait).ConfigureAwait(false);
            await MoveAsync(x, y).ConfigureAwait(false);
        }
        await ReleaseAsync(press, closing: false).ConfigureAwait(false);
        return CloudDelivery.Delivered;
    }

    private async Task<CloudDelivery> MouseScrollAsync(InputAction action)
    {
        if (action.Value == 0) return CloudDelivery.Delivered;
        int x = Clamp(action.From.X, GameWidth), y = Clamp(action.From.Y, GameHeight);
        if (x < 0 || y < 0) { x = _pointer?.X ?? GameWidth / 2; y = _pointer?.Y ?? GameHeight / 2; }
        if (await MoveAsync(x, y).ConfigureAwait(false) is null) return CloudDelivery.Refused;
        int step = action.Value > 0 ? -120 : 120;
        for (int i = 0; i < Math.Abs(action.Value); i++)
        {
            var delivery = await WheelAsync(x, y, step).ConfigureAwait(false);
            if (delivery != CloudDelivery.Delivered) return delivery;
            await Task.Delay((int)(WheelTickSeconds * 1000)).ConfigureAwait(false);
        }
        return CloudDelivery.Delivered;
    }

    // 云串流的鼠标是页面绝对坐标，游戏在指针锁定后把它折成相对量（§4.3）。
    // 光标走到页面边缘就再也推不动了；recenter（Alt 开光标 → 回中心 → 松 Alt，并保住 WASD）留到实机确认后再接。
    private async Task<CloudDelivery> TurnAsync(InputAction action)
    {
        int dx = action.Value;
        if (dx == 0) return CloudDelivery.Delivered;
        var cursor = _pointer ?? new Pixel(GameWidth / 2, GameHeight / 2);
        if (cursor.X + dx < 0 || cursor.X + dx >= GameWidth) return CloudDelivery.Refused;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(dx) / (double)MaxTurnStep));
        for (int i = 1; i <= steps; i++)
        {
            int step = (int)Math.Round(dx * i / (double)steps) - (int)Math.Round(dx * (i - 1) / (double)steps);
            var next = _pointer ?? new Pixel(GameWidth / 2, GameHeight / 2);
            if (await MoveAsync(next.X + step, next.Y, button: HeldButton()).ConfigureAwait(false) is null) return CloudDelivery.Refused;
        }
        return CloudDelivery.Delivered;
    }

    private string? HeldButton() =>
        _held.ContainsKey("mouse:left") ? "left" : _held.ContainsKey("mouse:right") ? "right" : _held.ContainsKey("mouse:middle") ? "middle" : null;

    private Pixel? _pointer;

    // 相对鼠标与转向都要知道当前指针在哪；只有授权成功后才更新。
    private async Task<CloudDelivery?> MoveAsync(int x, int y, string? button = null)
    {
        if (x < 0 || x >= GameWidth || y < 0 || y >= GameHeight) return null;
        var fields = new Dictionary<string, object?>
        {
            ["type"] = "mouseMoved",
            ["x"] = x,
            ["y"] = y,
            ["buttons"] = Buttons(button),
            ["pointerType"] = "mouse",
        };
        var delivery = await SendWithGrantAsync("move", "mouse", x, y, fields, null).ConfigureAwait(false);
        if (delivery == CloudDelivery.Delivered) _pointer = new Pixel(x, y);
        return delivery;
    }

    private static int Buttons(string? button) => button switch { "left" => 1, "right" => 2, "middle" => 4, _ => 0 };

    private async Task<CloudDelivery> WheelAsync(int x, int y, int delta)
    {
        var fields = new Dictionary<string, object?>
        {
            ["type"] = "mouseWheel",
            ["x"] = x,
            ["y"] = y,
            ["deltaX"] = 0,
            ["deltaY"] = delta,
        };
        return await SendWithGrantAsync("wheel", "mouse", x, y, fields, null).ConfigureAwait(false);
    }

    private static int Clamp(int value, int size) => value < 0 || value >= size ? -1 : value;

    private static double EpochMs(double monotonic) =>
        (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + (monotonic - Now) * 1000;

    // 令牌是页面侧 sequence（stamp 起点 + 每次授权 +1），带小数，必须按 double 读写，不能 GetInt64。
    private sealed record Grant(double Stamp, double Token, int X, int Y, double? Held, int Modifiers, int Buttons);

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    // 一次「授权 → 派发 → 回执」（§3.2）。返回 null 表示页面拒绝授权或当前没有稳帧表面。
    private async Task<Grant?> ArmAsync(string action, string control, int x, int y, double? untilMs)
    {
        var until = untilMs is { } value ? value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "null";
        var expression =
            $"window.__apapCloud ? window.__apapCloud.arm({Json(action)},{Json(control)},{x},{y},{until}) : null";
        var reply = await Require.Page.EvaluateAsync(expression, 3000).ConfigureAwait(false);
        if (reply is not { ValueKind: JsonValueKind.Object } grant) return null;
        if (!grant.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.Number) return null;
        return new Grant(
            grant.TryGetProperty("stamp", out var stamp) ? stamp.GetDouble() : 0,
            token.GetDouble(),
            grant.TryGetProperty("x", out var gx) ? gx.GetInt32() : x,
            grant.TryGetProperty("y", out var gy) ? gy.GetInt32() : y,
            grant.TryGetProperty("held", out var held) && held.ValueKind == JsonValueKind.Number ? held.GetDouble() : null,
            grant.TryGetProperty("modifiers", out var modifiers) ? modifiers.GetInt32() : 0,
            grant.TryGetProperty("buttons", out var buttons) ? buttons.GetInt32() : 0);
    }

    private async Task<CloudDelivery> ReceiptAsync(string action, string control, double token)
    {
        var expression = $"window.__apapCloud ? window.__apapCloud.received({Json(action)},{Json(control)},{token}) : null";
        var reply = await Require.Page.EvaluateAsync(expression, 3000).ConfigureAwait(false);
        return reply is { ValueKind: JsonValueKind.True } ? CloudDelivery.Delivered
            : reply is { ValueKind: JsonValueKind.False } ? CloudDelivery.Refused
            : CloudDelivery.Ambiguous;
    }

    private async Task<CloudDelivery> SendWithGrantAsync(string action, string control, int x, int y,
        Dictionary<string, object?> fields, double? untilMs)
    {
        await _grant.WaitAsync().ConfigureAwait(false);
        try
        {
            var grant = await ArmAsync(action, control, x, y, untilMs).ConfigureAwait(false);
            if (grant is null) return CloudDelivery.Refused;
            fields["timestamp"] = grant.Token;
            fields["modifiers"] = grant.Modifiers;
            if (action != "down")
            {
                fields["x"] = grant.X;
                fields["y"] = grant.Y;
                fields["buttons"] = grant.Buttons;
            }
            var method = action == "wheel" || control.StartsWith("mouse", StringComparison.Ordinal)
                ? "Input.dispatchMouseEvent" : "Input.dispatchKeyEvent";
            await Require.Page.SendAsync(method, fields, 4000).ConfigureAwait(false);
            return await ReceiptAsync(action, control, grant.Token).ConfigureAwait(false);
        }
        finally { _grant.Release(); }
    }

    // 按下（键或鼠标键）：授权、派发、登记租期。同控件已按住时只延长租期，不重新派发 keydown。
    private async Task<Press?> PressAsync(string id, bool isKey, string button, CloudKey key, int x, int y, double? untilEpochMs)
    {
        string control = isKey ? id : "mouse";
        await _grant.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_held.TryGetValue(id, out var existing) && existing.Expires > Now && !existing.Releasing)
            {
                if (untilEpochMs is { } extended) Schedule(existing, Now + Math.Max(0, (extended - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0));
                return existing;
            }
            if (existing is not null)
            {
                // 同控件的新 press 顶掉旧的：复用同一条释放任务，避免定时器释放与本次释放各起一条 keyUp 循环。
                // 最多等 400ms 的确认快路径；授权失败时旧键留在页面上由它自己的循环继续重试，不阻塞新按下。
                existing.Superseded = true;
                await Task.WhenAny(ReleaseAsync(existing, closing: false), Task.Delay(400)).ConfigureAwait(false);
            }
            var grant = await ArmAsync("down", id, x, y, untilEpochMs).ConfigureAwait(false);
            if (grant is null) return null;

            var fields = new Dictionary<string, object?>();
            Dictionary<string, object?> payload;
            if (isKey)
            {
                fields["type"] = "keyDown";
                fields["key"] = key.Key;
                fields["code"] = key.Code;
                fields["windowsVirtualKeyCode"] = key.VirtualKey;
                fields["autoRepeat"] = existing is not null;
                fields["timestamp"] = grant.Token;
                fields["modifiers"] = grant.Modifiers;
                payload = fields;
            }
            else
            {
                fields["type"] = "mousePressed";
                fields["x"] = grant.X;
                fields["y"] = grant.Y;
                fields["button"] = button;
                fields["buttons"] = grant.Buttons;
                fields["clickCount"] = 1;
                fields["timestamp"] = grant.Token;
                fields["modifiers"] = grant.Modifiers;
                payload = fields;
            }
            var press = new Press
            {
                Control = control, Id = id, Stamp = grant.Stamp, Owner = grant.Token,
                X = grant.X, Y = grant.Y, IsKey = isKey, Button = button, Key = key, Fields = payload,
            };
            _held[id] = press;
            try
            {
                await Require.Page.SendAsync(isKey ? "Input.dispatchKeyEvent" : "Input.dispatchMouseEvent", payload, 4000).ConfigureAwait(false);
            }
            catch
            {
                // 派发本身失败：按「回执丢失」处理，立刻走确认释放，绝不留挂键。
                _ = ReleaseAsync(press, closing: false);
                throw;
            }
            var delivery = await ReceiptAsync("down", id, grant.Token).ConfigureAwait(false);
            if (delivery == CloudDelivery.Delivered && untilEpochMs is { } lease) Schedule(press, Now + (lease - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) / 1000.0);
            if (delivery != CloudDelivery.Delivered) _ = ReleaseAsync(press, closing: false);
            return press;
        }
        finally { _grant.Release(); }
    }

    private void Schedule(Press press, double deadline)
    {
        press.Expires = deadline;
        press.Timer?.Cancel();
        press.Timer?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        press.Timer = cts;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay((int)Math.Max(0, (deadline - Now) * 1000), cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (_held.TryGetValue(press.Id, out var current) && ReferenceEquals(current, press)) await ReleaseAsync(press, closing: false).ConfigureAwait(false);
        });
    }

    private Task<bool> ReleaseAsync(Press press, bool closing)
    {
        press.Releasing = true;
        var existing = press.ReleaseTask;
        if (existing is not null) return AwaitRelease(existing, press);
        var task = ReleaseCoreAsync(press, closing);
        press.ReleaseTask = task;
        return AwaitRelease(task, press);
    }

    private async Task<bool> AwaitRelease(Task task, Press press)
    {
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(ReleaseTimeoutSeconds)).ConfigureAwait(false);
            return !_held.TryGetValue(press.Id, out var current) || !ReferenceEquals(current, press);
        }
        catch (Exception error) when (error is TimeoutException or CloudCdpException or System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException) { return false; }
    }

    private enum ReleaseOutcome { Confirmed, Pending }

    // 确认释放：向页面问「这个 token 还能不能抬」，拿到本次释放要用的坐标/修饰键后再派发 up。
    // 只有页面回 replaced/unpressed、回执 true、浏览器已关闭、被同控件新 press 顶掉或本设备关闭才放弃；
    // 其余情况按 0.15s 一直重试并把 press 留在 _held 里（Unconfirmed）：宁可断一次，也不假装按住的键已经松开（C7）。
    private async Task ReleaseCoreAsync(Press press, bool closing)
    {
        int attempt = 0;
        try
        {
            // 被顶掉只有在槽位真的换成新 press 之后才算结束：新 press 授权失败时旧键还留在页面上，必须继续重试。
            while (!_life.IsCancellationRequested && !Displaced(press))
            {
                attempt++;
                if (!Connected)
                {
                    // 页面已经没了，不需要「确认」松键；放弃并交出槽位，不能留下无人重试的悬挂项。
                    Forget(press);
                    break;
                }
                if (await ReleaseOnceAsync(press).ConfigureAwait(false) == ReleaseOutcome.Confirmed) { Forget(press); return; }
                press.Unconfirmed = true;
                if (attempt == 1)
                {
                    Interlocked.Increment(ref _errors);
                    Report("cloud.releaseError", $"{press.Id} attempt=1");
                }
                // 之后每 10 次记一条：0.15s 周期下每秒 6-7 行会淹没诊断日志，重试次数只进 detail。
                else if (attempt % 10 == 0) Report("cloud.releaseError", $"{press.Id} attempt={attempt}");
                if (closing) break;
                await Task.Delay((int)(ReleaseRetrySeconds * 1000), _life.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            press.Unconfirmed = true;
            Interlocked.Increment(ref _errors);
            Report("cloud.releaseError", $"{press.Id} {error.GetType().Name}");
        }
        finally
        {
            press.Timer?.Cancel();
            press.Timer?.Dispose();
            press.Timer = null;
        }
    }

    private async Task<ReleaseOutcome> ReleaseOnceAsync(Press press)
    {
        var expression = $"window.__apapCloud ? window.__apapCloud.releaseState({Json(press.Id)},{press.Stamp.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)},{press.Owner},{press.X},{press.Y}) : null";
        var reply = await Require.Page.EvaluateAsync(expression, 3000).ConfigureAwait(false);
        if (reply is { ValueKind: JsonValueKind.String } text && text.GetString() is "replaced" or "unpressed") return ReleaseOutcome.Confirmed;
        if (reply is not { ValueKind: JsonValueKind.Object } grant) return ReleaseOutcome.Pending;
        if (!grant.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.Number) return ReleaseOutcome.Pending;
        double owner = token.GetDouble();
        var payload = new Dictionary<string, object?>();
        if (press.IsKey)
        {
            payload["type"] = "keyUp";
            payload["key"] = press.Key.Key;
            payload["code"] = press.Key.Code;
            payload["windowsVirtualKeyCode"] = press.Key.VirtualKey;
            payload["timestamp"] = owner;
            payload["modifiers"] = grant.TryGetProperty("modifiers", out var modifiers) ? modifiers.GetInt32() : 0;
        }
        else
        {
            payload["type"] = "mouseReleased";
            payload["x"] = grant.TryGetProperty("x", out var gx) ? gx.GetInt32() : press.X;
            payload["y"] = grant.TryGetProperty("y", out var gy) ? gy.GetInt32() : press.Y;
            payload["button"] = press.Button;
            payload["buttons"] = grant.TryGetProperty("buttons", out var buttons) ? buttons.GetInt32() : 0;
            payload["clickCount"] = 1;
            payload["timestamp"] = owner;
            payload["modifiers"] = grant.TryGetProperty("modifiers", out var pm) ? pm.GetInt32() : 0;
        }
        await Require.Page.SendAsync(press.IsKey ? "Input.dispatchKeyEvent" : "Input.dispatchMouseEvent", payload, 4000).ConfigureAwait(false);
        var receipt = await ReceiptAsync("up", press.Id, owner).ConfigureAwait(false);
        return receipt == CloudDelivery.Delivered ? ReleaseOutcome.Confirmed : ReleaseOutcome.Pending;
    }

    // 槽位已经被同控件的新 press 占住（旧 press 的循环据此退出，新 press 接手后续释放）。
    private bool Displaced(Press press) =>
        press.Superseded && _held.TryGetValue(press.Id, out var current) && !ReferenceEquals(current, press);

    // 只有确认释放或浏览器关闭时才把 press 移出 _held；当前记录已经不是它就不动（被新 press 顶掉了）。
    private void Forget(Press press)
    {
        if (_held.TryGetValue(press.Id, out var current) && ReferenceEquals(current, press)) _held.TryRemove(press.Id, out _);
    }

    private async Task ReleaseAllAsync(bool closing)
    {
        var presses = _held.Values.ToArray();
        if (presses.Length == 0) return;
        await Task.WhenAll(presses.Select(p => ReleaseAsync(p, closing))).ConfigureAwait(false);
        int confirmed = presses.Count(p => !_held.TryGetValue(p.Id, out var current) || !ReferenceEquals(current, p));
        Report("cloud.releaseAll", $"confirmed={confirmed} unconfirmed={presses.Length - confirmed}");
    }
}
