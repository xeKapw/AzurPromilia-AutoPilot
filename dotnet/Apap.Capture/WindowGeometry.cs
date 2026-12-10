using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Apap.Capture;

[SupportedOSPlatform("windows")]
internal readonly record struct WindowGeometry(nint Handle, uint ProcessId, int Width, int Height,
    int CropX, int CropY, int SurfaceWidth, int SurfaceHeight, int ScreenX, int ScreenY)
{
    public static WindowGeometry Read(nint hwnd)
    {
        var pid = CheckWindow(hwnd);
        var previous = Native.SetThreadDpiAwarenessContext(-4);
        if (previous == 0)
            throw new CaptureException(CaptureStatus.HostError, "Could not use physical screen pixels on the capture thread.");

        try
        {
            if (Native.DwmGetWindowAttribute(hwnd, 9, out var bounds, Marshal.SizeOf<Rect>()) != 0
                || !Native.GetClientRect(hwnd, out var rect))
                throw new CaptureException(CaptureStatus.WindowUnavailable, "Could not read the target client area.");

            var origin = new Point { X = rect.Left, Y = rect.Top };
            if (!Native.ClientToScreen(hwnd, ref origin))
                throw new CaptureException(CaptureStatus.WindowUnavailable, "Could not locate the target client area on screen.");

            var client = new WindowGeometry(hwnd, pid, rect.Right - rect.Left, rect.Bottom - rect.Top,
                origin.X - bounds.Left, origin.Y - bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
                origin.X, origin.Y);
            if (client.Width <= 0 || client.Height <= 0 || client.CropX < 0 || client.CropY < 0
                || (long)client.CropX + client.Width > client.SurfaceWidth
                || (long)client.CropY + client.Height > client.SurfaceHeight
                || (long)client.SurfaceWidth * client.SurfaceHeight > 32_000_000)
                throw new CaptureException(CaptureStatus.GeometryChanged, "The target client area is outside the supported capture bounds.");

            return client;
        }
        finally
        {
            Native.SetThreadDpiAwarenessContext(previous);
        }
    }

    public void RequireSame(WindowGeometry current)
    {
        if (current.ProcessId != ProcessId || current.Handle != Handle)
            throw new CaptureException(CaptureStatus.WindowUnavailable, "The target window owner changed.");
        if (this != current)
            throw new CaptureException(CaptureStatus.GeometryChanged, "The target window moved or its client area changed.");
    }

    private static uint CheckWindow(nint hwnd)
    {
        if (hwnd == 0 || !Native.IsWindow(hwnd) || Native.IsIconic(hwnd)
            || Native.GetWindowThreadProcessId(hwnd, out var pid) == 0)
            throw new CaptureException(CaptureStatus.WindowUnavailable, "The target window is unavailable or minimized.");

        if (!Native.ProcessIdToSessionId(pid, out var targetSession)
            || !Native.ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSession)
            || targetSession != currentSession)
            throw new CaptureException(CaptureStatus.WindowUnavailable, "Run the capture probe in the target window's Windows session.");

        return pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    private static class Native
    {
        [DllImport("user32.dll")] public static extern bool IsWindow(nint hwnd);
        [DllImport("user32.dll")] public static extern bool IsIconic(nint hwnd);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
        [DllImport("user32.dll")] public static extern nint SetThreadDpiAwarenessContext(nint context);
        [DllImport("user32.dll")] public static extern bool GetClientRect(nint hwnd, out Rect rect);
        [DllImport("user32.dll")] public static extern bool ClientToScreen(nint hwnd, ref Point point);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect bounds, int size);
        [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    }
}
