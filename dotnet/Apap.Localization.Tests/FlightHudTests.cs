namespace Apap.Localization.Tests;

public sealed class FlightHudTests
{
    [Fact]
    public void RequiresBothKeycapsAndTheirDarkGlyphs()
    {
        const int width = 1920;
        const int height = 1080;
        var frame = new byte[width * height * 3];
        Fill(frame, width, 1792, 603, 1859, 624, glyph: true);
        Assert.Equal(FlightHudStatus.NotDetected, FlightHud.Read(frame, width, height));

        Fill(frame, width, 1836, 639, 1861, 662);
        Assert.Equal(FlightHudStatus.NotDetected, FlightHud.Read(frame, width, height));

        Fill(frame, width, 1836, 639, 1861, 662, glyph: true);
        Assert.Equal(FlightHudStatus.Airborne, FlightHud.Read(frame, width, height));
    }

    [Fact]
    public void RejectsUnsupportedGeometryAndTruncatedFrames()
    {
        Assert.Equal(FlightHudStatus.UnsupportedFrame, FlightHud.Read(new byte[1280 * 720 * 3], 1280, 720));
        Assert.Equal(FlightHudStatus.UnsupportedFrame, FlightHud.Read(new byte[17], 1920, 1080));
    }

    private static void Fill(byte[] frame, int width, int left, int top, int right, int bottom, bool glyph = false)
    {
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var offset = (y * width + x) * 3;
            var value = glyph && x % 4 == 0 ? (byte)20 : (byte)240;
            frame.AsSpan(offset, 3).Fill(value);
        }
    }
}
