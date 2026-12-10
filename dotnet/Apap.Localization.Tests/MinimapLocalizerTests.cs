using Apap.Maps;
using OpenCvSharp;

namespace Apap.Localization.Tests;

public sealed class MinimapLocalizerTests
{
    private static readonly MapCalibration Map = new("fixture", "合成地图", 512, 512, 92.8 / 60);

    [Fact]
    public void FindsWorldPositionFromMinimapWithARecentNearbyPrior()
    {
        using var chart = CreateTexture();
        using var frame = EmbedMinimap(chart, left: 190, top: 120);
        using var localizer = new MinimapLocalizer(chart, Map);

        var found = localizer.Locate(frame, priorX: 8, priorY: 60, searchRadiusMeters: 45);

        Assert.True(found.Accepted, $"{found.Failure} ({found.Inliers}/{found.Matches})");
        Assert.InRange(found.X!.Value, 16, 19);
        Assert.InRange(found.Y!.Value, 51, 55);
        Assert.True(found.Inliers >= 6);
    }

    [Fact]
    public void RejectsFeaturelessAndUncalibratedFrames()
    {
        using var chart = CreateTexture();
        using var blank = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        using var narrow = new Mat(1080, 1400, MatType.CV_8UC3, Scalar.All(0));
        using var localizer = new MinimapLocalizer(chart, Map);

        Assert.Equal(LocalizationFailure.InsufficientFeatures, localizer.Locate(blank, 8, 60, 45).Failure);
        Assert.Equal(LocalizationFailure.UnsupportedFrame, localizer.Locate(narrow, 8, 60, 45).Failure);
        Assert.Equal(LocalizationFailure.InvalidPrior, localizer.Locate(blank, double.NaN, 60, 45).Failure);
    }

    [Fact]
    public void DoesNotLockOntoAFeatureOutsideTheSearchRadius()
    {
        using var chart = CreateTexture();
        using var frame = EmbedMinimap(chart, left: 190, top: 120);
        using var localizer = new MinimapLocalizer(chart, Map);
        var result = localizer.Locate(frame, priorX: 7.5, priorY: 53, searchRadiusMeters: 3);

        Assert.False(result.Accepted);
        Assert.Null(result.X);
    }

    [Theory]
    [InlineData(0, 90)]
    [InlineData(37, 53)]
    [InlineData(-114, 204)]
    public void RecoversCameraHeadingFromRotatedTerrainIndependentlyOfTheCharacterArrow(int rotation, int expectedHeading)
    {
        using var chart = CreateTexture();
        using var frame = EmbedMinimap(chart, left: 190, top: 120, rotation);
        using var localizer = new MinimapLocalizer(chart, Map);

        var found = localizer.LocateCameraUp(frame, priorX: 8, priorY: 60, searchRadiusMeters: 45);

        Assert.True(found.Accepted, $"{found.Failure} ({found.Inliers}/{found.Matches})");
        Assert.InRange(found.X!.Value, 16, 19);
        Assert.InRange(found.Y!.Value, 51, 55);
        Assert.InRange(found.CameraHeadingDegrees!.Value, expectedHeading - 2, expectedHeading + 2);
    }

    [Fact]
    public void RejectsIdenticalTerrainThatAppearsTwiceInTheSearchArea()
    {
        using var texture = CreateTexture();
        using var chart = new Mat(512, 512, MatType.CV_8UC1, Scalar.All(60));
        using var patch = new Mat(texture, new Rect(100, 120, 167, 167));
        using var west = new Mat(chart, new Rect(60, 120, 167, 167));
        using var east = new Mat(chart, new Rect(270, 120, 167, 167));
        patch.CopyTo(west);
        patch.CopyTo(east);
        using var frame = EmbedMinimap(chart, left: 60, top: 120);
        using var localizer = new MinimapLocalizer(chart, Map);

        Assert.False(localizer.Locate(frame, priorX: -7.5, priorY: 53, searchRadiusMeters: 90).Accepted);
        Assert.False(localizer.LocateCameraUp(frame, priorX: -7.5, priorY: 53, searchRadiusMeters: 90).Accepted);
    }

    private static Mat CreateTexture()
    {
        var image = new Mat(512, 512, MatType.CV_8UC1, Scalar.All(60));
        var random = new Random(46031);
        for (var index = 0; index < 420; index++)
        {
            var color = Scalar.All(random.Next(10, 250));
            var point = new Point(random.Next(8, 503), random.Next(8, 503));
            Cv2.Circle(image, point, random.Next(2, 13), color, index % 3 == 0 ? -1 : 2, LineTypes.AntiAlias);
            if (index % 5 == 0)
                Cv2.Line(image, point, new Point(point.X + 13, point.Y - 5), color, 2, LineTypes.AntiAlias);
        }
        return image;
    }

    private static Mat EmbedMinimap(Mat chart, int left, int top, double rotation = 0)
    {
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        using var patch = new Mat(chart, new Rect(left, top, 167, 167));
        using var viewport = new Mat(frame, new Rect(61, 40, 167, 167));
        if (rotation == 0)
        {
            Cv2.CvtColor(patch, viewport, ColorConversionCodes.GRAY2BGR);
        }
        else
        {
            using var transform = Cv2.GetRotationMatrix2D(new Point2f(83.5f, 83), rotation, 1);
            using var spun = new Mat();
            Cv2.WarpAffine(patch, spun, transform, patch.Size());
            Cv2.CvtColor(spun, viewport, ColorConversionCodes.GRAY2BGR);
        }
        return frame;
    }
}
