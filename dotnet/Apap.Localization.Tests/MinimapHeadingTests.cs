using OpenCvSharp;

namespace Apap.Localization.Tests;

public sealed class MinimapHeadingTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(90, 270)]
    [InlineData(180, 180)]
    [InlineData(270, 90)]
    public void ReadsCharacterArrowInWorldCoordinates(int imageDegrees, int expectedWorldDegrees)
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        var angle = imageDegrees * Math.PI / 180;
        var points = new[] { (15, 0), (-6, 6), (-6, -6) }.Select(p => new Point(
            144 + (int)Math.Round(p.Item1 * Math.Cos(angle) - p.Item2 * Math.Sin(angle)),
            123 + (int)Math.Round(p.Item1 * Math.Sin(angle) + p.Item2 * Math.Cos(angle)))).ToArray();
        Cv2.FillConvexPoly(frame, points, new Scalar(0, 205, 255));

        var heading = MinimapHeading.Read(frame);

        Assert.NotNull(heading);
        var signedError = ((heading.Value - expectedWorldDegrees + 540) % 360) - 180;
        Assert.InRange(signedError, -3, 3);
    }

    [Fact]
    public void IgnoresYellowTerrainAwayFromTheCharacter()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Circle(frame, new Point(195, 123), 10, new Scalar(0, 205, 255), -1);
        Assert.Null(MinimapHeading.Read(frame));
    }
}
