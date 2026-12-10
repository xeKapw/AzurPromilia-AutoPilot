using OpenCvSharp;

namespace Apap.Localization.Tests;

public sealed class MinimapArrowMatcherTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(90)]
    [InlineData(127)]
    [InlineData(180)]
    [InlineData(270)]
    [InlineData(358)]
    public void ReadsRotatedSpriteInWorldDegrees(double expectedHeading)
    {
        using var bgra = CreateSprite();
        var matcher = CreateMatcher(bgra);
        using var frame = RenderFrame(bgra, expectedHeading);

        var reading = matcher.Read(frame);

        Assert.NotNull(reading.HeadingDegrees);
        var angleError = (reading.HeadingDegrees.Value - expectedHeading + 540) % 360 - 180;
        Assert.InRange(angleError, -4, 4);
    }

    [Fact]
    public void RejectsFramesWithoutTheArrow()
    {
        using var bgra = CreateSprite();
        var matcher = CreateMatcher(bgra);
        using var blank = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));

        Assert.Null(matcher.Read(blank).HeadingDegrees);

        Cv2.Circle(blank, new Point(144, 123), 6, new Scalar(81, 198, 255), -1);
        Assert.Null(matcher.Read(blank).HeadingDegrees);
    }

    [Fact]
    public void RejectsAReferenceMatchWithTwoEquallyPlausibleHeadings()
    {
        using var symmetricSprite = new Mat(49, 34, MatType.CV_8UC4, Scalar.All(0));
        Point[] shape = [new(16, 5), new(26, 24), new(16, 43), new(6, 24)];
        Cv2.FillConvexPoly(symmetricSprite, shape, new Scalar(81, 198, 255, 255));
        var matcher = CreateMatcher(symmetricSprite);
        using var frame = RenderFrame(symmetricSprite, 90);

        var reading = matcher.Read(frame);

        Assert.InRange(reading.Score, 0.90, 1);
        Assert.InRange(reading.Margin, 0, 0.05);
        Assert.Null(reading.HeadingDegrees);
    }

    [Fact]
    public void RejectsTheCorrectShapeAwayFromTheMinimapCenter()
    {
        using var bgra = CreateSprite();
        var matcher = CreateMatcher(bgra);
        using var frame = RenderFrame(bgra, 90, offsetX: 7);

        Assert.Null(matcher.Read(frame).HeadingDegrees);
    }

    [Fact]
    public void ReadsTheSpriteInAResampledFrame()
    {
        using var bgra = CreateSprite();
        var matcher = CreateMatcher(bgra);
        using var frame = RenderFrame(bgra, 240);
        using var largerFrame = new Mat();
        Cv2.Resize(frame, largerFrame, new Size(2560, 1440), interpolation: InterpolationFlags.Linear);

        var reading = matcher.Read(largerFrame);

        Assert.NotNull(reading.HeadingDegrees);
        Assert.InRange(reading.HeadingDegrees.Value, 236, 244);
    }

    [Fact]
    public void ReadsTheSpriteWhenGoldTerrainObscuresItsOutline()
    {
        using var bgra = CreateSprite();
        var matcher = CreateMatcher(bgra);
        var goldTerrain = new Scalar(55, 174, 237);
        using var frame = RenderFrame(bgra, 90, backgroundColor: goldTerrain);

        var reading = matcher.Read(frame);

        Assert.NotNull(reading.HeadingDegrees);
        Assert.InRange(reading.HeadingDegrees.Value, 86, 94);
        using var blankTerrain = new Mat(1080, 1920, MatType.CV_8UC3, goldTerrain);
        Assert.Null(matcher.Read(blankTerrain).HeadingDegrees);
    }

    private static MinimapArrowMatcher CreateMatcher(Mat bgra)
    {
        using var bgr = new Mat();
        using var alpha = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.ExtractChannel(bgra, alpha, 3);
        return new MinimapArrowMatcher(bgr, alpha);
    }

    private static Mat CreateSprite()
    {
        var sprite = new Mat(49, 34, MatType.CV_8UC4, Scalar.All(0));
        Point[] rim = [new(16, 5), new(32, 39), new(16, 34), new(1, 39)];
        Point[] fill = [new(16, 8), new(28, 35), new(16, 31), new(5, 35)];
        Cv2.FillConvexPoly(sprite, rim, new Scalar(246, 244, 251, 255));
        Cv2.FillConvexPoly(sprite, fill, new Scalar(81, 198, 255, 255));
        Cv2.Line(sprite, new Point(16, 28), new Point(16, 34), new Scalar(63, 111, 157, 255), 3);
        return sprite;
    }

    private static Mat RenderFrame(Mat bgra, double heading, double offsetX = 0, Scalar? backgroundColor = null)
    {
        const int oversampling = 8;
        const int side = 33;
        const double spriteScale = 0.46;
        var center = new Point2f((bgra.Cols - 1) / 2f, (bgra.Rows - 1) / 2f);
        using var transform = Cv2.GetRotationMatrix2D(center, heading - 90, spriteScale * oversampling);
        var canvasCenter = (side * oversampling - 1) / 2.0;
        transform.Set(0, 2, transform.At<double>(0, 2) + canvasCenter + offsetX * oversampling - center.X);
        transform.Set(1, 2, transform.At<double>(1, 2) + canvasCenter - center.Y);
        var background = backgroundColor ?? new Scalar(90, 150, 110);
        using var opaque = new Mat(bgra.Rows, bgra.Cols, MatType.CV_8UC3, background);
        using var alpha = new Mat();
        using var bgr = new Mat();
        Cv2.ExtractChannel(bgra, alpha, 3);
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        bgr.CopyTo(opaque, alpha);
        using var layer = new Mat();
        Cv2.WarpAffine(opaque, layer, transform, new Size(side * oversampling, side * oversampling),
            borderValue: background);

        var frame = new Mat(1080, 1920, MatType.CV_8UC3, background);
        using var crop = new Mat(frame, new Rect(128, 107, side, side));
        Cv2.Resize(layer, crop, crop.Size(), interpolation: InterpolationFlags.Area);
        return frame;
    }
}
