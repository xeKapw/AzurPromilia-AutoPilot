using OpenCvSharp;

namespace Apap.Localization;

internal static class MinimapRotation
{
    private const int MinimumInliers = 8;
    private const double ResidualLimit = 2.5;
    internal readonly record struct Match(Point2f Query, Point2f Reference);
    internal sealed record Model(double CenterX, double CenterY, double Heading, bool[] Inliers, int Count);

    public static Model? Fit(IReadOnlyList<Match> matches)
    {
        if (matches.Count < MinimumInliers)
            return null;

        var source = matches.Select(match => match.Query).ToArray();
        var target = matches.Select(match => match.Reference).ToArray();
        using var from = Mat.FromPixelData(matches.Count, 1, MatType.CV_32FC2, source);
        using var to = Mat.FromPixelData(matches.Count, 1, MatType.CV_32FC2, target);
        using var transform = Cv2.EstimateAffinePartial2D(from, to, method: RobustEstimationAlgorithms.RANSAC,
            ransacReprojThreshold: ResidualLimit, maxIters: 2000, confidence: 0.995);
        if (transform is null || transform.Empty())
            return null;

        var a = transform.At<double>(0, 0);
        var b = transform.At<double>(1, 0);
        var tx = transform.At<double>(0, 2);
        var ty = transform.At<double>(1, 2);
        var scale = double.Hypot(a, b);
        if (!double.IsFinite(scale) || scale is < 0.75 or > 1.30 || !double.IsFinite(tx) || !double.IsFinite(ty))
            return null;

        var inliers = new bool[matches.Count];
        var positions = new List<Point2f>();
        for (var i = 0; i < matches.Count; i++)
        {
            var (query, reference) = matches[i];
            var dx = a * query.X - b * query.Y + tx - reference.X;
            var dy = b * query.X + a * query.Y + ty - reference.Y;
            if (double.Hypot(dx, dy) > ResidualLimit)
                continue;
            inliers[i] = true;
            positions.Add(query);
        }

        const double centerX = MinimapSampling.QueryCenterX;
        const double centerY = MinimapSampling.QueryCenterY;
        var unique = positions.Distinct().ToArray();
        if (unique.Length < MinimumInliers || unique.Max(p => p.X) - unique.Min(p => p.X) < 42
            || unique.Max(p => p.Y) - unique.Min(p => p.Y) < 42
            || unique.Select(p => (p.X >= centerX, p.Y >= centerY)).Distinct().Count() < 3
            || Cv2.ContourArea(Cv2.ConvexHull(unique)) < 1200)
            return null;

        // The screen's upward unit vector becomes (b, -a) in map-image coordinates.
        var heading = (Math.Atan2(a, b) * 180 / Math.PI + 360) % 360;
        return new Model(a * centerX - b * centerY + tx, b * centerX + a * centerY + ty, heading, inliers, unique.Length);
    }
}
