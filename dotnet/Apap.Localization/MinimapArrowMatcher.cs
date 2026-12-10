using OpenCvSharp;

namespace Apap.Localization;

public sealed record MinimapArrowReading(
    double? HeadingDegrees,
    double Score = 0,
    double Margin = 0,
    string? Reason = null,
    string? Source = null,
    double? RawHeadingDegrees = null,
    double AreaRatio = 0);

/// <summary>Matches the minimap character arrow against the north-facing game sprite.</summary>
public sealed class MinimapArrowMatcher
{
    private const int RoiHalf = 16;
    private const int RoiSize = 2 * RoiHalf + 1;
    private const double CenterX = RoiHalf + 0.5;
    private const double CenterY = RoiHalf;
    private const double SpriteScale = 0.46;
    private const int Upsampling = 4;
    private const int GridSize = RoiSize * Upsampling;
    private const int AngleCount = 360;
    private const int RadiusCount = 56;
    private const int PolarRadius = 14;
    private const double MaximumAreaRatio = 1.60;
    private const int RivalExclusionDegrees = 30;
    private static readonly int[] WindowPixels = PixelsWithin(radius: 13);
    private static readonly int[] InnerPixels = PixelsWithin(radius: 5);
    private static readonly float[] RadialWeights = Enumerable.Range(0, RadiusCount)
        .Select(radius => (float)Math.Sqrt((radius + 0.5) * PolarRadius / RadiusCount)).ToArray();
    private readonly float[] referencePolar;
    private readonly double referenceNorm;
    private readonly double referenceArea;
    private readonly MinimapArrowPigmentMatcher? pigmentMatcher;

    public MinimapArrowMatcher(Mat spriteBgr, Mat spriteAlpha)
    {
        ArgumentNullException.ThrowIfNull(spriteBgr);
        ArgumentNullException.ThrowIfNull(spriteAlpha);
        if (spriteBgr.Empty() || spriteBgr.Type() != MatType.CV_8UC3)
            throw new ArgumentException("Expected a non-empty 8-bit BGR sprite.", nameof(spriteBgr));
        if (spriteAlpha.Empty() || spriteAlpha.Type() != MatType.CV_8UC1 || spriteAlpha.Size() != spriteBgr.Size())
            throw new ArgumentException("Expected an 8-bit sprite alpha mask matching the BGR sprite size.", nameof(spriteAlpha));

        using var reference = RenderReference(spriteBgr, spriteAlpha);
        using var polar = new Mat();
        if (!TryReadPolar(reference, double.PositiveInfinity, polar, out referenceArea, out _, out referenceNorm))
            throw new ArgumentException("The sprite has no recognizable gold arrow.", nameof(spriteBgr));
        polar.GetArray(out referencePolar);

        using var color = new Mat();
        using var alpha = new Mat();
        RenderNorthSprite(spriteBgr, spriteAlpha, color, alpha, rasterOffset: -0.5);
        pigmentMatcher = MinimapArrowPigmentMatcher.Create(color, alpha, CenterX, CenterY);
    }

    /// <summary>Estimates heading east = 0°, north = 90°. Rejected reads only expose diagnostic values.</summary>
    public MinimapArrowReading Read(Mat frame)
    {
        if (frame is null || !MinimapSampling.IsSupported(frame))
            return new(null, Reason: "frame_invalid");

        using var roi = MinimapSampling.CropBgr(frame, RoiHalf);
        var outline = ReadOutline(roi);
        return outline.HeadingDegrees.HasValue ? outline : pigmentMatcher?.Read(roi) ?? outline;
    }

