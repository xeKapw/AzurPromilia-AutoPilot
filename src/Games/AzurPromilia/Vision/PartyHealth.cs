using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

internal static class PartyHealth
{
    public static (double First, double Second, double Third) Read(Frame frame) =>
        (ReadSlot(frame, 0), ReadSlot(frame, 1), ReadSlot(frame, 2));

    internal static PixelRect Strip(PixelRect rect, int slot, bool ult)
    {
        ReadOnlySpan<double> rows = ult ? [.2498, .3298, .4081] : [.2436, .3219, .4011];
        int left = rect.X + (int)Math.Round(rect.Width * (ult ? .8971 : .8778));
        int right = rect.X + (int)Math.Round(rect.Width * .9228);
        int top = rect.Y + (int)Math.Round(rect.Height * rows[slot]) - 1;
        return new(left, top, right - left, Math.Max(4, (int)Math.Round(rect.Height * .0055)));
    }

    // The on-field member's number is translucent. Both other badges must
    // have a bright digit on a dark fill, otherwise the slot is unknown.
    public static int Active(Frame frame)
    {
        var rect = frame.Content;
        if (rect.Width < 640 || rect.Height < 360) return 0;
        int x = rect.X + (int)Math.Round(rect.Width * .9687), radius = (int)Math.Round(rect.Height * .0084);
        int selected = 0;
        for (int slot = 1; slot <= 3; slot++)
        {
            int y = rect.Y + (int)Math.Round(rect.Height * (.216 + (slot - 1) * .0788));
            int total = 0, bright = 0, white = 0, dark = 0, dim = 0;
            int low = 255, high = 0;
            for (int dy = -radius; dy <= radius; dy++)
            for (int dx = -radius; dx <= radius; dx++)
            {
                if (dx * dx + dy * dy >= radius * radius) continue;
                int i = (y + dy) * frame.Stride + (x + dx) * 4;
                int value = (frame.Pixels[i + 1] + frame.Pixels[i + 2]) / 2;
                total++;
                if (value >= 185) bright++;
                if (value >= 220) white++;
                if (value < 95) dark++;
                if (value >= 100) dim++;
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
            // The narrow '1' can cover less than 7% of the disc. Its opaque
            // stroke still has a white core, even over a very dark scene.
            bool thinOne = slot == 1 && white >= total * .04;
            if (dark >= total * .25 && (bright >= total * .07 || thinOne)) continue;
            // The selected digit can brighten against the sky. A flat patch
            // or a mostly white obstruction is not a translucent badge.
            if (selected != 0 || white > total * .01 || dim < total * .06 || high - low < 35) return 0;
            selected = slot;
        }
        return selected;
    }

    // When all three badges are dim after a teleport, a newly visible number
    // alone cannot distinguish switching from tapping the current member.
    // Compare only the digits to the right of the HP slash, never the fill bar.
    internal static bool MaxHealthChanged(Frame frame, ref byte[]? baseline)
    {
        var rect = frame.Content;
        if (rect.Width < 640 || rect.Height < 360) return false;
        int x = rect.X + rect.Width / 2, y = rect.Y + (int)Math.Round(rect.Height * .9264);
        int left = x + (int)Math.Round(rect.Height * .004), right = x + (int)Math.Round(rect.Height * .031);
        int half = (int)Math.Round(rect.Height * .006);
        int count = (right - left) * (2 * half + 1);
        if (baseline != null && baseline.Length != count) return false;
        var mask = baseline ?? new byte[count];
        int white = 0, different = 0, index = 0;
        for (int row = y - half; row <= y + half; row++)
        for (int col = left; col < right; col++, index++)
        {
            int i = row * frame.Stride + col * 4;
            byte ink = (byte)(frame.Pixels[i] >= 200 && frame.Pixels[i + 1] >= 200 && frame.Pixels[i + 2] >= 200 ? 1 : 0);
            white += ink;
            if (baseline == null) mask[index] = ink;
            else if (mask[index] != ink) different++;
        }
        if (white < count * .16 || white > count * .44) return false;
        baseline ??= mask;
        return different > count * .06;
    }

    public static unsafe int UltMask(Frame frame)
    {
        var rect = frame.Content;
        if (Strip(rect, 0, true).Width <= 0) return 0;
        using var image = frame.View();
        using var hsv = new Mat();
        int mask = 0;
        for (int slot = 0; slot < 3; slot++)
        {
            var bounds = Strip(rect, slot, true);
            using var strip = image.SubMat(bounds.Y, bounds.Bottom, bounds.X, bounds.Right);
            Cv2.CvtColor(strip, hsv, ColorConversionCodes.BGR2HSV);
            int blue = 0, width = hsv.Cols, height = hsv.Rows;
            for (int x = 0; x < width; x++)
            for (int row = 0; row < height; row++)
            {
                var p = ((Vec3b*)hsv.Ptr(row))[x];
                if (p.Item0 is < 88 or > 128 || p.Item1 < 80 || p.Item2 < 140) continue;
                blue++;
                break;
            }
            if (blue >= bounds.Width * .95) mask |= 1 << slot;
        }
        return mask;
    }

    private static double ReadSlot(Frame frame, int slot)
    {
        var bounds = Strip(frame.Content, slot, false);
        var pixels = frame.Pixels;
        int columns = 0;
        for (int x = bounds.X; x < bounds.Right; x++)
        {
            for (int y = bounds.Y; y < bounds.Bottom; y++)
            {
                int i = y * frame.Stride + x * 4;
                int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
                int max = Math.Max(r, Math.Max(g, b));
                // V >= 220, rounded S <= 35.
                if (max < 220 || 510 * (max - Math.Min(r, Math.Min(g, b))) >= 71 * max) continue;
                columns++;
                break;
            }
        }
        return (double)columns / bounds.Width;
    }
}
