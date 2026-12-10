using System.Runtime.Versioning;

namespace Apap.Capture.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowGeometryTests
{
    [Fact]
    public void AcceptsOnlyTheOriginalClientGeometryForTheSameOwner()
    {
        var original = new WindowGeometry(1, 100, 1920, 1080, 0, 0, 1920, 1080, 20, 30);

        original.RequireSame(original);
        Assert.Equal(CaptureStatus.GeometryChanged, Assert.Throws<CaptureException>(() =>
            original.RequireSame(original with { Width = 1921, SurfaceWidth = 1921 })).Status);
        Assert.Equal(CaptureStatus.GeometryChanged, Assert.Throws<CaptureException>(() =>
            original.RequireSame(original with { ScreenX = 21 })).Status);
        Assert.Equal(CaptureStatus.WindowUnavailable, Assert.Throws<CaptureException>(() =>
            original.RequireSame(original with { ProcessId = 101 })).Status);
    }
}
