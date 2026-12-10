namespace Apap.Localization;

public enum FlightHudStatus { UnsupportedFrame, NotDetected, Airborne }

/// <summary>Detects the two airborne-only keycaps in an exact 1920×1080 game client frame.</summary>
public static class FlightHud
{
    public static FlightHudStatus Read(ReadOnlySpan<byte> bgr, int width, int height)
    {
        if (width != 1920 || height != 1080 || bgr.Length != width * height * 3)
            return FlightHudStatus.UnsupportedFrame;

        return HasKeycap(bgr, width, 1792, 603, 1859, 624) && HasKeycap(bgr, width, 1836, 639, 1861, 662)
            ? FlightHudStatus.Airborne : FlightHudStatus.NotDetected;
    }

    private static bool HasKeycap(ReadOnlySpan<byte> frame, int stridePixels, int left, int top, int right, int bottom)
    {
        var white = 0;
        var dark = 0;
        for (var y = top; y < bottom; y++)
        for (var x = left; x < right; x++)
        {
            var offset = (y * stridePixels + x) * 3;
            var maximum = Math.Max(frame[offset], Math.Max(frame[offset + 1], frame[offset + 2]));
            var minimum = Math.Min(frame[offset], Math.Min(frame[offset + 1], frame[offset + 2]));
            if (minimum >= 200 && maximum - minimum <= 30)
                white++;
            if (maximum <= 155)
                dark++;
        }

        var count = (right - left) * (bottom - top);
        return white * 100 >= count * 45 && white * 100 <= count * 88
            && dark * 100 >= count * 8 && dark * 100 <= count * 40;
    }
}
