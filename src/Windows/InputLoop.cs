using System.Diagnostics;
using System.Runtime.InteropServices;
using Apap.Core;

namespace Apap.Windows;

/// <summary>
/// One producer boundary for the engine and capture loop. All native dispatch, deadlines,
/// hotkey messages and key-ups remain on one thread, including during shutdown.
/// </summary>
internal sealed class InputLoop : IDisposable
{
    private const int HotkeyId = 0x4150;
    private const int ShotKeyId = HotkeyId + 1;
    private const int ExportKeyId = HotkeyId + 2;
    private static readonly uint[] ExportModifiers = [0, 0x0002, 0x0004, 0x0006]; // plain, Ctrl, Shift, Ctrl+Shift
    private const uint ShotKey = 0x77; // F8
    internal const int QuickCaptureKey = 0x7A; // F11
    internal const int AnomalyMarkKey = 0xDC; // Backslash / Pipe (VK_OEM_5)
    private const long AnomalyMarkDebounceMs = 250;
    private const uint HotkeyMessage = 0x312;
    private const int MaxHoldMs = 2000;
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Queue<InputAction> _queue = new();
    private sealed record ManualMove(long Window, uint Pid, int X, int Y, long Sampled,
        Func<bool> Allowed, TaskCompletionSource<bool> Reply);
    private ManualMove? _manual;
    private readonly Thread _thread;
    private readonly Action _emergency;
    private readonly bool _globalHotkeys;
    private readonly Action? _screenshot;
    private readonly Action? _quickCapture;
    private readonly Action? _anomalyMark;
    private volatile bool _shotRegistered;
    public bool ScreenshotKeyReady => _shotRegistered;
    private readonly NativeInput _native = new();
    private bool _closing, _finished;
    private long _owner, _revision, _captureId;
    private long _releasedRevision = -1;
    private Client _target;
    private InputSettings _settings = new();
    private int _configuredStop;
    private (int Key, int Modifiers)[] _shortcuts = [], _activeShortcuts = [];
    private bool[] _shortcutsDown = [];
    private Action<int, long>? _shortcutPressed;

    // Only the worker mutates these. A revision change releases against the OLD
    // window and channel before adopting another target or accepting its actions.
    private readonly Dictionary<int, (long Until, long HardLimit)> _keys = new();
    private MouseHold? _mouse;
    private Client _client;
    private InputSettings _channels = new();
    private int _stopKey = -1;
    private readonly List<int> _exportKeys = new();
    private bool _awaitingExportMessage;
    private bool _down, _quickCaptureDown, _anomalyMarkDown, _foreground;
    private long _lastAnomalyMarkMs;
    private volatile int _heldCount;
    private volatile bool _registered;
    private long _lastActionMs;
    private static long Now => Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;

    public int HeldCount => _heldCount;
    public bool HotkeyReady => _registered;
    public long Errors => _native.Errors;
    public long LastActionMs => Interlocked.Read(ref _lastActionMs);
    internal static bool ShiftDown() => GetAsyncKeyState(0x10) < 0;

