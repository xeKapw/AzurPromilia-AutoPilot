using System.Runtime.Versioning;

namespace Apap.Input;

/// <summary>Injects acknowledged movement input into the Windows input stream for one foreground window.</summary>
/// <remarks>
/// A receipt reports insertion by Windows. Foreground checks and SendInput are separate Windows calls,
/// and a receipt does not prove the target window consumed the event.
/// </remarks>
public sealed class WindowsMovementTransport : IMovementInputTransport
{
    private const int MaximumRelativeDelta = 2000;
    private static readonly Dictionary<MovementKey, int> VirtualKeys = new()
    {
        [MovementKey.W] = 0x57,
        [MovementKey.A] = 0x41,
        [MovementKey.S] = 0x53,
        [MovementKey.D] = 0x44,
        [MovementKey.Space] = 0x20,
        [MovementKey.Ctrl] = 0x11,
        [MovementKey.Shift] = 0x10,
    };

    private readonly nint _targetWindow;
    private readonly (uint ProcessId, uint ThreadId) _targetOwner;
    private readonly IWindowsMovementNative _native;
    private readonly Lock _sync = new();
    private readonly Dictionary<MovementKey, OwnedKey> _ownedKeys = [];

    [SupportedOSPlatform("windows")]
    public WindowsMovementTransport(nint targetWindow) : this(targetWindow, new WindowsMovementNative()) { }

    internal WindowsMovementTransport(nint targetWindow, IWindowsMovementNative native)
    {
        _targetWindow = targetWindow;
        _native = native;
        _targetOwner = targetWindow == 0 ? default : native.GetWindowOwner(targetWindow);
    }

    /// <summary>Reports whether the original visible window is foreground and no unowned movement key is down.</summary>
    public bool CanSend
    {
        get
        {
            lock (_sync)
                return CanSendInput();
        }
    }

    public bool TrySend(MovementKey key, bool down)
    {
        if (!VirtualKeys.TryGetValue(key, out var virtualKey))
            return false;

        lock (_sync)
        {
            if (!down)
                return Release(key);
            if (_ownedKeys.TryGetValue(key, out var owned))
                return owned.Confirmed && CanSendInput();

            var scanCode = _native.MapScanCode(virtualKey);
            if (scanCode == 0 || !CanSendInput())
                return false;

            // Record ownership before entering Windows so an interrupted call can still be cleaned up.
            _ownedKeys.Add(key, new(scanCode, Confirmed: false));
            var input = WindowsInput.Key(scanCode, down: true);
            var sent = _native.Send(ref input);
            if (sent == 1)
            {
                _ownedKeys[key] = new(scanCode, Confirmed: true);
                return true;
            }
            // One INPUT was requested. A zero receipt confirms it was never inserted.
            if (sent == 0)
                _ownedKeys.Remove(key);
            return false;
        }
    }

    /// <summary>Sends one nonzero relative move of at most 2000 units per axis.</summary>
    public bool TryMoveRelative(int dx, int dy)
    {
        if (dx is < -MaximumRelativeDelta or > MaximumRelativeDelta
            || dy is < -MaximumRelativeDelta or > MaximumRelativeDelta
            || (dx == 0 && dy == 0))
            return false;

        lock (_sync)
        {
            var input = WindowsInput.RelativeMove(dx, dy);
            return CanSendInput() && _native.Send(ref input) == 1;
        }
    }

    private bool Release(MovementKey key)
    {
        if (!_ownedKeys.TryGetValue(key, out var owned))
            return true;

        // The synthetic down belongs to this adapter even if focus changed or Windows still reports it down.
        var input = WindowsInput.Key(owned.ScanCode, down: false);
        if (_native.Send(ref input) != 1)
            return false;
        _ownedKeys.Remove(key);
        return true;
    }

    private bool CanSendInput()
    {
        if (_targetOwner.ProcessId == 0 || _targetOwner.ThreadId == 0
            || _native.ForegroundWindow != _targetWindow
            || !_native.IsVisible(_targetWindow) || _native.IsMinimized(_targetWindow))
            return false;

        foreach (var (key, virtualKey) in VirtualKeys)
            if (!_ownedKeys.ContainsKey(key) && _native.IsKeyDown(virtualKey))
                return false;

        return _native.GetWindowOwner(_targetWindow) == _targetOwner
            && _native.ForegroundWindow == _targetWindow;
    }

    private readonly record struct OwnedKey(ushort ScanCode, bool Confirmed);
}