    private MinimapArrowReading ReadOutline(Mat roi)
    {
        using var polar = new Mat();
        if (!TryReadPolar(roi, referenceArea * MaximumAreaRatio, polar, out var area, out var center, out var norm))
            return new(null, Reason: "no_gold_component");

        using var reference = Mat.FromPixelData(AngleCount, RadiusCount, MatType.CV_32FC1, referencePolar);
        using var doubled = Cv2.Repeat(polar, 2, 1);
        using var wrapped = doubled.RowRange(0, AngleCount * 2 - 1);
        using var correlation = new Mat();
        // Matching cyclic shifts of the mean-centered polar image gives the same
        // correlation as the Python FFT method, with a fixed norm for every shift.
        Cv2.MatchTemplate(wrapped, reference, correlation, TemplateMatchModes.CCorr);
        correlation.GetArray(out float[] peaks);
        var best = Array.IndexOf(peaks, peaks.Max());
        var rivalScore = Enumerable.Range(0, AngleCount)
            .Where(angle => AngleDistance(angle, best) > RivalExclusionDegrees)
            .Max(angle => peaks[angle]);
        var normalization = norm * referenceNorm;
        var score = Math.Clamp(peaks[best] / normalization, -1, 1);
        var margin = (peaks[best] - rivalScore) / normalization;
        var angleOffset = PeakOffset(peaks[(best + AngleCount - 1) % AngleCount], peaks[best],
            peaks[(best + 1) % AngleCount]);
        // Advancing the query in image-angle rows rotates the arrow clockwise in world space.
        var heading = (90 - best - angleOffset + 360) % 360;
        var areaRatio = area / referenceArea;
        var centerDistance = double.Hypot(center.X / Upsampling - CenterX, center.Y / Upsampling - CenterY);
        var reason = centerDistance > 4 ? "off_center"
            : score < 0.80 ? "score"
            : margin < 0.05 ? "margin"
            : areaRatio is < 0.55 or > MaximumAreaRatio ? "area"
            : null;
        return new(reason is null ? heading : null, score, margin, reason,
            reason is null ? "polar_sprite" : null, heading, areaRatio);
    }

    private static Mat RenderReference(Mat bgr, Mat opacity)
    {
        using var color = new Mat();
        using var alpha = new Mat();
        using var alphaBgr = new Mat();
        RenderNorthSprite(bgr, opacity, color, alpha, rasterOffset: 0);
        Cv2.Merge([alpha, alpha, alpha], alphaBgr);

        using var background = new Mat(color.Size(), MatType.CV_32FC3, new Scalar(90, 150, 110));
        Cv2.Multiply(background, alphaBgr, alphaBgr);
        Cv2.Subtract(background, alphaBgr, background);
        Cv2.Add(color, background, color);
        var composited = new Mat();
        color.ConvertTo(composited, MatType.CV_8UC3);
        return composited;
    }

    private static void RenderNorthSprite(Mat bgr, Mat opacity, Mat color, Mat alpha, double rasterOffset)
    {
        const int rasterScale = 8;
        const int highResolutionSize = RoiSize * rasterScale;
        var center = new Point2f((bgr.Cols - 1) / 2f, (bgr.Rows - 1) / 2f);
        using var transform = Cv2.GetRotationMatrix2D(center, 0, SpriteScale * rasterScale);
        var rasterCenter = highResolutionSize / 2.0 + rasterOffset;
        transform.Set(0, 2, transform.At<double>(0, 2) + rasterCenter - center.X);
        transform.Set(1, 2, transform.At<double>(1, 2) + rasterCenter - center.Y);

        using var alphaBgr = new Mat();
        opacity.ConvertTo(alpha, MatType.CV_32FC1, 1.0 / 255);
        Cv2.Merge([alpha, alpha, alpha], alphaBgr);
        bgr.ConvertTo(color, MatType.CV_32FC3);
        Cv2.Multiply(color, alphaBgr, color);

        using var bigColor = new Mat();
        using var bigAlpha = new Mat();
        var bigSize = new Size(highResolutionSize, highResolutionSize);
        Cv2.WarpAffine(color, bigColor, transform, bigSize);
        Cv2.WarpAffine(alpha, bigAlpha, transform, bigSize);
        var size = new Size(RoiSize, RoiSize);
        Cv2.Resize(bigColor, color, size, interpolation: InterpolationFlags.Area);
        Cv2.Resize(bigAlpha, alpha, size, interpolation: InterpolationFlags.Area);
    }

