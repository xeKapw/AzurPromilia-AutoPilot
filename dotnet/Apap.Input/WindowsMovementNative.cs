using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Apap.Input;

internal interface IWindowsMovementNative
{
    nint ForegroundWindow { get; }
    (uint ProcessId, uint ThreadId) GetWindowOwner(nint window);
    bool IsVisible(nint window);
    bool IsMinimized(nint window);
    bool IsKeyDown(int virtualKey);
    ushort MapScanCode(int virtualKey);
    uint Send(ref WindowsInput input);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsMovementNative : IWindowsMovementNative
{
    private const uint VirtualKeyToScanCode = 0;
    private static readonly int InputSize = Marshal.SizeOf<WindowsInput>();

    public nint ForegroundWindow => Native.GetForegroundWindow();

    public (uint ProcessId, uint ThreadId) GetWindowOwner(nint window)
    {
        var threadId = Native.GetWindowThreadProcessId(window, out var processId);
        return (processId, threadId);
    }

    public bool IsVisible(nint window) => Native.IsWindowVisible(window);
    public bool IsMinimized(nint window) => Native.IsIconic(window);
    public bool IsKeyDown(int virtualKey) => (Native.GetAsyncKeyState(virtualKey) & 0x8000) != 0;
    public ushort MapScanCode(int virtualKey) => (ushort)Native.MapVirtualKeyW((uint)virtualKey, VirtualKeyToScanCode);
    public uint Send(ref WindowsInput input) => Native.SendInput(1, ref input, InputSize);

    private static class Native
    {
        [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint window, out uint processId);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint window);
        [DllImport("user32.dll")] public static extern bool IsIconic(nint window);
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int virtualKey);
        [DllImport("user32.dll", ExactSpelling = true)] public static extern uint MapVirtualKeyW(uint code, uint mapType);
        [DllImport("user32.dll")] public static extern uint SendInput(uint count, ref WindowsInput input, int inputSize);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct WindowsInput
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseMove = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint KeyScanCode = 0x0008;

    public uint Type;
    public WindowsInputData Data;

    public static WindowsInput Key(ushort scanCode, bool down) => new()
    {
        Type = InputKeyboard,
        Data = new()
        {
            Keyboard = new() { ScanCode = scanCode, Flags = KeyScanCode | (down ? 0 : KeyUp) },
        },
    };

    public static WindowsInput RelativeMove(int dx, int dy) => new()
    {
        Type = InputMouse,
        Data = new()
        {
            Mouse = new() { X = dx, Y = dy, Flags = MouseMove },
        },
    };
}

[StructLayout(LayoutKind.Explicit)]
internal struct WindowsInputData
{
    [FieldOffset(0)] public WindowsMouseInput Mouse;
    [FieldOffset(0)] public WindowsKeyboardInput Keyboard;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WindowsMouseInput
{
    public int X, Y;
    public uint MouseData, Flags, Time;
    public nuint ExtraInfo;
}

[StructLayout(LayoutKind.Sequential)]
internal struct WindowsKeyboardInput
{
    public ushort VirtualKey, ScanCode;
    public uint Flags, Time;
    public nuint ExtraInfo;
}
