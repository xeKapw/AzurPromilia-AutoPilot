using System.Diagnostics;
using Apap.Core;

namespace Apap.Windows;

/// <summary>One client binding, one replaceable BGRA slot and one independently scheduled input owner.</summary>
public sealed partial class GameDevice : IGameDevice
{
    public static bool ShiftDown() => InputLoop.ShiftDown();
    public static void RequestShutdown()
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "shutdown.exe"), "/s /t 0")
        {
            UseShellExecute = false, CreateNoWindow = true
        });
        if (process == null) throw new DataError("wf.powerFailed");
    }

    private static readonly Lock ClientLaunch = new();
    private static readonly CaptureMode[] Automatic =
        [CaptureMode.Wgc, CaptureMode.Dxgi, CaptureMode.Gdi, CaptureMode.PrintWindow];

    private readonly Lock _slot = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly InputLoop _input;
    private readonly Thread _worker;
    private volatile DeviceOptions _options = new();
    private volatile DeviceStatus _status = new();
    private volatile bool _shutdown;
    private volatile bool _previewOnly;
    private volatile bool _overlayOnly;
    private volatile int _overlayInterval;

    public void SetOverlayInterval(int interval)
    {
        lock (_slot)
        {
            if (_shutdown || _overlayInterval == interval) return;
            if (_overlayOnly && interval < _overlayInterval) _changed.Set();
            _overlayInterval = interval;
        }
    }
    private Frame? _latest;
    private long _sequence;
    private Task? _probeWorker;

    public event Action<string, string>? CaptureLog;
    private readonly Dictionary<(string Key, CaptureMode Mode), long> _reported = [];

    private void Report(string key, CaptureMode mode, string detail = "")
    {
        // All sources can fail together (e.g. an occluded desktop). Bound repeated diagnostics.
        long now = Environment.TickCount64;
        if (_reported.TryGetValue((key, mode), out long last) && now - last < 10000) return;
        _reported[(key, mode)] = now;
        try { CaptureLog?.Invoke(key, $"{mode}{detail}"); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    private void ReportError(CaptureMode mode, Exception error, bool opening = false) =>
        Report(opening ? "device.captureInitFailed" : error is TimeoutException ? "device.captureTimeout" : "device.captureError",
            mode, $" {error.GetType().Name} 0x{error.HResult:X8}");

    public GameDevice(Action onEmergency, Action? onScreenshot = null, Action? onQuickCapture = null,
        bool globalHotkeys = true, Action? onAnomalyMark = null)
    {
        ArgumentNullException.ThrowIfNull(onEmergency);
        _input = new(onEmergency, _options.StopKey, onScreenshot, onQuickCapture, globalHotkeys, onAnomalyMark);
        _worker = new Thread(CaptureLoop) { IsBackground = true, Name = "APAP capture" };
        _worker.SetApartmentState(ApartmentState.MTA);
        AppDomain.CurrentDomain.ProcessExit += Exiting;
        AppDomain.CurrentDomain.UnhandledException += Unhandled;
        _worker.Start();
    }

    public static IReadOnlyList<WindowInfo> Windows() => WindowTarget.List();

    public static bool IsGameForeground(DeviceOptions options)
    {
        var window = WindowTarget.Find(options);
        return window != 0 && window == WindowTarget.GetForegroundWindow();
    }

    public static void CheckBindings(string stopKey, IEnumerable<string> names)
    {
        int stop = NativeInput.Key(stopKey);
        var keys = names.Select(NativeInput.Key).ToArray();
        if (stop == 0 || keys.Contains(0)) throw new DataError("settings.invalidKey");
        if (keys.Contains(stop) || keys.Contains(InputLoop.QuickCaptureKey))
            throw new DataError("settings.hotkeyConflict");
    }

    public static void CheckShortcuts(string[] names, string stopKey)
    {
        var keys = names.Select(NativeInput.Shortcut).ToArray();
        if (keys.Distinct().Count() != keys.Length || keys.Any(k => k.Key == NativeInput.Key(stopKey) ||
            k.Key is 0x7A or 0x7B || k == (0x77, 6))) throw new DataError("hud.shortcutConflict");
    }

    public void ConfigureShortcuts(string[] names, Action<int, long> pressed) => _input.ConfigureShortcuts(names, pressed);

    public void Configure(DeviceOptions options, bool previewOnly = false, bool overlayOnly = false)
    {
        lock (_slot)
        {
            if (_shutdown) return;
            _previewOnly = previewOnly;
            if (_overlayOnly && !overlayOnly) _changed.Set();
            _overlayOnly = overlayOnly;
            if (ReferenceEquals(_options, options) || _options == options) return;
            _options = options with { };
            _input.Configure(options);
            _latest?.Dispose();
            _latest = null;
            _status = new(State: "device.starting");
            _changed.Set();
        }
    }

    public DeviceStatus Status => _status with
    {
        HotkeyReady = _input.HotkeyReady,
        InputErrors = _input.Errors,
        HeldCount = _input.HeldCount
    };

    /// <summary>The caller owns one reference until Dispose. Static surfaces keep their original time and sequence.</summary>
    public Frame? Acquire()
    {
        lock (_slot) return _latest?.Retain();
    }

    public void Claim(long runId) => _input.Claim(runId);

    public void BeginStopInput() => _input.BeginStop();
    public void StopInput() => _input.Dispose();
    public void EmergencyRelease() => _input.EmergencyRelease();
    public Task WaitForReleaseAsync(CancellationToken token) => _input.WaitForReleaseAsync(token);
    public void Revoke(long runId) => _input.Revoke(runId);
    public void Send(long runId, InputAction action) => _input.Send(runId, action);
    public bool FocusWindow() => WindowTarget.TryFocus(_options);

    private static string LocalPath(string path, string errorKey)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException(errorKey);
        string fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) ||
            new DriveInfo(fullPath[..1]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new ArgumentException(errorKey);
        return fullPath;
    }

    public static void OpenDirectory(string path)
    {
        string folder = LocalPath(path, "device.directory");
        if (!Directory.Exists(folder)) throw new ArgumentException("device.directory");
        using var opened = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true, Verb = "open" });
    }

    public static bool IsClientPath(string executable)
    {
        try { ValidateClientPath(executable); return true; }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static (string Path, string Launcher) ValidateClientPath(string executable)
    {
        string path = LocalPath(executable, "device.clientPath");
        string launcher = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(launcher) || path.AsSpan(2).Contains(':') ||
            !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new ArgumentException("device.clientPath");
        return (path, launcher);
    }

    public static void StartClient(string executable, string? gameProcessName)
    {
        var (path, launcher) = ValidateClientPath(executable);
        // The selected executable may be a launcher. A running game can take
        // time to display its first window, and a launcher may have no window.
        string client = WindowTarget.NormalizeProcessName(gameProcessName);
        lock (ClientLaunch)
        {
            if (client.Length > 0 && !string.Equals(client, launcher, StringComparison.OrdinalIgnoreCase))
                RequireAbsent(client);
            RequireAbsent(launcher);
            StartExecutable(path);
        }
    }

    private static void StartExecutable(string path, Action? admitLaunch = null)
    {
        var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
        admitLaunch?.Invoke();
        using var started = Process.Start(start);
    }

    private static void RequireAbsent(string name)
    {
        var matches = Process.GetProcessesByName(name);
        foreach (var process in matches) process.Dispose();
        if (matches.Length != 0) throw new InvalidOperationException("device.clientRunning");
    }

    private void CaptureLoop()
    {
        using var dpi = new WindowTarget.PhysicalPixels();
        try
        {
            while (!_shutdown)
            {
                var options = _options;
                if (options.WindowId == 0 && string.IsNullOrWhiteSpace(options.ProcessName))
                {
                    Publish(options, default, CaptureMode.Auto, "device.idle");
                    _changed.WaitOne();
                    continue;
                }

                try
                {
                    var window = WindowTarget.Find(options);
                    if (!WindowTarget.TryMeasure(window, out var client))
                    {
                        Publish(options, default, CaptureMode.Auto, "device.missing");
                        _changed.WaitOne(850);
                        continue;
                    }
                    if (client.Width <= 0 || client.Height <= 0)
                    {
                        Publish(options, client, CaptureMode.Auto, "device.minimized");
                        _changed.WaitOne(300);
                        continue;
                    }
                    CaptureWindow(options, client);
                }
                catch (Exception error)
                {
                    ReportError(_status.Capture, error);
                    Publish(options, default, CaptureMode.Auto, "device.noFrame");
                    _changed.WaitOne(250);
                }
            }
        }
        finally { _changed.Dispose(); }
    }

    private static IEnumerable<CaptureMode> Sources(CaptureMode preferred)
    {
        if (preferred != CaptureMode.Auto) yield return preferred;
        foreach (var mode in Automatic)
            if (mode != preferred) yield return mode;
    }

    private void CaptureWindow(DeviceOptions options, Client initial)
    {
        var modes = Sources(options.Capture).ToArray();
        bool recovering = _status.State is "device.noFrame" or "device.black";
        int retries = 0;
        var previous = modes[0];
        bool rebuild = false;
        int i = 0;
        while (i < modes.Length)
        {
            if (_shutdown || !ReferenceEquals(options, _options)) return;
            var mode = modes[i];
            Report(rebuild ? "device.captureRetry" : "device.captureInit", mode, $" {initial.Width}×{initial.Height}");
            Publish(options, initial, mode, "device.starting");
            using var attempt = new CaptureAttempt(this, mode, modes[0], retries);
            try
            {
                attempt.Source = Capture.Open(mode, initial);
                if (Pump(options, initial, attempt, previous, rebuild || i > 0 || recovering)) return;
            }
            catch (Exception error) { ReportError(attempt.Mode, error, attempt.Source == null); }
            retries = attempt.Retries;
            if (attempt.Received) previous = attempt.Mode;
            // After a successful handover, restart fallback order from the preferred mode.
            if (attempt.Mode != mode) { i = 0; mode = attempt.Mode; rebuild = false; }
            Publish(options, initial, mode, _status.State == "device.black" ? "device.black" : "device.noFrame");
            rebuild = !rebuild && attempt.Received && mode is CaptureMode.Dxgi or CaptureMode.Wgc;
            if (!rebuild) i++;
        }
        _changed.WaitOne(450);
    }

    // true means the window, monitor, DPI, size or user selection changed.
    // false means the same target needs a fresh capture source.
    private bool Pump(DeviceOptions options, Client initial, CaptureAttempt attempt, CaptureMode previous, bool recovering)
    {
        long sampleStart = Environment.TickCount64;
        long lastFrame = sampleStart, blackSince = 0, awaitingChange = 0;
        long lastSequence = 0;
        int count = 0;
        double fps = 0;
        while (!_shutdown && ReferenceEquals(options, _options))
        {
            if (!WindowTarget.TryMeasure(initial.Handle, out var current) || !initial.Matches(current))
            {
                Publish(options, default, CaptureMode.Auto, "device.starting");
                return true;
            }

            long start = Environment.TickCount64;
            var mode = attempt.Mode;
            using var active = attempt.Source!.Read(current, Interlocked.Increment(ref _sequence));
            // Read the fallback first. A pending PrintWindow probe can return the previous
            // tick's frame; never replace a published frame with an older sequence.
            using var candidate = attempt.Received && blackSince == 0 && mode != attempt.Preferred
                ? Probe(current, attempt, lastSequence, lastFrame)
                : null;
            if (candidate != null)
            {
                Report("device.captureSwitch", mode, $" → {attempt.Preferred}");
                mode = attempt.Mode;
                recovering = true;
                count = 0;
                sampleStart = start;
                fps = 0;
            }
            var frame = candidate ?? active;
            long now = Environment.TickCount64;
            if (frame?.Content.Width == 0)
            {
                if (blackSince == 0)
                {
                    blackSince = now;
                    Publish(options, current, mode, "device.starting");
                }
            }
            else if (frame is not null)
            {
                if (!attempt.Received && mode != previous)
                    Report("device.captureSwitch", previous, $" → {mode}");
                lastFrame = frame.CapturedMs;
                lastSequence = frame.Sequence;
                blackSince = awaitingChange = 0;
                attempt.Received = true;
                count++;
                Publish(options, current, mode, "device.live", fps, frame);
                if (recovering) Report("device.captureRecovered", mode);
                recovering = false;
            }
            else if (attempt.Received && blackSince == 0 && now - lastFrame >= 500)
            {
                // WGC and DXGI do not present on a still page. Do not re-stamp or drop it.
                // A long silence after fresh input is a reason to probe the source again.
                Publish(options, current, mode, "device.static", fps, keep: true);
                if (_input.LastActionMs > lastFrame)
                {
                    if (awaitingChange == 0) awaitingChange = now;
                    if (now - awaitingChange > 1200)
                    {
                        Report("device.captureStalled", mode, $" {now - lastFrame} ms");
                        return false;
                    }
                }
            }
            if (blackSince != 0 && now - blackSince >= 350 && _status.State != "device.black")
            {
                Report("device.captureBlack", mode, $" {now - blackSince} ms");
                recovering = true;
                Publish(options, current, mode, "device.black");
            }
            if (blackSince != 0 && now - blackSince >= 850) return false;
            if (!attempt.Received && now - lastFrame > 1800)
            {
                Report("device.captureTimeout", mode, $" {now - lastFrame} ms");
                return false;
            }

            if (now - sampleStart >= 1000)
            {
                fps = Math.Round(count * 1000d / (now - sampleStart), 1);
                count = 0;
                sampleStart = now;
            }
            int interval = _previewOnly ? 120 : mode is CaptureMode.PrintWindow or CaptureMode.Gdi ? 50 : 33;
            if (_overlayOnly && attempt.Received && blackSince == 0 && attempt.Probe == null)
                interval = Math.Max(interval, _overlayInterval);
            _changed.WaitOne((int)Math.Max(1, interval - (now - start)));
        }
        return true;
    }

    private sealed class CaptureAttempt(GameDevice device, CaptureMode mode, CaptureMode preferred, int retries) : IDisposable
    {
        public CaptureMode Mode = mode;
        public readonly CaptureMode Preferred = preferred;
        public ICapture? Source;
        public ProbeResult? Probe;
        public bool Received;
        public int Retries = retries;
        public long RetryAt = Environment.TickCount64 + CaptureRecovery.DelayMs(retries);

        public void Promote(ICapture source)
        {
            var old = Source;
            device._probeWorker = Task.Run(() =>
            {
                try { old?.Dispose(); }
                catch (Exception error) { Debug.WriteLine(error); }
            });
            Source = source;
            Mode = Preferred;
            Retries = 0;
        }

        // An error releasing the unused channel must not tear down the working one.
        private void Close(ICapture? source, CaptureMode channel)
        {
            try { source?.Dispose(); }
            catch (Exception error) { device.ReportError(channel, error); }
        }

        public void CancelProbe()
        {
            if (Probe is not { } probe) return;
            Probe = null;
            probe.Cancelled = true;
            device._probeWorker = device._probeWorker!.ContinueWith(_ => probe.Dispose(), TaskScheduler.Default);
        }

        public void Dispose()
        {
            CancelProbe();
            Close(Source, Mode);
        }
    }

    // The probe exclusively owns its source until its task completes. A stuck driver
    // cannot block the live fallback or spawn additional probes on a later binding.
    private sealed class ProbeResult(Client client) : IDisposable
    {
        public readonly long Started = Environment.TickCount64;
        public long Finished;
        public volatile bool Cancelled;
        public ICapture? Source;
        public Frame? Image;
        public Exception? Error;
        public bool Black;

        public void Run(GameDevice device, CaptureMode mode)
        {
            try
            {
                using var dpi = new WindowTarget.PhysicalPixels();
                Source ??= Capture.Open(mode, client);
                long first = Image?.CapturedMs ?? -1;
                Image?.Dispose();
                Image = null;
                while (!Cancelled && Environment.TickCount64 - Started < CaptureRecovery.TimeoutMs)
                {
                    if (!WindowTarget.TryMeasure(client.Handle, out var current) || !client.Matches(current)) return;
                    using var frame = Source.Read(current, Interlocked.Increment(ref device._sequence));
                    if (frame?.Content.Width == 0) { Black = true; return; }
                    if (frame != null)
                    {
                        if (first >= 0 && frame.CapturedMs > first) { Image = frame.Retain(); return; }
                        first = frame.CapturedMs;
                    }
                    Thread.Sleep(25);
                }
            }
            catch (Exception error) { Error = error; }
            finally { Finished = Environment.TickCount64; }
        }

        public void Dispose()
        {
            Image?.Dispose();
            try { Source?.Dispose(); }
            catch (Exception error) { Debug.WriteLine(error); }
        }
    }

    private Frame? Probe(Client client, CaptureAttempt attempt, long lastSequence, long lastFrame)
    {
        long now = Environment.TickCount64;
        var preferred = attempt.Preferred;
        if (_input.HeldCount != 0 || now - _input.LastActionMs < 1500)
        {
            if (attempt.Probe != null)
            {
                attempt.CancelProbe();
                attempt.RetryAt = now + CaptureRecovery.DelayMs(attempt.Retries);
            }
            return null;
        }
        if (attempt.Probe is not { } probe)
        {
            if (now < attempt.RetryAt || _probeWorker is { IsCompleted: false }) return null;
            Report("device.captureRetry", preferred);
            var pending = new ProbeResult(client);
            _probeWorker = Task.Run(() => pending.Run(this, preferred));
            attempt.Probe = pending;
            return null;
        }
        bool completed = _probeWorker!.IsCompleted;
        long elapsed = (completed ? probe.Finished : now) - probe.Started;
        if (elapsed >= CaptureRecovery.TimeoutMs) Report("device.captureTimeout", preferred, $" {elapsed} ms");
        else if (!completed) return null;
        else if (probe.Error != null) ReportError(preferred, probe.Error, probe.Source == null);
        else if (probe.Black) Report("device.captureBlack", preferred);
        else if (probe.Image is { } frame && CaptureRecovery.Fresh(frame.Sequence, frame.CapturedMs, lastSequence, lastFrame, now))
        {
            attempt.Promote(probe.Source!);
            attempt.Probe = null;
            return frame;
        }
        else if (probe.Image != null && now - probe.Started < CaptureRecovery.TimeoutMs)
        {
            // A fallback present may have won the race. Keep the warmed source, never rewind the slot.
            _probeWorker = Task.Run(() => probe.Run(this, preferred));
            return null;
        }
        else Report("device.captureStale", preferred);
        attempt.Retries = Math.Min(3, attempt.Retries + 1);
        attempt.RetryAt = now + CaptureRecovery.DelayMs(attempt.Retries);
        attempt.CancelProbe();
        return null;
    }

    private void Publish(DeviceOptions options, Client client, CaptureMode mode, string state,
        double fps = 0, Frame? frame = null, bool keep = false)
    {
        lock (_slot)
        {
            if (_shutdown || !ReferenceEquals(_options, options)) return;
            // The first valid sequence identifies a continuous binding. A dropped
            // source clears it before a new window (even a reused HWND) can be used.
            long captureId = _status.CaptureId;
            if (!keep)
            {
                if (frame is null) captureId = 0;
                else
                {
                    if (captureId == 0) captureId = frame.Sequence;
                    frame.CaptureId = captureId;
                }
                _input.Bind(frame is null ? default : client, captureId);
                _latest?.Dispose();
                _latest = frame?.Retain();
            }
            _status = new(client.Handle, state, mode, client.Width, client.Height,
                client.Handle != 0 && client.Foreground, Fps: fps, CaptureId: captureId);
        }
    }

    private void Exiting(object? sender, EventArgs args) => Dispose();
    private void Unhandled(object sender, UnhandledExceptionEventArgs args) => Dispose();

    public void BeginStopCapture()
    {
        lock (_slot)
        {
            if (_shutdown) return;
            _shutdown = true;
            _changed.Set();
            _latest?.Dispose();
            _latest = null;
            _status = new(State: "device.closed");
        }
    }

    public Task WaitForCaptureAsync()
    {
        // Only the capture thread replaces the probe/retired-source task.
        _worker.Join();
        return _probeWorker ?? Task.CompletedTask;
    }

    public void Dispose()
    {
        BeginStopCapture();
        _input.Dispose(); // joins the release thread before waiting for GPU cleanup
        AppDomain.CurrentDomain.ProcessExit -= Exiting;
        AppDomain.CurrentDomain.UnhandledException -= Unhandled;
        if (_worker != Thread.CurrentThread) _worker.Join(1500);
    }
}
