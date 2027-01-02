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
    private readonly record struct PendingInput(InputAction Action, long Owner, long Generation, long CaptureId);
    // 生命周期也会读走待派发动作。满时 TryWrite 立即失败，由 Send 清积压并释放持键。
    private readonly Channel<PendingInput> _queue = Channel.CreateBounded<PendingInput>(
        new BoundedChannelOptions(32) { SingleReader = false, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _life = new();
    private readonly Task _pump;
    private readonly Func<CancellationToken, Task<ICloudBrowser>> _start;
    private long _owner;
    private long _captureId;
    private long _captureBindings;
    private long _generation;
    private long _errors;
    private int _staleReported;
    private int _surfaceReady;
    private volatile int _networkDelayMs = -1;
    private long _delayObservedAt;
    private long _nextDelayProbeAt;
    private int _refreshing;
    private long _fpsBits;
    private volatile bool _closing;
    private int _disposed;

    public event Action<string, string>? CaptureLog;

    public string ProfileDirectory { get; }
    public CloudPhase Phase { get; private set; } = CloudPhase.Unknown;
    public bool Connected => _browser is { IsOpen: true };

    // 前端通常每 5 秒轮询；隐藏时由捕获循环补采，连续探测失败后旧值仍会过期。
    private const int DelayProbeIntervalMs = 6000;
    public bool SampleNetworkDelay { get; set; }
    public int? NetworkDelayMs => SampleNetworkDelay && Connected && Phase == CloudPhase.Play &&
        Environment.TickCount64 - Interlocked.Read(ref _delayObservedAt) < 10_000 &&
        _networkDelayMs is >= 0 and var delay ? delay : null;

    public bool Ready => Connected && Phase == CloudPhase.Play && Volatile.Read(ref _surfaceReady) != 0 &&
        Volatile.Read(ref _captureId) != 0 && Environment.TickCount64 - Interlocked.Read(ref _lastFrameAt) <= IdleIntervalMs + 500;

    public CloudDevice(string profileDirectory, Func<CancellationToken, Task<ICloudBrowser>> start)
    {
        if (string.IsNullOrWhiteSpace(profileDirectory)) throw new ArgumentException("profileDirectory", nameof(profileDirectory));
        ProfileDirectory = profileDirectory;
        _start = start ?? throw new ArgumentNullException(nameof(start));
        _pump = Task.Run(PumpAsync);
    }

    private ICloudBrowser Require => _browser ?? throw new DataError("cloud.notConnected");

    // Manual opening only attaches the view. The task start path owns automatic entry.
    public async Task OpenAsync(CancellationToken cancel)
    {
        if (_closing || Volatile.Read(ref _inputClosed) != 0) throw new ObjectDisposedException(nameof(CloudDevice));
        cancel.ThrowIfCancellationRequested();
        if (_browser is not { IsOpen: true })
        {
            if (_browser is not null) await DisconnectAsync().ConfigureAwait(false);
            var browser = await _start(cancel).WaitAsync(cancel).ConfigureAwait(false);
            AttachBrowser(browser);
        }
    }

    private volatile bool _interactive;
    public bool Interactive { get => _interactive; set => _interactive = value; }

    public bool SurfaceBlocked => SurfaceIssue is "occluded" or "paused" or "size" or "aspect" or "outside" or "sourceAspect";

    // 由引擎确认持续时长。只看串流绑定与帧龄，不比较画面内容。
    public bool StreamInterrupted => !Interactive && !_closing && _browser is { } browser &&
        Phase is not (CloudPhase.Login or CloudPhase.Outside or CloudPhase.Ended or CloudPhase.Queue) &&
        !SurfaceBlocked &&
        (!browser.IsOpen || Phase == CloudPhase.Error || Phase == CloudPhase.Play && !Ready ||
            Phase == CloudPhase.Loading && SurfaceIssue is "source" or "element");

    // 只让已断流的内嵌页回大厅，保留配置和登录态。导航前在页面内再次核对。
    public async Task ReconnectAsync(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (!Connected || !StreamInterrupted) return;
        var phase = await ProbeAsync(cancel).ConfigureAwait(false);
        if (!StreamInterrupted || phase is not (CloudPhase.Play or CloudPhase.Error or CloudPhase.Loading)) return;
        var sample = phase == CloudPhase.Play ? await Require.SurfaceAsync(cancel).ConfigureAwait(false) : null;
        if (phase == CloudPhase.Play)
        {
            if (sample?.TotalVideoFrames == null) return;
            await Task.Delay(500, cancel).ConfigureAwait(false);
            if (!StreamInterrupted) return;
        }
        var result = await Require.Page.EvaluateAsync($$"""
            (() => {
              const state = window.__apapCloudState?.({action:'inspect'});
              if (state?.phase === 'play') {
                const live = window.__apapCloud?.surface?.();
                if (!live || live.stamp !== {{Json(sample?.Stamp)}} || live.total !== {{Json(sample?.TotalVideoFrames)}}) return false;
              } else if (state?.phase !== 'error' &&
                         !(state?.phase === 'loading' && ['source','element'].includes(state.reason))) return false;
              location.replace('/cloudgame');
              return true;
            })()
            """, 4000, cancel).ConfigureAwait(false);
        if (result is not { ValueKind: JsonValueKind.True }) return;
        Apply(CloudPhase.Unknown, surfaceReady: false);
        DropLatest();
        await Task.Delay(1000, cancel).ConfigureAwait(false);
    }

    public async Task<CloudPhase> ConnectAsync(CancellationToken cancel)
    {
        await OpenAsync(cancel).ConfigureAwait(false);
        double reloadAt = Now + CloudBrowser.ReadyTimeout.TotalSeconds;
        bool resized = false;
        double blockedSince = 0;
        CloudPhase enteredPhase = CloudPhase.Unknown;
        double enteredAt = double.NegativeInfinity;
        int enters = 0;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            CloudPhase phase;
            try { phase = await ProbeAsync(cancel).ConfigureAwait(false); }
            catch (TimeoutException) when (Connected && !cancel.IsCancellationRequested)
            {
                await Task.Delay(500, cancel).ConfigureAwait(false);
                continue;
            }
            if (phase != CloudPhase.Loading || !SurfaceBlocked)
                blockedSince = 0;
            if (phase == CloudPhase.Queue) reloadAt = double.PositiveInfinity;
            if (phase is CloudPhase.Start or CloudPhase.Resume)
            {
                Apply(phase, surfaceReady: false);
                if ((phase != enteredPhase || Now - enteredAt >= 15) && enters < 3)
                {
                    enters++;
                    enteredPhase = phase;
                    enteredAt = Now;
                    await EnterAsync(phase, cancel).ConfigureAwait(false);
                }
                await Task.Delay(800, cancel).ConfigureAwait(false);
                continue;
            }
            if (phase == CloudPhase.Loading)
            {
                Apply(phase, surfaceReady: false);
                if (SurfaceBlocked)
                {
                    if (blockedSince == 0) blockedSince = Now;
                    if (!resized && Now - blockedSince >= 2 && SurfaceIssue is not ("occluded" or "paused"))
                    {
                        resized = true;
                        Report("cloud.phaseProbe", "request player resize");
                        await Require.Page.EvaluateAsync(
                            "window.__apapCloudState?.({action:'resize',phase:'loading'})", 4000, cancel).ConfigureAwait(false);
                    }
                    if (SurfaceIssue is ("occluded" or "paused") && Now - blockedSince >= 8) return phase;
                }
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
                await Task.Delay(300, cancel).ConfigureAwait(false);
                continue;
            }
            Apply(phase, surfaceReady: false);
            if (phase is not (CloudPhase.Lobby or CloudPhase.Unknown or CloudPhase.Queue)) return phase;
            if (phase == CloudPhase.Lobby && Now >= reloadAt && enters == 0)
            {
                reloadAt = double.PositiveInfinity;
                await ReloadAsync(phase, cancel).ConfigureAwait(false);
            }
            await Task.Delay(1500, cancel).ConfigureAwait(false);
        }
    }

    public async Task DisconnectAsync()
    {
        InterruptInput(clearOwner: true, closeInput: false);
        try { await WaitForReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        RetirePressSession();
        var browser = _browser;
        _browser = null;
        CancellationTokenSource? capture;
        lock (_slot) capture = _captureLife;
        try { capture?.Cancel(); } catch (ObjectDisposedException) { }
        await WaitCaptureAsync().ConfigureAwait(false);
        if (browser is not null) browser.InputFocusLost -= OnInputFocusLost;
        Phase = CloudPhase.Unknown;
        _networkDelayMs = -1;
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
        if (phase != CloudPhase.Play) _networkDelayMs = -1;
        SurfaceIssue = issue;
        string state = $"phase={phase} issue={issue}";
        if (Interlocked.Exchange(ref _lastProbe, state) != state)
            Report("cloud.phaseProbe", $"{state} {detail}");
    }

    public async Task<CloudPhase> ProbeAsync(CancellationToken cancel = default)
    {
        var browser = Require;
        Interlocked.Exchange(ref _nextDelayProbeAt, Environment.TickCount64 + DelayProbeIntervalMs);
        JsonElement? value;
        try
        {
            value = await browser.Page.EvaluateAsync(
                SampleNetworkDelay ? "window.__apapCloudState?.({ action: 'inspect', delay: true })" :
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
        int Number(string key, int fallback = 0) => item.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number &&
            v.TryGetInt32(out var n) ? n : fallback;
        var phase = CloudBrowser.Parse(Field("phase"));
        if (phase == CloudPhase.Play)
        {
            _networkDelayMs = Number("networkDelayMs", -1);
            Interlocked.Exchange(ref _delayObservedAt, Environment.TickCount64);
        }
        var reason = Field("reason");
        string issue = reason is "size" or "aspect" or "outside" or "sourceAspect" or "occluded" or "element"
            or "source" or "paused" or "settling" or "guard" ? reason : "";
        int sourceWidth = Number("sourceW"), sourceHeight = Number("sourceH");
        _loadingSize = phase == CloudPhase.Loading && sourceWidth > 0 && sourceHeight > 0
            ? new(sourceWidth, sourceHeight) : null;
        RecordProbe(phase, issue, phase == CloudPhase.Loading ?
            $"viewport={Number("width")}x{Number("height")} view={Number("viewW")}x{Number("viewH")} " +
            $"stream={sourceWidth}x{sourceHeight}" : "");
        return phase;
    }

    // Don't wait on the page from the capture loop or stop capture on a transient loading state.
    private async Task RefreshDelayAsync(CancellationToken cancel)
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        try { await ProbeAsync(cancel).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { /* ProbeAsync records failures. */ }
        finally { Volatile.Write(ref _refreshing, 0); }
    }

    // A status refresh must never navigate, reload or press a button.
    public async Task<CloudPhase> RefreshPhaseAsync(CancellationToken cancel)
    {
        var browser = _browser;
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return Phase;
        CloudPhase phase;
        try { phase = await ProbeAsync(cancel).ConfigureAwait(false); }
        finally { Volatile.Write(ref _refreshing, 0); }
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
        // 捕获方持有 _slot；输入侧不得在 _lifecycle 内反向获取 _slot。
        lock (_lifecycle)
        {
            if (_captureId == captureId) return;
            if (_captureId != 0) Invalidate();
            Volatile.Write(ref _captureId, captureId);
            _pointer = null;
            _staleReported = 0;
        }
    }

    public void SendEntryClick(long lease, Pixel point, long captureId, int durationMs, CancellationToken cancel)
    {
        lock (_lifecycle)
        {
            cancel.ThrowIfCancellationRequested();
            if (lease >= 0 || Interactive || !Ready || _captureId != captureId || _closing || _inputClosed != 0) return;
            ClaimLocked(lease, recover: false);
            cancel.ThrowIfCancellationRequested();
            Send(lease, new InputAction(InputKind.Click, From: point, DurationMs: durationMs, CaptureId: captureId));
        }
    }

    public void Claim(long runId) => Claim(runId, recover: false);

    public void Claim(long runId, bool recover)
    {
        lock (_lifecycle)
        {
            if (_closing || _inputClosed != 0 || runId <= 0) return;
            ClaimLocked(runId, recover);
        }
        WakeCapture();
    }

    private void ClaimLocked(long runId, bool recover)
    {
        Invalidate();
        _recoverTask = recover;
        if (!recover) _recovery = null;
        Volatile.Write(ref _owner, runId);
    }

    public void Revoke(long runId)
    {
        RevokeInput(runId);
    }

    public void Send(long runId, InputAction action)
    {
        string reason;
        lock (_lifecycle)
        {
            if (_closing || _inputClosed != 0 || runId == 0 || _owner != runId) return;
            if (action.Kind == InputKind.ReleaseAll) { Invalidate(); return; }
            if (_recovery != null) return;
            if (action.Kind != InputKind.Release && (_captureId == 0 || action.CaptureId != _captureId))
            {
                if (_staleReported != 0) return;
                _staleReported = 1;
                reason = $"captureId={action.CaptureId} bound={_captureId}";
            }
            else
            {
                if (_queue.Writer.TryWrite(new(action, runId, _generation, _captureId))) return;
                Invalidate();
                Interlocked.Increment(ref _errors);
                reason = "queueFull";
            }
        }
        Report("cloud.sendRefused", $"{action.Kind} {action.Key} {reason}");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        long revision;
        lock (_lifecycle)
        {
            _closing = true;
            Interlocked.Increment(ref _generation);
            revision = Interlocked.Increment(ref _revision);
            _queue.Writer.TryComplete();
        }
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
                while (reader.TryRead(out var pending))
                {
                    var action = pending.Action;
                    if (pending.Owner != Volatile.Read(ref _owner) || pending.CaptureId != Volatile.Read(ref _captureId)) continue;
                    try
                    {
                        var delivery = await DispatchAsync(action, pending.Generation).ConfigureAwait(false);
                        if (delivery == CloudDelivery.Delivered && action.Kind != InputKind.Release)
                        {
                            lock (_lifecycle) if (Current(pending.Generation)) _failures = default;
                        }
                        if (delivery is CloudDelivery.Refused or CloudDelivery.Ambiguous)
                        {
                            AbortPending(pending.Generation);
                            Report("cloud.sendRefused", $"{action.Kind} {action.Key} {delivery}");
                        }
                    }
                    catch (OperationCanceledException) when (_life.IsCancellationRequested) { return; }
                    catch (Exception error)
                    {
                        // CDP 层还会抛 InvalidDataException / InvalidOperationException / ObjectDisposedException；
                        // 漏掉任何一种都会让这个泵静默停掉，而队列照旧收活，所以这里不按类型挑。
                        AbortPending(pending.Generation);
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
            Report("cloud.keyUnsupported", action.Key);
            return CloudDelivery.Refused;
        }
        var id = "key:" + key.Code;
        int duration = Duration(action, hold ? 300 : 45, MaxHoldMs);
        double deadline = Now + duration / 1000.0;
        var press = await PressAsync(id, isKey: true, button: "", key: key, x: 0, y: 0,
            untilEpochMs: EpochMs(deadline), generation).ConfigureAwait(false);
        if (press is null) return PressFailed(generation);
        if (hold) return Current(generation) ? CloudDelivery.Delivered : CloudDelivery.Skipped;
        return await PulseAsync(press, duration, generation).ConfigureAwait(false);
    }

    private CloudDelivery PressFailed(long generation) =>
        Current(generation) ? CloudDelivery.Refused : CloudDelivery.Skipped;

    private async Task<CloudDelivery> PulseAsync(Press press, int duration, long generation)
    {
        if (Current(generation)) await Task.Delay(duration).ConfigureAwait(false);
        if (!await ReleaseAsync(press, closing: false).ConfigureAwait(false)) return CloudDelivery.Ambiguous;
        return Current(generation) ? CloudDelivery.Delivered : CloudDelivery.Skipped;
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
            if (moved != CloudDelivery.Delivered) return moved;
            await Task.Delay(90, _life.Token).ConfigureAwait(false);
            if (!Current(generation)) return CloudDelivery.Skipped;
        }
        int hold = Duration(action, action.Kind == InputKind.Press ? 55 : 80, MaxHoldMs);
        var press = await PressAsync("mouse:" + button, isKey: false, button: button, key: default, x: x, y: y,
            untilEpochMs: EpochMs(Now + MaxHoldMs / 1000.0), generation).ConfigureAwait(false);
        if (press is null) return PressFailed(generation);
        var result = await PulseAsync(press, hold, generation).ConfigureAwait(false);
        if (move && action.MoveAfterClick is { } point && result == CloudDelivery.Delivered && Current(generation))
        {
            await Task.Delay(InputAction.AfterClickDelayMs, _life.Token).ConfigureAwait(false);
            if (Current(generation))
                await MoveAsync(Clamp(point.X, GameWidth), Clamp(point.Y, GameHeight), null, generation).ConfigureAwait(false);
        }
        return result;
    }

    private async Task<CloudDelivery> MouseDragAsync(InputAction action, long generation)
    {
        var button = Button(action.Key);
        int x0 = Clamp(action.From.X, GameWidth), y0 = Clamp(action.From.Y, GameHeight);
        int x1 = Clamp(action.To.X, GameWidth), y1 = Clamp(action.To.Y, GameHeight);
        if (x0 < 0 || y0 < 0 || x1 < 0 || y1 < 0) return CloudDelivery.Refused;
        var start = await MoveAsync(x0, y0, null, generation).ConfigureAwait(false);
        if (start != CloudDelivery.Delivered) return start;
        var press = await PressAsync("mouse:" + button, isKey: false, button: button, key: default, x: x0, y: y0,
            untilEpochMs: EpochMs(Now + MaxHoldMs / 1000.0), generation).ConfigureAwait(false);
        if (press is null) return PressFailed(generation);
        var delivery = CloudDelivery.Delivered;
        bool released;
        try
        {
            int ms = Duration(action, 280, MaxHoldMs);
            var holds = action.DragHolds(MaxHoldMs - ms);
            int steps = Math.Max(1, (int)Math.Ceiling(ms / 1000.0 * 45));
            var watch = Stopwatch.StartNew();
            for (int i = 1; i <= steps; i++)
            {
                double t = i / (double)steps;
                int x = x0 + (int)Math.Round((x1 - x0) * t), y = y0 + (int)Math.Round((y1 - y0) * t);
                int wait = (int)(holds.Start + ms * t - watch.ElapsedMilliseconds);
                if (wait > 0) await Task.Delay(wait, _life.Token).ConfigureAwait(false);
                delivery = await MoveAsync(x, y, press, generation).ConfigureAwait(false);
                if (delivery != CloudDelivery.Delivered) break;
            }
            if (holds.End > 0 && delivery == CloudDelivery.Delivered && Current(generation))
                await Task.Delay(holds.End, _life.Token).ConfigureAwait(false);
        }
        finally { released = await ReleaseAsync(press, closing: false).ConfigureAwait(false); }
        if (!released) return CloudDelivery.Ambiguous;
        return Current(generation) ? delivery : CloudDelivery.Skipped;
    }

    private async Task<CloudDelivery> MouseScrollAsync(InputAction action, long generation)
    {
        if (action.Value == 0) return CloudDelivery.Delivered;
        int x = Clamp(action.From.X, GameWidth), y = Clamp(action.From.Y, GameHeight);
        if (x < 0 || y < 0) { x = _pointer?.X ?? GameWidth / 2; y = _pointer?.Y ?? GameHeight / 2; }
        var moved = await MoveAsync(x, y, null, generation).ConfigureAwait(false);
        if (moved != CloudDelivery.Delivered) return moved;
        // APAP 的 Value 是滚轮增量（±120 = 1 格），不是格子数；此处换算成格子数循环。
        int ticks = Math.Max(1, (int)Math.Round(Math.Abs(action.Value) / 120.0));
        int step = action.Value > 0 ? -120 : 120;
        for (int i = 0; i < ticks; i++)
        {
            if (!Connected) return CloudDelivery.Skipped;
            var delivery = await SendMouseAsync(x, y, step, null, generation).ConfigureAwait(false);
            if (delivery != CloudDelivery.Delivered) return delivery;
            await Task.Delay((int)(WheelTickSeconds * 1000)).ConfigureAwait(false);
        }
        return Current(generation) ? CloudDelivery.Delivered : CloudDelivery.Skipped;
    }
}
