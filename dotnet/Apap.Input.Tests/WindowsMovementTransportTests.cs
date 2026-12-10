using System.Runtime.InteropServices;

namespace Apap.Input.Tests;

public sealed class WindowsMovementTransportTests
{
    private const int TargetWindow = 1;

    [Theory]
    [InlineData("focus")]
    [InlineData("owner")]
    [InlineData("hidden")]
    [InlineData("minimized")]
    public void LostWindowGateRejectsNewInputButAllowsOwnedRelease(string change)
    {
        var native = new FakeWindowsInput();
        var transport = new WindowsMovementTransport(TargetWindow, native);
        Assert.True(transport.TrySend(MovementKey.W, down: true));

        switch (change)
        {
            case "focus": native.ForegroundWindow = 2; break;
            case "owner": native.WindowOwner = (101, 200); break;
            case "hidden": native.Visible = false; break;
            case "minimized": native.Minimized = true; break;
        }

        Assert.False(transport.CanSend);
        Assert.False(transport.TrySend(MovementKey.Space, down: true));
        Assert.False(transport.TryMoveRelative(24, -7));
        Assert.True(transport.TrySend(MovementKey.Space, down: false));
        Assert.True(transport.TrySend(MovementKey.W, down: false));
        Assert.True(transport.TrySend(MovementKey.W, down: false));
        Assert.Collection(native.Events,
            input => AssertKeyboard(input, 0x11, 0x0008),
            input => AssertKeyboard(input, 0x11, 0x000A));
    }

