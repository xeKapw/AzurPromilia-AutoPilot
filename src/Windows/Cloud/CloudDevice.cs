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

    public bool Ready => Connected && Phase == CloudPhase.Play && Volatile.Read(ref _surfaceReady) != 0 &&
        Volatile.Read(ref _captureId) != 0 && Environment.TickCount64 - Interlocked.Read(ref _lastFrameAt) <= IdleIntervalMs + 500;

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

    // Manual opening only attaches the view. The task start path owns automatic entry.
    public async Task OpenAsync(CancellationToken cancel)
    {
        if (_closing || Volatile.Read(ref _inputClosed) != 0) throw new ObjectDisposedException(nameof(CloudDevice));
        if (_browser is not { IsOpen: true })
        {
            if (_browser is not null) await DisconnectAsync().ConfigureAwait(false);
            var browser = _start is { } start
                ? await start(cancel).ConfigureAwait(false)
                : await CloudBrowser.StartAsync(ProfileDirectory, BrowserPath, null, cancel).ConfigureAwait(false);
            AttachBrowser(browser);
        }
    }

    public async Task<CloudPhase> ConnectAsync(CancellationToken cancel = default)
    {
        await OpenAsync(cancel).ConfigureAwait(false);
        var deadline = Now + CloudBrowser.ReadyTimeout.TotalSeconds;
        bool reloaded = false;
        bool resized = false;
        double blockedSince = 0;
        bool streamWait = false;
        CloudPhase enteredPhase = CloudPhase.Unknown;
        double enteredAt = double.NegativeInfinity;
        int enters = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            var phase = await ProbeAsync(cancel).ConfigureAwait(false);
            if (phase != CloudPhase.Loading || SurfaceIssue is not ("size" or "aspect" or "outside" or "sourceAspect" or "occluded"))
                blockedSince = 0;
            if (phase == CloudPhase.Login)
            {
                Apply(phase, surfaceReady: false);
                return phase;
            }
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
                if (SurfaceIssue is "size" or "aspect" or "outside" or "sourceAspect" or "occluded")
                {
                    if (blockedSince == 0) blockedSince = Now;
                    if (!resized && Now - blockedSince >= 2 && SurfaceIssue != "occluded")
                    {
                        resized = true;
                        Report("cloud.phaseProbe", "request player resize");
                        await Require.Page.EvaluateAsync(
                            "window.__apapCloudState?.({action:'resize',phase:'loading'})", 4000, cancel).ConfigureAwait(false);
                    }
                    if (Now - blockedSince >= 8) return phase;
                }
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
                catch (Exception error) when (error is not OutOfMemoryException && !cancel.IsCancellationRequested)
                {
                    RecordProbe(CloudPhase.Loading, "surfaceError", error.GetType().Name);
                    surface = null;
                }
                if (surface is not null)
                {
                    Apply(CloudPhase.Play, surfaceReady: true);
                    EnsureCapture();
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
            if (phase is not (CloudPhase.Lobby or CloudPhase.Unknown)) return phase;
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
        CancellationTokenSource? capture;
        lock (_slot) capture = _captureLife;
        try { capture?.Cancel(); } catch (ObjectDisposedException) { }
        await WaitCaptureAsync().ConfigureAwait(false);
        if (browser is not null) browser.InputFocusLost -= OnInputFocusLost;
        Phase = CloudPhase.Unknown;
        _loadingSize = null;
        _lastProbe = null;
        SurfaceIssue = "";
        MarkSurface(false);
        DropLatest();
        if (browser is not null) await browser.DisposeAsync().ConfigureAwait(false);
    }

    public string SurfaceIssue { get; private set; } = "";
    private string? _lastProbe;

    private void RecordProbe(CloudPhase phase, string issue, string detail)
    {
        SurfaceIssue = issue;
        string state = $"phase={phase} issue={issue}";
        if (Interlocked.Exchange(ref _lastProbe, state) != state)
            Report("cloud.phaseProbe", $"{state} {detail}");
    }

    public async Task<CloudPhase> ProbeAsync(CancellationToken cancel = default)
    {
        var browser = Require;
        JsonElement? value;
        try
        {
            value = await browser.Page.EvaluateAsync(
                "window.__apapCloudState?.({ action: 'inspect' })", 4000, cancel).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (browser == _browser) RecordProbe(CloudPhase.Unknown, "probeError", error.GetType().Name);
            throw;
        }
        if (browser != _browser) return CloudPhase.Unknown;
        if (value is not { ValueKind: JsonValueKind.Object } item)
        {
            RecordProbe(CloudPhase.Unknown, "script", "");
            return CloudPhase.Unknown;
        }
        string Field(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : "";
        int Dimension(string key) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt32(out var n) ? n : 0;
        var phase = CloudBrowser.Parse(Field("phase"));
        var reason = Field("reason");
        string issue = reason is "size" or "aspect" or "outside" or "sourceAspect" or "occluded" or "element"
            or "source" or "paused" or "settling" or "guard" ? reason : "";
        int sourceWidth = Dimension("sourceW"), sourceHeight = Dimension("sourceH");
        _loadingSize = phase == CloudPhase.Loading && sourceWidth > 0 && sourceHeight > 0
            ? new(sourceWidth, sourceHeight) : null;
        RecordProbe(phase, issue, phase == CloudPhase.Loading ?
            $"viewport={Dimension("width")}x{Dimension("height")} view={Dimension("viewW")}x{Dimension("viewH")} " +
            $"stream={sourceWidth}x{sourceHeight}" : "");
        return phase;
    }

    // A status refresh must never navigate, reload or press a button.
    public async Task<CloudPhase> RefreshPhaseAsync(CancellationToken cancel)
    {
        var browser = _browser;
        var phase = await ProbeAsync(cancel).ConfigureAwait(false);
        if (browser == null || browser != _browser || cancel.IsCancellationRequested) return Phase;
        if (phase == CloudPhase.Play)
        {
            if (Phase != phase) Apply(phase, surfaceReady: false);
            EnsureCapture();
        }
        else if (phase is CloudPhase.Loading or CloudPhase.Login or CloudPhase.Queue or CloudPhase.Ended or CloudPhase.Error
            or CloudPhase.Start or CloudPhase.Resume or CloudPhase.Lobby or CloudPhase.Outside)
        {
            Apply(phase, surfaceReady: false);
            DropLatest();
        }
        return phase;
    }

    private void Apply(CloudPhase phase, bool surfaceReady)
    {
        Phase = phase;
        Volatile.Write(ref _surfaceReady, surfaceReady ? 1 : 0);
    }

    internal void MarkSurface(bool ready)
    {
        Volatile.Write(ref _surfaceReady, ready ? 1 : 0);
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

    public DeviceStatus Status => new()
    {
        State = !Connected ? "device.idle" : Ready ? "device.live" : "device.starting",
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

    public void Configure(DeviceOptions options, bool previewOnly = false, bool overlayOnly = false) =>
        ArgumentNullException.ThrowIfNull(options);

    public void ConfigureShortcuts(string[] names, Action<int, long> pressed) { }

    public Frame? Acquire() => RetainLatest();

    // The embedded player has no desktop overlay capture loop.
    public void SetOverlayInterval(int interval) { }

    public Frame CaptureOnce(DeviceOptions options, CancellationToken cancel) => CaptureSingle(options, cancel);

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
    }

    public void Claim(long runId)
    {
        if (_closing || Volatile.Read(ref _inputClosed) != 0 || runId <= 0) return;
        Volatile.Write(ref _owner, runId);
        WakeCapture();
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
