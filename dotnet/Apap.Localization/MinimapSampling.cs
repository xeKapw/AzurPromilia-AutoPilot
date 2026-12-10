using OpenCvSharp;

namespace Apap.Localization;

internal static class MinimapSampling
{
    public const int ReferenceWidth = 1920;
    public const int ReferenceHeight = 1080;
    public const int QueryHalf = 83;
    public const int QuerySize = 2 * QueryHalf + 1;
    public const double RadiusPixels = 92.8;
    public const double RadiusMeters = 60;
    public const double QueryCenterX = QueryHalf + 0.5;
    public const double QueryCenterY = QueryHalf;
    private const double CenterX = 144.5;
    private const double CenterY = 123;

    public static bool IsSupported(Mat frame) => !frame.Empty() && frame.Type() == MatType.CV_8UC3
        && Math.Abs((double)frame.Cols / frame.Rows - (double)ReferenceWidth / ReferenceHeight) <= 0.015;

    public static void CropGray(Mat frame, Mat output)
    {
        using var sampled = CropBgr(frame);
        Cv2.CvtColor(sampled, output, ColorConversionCodes.BGR2GRAY);
    }

    public static Mat CropBgr(Mat frame, int half = QueryHalf)
    {
        var size = 2 * half + 1;
        if (frame.Cols == ReferenceWidth && frame.Rows == ReferenceHeight)
            return new Mat(frame, new Rect((int)CenterX - half, (int)CenterY - half, size, size));

        var scale = (double)frame.Rows / ReferenceHeight;
        var sampled = new Mat();
        Sample(frame, sampled, size, scale, scale, CenterX * frame.Cols / ReferenceWidth,
            CenterY * scale, half + 0.5, half);
        return sampled;
    }

    public static void FillQueryMask(Mat mask)
    {
        const double inner = 30;
        const double outer = RadiusPixels - 8 - 2;
        for (var y = 0; y < QuerySize; y++)
        for (var x = 0; x < QuerySize; x++)
        {
            var dx = x - QueryCenterX;
            var dy = y - QueryCenterY;
            var squared = dx * dx + dy * dy;
            if (squared >= inner * inner && squared <= outer * outer)
                mask.Set(y, x, (byte)255);
        }
    }

    public static void Sample(Mat input, Mat output, int size, double scaleX, double scaleY,
        double sourceCenterX, double sourceCenterY, double targetCenterX, double targetCenterY)
    {
        using var transform = new Mat(2, 3, MatType.CV_64FC1, Scalar.All(0));
        transform.Set(0, 0, scaleX);
        transform.Set(1, 1, scaleY);
        transform.Set(0, 2, sourceCenterX - targetCenterX * scaleX);
        transform.Set(1, 2, sourceCenterY - targetCenterY * scaleY);
        Cv2.WarpAffine(input, output, transform, new Size(size, size),
            InterpolationFlags.Linear | InterpolationFlags.WarpInverseMap, BorderTypes.Constant);
    }
}