    private static bool TryReadPolar(Mat roi, double areaLimit, Mat polar,
        out double area, out Point2f center, out double norm)
    {
        using var hsv = new Mat();
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        hsv.GetArray(out Vec3b[] pixels);
        var goldWeights = new float[pixels.Length];
        for (var i = 0; i < pixels.Length; i++)
        {
            var color = pixels[i];
            var hue = Math.Clamp(Math.Min(color.Item0 - 9f, 45f - color.Item0) / 4, 0, 1);
            var saturation = Math.Clamp((color.Item1 - 55f) / 40, 0, 1);
            var brightness = Math.Clamp((color.Item2 - 125f) / 40, 0, 1);
            goldWeights[i] = hue * saturation * brightness;
        }

        using var gold = Mat.FromPixelData(RoiSize, RoiSize, MatType.CV_32FC1, goldWeights);
        using var upsampled = new Mat();
        Cv2.Resize(gold, upsampled, new Size(GridSize, GridSize), interpolation: InterpolationFlags.Linear);
        upsampled.GetArray(out float[] allWeights);
        var weights = new float[allWeights.Length];
        var maskPixels = new byte[allWeights.Length];
        foreach (var index in WindowPixels)
        {
            weights[index] = allWeights[index];
            maskPixels[index] = weights[index] >= 0.45f ? (byte)255 : (byte)0;
        }

        using var weightMap = Mat.FromPixelData(GridSize, GridSize, MatType.CV_32FC1, weights);
        using var mask = Mat.FromPixelData(GridSize, GridSize, MatType.CV_8UC1, maskPixels);
        using var neighborKernel = new Mat(3, 3, MatType.CV_8UC1, Scalar.All(1));
        using var closed = new Mat();
        Cv2.MorphologyEx(mask, closed, MorphTypes.Close, neighborKernel);
        using var component = new Mat();
        area = IsolateCenterComponent(closed, weights, areaLimit, component);
        center = default;
        norm = 0;
        if (area == 0)
            return false;

        using var expanded = new Mat();
        using var componentWeights = new Mat();
        Cv2.Dilate(component, expanded, neighborKernel);
        weightMap.CopyTo(componentWeights, expanded);
        var moments = Cv2.Moments(componentWeights);
        if (moments.M00 <= 0)
            return false;

        center = new((float)(moments.M10 / moments.M00), (float)(moments.M01 / moments.M00));
        Cv2.WarpPolar(componentWeights, polar, new Size(RadiusCount, AngleCount), center,
            PolarRadius * Upsampling, InterpolationFlags.Linear | InterpolationFlags.WarpFillOutliers,
            WarpPolarMode.Linear);
        polar.GetArray(out float[] values);
        for (var index = 0; index < values.Length; index++)
            values[index] *= RadialWeights[index % RadiusCount];
        polar.SetArray(values);
        Cv2.Subtract(polar, Cv2.Mean(polar), polar);
        norm = Cv2.Norm(polar, NormTypes.L2);
        return norm > 1e-9;
    }

    private static double IsolateCenterComponent(Mat mask, float[] weights, double areaLimit, Mat component)
    {
        using var eroded = new Mat();
        using var labels = new Mat();
        var area = 0.0;
        for (var radius = 0; radius <= 4; radius++)
        {
            var kernelSize = 2 * radius + 1;
            using var kernel = new Mat(kernelSize, kernelSize, MatType.CV_8UC1, Scalar.All(1));
            if (radius > 0)
                Cv2.Erode(mask, eroded, kernel);

            var count = Cv2.ConnectedComponents(radius == 0 ? mask : eroded, labels);
            if (count < 2)
                break;

            labels.GetArray(out int[] labelPixels);
            var masses = new double[count];
            foreach (var index in InnerPixels)
                masses[labelPixels[index]] += weights[index];
            masses[0] = 0;
            var heaviest = Array.IndexOf(masses, masses.Max());
            if (heaviest == 0)
                break;

            Cv2.InRange(labels, Scalar.All(heaviest), Scalar.All(heaviest), component);
            if (radius > 0)
            {
                Cv2.Dilate(component, component, kernel);
                Cv2.BitwiseAnd(component, mask, component);
            }

            area = (double)Cv2.CountNonZero(component) / (Upsampling * Upsampling);
            if (area <= areaLimit)
                break;
        }

        return area;
    }

    private static int[] PixelsWithin(int radius)
    {
        var center = GridSize / 2;
        var scaledRadius = radius * Upsampling;
        return Enumerable.Range(0, GridSize * GridSize).Where(index =>
        {
            var dx = index % GridSize - center;
            var dy = index / GridSize - center;
            return dx * dx + dy * dy <= scaledRadius * scaledRadius;
        }).ToArray();
    }

    internal static double AngleDistance(double first, double second) =>
        Math.Abs((first - second + 540) % 360 - 180);

    internal static double PeakOffset(double previous, double best, double next)
    {
        var curvature = previous - 2 * best + next;
        return Math.Abs(curvature) > 1e-12 ? Math.Clamp(0.5 * (previous - next) / curvature, -0.5, 0.5) : 0;
    }
}
