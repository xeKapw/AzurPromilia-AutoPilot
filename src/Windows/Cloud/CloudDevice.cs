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
public sealed partial class CloudDevice : IGameDevice
{
    private const int GameWidth = 1920, GameHeight = 1080;
    private const int MaxTurnStep = 450;
    private const double WheelTickSeconds = 0.04;

    private static readonly double TicksToSeconds = 1.0 / Stopwatch.Frequency;
    private static double Now => Stopwatch.GetTimestamp() * TicksToSeconds;

    private volatile ICloudBrowser? _browser;
    private readonly Channel<InputAction> _queue = Channel.CreateUnbounded<InputAction>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _life = new();
    private readonly Task _pump;
    private readonly Action<string, string>? _log;
    private readonly Func<CancellationToken, Task<ICloudBrowser>>? _start;
    private DeviceOptions _options = new();
    private volatile DeviceStatus _status = new(State: "device.starting");
    private long _owner;
    private long _captureId;
    private long _captureBindings;
    private long _generation;
    private long _errors;
    private int _staleReported;
    private int _surfaceReady;
    private long _fpsBits;
    private volatile bool _closing;
    private int _disposed;

    public event Action<string, string>? CaptureLog;

    public string ProfileDirectory { get; }
    public string? BrowserPath { get; }
    public CloudPhase Phase { get; private set; } = CloudPhase.Unknown;
    public bool Connected => _browser is { IsOpen: true };

    public bool Ready => Phase == CloudPhase.Play && Volatile.Read(ref _surfaceReady) != 0 &&
        Volatile.Read(ref _captureId) != 0;