    [Fact]
    public void InvalidInitialWindowCannotBecomeAnInputTarget()
    {
        var native = new FakeWindowsInput { WindowOwner = default };
        var transport = new WindowsMovementTransport(TargetWindow, native);
        native.WindowOwner = (100, 200);

        Assert.False(transport.CanSend);
        Assert.False(transport.TrySend(MovementKey.W, down: true));
        Assert.Empty(native.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ForegroundIsRecheckedAfterReadingKeyStates(bool moveMouse)
    {
        var native = new FakeWindowsInput();
        var transport = new WindowsMovementTransport(TargetWindow, native);
        native.WhenReadingKeyState = () => native.ForegroundWindow = 2;

        var sent = moveMouse
            ? transport.TryMoveRelative(24, -7)
            : transport.TrySend(MovementKey.W, down: true);

        Assert.False(sent);
        Assert.Empty(native.Events);
    }

    [Theory]
    [InlineData(MovementKey.W, 0x11)]
    [InlineData(MovementKey.A, 0x1E)]
    [InlineData(MovementKey.S, 0x1F)]
    [InlineData(MovementKey.D, 0x20)]
    [InlineData(MovementKey.Space, 0x39)]
    [InlineData(MovementKey.Ctrl, 0x1D)]
    [InlineData(MovementKey.Shift, 0x2A)]
    public void MovementKeysUseTheWindowsScanCodeForDownAndUp(MovementKey key, ushort scanCode)
    {
        var native = new FakeWindowsInput();
        var transport = new WindowsMovementTransport(TargetWindow, native);

        Assert.True(transport.TrySend(key, down: true));
        Assert.True(transport.TrySend(key, down: false));
        Assert.Collection(native.Events,
            input => AssertKeyboard(input, scanCode, 0x0008),
            input => AssertKeyboard(input, scanCode, 0x000A));
    }

    [Fact]
    public void DeniedInitialPhysicalKeyDoesNotAcquireOwnershipOrSendAnUp()
    {
        var native = new FakeWindowsInput();
        native.PressedVirtualKeys.Add(0x57);
        var transport = new WindowsMovementTransport(TargetWindow, native);
        var owner = new MovementInput(transport, TimeSpan.FromMinutes(1));
        var start = TimeProvider.System.GetTimestamp();
        var lease = Assert.IsType<MovementLease>(owner.TryBegin(long.MaxValue, start));

        Assert.False(transport.CanSend);
        Assert.False(owner.TryPress(lease, MovementKey.W));
        Assert.True(owner.AllKeysReleased);
        Assert.Empty(native.Events);

        native.PressedVirtualKeys.Clear();
        Assert.True(transport.CanSend);
        Assert.True(transport.TrySend(MovementKey.W, down: true));
        Assert.Single(native.Events);
    }

    [Fact]
    public void OwnedKeyReportedDownByWindowsDoesNotBlockOwnGateOrCleanup()
    {
        var native = new FakeWindowsInput();
        var transport = new WindowsMovementTransport(TargetWindow, native);
        Assert.True(transport.TrySend(MovementKey.W, down: true));
        native.PressedVirtualKeys.Add(0x57);

        Assert.True(transport.CanSend);
        native.ForegroundWindow = 2;
        Assert.True(transport.TrySend(MovementKey.W, down: false));
        Assert.Collection(native.Events,
            input => AssertKeyboard(input, 0x11, 0x0008),
            input => AssertKeyboard(input, 0x11, 0x000A));
    }

    [Fact]
    public void RejectedDownFromWindowsNeedsNoSyntheticCleanup()
    {
        var native = new FakeWindowsInput { OnSend = () => 0 };
        var transport = new WindowsMovementTransport(TargetWindow, native);
        var owner = new MovementInput(transport, TimeSpan.FromMinutes(1));
        var start = TimeProvider.System.GetTimestamp();
        var lease = Assert.IsType<MovementLease>(owner.TryBegin(long.MaxValue, start));

        Assert.False(owner.TryPress(lease, MovementKey.W));
        Assert.True(owner.AllKeysReleased);
        AssertKeyboard(Assert.Single(native.Events), 0x11, 0x0008);
    }

    [Fact]
    public void UnknownDownOutcomeRemainsOwnedForRelease()
    {
        var native = new FakeWindowsInput { OnSend = () => throw new IOException() };
        var transport = new WindowsMovementTransport(TargetWindow, native);
        Assert.Throws<IOException>(() => transport.TrySend(MovementKey.W, down: true));
        Assert.False(transport.TrySend(MovementKey.W, down: true));
        native.OnSend = null;
        native.ForegroundWindow = 2;

        Assert.True(transport.TrySend(MovementKey.W, down: false));
        Assert.Collection(native.Events,
            input => AssertKeyboard(input, 0x11, 0x0008),
            input => AssertKeyboard(input, 0x11, 0x000A));
    }

    [Fact]
    public void FailedReleaseRemainsOwnedForRetryAfterFocusLoss()
    {
        var native = new FakeWindowsInput();
        var transport = new WindowsMovementTransport(TargetWindow, native);
        Assert.True(transport.TrySend(MovementKey.W, down: true));
        native.ForegroundWindow = 2;
        native.OnSend = () => 0;

        Assert.False(transport.TrySend(MovementKey.W, down: false));
        native.OnSend = null;
        Assert.True(transport.TrySend(MovementKey.W, down: false));
        Assert.True(transport.TrySend(MovementKey.W, down: false));
        Assert.Collection(native.Events,
            input => AssertKeyboard(input, 0x11, 0x0008),
            input => AssertKeyboard(input, 0x11, 0x000A),
            input => AssertKeyboard(input, 0x11, 0x000A));
    }

    [Fact]
    public void RelativeMouseMoveReturnsReceiptForExactSignedDelta()
    {
        var native = new FakeWindowsInput { OnSend = () => 0 };
        var transport = new WindowsMovementTransport(TargetWindow, native);

        Assert.False(transport.TryMoveRelative(24, -7));
        native.OnSend = null;
        Assert.True(transport.TryMoveRelative(-2000, 2000));
        Assert.Collection(native.Events,
            input => AssertMouse(input, 24, -7),
            input => AssertMouse(input, -2000, 2000));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-2001, 0)]
    [InlineData(0, 2001)]
    [InlineData(int.MinValue, 1)]
    public void RelativeMovesOutsideAlignmentBoundsDoNotDispatch(int dx, int dy)
    {
        var native = new FakeWindowsInput();
        var transport = new WindowsMovementTransport(TargetWindow, native);

        Assert.False(transport.TryMoveRelative(dx, dy));
        Assert.Empty(native.Events);
    }

    [Fact]
    public void SendInputLayoutMatchesWin32PointerAlignment()
    {
        var x64 = IntPtr.Size == 8;
        Assert.Equal(x64 ? 40 : 28, Marshal.SizeOf<WindowsInput>());
        Assert.Equal(x64 ? 8 : 4, Marshal.OffsetOf<WindowsInput>(nameof(WindowsInput.Data)).ToInt32());
        Assert.Equal(x64 ? 32 : 24, Marshal.SizeOf<WindowsMouseInput>());
        Assert.Equal(x64 ? 24 : 20, Marshal.OffsetOf<WindowsMouseInput>(nameof(WindowsMouseInput.ExtraInfo)).ToInt32());
        Assert.Equal(x64 ? 24 : 16, Marshal.SizeOf<WindowsKeyboardInput>());
        Assert.Equal(x64 ? 16 : 12, Marshal.OffsetOf<WindowsKeyboardInput>(nameof(WindowsKeyboardInput.ExtraInfo)).ToInt32());
    }

    private static void AssertKeyboard(WindowsInput input, ushort scanCode, uint flags)
    {
        Assert.Equal(1u, input.Type);
        Assert.Equal(0, input.Data.Keyboard.VirtualKey);
        Assert.Equal(scanCode, input.Data.Keyboard.ScanCode);
        Assert.Equal(flags, input.Data.Keyboard.Flags);
    }

    private static void AssertMouse(WindowsInput input, int dx, int dy)
    {
        Assert.Equal(0u, input.Type);
        Assert.Equal(dx, input.Data.Mouse.X);
        Assert.Equal(dy, input.Data.Mouse.Y);
        Assert.Equal(1u, input.Data.Mouse.Flags);
    }

    private sealed class FakeWindowsInput : IWindowsMovementNative
    {
        public nint ForegroundWindow { get; set; } = TargetWindow;
        public (uint ProcessId, uint ThreadId) WindowOwner { get; set; } = (100, 200);
        public bool Visible { get; set; } = true;
        public bool Minimized { get; set; }
        public HashSet<int> PressedVirtualKeys { get; } = [];
        public List<WindowsInput> Events { get; } = [];
        public Action? WhenReadingKeyState { get; set; }
        public Func<uint>? OnSend { get; set; }

        public (uint ProcessId, uint ThreadId) GetWindowOwner(nint window) => WindowOwner;
        public bool IsVisible(nint window) => Visible;
        public bool IsMinimized(nint window) => Minimized;
        public bool IsKeyDown(int virtualKey)
        {
            WhenReadingKeyState?.Invoke();
            return PressedVirtualKeys.Contains(virtualKey);
        }
        public ushort MapScanCode(int virtualKey) => virtualKey switch
        {
            0x57 => 0x11,
            0x41 => 0x1E,
            0x53 => 0x1F,
            0x44 => 0x20,
            0x20 => 0x39,
            0x11 => 0x1D,
            0x10 => 0x2A,
            _ => 0,
        };

        public uint Send(ref WindowsInput input)
        {
            Events.Add(input);
            return OnSend?.Invoke() ?? 1;
        }
    }
}
