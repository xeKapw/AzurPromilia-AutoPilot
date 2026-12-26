using System.Runtime.InteropServices;

namespace Apap.Windows;

public static class CloudViewNative
{
    const uint NoMove = 0x0002, NoSize = 0x0001, NoActivate = 0x0010;

    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] private static extern bool EnableWindow(nint window, bool enable);

    public static void SetInteractive(nint window, bool enabled)
    {
        if (IsWindowEnabled(window) != enabled) EnableWindow(window, enabled);
        if (IsWindowEnabled(window) != enabled) throw new Apap.Core.DataError("cloud.viewFailed");
    }

    // Bring a child/owned window to the top of its sibling z-order without moving, sizing or activating it.
    public static void Raise(nint window) => SetWindowPos(window, 0, 0, 0, 0, 0, NoMove | NoSize | NoActivate);
}