    // 连接由 ConnectAsync 建立（用户点「连接」或登录窗口关掉之后）；构造时只记住 profile 与浏览器路径。
    public CloudDevice(string profileDirectory, string? browserPath = null, Action<string, string>? log = null,
        Func<CancellationToken, Task<ICloudBrowser>>? start = null)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) throw new ArgumentException("profileDirectory", nameof(profileDirectory));
        ProfileDirectory = profileDirectory;
        BrowserPath = browserPath;
        _log = log;
        _start = start;
        _pump = Task.Run(PumpAsync);
    }

    // 已经起好的浏览器（探针与测试用）。State 由 phase 决定，构造时不预设 device.live。
    public CloudDevice(CloudBrowser browser, Action<string, string>? log = null)
        : this(browser.ProfileDirectory, browser.ExecutablePath, log)
    {
        ArgumentNullException.ThrowIfNull(browser);
        AttachBrowser(browser);
    }

    private ICloudBrowser Require => _browser ?? throw new DataError("cloud.notConnected");

    // 起专用 Edge 并连上页面。同一 profile 已被占用时 StartAsync 抛 cloud.profileBusy。
    // 单次探针不能当结论（页面加载与登录控件渲染有先后），这里探到阶段稳定或超时为止；超时还停在 lobby 就 reload 一次再探。
    public async Task<CloudPhase> ConnectAsync(CancellationToken cancel = default)
    {
        if (_closing || Volatile.Read(ref _inputClosed) != 0) throw new ObjectDisposedException(nameof(CloudDevice));
        if (_browser is not { IsOpen: true })
        {
            var browser = _start is { } start
                ? await start(cancel).ConfigureAwait(false)
                : await CloudBrowser.StartAsync(ProfileDirectory, BrowserPath, null, cancel).ConfigureAwait(false);
            AttachBrowser(browser);
        }

        var deadline = Now + CloudBrowser.ReadyTimeout.TotalSeconds;
        bool reloaded = false;
        bool streamWait = false;
        CloudPhase enteredPhase = CloudPhase.Unknown;
        double enteredAt = double.NegativeInfinity;
        int enters = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var phase = await ProbeAsync(cancel).ConfigureAwait(false);
            if (phase is CloudPhase.Start or CloudPhase.Resume)
            {
                Apply(phase, surfaceReady: false);
                if (!streamWait)
                {
                    streamWait = true;
                    deadline = Now + CloudBrowser.StreamTimeout.TotalSeconds;
                }
                if ((phase != enteredPhase || Now - enteredAt >= 15) && enters < 3)
                {
                    enters++;
                    enteredPhase = phase;
                    enteredAt = Now;
                    await EnterAsync(phase, cancel).ConfigureAwait(false);
                }
                if (Now >= deadline) return phase;
                await Task.Delay(800, cancel).ConfigureAwait(false);
                continue;
            }
            if (phase == CloudPhase.Loading)
            {
                Apply(phase, surfaceReady: false);
                if (!streamWait)
                {
                    streamWait = true;
                    deadline = Now + CloudBrowser.StreamTimeout.TotalSeconds;
                }
                if (Now >= deadline) return phase;
                await Task.Delay(500, cancel).ConfigureAwait(false);
                continue;
            }
            if (phase == CloudPhase.Play)
            {
                CloudSurface? surface;
                try { surface = await Require.SurfaceAsync(cancel).ConfigureAwait(false); }
                catch (Exception error) when (error is not OutOfMemoryException) { surface = null; }
                if (surface is not null)
                {
                    Apply(CloudPhase.Play, surfaceReady: true);
                    return CloudPhase.Play;
                }
                Apply(CloudPhase.Loading, surfaceReady: false);
                if (!streamWait)
                {
                    streamWait = true;
                    deadline = Now + CloudBrowser.StreamTimeout.TotalSeconds;
                }
                if (Now >= deadline) return CloudPhase.Loading;
                await Task.Delay(300, cancel).ConfigureAwait(false);
                continue;
            }
            Apply(phase, surfaceReady: false);
            if (phase is not (CloudPhase.Login or CloudPhase.Lobby or CloudPhase.Unknown)) return phase;
            if (Now >= deadline)
            {
                if (reloaded) return phase;
                reloaded = true;
                await ReloadAsync(phase, cancel).ConfigureAwait(false);
                deadline = Now + CloudBrowser.ReadyTimeout.TotalSeconds;
            }
            await Task.Delay(1500, cancel).ConfigureAwait(false);
        }
    }

    public async Task DisconnectAsync()
    {
        InterruptInput(clearOwner: true, closeInput: false);
        try { await WaitForReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        var browser = _browser;
        _browser = null;
        if (browser is not null) browser.InputFocusLost -= OnInputFocusLost;
        Phase = CloudPhase.Unknown;
        MarkSurface(false);
        DropLatest();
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

    private void Apply(CloudPhase phase, bool surfaceReady)
    {
        Phase = phase;
        Volatile.Write(ref _surfaceReady, surfaceReady ? 1 : 0);
        UpdateState();
    }

    internal void MarkSurface(bool ready)
    {
        Volatile.Write(ref _surfaceReady, ready ? 1 : 0);
        if (Phase == CloudPhase.Play) UpdateState();
    }

    private void AttachBrowser(ICloudBrowser browser)
    {
        _browser = browser;
        browser.InputFocusLost += OnInputFocusLost;
    }

    private void OnInputFocusLost() => InterruptInput(clearOwner: false, closeInput: false);

    private async Task EnterAsync(CloudPhase phase, CancellationToken cancel)
    {
        var name = phase == CloudPhase.Resume ? "resume" : "start";
        await Require.Page.EvaluateAsync(
            $"window.__apapCloudState ? window.__apapCloudState({{ action: 'enter', phase: '{name}' }}) : null",
            4000, cancel).ConfigureAwait(false);
        Report("cloud.phaseProbe", $"enter={name}");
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
        Fps = CaptureFps,
    };

    private double CaptureFps => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _fpsBits));

    private bool Drivable => !_closing && Volatile.Read(ref _inputClosed) == 0 &&
        Volatile.Read(ref _owner) != 0 && Connected && Ready && !_pump.IsCompleted;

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
    public Frame? Acquire() => RetainLatest();

    // M2 的取帧循环按这个间隔做覆盖层节流（云帧全幅，不需要本机那种通道切换）。
    private int _overlayInterval;
    internal int OverlayInterval => Volatile.Read(ref _overlayInterval);

    public void SetOverlayInterval(int interval) => Volatile.Write(ref _overlayInterval, interval);

    // 云模式的单张截图也要走 WebRTC 取帧，M2 之前如实报「没有画面」，不假装成功。
    public Frame CaptureOnce(DeviceOptions options, CancellationToken cancel) => CaptureSingle(options, cancel);

    // M2 之前没有取帧循环，等待它的收尾立即完成；接帧循环后换成它自己的完成信号。
    public Task WaitForCaptureAsync() => WaitCaptureAsync();

    public void BeginStopCapture() => StopCapture();

    // 云模式没有本机全局热键，截图快捷键由 Workbench 自己的窗口热键负责。
    public bool ScreenshotKeyReady => CaptureReady;

    // 取帧循环发布新画面时登记 CaptureId：帧与动作的 CaptureId 必须同源，否则动作会被下面的门控丢掉。
    // The frame loop owns the binding: an id is issued when a binding's first frame arrives and stays
    // bound until the stream breaks, so frames keep the same captureId while only Sequence advances
    // (the same contract as GameDevice.Publish).
    internal void BindCapture(long captureId)
    {
        if (Interlocked.Exchange(ref _captureId, captureId) == captureId) return;
        if (captureId != 0) Interlocked.Exchange(ref _staleReported, 0);
        UpdateState();
    }

    private void UpdateState() => _status = _status with { State = Ready ? "device.live" : "device.starting" };

    public void Claim(long runId)
    {
        if (_closing || Volatile.Read(ref _inputClosed) != 0 || runId <= 0) return;
        Volatile.Write(ref _owner, runId);
        Invalidate();
    }

    public void Revoke(long runId)
    {
        RevokeInput(runId);
    }

    public void Send(long runId, InputAction action)
    {
        if (_closing || Volatile.Read(ref _inputClosed) != 0 || runId == 0 ||
            Interlocked.Read(ref _owner) != runId) return;
        if (action.Kind == InputKind.ReleaseAll) { Invalidate(); return; }
        // 上一帧画面识别出的动作不能驱动新画面；只有释放动作跨过这道边界。
        long bound = Volatile.Read(ref _captureId);
        if (action.Kind != InputKind.Release && (bound == 0 || action.CaptureId != bound))
        {
            // A dropped action used to be silent, which hid a whole run of lost input. Report the first
            // one of each binding with both ids so a mismatch is visible in the log.
            if (Interlocked.Exchange(ref _staleReported, 1) == 0)
                Report("cloud.sendRefused", $"{action.Kind} {action.Key} captureId={action.CaptureId} bound={bound}");
            return;
        }
        _queue.Writer.TryWrite(action);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closing = true;
        Interlocked.Increment(ref _generation);
        long revision = Interlocked.Increment(ref _revision);
        _queue.Writer.TryComplete();
        try { _pump.Wait(TimeSpan.FromSeconds(ReleaseTimeoutSeconds)); }
        catch (AggregateException) { }
        try { ReleaseAllAsync(closing: true, revision).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        _life.Cancel();
        try { _pump.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
        if (_pump.IsCompleted)
        {
            _grant.Dispose();
            _life.Dispose();
        }
    }

    private async Task PumpAsync()
    {
        var reader = _queue.Reader;
        try
        {
            while (true)
            {
                try
                {
                    if (!await reader.WaitToReadAsync(_life.Token).ConfigureAwait(false)) break;
                }
                catch (OperationCanceledException error) when (!_life.IsCancellationRequested)
                {
                    // A cancellation that did not come from the device lifetime must not stop the pump.
                    Interlocked.Increment(ref _errors);
                    Report("cloud.sendError", $"pump {error.GetType().Name}");
                    continue;
                }
                while (reader.TryRead(out var action))
                {
                    long generation = Interlocked.Read(ref _generation);
                    try
                    {
                        var delivery = await DispatchAsync(action, generation).ConfigureAwait(false);
                        if (delivery is CloudDelivery.Refused or CloudDelivery.Ambiguous)
                            Report("cloud.sendRefused", $"{action.Kind} {action.Key} {delivery}");
                    }
                    catch (OperationCanceledException) when (_life.IsCancellationRequested) { return; }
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
        catch (OperationCanceledException) when (_life.IsCancellationRequested) { }
        finally
        {
            try
            {
                await ReleaseAllAsync(closing: true, Interlocked.Read(ref _revision)).ConfigureAwait(false);
            }
            catch (Exception error) { Debug.WriteLine(error); }
            Report("cloud.pumpStopped", _closing ? "closing" : "unexpected");
        }
    }

    private async Task<CloudDelivery> DispatchAsync(InputAction action, long generation)
    {
        if (!Current(generation)) return CloudDelivery.Skipped;
        return action.Kind switch
        {
            InputKind.Tap => await KeyPressAsync(action, hold: false, generation).ConfigureAwait(false),
            InputKind.Hold => await KeyPressAsync(action, hold: true, generation).ConfigureAwait(false),
            InputKind.Release => await KeyReleaseAsync(action).ConfigureAwait(false),
            InputKind.Press => await MouseClickAsync(action, move: false, generation).ConfigureAwait(false),
            InputKind.Click => await MouseClickAsync(action, move: true, generation).ConfigureAwait(false),
            InputKind.Drag => await MouseDragAsync(action, generation).ConfigureAwait(false),
            InputKind.Scroll => await MouseScrollAsync(action, generation).ConfigureAwait(false),
            InputKind.Turn => await TurnAsync(action, generation).ConfigureAwait(false),
            _ => CloudDelivery.Skipped,
        };
    }

    private static int Duration(InputAction action, int fallback, int max = 30000) =>
        Math.Clamp(action.DurationMs <= 0 ? fallback : action.DurationMs, 1, max);

    private async Task<CloudDelivery> KeyPressAsync(InputAction action, bool hold, long generation)
    {
        if (!CloudKeys.TryResolve(action.Key, out var key))
        {
            Interlocked.Increment(ref _errors);
            Report("cloud.keyUnsupported", action.Key);
            return CloudDelivery.Refused;
        }
        var id = "key:" + key.Code;
        int duration = Duration(action, hold ? 300 : 45, MaxHoldMs);
        double deadline = Now + duration / 1000.0;
        var press = await PressAsync(id, isKey: true, button: "", key: key, x: 0, y: 0,
            untilEpochMs: EpochMs(deadline), generation).ConfigureAwait(false);
        if (press is null) return CloudDelivery.Skipped;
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

    private async Task<CloudDelivery> MouseClickAsync(InputAction action, bool move, long generation)
    {
        var button = Button(action.Key);
        int x = move ? Clamp(action.From.X, GameWidth) : -1, y = move ? Clamp(action.From.Y, GameHeight) : -1;
        if (move && x < 0) x = GameWidth / 2;
        if (move && y < 0) y = GameHeight / 2;
        if (!move && _pointer is { } cursor) { x = cursor.X; y = cursor.Y; }
        if (x < 0 || y < 0) return CloudDelivery.Refused;
        // Welink only updates its pointer on mousemove: without moving first, the click lands on the stale
        // cursor coordinate (or open-map background). Same order as InputLoop: move -> hover 90ms -> press.
        if (move)
        {
            var moved = await MoveAsync(x, y, null, generation).ConfigureAwait(false);
            if (moved is null or CloudDelivery.Skipped or CloudDelivery.Refused) return moved ?? CloudDelivery.Refused;
            await Task.Delay(90, _life.Token).ConfigureAwait(false);
            if (!Current(generation)) return CloudDelivery.Skipped;
        }
        int hold = Duration(action, action.Kind == InputKind.Press ? 55 : 80, MaxHoldMs);
        var press = await PressAsync("mouse:" + button, isKey: false, button: button, key: default, x: x, y: y,
            untilEpochMs: EpochMs(Now + MaxHoldMs / 1000.0), generation).ConfigureAwait(false);
        if (press is null) return CloudDelivery.Skipped;
        await Task.Delay(hold).ConfigureAwait(false);
        await ReleaseAsync(press, closing: false).ConfigureAwait(false);
        return CloudDelivery.Delivered;
    }

    private async Task<CloudDelivery> MouseDragAsync(InputAction action, long generation)
    {
        var button = Button(action.Key);
        int x0 = Clamp(action.From.X, GameWidth), y0 = Clamp(action.From.Y, GameHeight);
        int x1 = Clamp(action.To.X, GameWidth), y1 = Clamp(action.To.Y, GameHeight);
        if (x0 < 0 || y0 < 0 || x1 < 0 || y1 < 0) return CloudDelivery.Refused;
        var start = await MoveAsync(x0, y0, null, generation).ConfigureAwait(false);
        if (start is null or CloudDelivery.Skipped or CloudDelivery.Refused) return CloudDelivery.Refused;
        var press = await PressAsync("mouse:" + button, isKey: false, button: button, key: default, x: x0, y: y0,
            untilEpochMs: EpochMs(Now + MaxHoldMs / 1000.0), generation).ConfigureAwait(false);
        if (press is null) return CloudDelivery.Refused;
        try
        {
            int ms = Duration(action, 280, MaxHoldMs);
            int steps = Math.Max(1, (int)Math.Ceiling(ms / 1000.0 * 45));
            var watch = Stopwatch.StartNew();
            for (int i = 1; i <= steps; i++)
            {
                double t = i / (double)steps;
                int x = x0 + (int)Math.Round((x1 - x0) * t), y = y0 + (int)Math.Round((y1 - y0) * t);
                int wait = (int)(ms * t - watch.ElapsedMilliseconds);
                if (wait > 0) await Task.Delay(wait).ConfigureAwait(false);
                if (!Current(generation)) break;
                await MoveAsync(x, y, button, generation).ConfigureAwait(false);
            }
        }
        finally { await ReleaseAsync(press, closing: false).ConfigureAwait(false); }
        return CloudDelivery.Delivered;
    }

    private async Task<CloudDelivery> MouseScrollAsync(InputAction action, long generation)
    {
        if (action.Value == 0) return CloudDelivery.Delivered;
        int x = Clamp(action.From.X, GameWidth), y = Clamp(action.From.Y, GameHeight);
        if (x < 0 || y < 0) { x = _pointer?.X ?? GameWidth / 2; y = _pointer?.Y ?? GameHeight / 2; }
        CloudDelivery? moved = null;
        try { moved = await MoveAsync(x, y, null, generation).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Interlocked.Increment(ref _errors);
            Report("cloud.sendError", $"Scroll move {error.GetType().Name}");
        }
        if (moved == CloudDelivery.Skipped) return CloudDelivery.Skipped;
        if (moved != CloudDelivery.Delivered) Report("cloud.sendRefused", $"Scroll move {moved?.ToString() ?? "null"}");
        // APAP 的 Value 是滚轮增量（±120 = 1 格），不是格子数；此处换算成格子数循环。
        int ticks = Math.Max(1, (int)Math.Round(Math.Abs(action.Value) / 120.0));
        int step = action.Value > 0 ? -120 : 120;
        for (int i = 0; i < ticks; i++)
        {
            if (!Current(generation) || !Connected) break;
            try
            {
                var delivery = await WheelAsync(x, y, step, generation).ConfigureAwait(false);
                if (delivery != CloudDelivery.Delivered)
                    Report("cloud.sendRefused", $"Scroll {delivery}");
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _errors);
                Report("cloud.sendError", $"Scroll {error.GetType().Name}");
            }
            await Task.Delay((int)(WheelTickSeconds * 1000)).ConfigureAwait(false);
        }
        return CloudDelivery.Delivered;
    }
}
