using System.Buffers;

namespace Apap.Core;

public readonly record struct Pixel(int X, int Y);
public readonly record struct PixelRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public Pixel Center => new(X + Width / 2, Y + Height / 2);
    public bool Contains(Pixel p) => X <= p.X && p.X < Right && Y <= p.Y && p.Y < Bottom;
    public PixelRect Intersect(PixelRect b)
    {
        int left = Math.Max(X, b.X), top = Math.Max(Y, b.Y);
        return new(left, top, Math.Max(0, Math.Min(Right, b.Right) - left), Math.Max(0, Math.Min(Bottom, b.Bottom) - top));
    }
}

public readonly record struct WorldPoint(double X, double Y)
{
    public double DistanceTo(WorldPoint b) => double.Hypot(X - b.X, Y - b.Y);
}

public sealed record TextHit(string Text, PixelRect Bounds, double Score = 1);
public delegate ValueTask<IReadOnlyList<TextHit>> ReadText(Frame frame, PixelRect region, string locale, CancellationToken token);

public enum CaptureMode { Auto, Wgc, Dxgi, Gdi, PrintWindow, Cloud }
public enum InputChannel { SendInput, PostMessage }
/// <summary>
/// Press clicks a mouse button where the cursor already is, without placing it. Key names the button:
/// "right" or "rbutton", "middle" or "mbutton", anything else being the left one.
/// </summary>
public enum InputKind { Tap, Hold, Release, ReleaseAll, Click, Drag, Scroll, Turn, Press }

public sealed record InputSettings(
    InputChannel Keyboard = InputChannel.SendInput,
    InputChannel Click = InputChannel.SendInput,
    InputChannel Drag = InputChannel.SendInput,
    InputChannel Scroll = InputChannel.SendInput,
    InputChannel Turn = InputChannel.SendInput);

public sealed record DeviceOptions(
    long WindowId = 0,
    string ProcessName = "",
    CaptureMode Capture = CaptureMode.Auto,
    InputSettings? Input = null,
    string StopKey = "F10");

public sealed record WindowInfo(long WindowId, string Title, string ProcessName, int Width, int Height);

public sealed record DeviceStatus(
    long WindowId = 0,
    string State = "device.idle",
    CaptureMode Capture = CaptureMode.Auto,
    int Width = 0,
    int Height = 0,
    bool Foreground = false,
    bool HotkeyReady = false,
    double Fps = 0,
    long InputErrors = 0,
    int HeldCount = 0,
    long CaptureId = 0)
{
    public PixelRect? Content { get; init; }
}

public readonly record struct InputAction(
    InputKind Kind,
    string Key = "",
    int DurationMs = 0,
    Pixel From = default,
    Pixel To = default,
    int Value = 0,
    long CaptureId = 0,
    bool ForegroundOnly = false)
{
    // DurationMs covers movement. Hold still after pressing or before releasing a drag.
    public int DragStartHoldMs { get; init; }
    public int DragEndHoldMs { get; init; }
    // Move without pressing again, only after a normally completed click.
    public Pixel? MoveAfterClick { get; init; }
    public const int AfterClickDelayMs = 200;

    public (int Start, int End) DragHolds(int remainingMs)
    {
        if (Kind != InputKind.Drag || remainingMs <= 0) return default;
        int start = Math.Clamp(DragStartHoldMs, 0, remainingMs);
        return (start, Math.Clamp(DragEndHoldMs, 0, remainingMs - start));
    }
}

/// <summary>BGRA8, top down, in physical client pixels. One reference per capture slot or reader.</summary>
public sealed class Frame(
    long windowId, long sequence, long capturedMs, int width, int height, int stride,
    byte[] pixels, PixelRect content, CaptureMode source, bool pooled = true) : IDisposable
{
    private int _references = 1;
    public long CaptureId { get; set; }
    public long WindowId { get; } = windowId;
    public long Sequence { get; } = sequence;
    public long CapturedMs { get; } = capturedMs;
    public int Width { get; } = width;
    public int Height { get; } = height;
    public int Stride { get; } = stride;
    public byte[] Pixels { get; } = pixels;
    public PixelRect Content { get; } = content;
    public CaptureMode Source { get; } = source;

    public Frame? Retain()
    {
        int count = Volatile.Read(ref _references);
        while (count > 0)
        {
            int observed = Interlocked.CompareExchange(ref _references, count + 1, count);
            if (observed == count) return this;
            count = observed;
        }
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) == 0 && pooled)
            ArrayPool<byte>.Shared.Return(Pixels);
    }
}