    public InputLoop(Action onEmergency, string stopKey, Action? screenshot, Action? quickCapture = null,
        bool globalHotkeys = true, Action? anomalyMark = null)
    {
        _globalHotkeys = globalHotkeys;
        _emergency = onEmergency;
        _screenshot = screenshot;
        _quickCapture = quickCapture;
        _anomalyMark = anomalyMark;
        _configuredStop = NativeInput.Key(stopKey);
        _thread = new Thread(Run) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "APAP input" };
        _thread.Start();
    }

    public void Configure(DeviceOptions options)
    {
        lock (_gate)
        {
            if (_closing) return;
            _settings = options.Input ?? new();
            _configuredStop = NativeInput.Key(options.StopKey);
            _target = default;
            _captureId = 0;
            Invalidate();
        }
    }

    public void ConfigureShortcuts(string[] names, Action<int, long> pressed)
    {
        var keys = names.Select(NativeInput.Shortcut).ToArray();
        lock (_gate)
        {
            if (_closing || _shortcuts.SequenceEqual(keys)) return;
            _shortcuts = keys;
            _shortcutPressed = pressed;
            _signal.Set();
        }
    }

    public void Bind(Client target, long captureId)
    {
        lock (_gate)
        {
            if (_closing || (_captureId == captureId && _target.Matches(target))) return;
            _target = target;
            _captureId = captureId;
            Invalidate();
        }
    }

    public void Claim(long runId)
    {
        lock (_gate)
        {
            if (_closing || runId <= 0 || runId == _owner) return;
            _owner = runId;
            Invalidate();
        }
    }

    public void EmergencyRelease()
    {
        lock (_gate)
        {
            if (_closing) return;
            _owner = 0;
            Invalidate();
        }
    }

    public async Task WaitForReleaseAsync(CancellationToken token)
    {
        long revision = Interlocked.Read(ref _revision);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        while (Interlocked.Read(ref _releasedRevision) < revision)
            await Task.Delay(8, limit.Token).ConfigureAwait(false);
    }

    public void Revoke(long runId)
    {
        lock (_gate)
        {
            if (_closing || runId != _owner) return;
            _owner = 0;
            Invalidate();
        }
    }

    public void Send(long runId, InputAction action)
    {
        lock (_gate)
        {
            if (_closing || runId == 0 || _owner != runId) return;
            if (action.Kind == InputKind.ReleaseAll)
            {
                Invalidate();
                return;
            }
            if (_target.Handle == 0) return;
            // A delayed recognition result from a previous surface must not
            // control the newly bound client. Only releases cross this boundary.
            if (action.Kind != InputKind.Release && (_captureId == 0 || action.CaptureId != _captureId)) return;
            _queue.Enqueue(action);
            _signal.Set();
        }
    }

    // A manual movement never joins the engine queue or takes an input lease.
    public Task<bool> ManualTurn(long window, uint pid, int dx, int dy, long sampled, Func<bool> allowed)
    {
        lock (_gate)
        {
            if (_closing || _owner != 0 || _manual != null || _heldCount != 0 ||
                !MousePolicy.ValidTurn(dx, dy, sampled, Environment.TickCount64)) return Task.FromResult(false);
            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _manual = new(window, pid, dx, dy, sampled, allowed, reply);
            _signal.Set();
            return reply.Task;
        }
    }

    private void Invalidate()
    {
        _manual?.Reply.TrySetResult(false);
        _manual = null;
        _queue.Clear();
        Interlocked.Increment(ref _revision);
        _signal.Set();
    }

    private void Run()
    {
        using var dpi = new WindowTarget.PhysicalPixels();
        long activeRevision = -1;
        nint signal = _signal.SafeWaitHandle.DangerousGetHandle();
        try
        {
            while (true)
            {
                InputAction? next;
                ManualMove? manual;
                bool moved = false;
                long revision;
                Client target;
                InputSettings channels;
                int stop;
                long capture;
                (int Key, int Modifiers)[] shortcuts;
                Action<int, long>? shortcutPressed;
                lock (_gate)
                {
                    if (_closing) return;
                    revision = _revision;
                    target = _target;
                    channels = _settings;
                    stop = _configuredStop;
                    capture = _captureId;
                    shortcuts = _shortcuts;
                    shortcutPressed = _shortcutPressed;
                    next = _queue.TryDequeue(out var action) ? action : null;
                    manual = _manual;
                    _manual = null;
                }

                try
                {
                    if (revision != activeRevision)
                    {
                        ReleaseAll();
                        _client = target;
                        _channels = channels;
                        _foreground = target.Handle != 0 && target.Foreground;
                        if (_globalHotkeys && _stopKey != stop) SetHotkey(stop);
                        activeRevision = revision;
                        Interlocked.Exchange(ref _releasedRevision, revision);
                    }
                    if (_globalHotkeys && StopPressed(out bool export))
                    {
                        EmergencyRelease();
                        ReleaseAll();
                        if (export) _quickCapture!();
                        else _emergency();
                        continue;
                    }

                    if (_globalHotkeys) PollShortcuts(shortcuts, shortcutPressed, target, capture);
                    if (manual != null)
                    {
                        moved = !next.HasValue && _heldCount == 0 &&
                            ChildGameWindow.TryManualTarget(manual.Window, manual.Pid, out var game) &&
                            manual.Allowed() && activeRevision == Interlocked.Read(ref _revision) &&
                            MousePolicy.ValidTurn(manual.X, manual.Y, manual.Sampled, Environment.TickCount64) &&
                            _native.Relative(game, manual.X, manual.Y);
                    }
                    if (_client.Handle != 0 && (_heldCount != 0 || next.HasValue))
                    {
                        if (!CheckTarget(next.HasValue || _mouse is not null))
                        {
                            ReleaseAll();
                            lock (_gate)
                            {
                                if (activeRevision == _revision) Invalidate();
                            }
                            continue;
                        }
                        if (activeRevision != Interlocked.Read(ref _revision)) continue;
                        Advance();
                        if (next is { } packet && activeRevision == Interlocked.Read(ref _revision))
                            Dispatch(packet);
                        _heldCount = _keys.Count + (_mouse is null ? 0 : 1);
                    }
                }
                catch (Exception)
                {
                    // An OS delivery error is diagnostic only. Leave the decision to the next observation.
                    _native.Fault();
                    ReleaseAll();
                }
                finally { manual?.Reply.TrySetResult(moved); }

                if (next.HasValue) continue;
                // Poll stop & F11 quick-capture keys periodically even when RegisterHotKey succeeded, because
                // held modifiers (e.g. Ctrl while descending or Shift/WASD/Space) suppress plain WM_HOTKEY delivery.
                bool poll = _globalHotkeys && (_stopKey != 0 || _quickCapture != null || _anomalyMark != null || shortcuts.Length > 0);
                uint delay = _heldCount > 0 ? 4u : poll ? 16u : uint.MaxValue;
                if (MsgWaitForMultipleObjectsEx(1, ref signal, delay, 0x80, 4) == uint.MaxValue)
                {
                    _native.Fault();
                    _signal.WaitOne(4);
                }
            }
        }
        finally
        {
            ReleaseAll();
            if (_registered) UnregisterHotKey(0, HotkeyId);
            if (_shotRegistered) UnregisterHotKey(0, ShotKeyId);
            foreach (int id in _exportKeys) UnregisterHotKey(0, id);
            _shotRegistered = _registered = false;
            lock (_gate)
            {
                _finished = true;
                _signal.Dispose();
            }
        }
    }

    private bool CheckTarget(bool measure)
    {
        bool active = _client.Foreground;
        if (_foreground && !active) return false;
        _foreground = active;
        // Key expiry must not wait on the compositor for a window rectangle.
        if (!measure) return WindowTarget.IsOriginal(_client.Handle, _client.ProcessId);
        if (!WindowTarget.TryMeasure(_client.Handle, out var current) || !_client.Matches(current)) return false;
        _client = current;
        return true;
    }

    private void SetHotkey(int key)
    {
        if (_registered) UnregisterHotKey(0, HotkeyId);
        if (_shotRegistered) UnregisterHotKey(0, ShotKeyId);
        foreach (int id in _exportKeys) UnregisterHotKey(0, id);
        _exportKeys.Clear();
        _stopKey = key;
        _down = false;
        // VK_F12 is reserved by Windows for the debugger.
        _registered = key is not (0 or 0x7B) && RegisterHotKey(0, HotkeyId, 0x4000 /* no repeat */, (uint)key);
        if (_quickCapture != null)
            for (int i = key == QuickCaptureKey ? 1 : 0; i < ExportModifiers.Length; i++)
                if (RegisterHotKey(0, ExportKeyId + i, 0x4000 | ExportModifiers[i], QuickCaptureKey))
                    _exportKeys.Add(ExportKeyId + i);
        _shotRegistered = _screenshot != null && key != ShotKey &&
            RegisterHotKey(0, ShotKeyId, 0x4000 | 0x0002 | 0x0004, ShotKey); // Ctrl+Shift+F8
    }

    private bool StopPressed(out bool export)
    {
        export = false;
        bool stop = false;
        if (_stopKey != 0)
        {
            // Always sample the physical stop key so F10 works even while Ctrl/Shift/Space/WASD are held.
            bool previous = _down;
            _down = GetAsyncKeyState(_stopKey) < 0;
            stop = _down && !previous;
        }
        bool physicalEdge = false, delivered = false;
        if (_quickCapture != null)
        {
            // F11 must invalidate queued inputs and release held keys exactly like F10.
            bool down = GetAsyncKeyState(QuickCaptureKey) < 0;
            physicalEdge = down && !_quickCaptureDown;
            _quickCaptureDown = down;
            export = physicalEdge;
            stop |= export;
        }
        while (PeekMessageW(out var message, -1, HotkeyMessage, HotkeyMessage, 1))
        {
            long key = (long)message.LParam >> 16;
            if (key == QuickCaptureKey && _quickCapture != null &&
                (_exportKeys.Contains((int)message.WParam) || (message.WParam == HotkeyId && _stopKey == QuickCaptureKey)))
            {
                // MOD_NOREPEAT reports a second press even if polling missed the release.
                if (!_awaitingExportMessage) export = delivered = true;
                _awaitingExportMessage = false;
                stop |= export;
            }
            else if (message.WParam == HotkeyId && key == _stopKey) stop = true;
            if (message.WParam == ShotKeyId && _shotRegistered && !stop) _screenshot?.Invoke();
        }
        if (!_quickCaptureDown || delivered) _awaitingExportMessage = false;
        else if (physicalEdge) _awaitingExportMessage = true;
        if (_anomalyMark != null && _stopKey != AnomalyMarkKey)
        {
            // Sample physical VK_OEM_5 (\ |) independently of held modifiers or IME mode without interrupting execution.
            bool prevMark = _anomalyMarkDown;
            _anomalyMarkDown = GetAsyncKeyState(AnomalyMarkKey) < 0;
            if (_anomalyMarkDown && !prevMark && !stop)
            {
                long now = Now;
                if (now - _lastAnomalyMarkMs >= AnomalyMarkDebounceMs)
                {
                    _lastAnomalyMarkMs = now;
                    _anomalyMark.Invoke();
                }
            }
        }
        return stop;
    }

    private void PollShortcuts((int Key, int Modifiers)[] shortcuts, Action<int, long>? pressed, Client target, long capture)
    {
        if (!ReferenceEquals(_activeShortcuts, shortcuts))
        {
            _activeShortcuts = shortcuts;
            _shortcutsDown = shortcuts.Select(k => GetAsyncKeyState(k.Key) < 0).ToArray();
        }
        if (shortcuts.Length == 0) return;
        int modifiers = (GetAsyncKeyState(0x12) < 0 ? 1 : 0) | (GetAsyncKeyState(0x11) < 0 ? 2 : 0) |
            (GetAsyncKeyState(0x10) < 0 ? 4 : 0) | (GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0 ? 8 : 0);
        for (int i = 0; i < shortcuts.Length; i++)
        {
            var key = shortcuts[i];
            bool down = GetAsyncKeyState(key.Key) < 0;
            bool fire = down && !_shortcutsDown[i] && modifiers == key.Modifiers;
            _shortcutsDown[i] = down;
            // The overlay toggle can start capture. Its handler checks the configured game on demand.
            if (fire && (target.Handle == 0 ? i == 0 : target.Foreground)) pressed?.Invoke(i, capture);
        }
    }

    private void Dispatch(InputAction action)
    {
        InputChannel channel = action.Kind switch
        {
            InputKind.Click => _channels.Click,
            InputKind.Drag => _channels.Drag,
            InputKind.Scroll => _channels.Scroll,
            InputKind.Turn => _channels.Turn,
            InputKind.Press => _channels.Click,
            _ => _channels.Keyboard
        };
        if ((action.ForegroundOnly || channel != InputChannel.PostMessage) && !_foreground && action.Kind != InputKind.Release) return;
        // A press does not place the cursor. Its messages still carry a position: the centre of the window.
        var start = action.Kind == InputKind.Press ? _client.Clamp(new Pixel(_client.Width / 2, _client.Height / 2)) : _client.Clamp(action.From);
        Interlocked.Exchange(ref _lastActionMs, Environment.TickCount64);
        switch (action.Kind)
        {
            case InputKind.Release:
                ReleaseKey(NativeInput.Key(action.Key));
                break;
            case InputKind.Hold:
            case InputKind.Tap:
                int key = NativeInput.Key(action.Key);
                if (key == 0) { _native.Fault(); break; }
                if (action.Kind == InputKind.Tap) ReleaseKey(key);
                int duration = Duration(action, action.Kind == InputKind.Tap ? 45 : 300);
                long now = Now;
                bool held = _keys.TryGetValue(key, out var timed);
                long limit = action.Kind == InputKind.Hold ? now + MaxHoldMs : (held ? timed.HardLimit : now + MaxHoldMs);
                _keys[key] = (Math.Min(limit, now + duration), limit);
                if (!held) _native.Keyboard(_client, channel, key, false);
                break;
            case InputKind.Click:
            case InputKind.Drag:
            case InputKind.Press:
                ReleasePointer();
                bool drag = action.Kind == InputKind.Drag, press = action.Kind == InputKind.Press;
                var end = drag ? _client.Clamp(action.To) : start;
                var button = action.Key?.ToLowerInvariant() switch
                {
                    "middle" or "mbutton" => PointerButton.Middle,
                    "right" or "rbutton" => PointerButton.Right,
                    _ => PointerButton.Left
                };
                var ms = Duration(action, drag ? 280 : press ? 55 : 80);
                // Move cursor first and let game UI process hover before pressing mouse down,
                // preventing clicks from firing at the previous/stale cursor coordinate or mid-hover.
                // A press acts where the cursor already is, so it neither moves nor waits.
                int hoverMs = drag ? 45 : 90;
                if (button == PointerButton.Middle || press) hoverMs = 0;
                else _native.Move(_client, channel, start);
                _mouse = new MouseHold(channel, button, press, start, end, Now + hoverMs, ms,
                    action.DragHolds(MaxHoldMs - ms), action.Kind == InputKind.Click ? action.MoveAfterClick : null);
                break;
            case InputKind.Scroll:
                _native.Scroll(_client, channel, start, action.Value);
                break;
            case InputKind.Turn:
                _native.Turn(_client, channel, action.Value);
                break;
        }
    }

    private static int Duration(InputAction action, int fallback) =>
        Math.Clamp(action.DurationMs <= 0 ? fallback : action.DurationMs, 1, MaxHoldMs);

    private void Advance()
    {
        long now = Now;
        foreach (var (key, expires) in _keys)
            if (now >= expires.Until) ReleaseKey(key); // Dictionary supports removal during enumeration.

        if (_mouse is not { } button) return;
        if (button.MoveAt is long moveAt)
        {
            if (now < moveAt) return;
            _mouse = null;
            if (button.MoveAfterClick is { } point && (_foreground || button.Channel == InputChannel.PostMessage))
                _native.Move(_client, button.Channel, _client.Clamp(point));
            return;
        }
        if (button.PressedAt is not long pressedAt)
        {
            if (now < button.PressAt) return;
            // Keep existing gestures on their scheduled timeline. Long presses start at button down.
            button.PressedAt = button.Holds.Start > 0 ? now : button.PressAt;
            if (button.Button != PointerButton.Middle && !button.Still) _native.Move(_client, button.Channel, button.Start);
            _native.Button(_client, button.Channel, button.Start, button.Button, false);
            return;
        }
        double t = Math.Clamp((double)(now - pressedAt - button.Holds.Start) / button.Duration, 0, 1);
        var position = new Pixel(
            button.Start.X + (int)Math.Round((button.End.X - button.Start.X) * t),
            button.Start.Y + (int)Math.Round((button.End.Y - button.Start.Y) * t));
        if (button.Position != position)
        {
            _native.Move(_client, button.Channel, position, (uint)button.Button);
            button.Position = position;
        }
        if (t < 1) return;
        button.ReleaseAt ??= Math.Min(now + button.Holds.End, pressedAt + MaxHoldMs);
        if (now < button.ReleaseAt) return;
        ReleasePointer();
        // Let the game process mouse-up at the button before moving away. A new
        // gesture, focus loss or cancellation discards the pending move.
        if (button.MoveAfterClick != null)
        {
            button.PressedAt = null;
            button.MoveAt = Now + InputAction.AfterClickDelayMs;
            _mouse = button;
        }
    }

    private void ReleaseKey(int key)
    {
        if (!_keys.Remove(key)) return;
        try { _native.Keyboard(_client, _channels.Keyboard, key, true); }
        catch (Exception) { _native.Fault(); }
    }

    private void ReleasePointer()
    {
        if (_mouse is not { } button) return;
        _mouse = null;
        if (button.PressedAt == null) return;
        try { _native.Button(_client, button.Channel, button.Position, button.Button, true); }
        catch (Exception) { _native.Fault(); }
    }

    private void ReleaseAll()
    {
        foreach (var key in _keys.Keys) ReleaseKey(key);
        ReleasePointer();
        _native.ResetPointer();
        _heldCount = 0;
    }

    internal void BeginStop()
    {
        lock (_gate)
        {
            if (_finished) return;
            _closing = true;
            _owner = 0;
            Invalidate();
        }
    }

    public void Dispose()
    {
        BeginStop();
        if (Thread.CurrentThread != _thread) _thread.Join();
    }

    // Still marks a press: the cursor is neither placed nor dragged, only the button changes.
    private sealed class MouseHold(InputChannel channel, PointerButton button, bool still, Pixel start, Pixel end,
        long pressAt, int duration, (int Start, int End) holds, Pixel? moveAfterClick)
    {
        public readonly InputChannel Channel = channel;
        public readonly PointerButton Button = button;
        public readonly bool Still = still;
        public readonly Pixel Start = start;
        public readonly Pixel End = end;
        public readonly long PressAt = pressAt;
        public readonly int Duration = duration;
        public readonly (int Start, int End) Holds = holds;
        public readonly Pixel? MoveAfterClick = moveAfterClick;
        public long? PressedAt;
        public long? ReleaseAt;
        public long? MoveAt;
        public Pixel Position = start;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Hwnd;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public WindowTarget.Point Point;
        public uint Private;
    }

    [DllImport("user32")] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int vk);
    [DllImport("user32")] private static extern bool PeekMessageW(out Message msg, nint hwnd, uint first, uint last, uint flags);
    [DllImport("user32")] private static extern uint MsgWaitForMultipleObjectsEx(
        uint count, ref nint handles, uint milliseconds, uint wakeMask, uint flags);
}
