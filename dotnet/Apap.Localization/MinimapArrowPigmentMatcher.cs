using OpenCvSharp;

namespace Apap.Localization;

/// <summary>Fixed-center sprite check using the fill, rim and tail colors independently.</summary>
internal sealed class MinimapArrowPigmentMatcher
{
    private const int AngleStep = 5;
    private const int AngleCount = 360 / AngleStep;
    private readonly SpritePixel[] pixels;
    private readonly int[] groupSizes;
    private readonly float[] xCoordinates;
    private readonly float[] yCoordinates;

    private MinimapArrowPigmentMatcher(SpritePixel[] pixels, int[] groupSizes, double centerX, double centerY)
    {
        this.pixels = pixels;
        this.groupSizes = groupSizes;
        xCoordinates = new float[AngleCount * pixels.Length];
        yCoordinates = new float[xCoordinates.Length];
        for (var angle = 0; angle < AngleCount; angle++)
        {
            var radians = (angle * AngleStep - 90) * Math.PI / 180;
            var (sin, cos) = Math.SinCos(radians);
            for (var index = 0; index < pixels.Length; index++)
            {
                var pixel = pixels[index];
                xCoordinates[angle * pixels.Length + index] = (float)(centerX + cos * pixel.X + sin * pixel.Y);
                yCoordinates[angle * pixels.Length + index] = (float)(centerY - sin * pixel.X + cos * pixel.Y);
            }
        }
    }

    public static MinimapArrowPigmentMatcher? Create(Mat premultipliedColor, Mat alpha, double centerX, double centerY)
    {
        premultipliedColor.GetArray(out Vec3f[] colors);
        alpha.GetArray(out float[] opacity);
        var groupSizes = new int[3];
        var pixels = new List<SpritePixel>();
        for (var index = 0; index < colors.Length; index++)
        {
            if (opacity[index] <= 0.85f)
                continue;

            var x = index % alpha.Cols - (int)centerX;
            var y = index / alpha.Cols - (int)centerY;
            var b = colors[index].Item0 / opacity[index];
            var g = colors[index].Item1 / opacity[index];
            var r = colors[index].Item2 / opacity[index];
            var group = r > 245 && g > 185 && b < 170 ? 0
                : b > 175 && r > 210 && g > 195 ? 1
                : r < 205 && g < 155 && b < 115 && Math.Abs(x) <= 2 && y is > 0 and < 7 ? 2
                : -1;
            if (group < 0)
                continue;

            pixels.Add(new SpritePixel(x, y, group, new Vec3f(b, g, r)));
            groupSizes[group]++;
        }

        return groupSizes.Contains(0) ? null : new(pixels.ToArray(), groupSizes, centerX, centerY);
    }

    public MinimapArrowReading? Read(Mat roi)
    {
        using var xMap = Mat.FromPixelData(AngleCount, pixels.Length, MatType.CV_32FC1, xCoordinates);
        using var yMap = Mat.FromPixelData(AngleCount, pixels.Length, MatType.CV_32FC1, yCoordinates);
        using var remapped = new Mat();
        Cv2.Remap(roi, remapped, xMap, yMap, InterpolationFlags.Linear);
        remapped.GetArray(out Vec3b[] samples);

        var errors = new PigmentErrors[AngleCount];
        for (var angle = 0; angle < AngleCount; angle++)
            errors[angle] = MeasureErrors(samples.AsSpan(angle * pixels.Length, pixels.Length));

        var best = Enumerable.Range(0, AngleCount).MinBy(angle => errors[angle].Cost);
        var match = errors[best];
        var rivalCost = Enumerable.Range(0, AngleCount)
            .Where(angle => MinimapArrowMatcher.AngleDistance(angle * AngleStep, best * AngleStep) >= 30)
            .Min(angle => errors[angle].Cost);
        var margin = rivalCost - match.Cost;
        if (match.Cost > 26 || margin < 12 || match.Gold > 20 || match.Rim > 38 || match.Tail > 42)
            return null;

        var bestSamples = samples.AsSpan(best * pixels.Length, pixels.Length);
        if (Median(bestSamples, group: 1, channel: 0) - Median(bestSamples, group: 0, channel: 0) < 48
            || Median(bestSamples, group: 1, channel: 1) - Median(bestSamples, group: 2, channel: 1) < 42)
            return null;

        var offset = MinimapArrowMatcher.PeakOffset(errors[(best + AngleCount - 1) % AngleCount].Cost,
            match.Cost, errors[(best + 1) % AngleCount].Cost);
        var heading = ((best + offset) * AngleStep + 360) % 360;
        return new(heading, 1 - match.Cost / 100, Math.Min(1, margin / 100),
            Source: "direct_rgb_sprite", RawHeadingDegrees: heading, AreaRatio: 1);
    }

    private PigmentErrors MeasureErrors(ReadOnlySpan<Vec3b> samples)
    {
        Span<double> totals = stackalloc double[3];
        totals.Clear();
        for (var index = 0; index < pixels.Length; index++)
        {
            var expected = pixels[index];
            var actual = samples[index];
            var b = actual.Item0 - expected.Color.Item0;
            var g = actual.Item1 - expected.Color.Item1;
            var r = actual.Item2 - expected.Color.Item2;
            totals[expected.Group] += Math.Sqrt((b * b + g * g + r * r) / 3);
        }

        return new(totals[0] / groupSizes[0], totals[1] / groupSizes[1], totals[2] / groupSizes[2]);
    }

    private double Median(ReadOnlySpan<Vec3b> samples, int group, int channel)
    {
        var values = new byte[groupSizes[group]];
        var count = 0;
        for (var index = 0; index < pixels.Length; index++)
        {
            if (pixels[index].Group == group)
                values[count++] = channel == 0 ? samples[index].Item0 : samples[index].Item1;
        }

        Array.Sort(values);
        return (values[(count - 1) / 2] + values[count / 2]) / 2.0;
    }

    private readonly record struct SpritePixel(int X, int Y, int Group, Vec3f Color);

    private readonly record struct PigmentErrors(double Gold, double Rim, double Tail)
    {
        public double Cost => 0.40 * Gold + 0.35 * Rim + 0.25 * Tail;
    }
}
