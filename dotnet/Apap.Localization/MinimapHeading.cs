using OpenCvSharp;

namespace Apap.Localization;

/// <summary>Diagnostic character-heading estimate from the original coloured-arrow fallback.</summary>
public static class MinimapHeading
{
    public static double? Read(Mat frame)
    {
        if (!MinimapSampling.IsSupported(frame))
            return null;

        using var roi = MinimapSampling.CropBgr(frame);
        using var hsv = new Mat();
        using var mask = new Mat();
        using var nearCentre = new Mat(roi.Rows, roi.Cols, MatType.CV_8UC1, Scalar.All(0));
        Cv2.CvtColor(roi, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(12, 70, 140), new Scalar(42, 255, 255), mask);
        Cv2.Circle(nearCentre, new Point((int)MinimapSampling.QueryCenterX, (int)MinimapSampling.QueryCenterY),
            (int)((MinimapSampling.RadiusPixels - 8) * 0.32), Scalar.All(255), -1);
        Cv2.BitwiseAnd(mask, nearCentre, mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        var contour = contours.Where(points => points.Length >= 3 && Cv2.ContourArea(points) is >= 40 and <= 600)
            .MinBy(points => points.Min(DistanceFromCenterSquared));
        if (contour is null)
            return null;

        var meanX = contour.Average(point => point.X);
        var meanY = contour.Average(point => point.Y);
        var scaled = contour.Select(point => (X: point.X - meanX, Y: point.Y - meanY)).ToArray();
        var variance = scaled.Sum(point => point.X * point.X - point.Y * point.Y);
        var covariance = 2 * scaled.Sum(point => point.X * point.Y);
        if (variance == 0 && covariance == 0)
            return null;

        var axis = 0.5 * Math.Atan2(covariance, variance);
        var along = scaled.Select(point => point.X * Math.Cos(axis) + point.Y * Math.Sin(axis)).ToArray();
        if (along.Max() < -along.Min())
            axis += Math.PI;
        return (360 - axis * 180 / Math.PI) % 360;
    }

    private static double DistanceFromCenterSquared(Point point)
    {
        var x = point.X - MinimapSampling.QueryCenterX;
        var y = point.Y - MinimapSampling.QueryCenterY;
        return x * x + y * y;
    }
}
