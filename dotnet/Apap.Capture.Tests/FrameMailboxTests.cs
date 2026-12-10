using System.IO.MemoryMappedFiles;

namespace Apap.Capture.Tests;

public sealed class FrameMailboxTests
{
    [Fact]
    public void CopiesThePublishedSlotAndRejectsDuplicateSequences()
    {
        using var mapping = MemoryMappedFile.CreateNew(null, 76);
        using var view = mapping.CreateViewAccessor();
        var reader = new FrameMailbox(view, 1, 2);
        Publish(view, 1, 0);
        var first = Assert.IsType<CapturedFrame>(reader.TryRead(1_001, 1_000));

        Assert.Equal(1UL, first.Sequence);
        Assert.Equal(1_000, first.PublishedTicks);
        Assert.Null(first.SourceQpcTicks);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, first.Bgr.ToArray());
        Assert.Null(reader.TryRead(1_001, 1_000));

        Publish(view, 2, 1);
        view.Write(8, 1_000L);
        Assert.Null(reader.TryRead(1_001, 1_000));
        Publish(view, 2, 1);
        var second = Assert.IsType<CapturedFrame>(reader.TryRead(1_001, 1_000));
        Assert.Equal(new byte[] { 2, 2, 3, 4, 5, 6 }, second.Bgr.ToArray());
        Assert.Equal(1, first.Bgr.Span[0]);
    }

    [Fact]
    public void UsesSourceTimeToRejectLateCaptureEvenWhenPublicationIsFresh()
    {
        using var mapping = MemoryMappedFile.CreateNew(null, 76);
        using var view = mapping.CreateViewAccessor();
        var reader = new FrameMailbox(view, 1, 2);

        Publish(view, 1, 0);
        view.Write(56, 4_000_000L);
        Assert.Null(reader.TryRead(1_001, 1_000));
        view.Write(56, 9_500_000L);
        var fresh = Assert.IsType<CapturedFrame>(reader.TryRead(1_001, 1_000));
        Assert.Equal(950L, fresh.SourceQpcTicks);

        Publish(view, 2, 1);
        Assert.Null(reader.TryRead(1_002, 1_000));
    }

    [Theory]
    [InlineData(1_601, 1_000)]
    [InlineData(930, 1_000)]
    [InlineData(1_001, 10_000)]
    public void RejectsStaleFutureOrIncompatibleClockData(long now, long frequency)
    {
        using var mapping = MemoryMappedFile.CreateNew(null, 76);
        using var view = mapping.CreateViewAccessor();
        var reader = new FrameMailbox(view, 1, 2);
        Publish(view, 1, 0);

        Assert.Null(reader.TryRead(now, frequency));
    }

    [Fact]
    public void RejectsUnpublishedAndInvalidHeaders()
    {
        using var mapping = MemoryMappedFile.CreateNew(null, 76);
        using var view = mapping.CreateViewAccessor();
        var reader = new FrameMailbox(view, 1, 2);
        Assert.Null(reader.TryRead(1_001, 1_000));

        Publish(view, 1, 0);
        view.Write(40, 2UL);
        Assert.Null(reader.TryRead(1_001, 1_000));
        Publish(view, 1, 1);
        Assert.Null(reader.TryRead(1_001, 1_000));
        Publish(view, 1, 0);
        view.Write(20, 8);
        Assert.Null(reader.TryRead(1_001, 1_000));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ReportsTerminalHostStates(int status)
    {
        using var mapping = MemoryMappedFile.CreateNew(null, 76);
        using var view = mapping.CreateViewAccessor();
        var reader = new FrameMailbox(view, 1, 2);
        Publish(view, 1, 0);
        view.Write(28, status);

        Assert.Equal(status, (int)Assert.Throws<CaptureException>(() => reader.TryRead(1_001, 1_000)).Status);
    }

    [Fact]
    public void TreatsAHeaderChangeDuringCopyAsAnUnstableFrame()
    {
        var first = new FrameHeader(1, 1_000, 0, 1, 2, CaptureStatus.Running, 1_000, 1);
        var next = first with { Sequence = 2, Slot = 1, PublishedSequence = 2, PublishedTicks = 1_001 };
        var memory = new AdvancingMemory(first, next);
        var reader = new FrameMailbox(memory, 1, 2);

        Assert.Null(reader.TryRead(1_002, 1_000));
        var frame = Assert.IsType<CapturedFrame>(reader.TryRead(1_002, 1_000));
        Assert.Equal(2UL, frame.Sequence);
        Assert.Equal(1_001, frame.PublishedTicks);
    }

    private sealed class AdvancingMemory(FrameHeader initial, FrameHeader next) : IFrameMemory
    {
        private FrameHeader _header = initial;

        public FrameHeader ReadHeader() => _header;

        public int CopyPixels(long offset, byte[] target)
        {
            Array.Fill(target, (byte)_header.Sequence);
            _header = next;
            return target.Length;
        }
    }

    private static void Publish(MemoryMappedViewAccessor view, ulong sequence, int slot)
    {
        view.WriteArray(64 + slot * 6, new byte[] { (byte)sequence, 2, 3, 4, 5, 6 }, 0, 6);
        view.Write(8, 999L + (long)sequence);
        view.Write(16, slot);
        view.Write(20, 1);
        view.Write(24, 2);
        view.Write(28, 1);
        view.Write(32, 1_000L);
        view.Write(40, sequence);
        view.Write(0, sequence);
    }
}
