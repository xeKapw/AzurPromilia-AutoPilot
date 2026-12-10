using System.IO.MemoryMappedFiles;

namespace Apap.Capture;

public enum CaptureStatus
{
    Starting = 0,
    Running = 1,
    GeometryChanged = 2,
    WindowUnavailable = 3,
    HostError = 4,
}

public sealed class CaptureException(CaptureStatus status, string message) : IOException(message)
{
    public CaptureStatus Status { get; } = status;
}

/// <summary>A BGR frame with the host's QPC publication timestamp and, when provided, its WGC source time.</summary>
public sealed record CapturedFrame(ulong Sequence, long PublishedTicks, ReadOnlyMemory<byte> Bgr)
{
    public long? SourceQpcTicks { get; init; }
}

internal readonly record struct FrameHeader(ulong Sequence, long PublishedTicks, int Slot, int Width, int Height,
    CaptureStatus Status, long Frequency, ulong PublishedSequence, long SourceTime100ns = 0);

internal interface IFrameMemory
{
    FrameHeader ReadHeader();
    int CopyPixels(long offset, byte[] target);
}

internal sealed class FrameMailbox(IFrameMemory memory, int width, int height)
{
    // Keep these offsets in sync with native/ApapCaptureHost/Program.cs.
    private const int HeaderSize = 64;
    private readonly int _frameBytes = checked(width * height * 3);
    private ulong _lastSequence;
    private long _lastPublishedTicks;
    private long? _lastSourceTicks;

    public FrameMailbox(MemoryMappedViewAccessor view, int width, int height) : this(new MappedFrameMemory(view), width, height) { }

    public static long Capacity(int width, int height) => checked(HeaderSize + 2L * width * height * 3);

    public CapturedFrame? TryRead(long now, long frequency)
    {
        var header = memory.ReadHeader();
        ThrowIfTerminal(header.Status);
        if (header.Status != CaptureStatus.Running || header.Sequence <= _lastSequence
            || header.PublishedSequence != header.Sequence
            || header.Slot != (int)((header.Sequence - 1) & 1)
            || header.Width != width || header.Height != height
            || header.Frequency != frequency || frequency <= 0
            || header.PublishedTicks <= _lastPublishedTicks)
            return null;

        var age = (now - (double)header.PublishedTicks) / frequency;
        if (age is < -0.05 or > 0.5)
            return null;

        long? sourceTicks = null;
        if (header.SourceTime100ns > 0)
        {
            var converted = (Int128)header.SourceTime100ns * frequency / TimeSpan.TicksPerSecond;
            if (converted <= 0 || converted > header.PublishedTicks || converted <= _lastSourceTicks)
                return null;

            sourceTicks = (long)converted;
            if ((now - (double)sourceTicks.Value) / frequency > 0.5)
                return null;
        }
        else if (header.SourceTime100ns < 0 || _lastSourceTicks is not null)
            return null;

        var pixels = GC.AllocateUninitializedArray<byte>(_frameBytes);
        if (memory.CopyPixels(HeaderSize + header.Slot * (long)_frameBytes, pixels) != pixels.Length)
            return null;

        var afterCopy = memory.ReadHeader();
        ThrowIfTerminal(afterCopy.Status);
        if (header != afterCopy)
            return null;

        _lastSequence = header.Sequence;
        _lastPublishedTicks = header.PublishedTicks;
        _lastSourceTicks = sourceTicks;
        return new CapturedFrame(header.Sequence, header.PublishedTicks, pixels) { SourceQpcTicks = sourceTicks };
    }

    private sealed class MappedFrameMemory(MemoryMappedViewAccessor view) : IFrameMemory
    {
        public FrameHeader ReadHeader() => new(view.ReadUInt64(0), view.ReadInt64(8), view.ReadInt32(16),
            view.ReadInt32(20), view.ReadInt32(24), (CaptureStatus)view.ReadInt32(28), view.ReadInt64(32),
            view.ReadUInt64(40), view.ReadInt64(56));

        public int CopyPixels(long offset, byte[] target) => view.ReadArray(offset, target, 0, target.Length);
    }

    private static void ThrowIfTerminal(CaptureStatus status)
    {
        if (status is CaptureStatus.Starting or CaptureStatus.Running)
            return;

        throw new CaptureException(status, status switch
        {
            CaptureStatus.GeometryChanged => "The game window size or capture geometry changed.",
            CaptureStatus.WindowUnavailable => "The target window closed or was minimized.",
            _ => "The capture host reported an error.",
        });
    }
}
