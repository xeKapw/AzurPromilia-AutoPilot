using Apap.Maps;
using OpenCvSharp;
using OpenCvSharp.Features2D;

namespace Apap.Localization;

public enum LocalizationFailure
{
    None,
    UnsupportedFrame,
    InvalidPrior,
    InsufficientFeatures,
    NoConsensus,
    CompetingLocations,
}

public sealed record MinimapFix(LocalizationFailure Failure, int Matches = 0, int Inliers = 0,
    int CompetingInliers = 0, double? X = null, double? Y = null)
{
    public bool Accepted => Failure == LocalizationFailure.None;
    public double? CameraHeadingDegrees { get; init; }
}

/// <summary>Estimates a minimap pose within a caller-supplied neighbourhood of the map.</summary>
public sealed class MinimapLocalizer : IDisposable
{
    private const double MatchRatio = 0.85;
    private const double ConsensusPixels = 3;
    private const int MinimumInliers = 6;
    private const double MaximumSearchMeters = 250;
    private readonly MapCalibration _map;
    private readonly Mat _chart;
    private readonly Mat _queryMask;
    private readonly SIFT _sift;
    private readonly double _queryPixelsPerUnit;
    private bool _disposed;

    public MinimapLocalizer(Mat chart, MapCalibration map)
    {
        ArgumentNullException.ThrowIfNull(chart);
        ArgumentNullException.ThrowIfNull(map);
        if (!Positive(map.WidthUnits) || !Positive(map.HeightUnits) || !Positive(map.UnitsPerMeter))
            throw new ArgumentException("需要有效的地图宽度、高度和比例标定。", nameof(map));
        if (chart.Empty() || (chart.Type() != MatType.CV_8UC1 && chart.Type() != MatType.CV_8UC3)
            || Math.Abs(chart.Cols * map.HeightUnits / (chart.Rows * map.WidthUnits) - 1) > 0.001)
            throw new ArgumentException("地图图片必须是与标定比例相符的灰度或 BGR 底图。", nameof(chart));

        _map = map;
        _queryPixelsPerUnit = MinimapSampling.RadiusPixels / (MinimapSampling.RadiusMeters * map.UnitsPerMeter);
        _chart = new Mat();
        _queryMask = new Mat(MinimapSampling.QuerySize, MinimapSampling.QuerySize, MatType.CV_8UC1, Scalar.All(0));
        if (chart.Type() == MatType.CV_8UC1) chart.CopyTo(_chart);
        else Cv2.CvtColor(chart, _chart, ColorConversionCodes.BGR2GRAY);
        MinimapSampling.FillQueryMask(_queryMask);
        _sift = SIFT.Create();
    }

    public MinimapFix Locate(Mat frame, double priorX, double priorY, double searchRadiusMeters)
        => Locate(frame, priorX, priorY, searchRadiusMeters, cameraUp: false);

    /// <summary>Fits rotated terrain to read the camera's world heading when the client minimap follows the camera.</summary>
    public MinimapFix LocateCameraUp(Mat frame, double priorX, double priorY, double searchRadiusMeters)
        => Locate(frame, priorX, priorY, searchRadiusMeters, cameraUp: true);

    private MinimapFix Locate(Mat frame, double priorX, double priorY, double searchRadiusMeters, bool cameraUp)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(frame);
        if (!MinimapSampling.IsSupported(frame))
            return new(LocalizationFailure.UnsupportedFrame);
        if (!InChart(priorX, priorY) || !Positive(searchRadiusMeters) || searchRadiusMeters > MaximumSearchMeters)
            return new(LocalizationFailure.InvalidPrior);

        using var query = new Mat();
        using var queryDescriptors = new Mat();
        MinimapSampling.CropGray(frame, query);
        _sift.DetectAndCompute(query, _queryMask, out var queryPoints, queryDescriptors);
        if (queryPoints.Length < MinimumInliers)
            return new(LocalizationFailure.InsufficientFeatures);

        var searchPixels = searchRadiusMeters * (MinimapSampling.RadiusPixels / MinimapSampling.RadiusMeters);
        var half = MinimapSampling.QueryHalf + (int)Math.Ceiling(searchPixels) + 8;
        using var reference = new Mat();
        using var referenceMask = new Mat(2 * half + 1, 2 * half + 1, MatType.CV_8UC1, Scalar.All(0));
        using var referenceDescriptors = new Mat();
        SampleReference(reference, referenceMask, priorX, priorY, half);
        _sift.DetectAndCompute(reference, referenceMask, out var referencePoints, referenceDescriptors);
        if (referencePoints.Length < MinimumInliers)
            return new(LocalizationFailure.InsufficientFeatures);

        using var matcher = new BFMatcher(NormTypes.L2);
        var pairs = matcher.KnnMatch(queryDescriptors, referenceDescriptors, 2);
        var votes = new List<Offset>();
        var correspondences = new List<MinimapRotation.Match>();
        var usedReferencePoints = new HashSet<int>();
        foreach (var match in pairs.Where(pair => pair.Length == 2 && pair[0].Distance < MatchRatio * pair[1].Distance)
            .Select(pair => pair[0]).OrderBy(match => match.Distance))
        {
            var a = queryPoints[match.QueryIdx].Pt;
            var b = referencePoints[match.TrainIdx].Pt;
            if (cameraUp)
            {
                if (usedReferencePoints.Add(match.TrainIdx))
                    correspondences.Add(new MinimapRotation.Match(a, b));
                continue;
            }
            var vote = new Offset(b.X - a.X + MinimapSampling.QueryCenterX - half,
                b.Y - a.Y + MinimapSampling.QueryCenterY - half);
            if (vote.LengthSquared <= searchPixels * searchPixels && usedReferencePoints.Add(match.TrainIdx))
                votes.Add(vote);
        }

        return cameraUp ? ResolveRotated(correspondences, priorX, priorY, half, searchPixels) : ResolveVotes(votes, priorX, priorY);
    }

    private void SampleReference(Mat reference, Mat mask, double priorX, double priorY, int half)
    {
        var chartPixelsPerUnitX = _chart.Cols / _map.WidthUnits;
        var chartPixelsPerUnitY = _chart.Rows / _map.HeightUnits;
        var x = _chart.Cols / 2.0 + priorX * chartPixelsPerUnitX;
        var y = _chart.Rows / 2.0 - priorY * chartPixelsPerUnitY;
        var sx = chartPixelsPerUnitX / _queryPixelsPerUnit;
        var sy = chartPixelsPerUnitY / _queryPixelsPerUnit;
        MinimapSampling.Sample(_chart, reference, 2 * half + 1, sx, sy, x, y, half, half);

        // Do not give SIFT a synthetic edge at the out-of-chart padding.
        var left = Math.Max(0, (int)Math.Ceiling(half - x / sx));
        var top = Math.Max(0, (int)Math.Ceiling(half - y / sy));
        var right = Math.Min(2 * half, (int)Math.Floor(half + (_chart.Cols - 1 - x) / sx));
        var bottom = Math.Min(2 * half, (int)Math.Floor(half + (_chart.Rows - 1 - y) / sy));
        if (right >= left && bottom >= top)
            Cv2.Rectangle(mask, new Rect(left, top, right - left + 1, bottom - top + 1), Scalar.All(255), -1);
    }

    private MinimapFix ResolveVotes(List<Offset> votes, double priorX, double priorY)
    {
        var centres = votes.Select(candidate => new
        {
            Candidate = candidate,
            Count = votes.Count(vote => vote.DistanceSquared(candidate) <= ConsensusPixels * ConsensusPixels),
        }).OrderByDescending(group => group.Count).ToArray();
        var best = centres.FirstOrDefault();
        if (best is null || best.Count < MinimumInliers)
            return new(LocalizationFailure.NoConsensus, votes.Count, best?.Count ?? 0);

        var second = centres.FirstOrDefault(group => group.Candidate.DistanceSquared(best.Candidate) > 4 * ConsensusPixels * ConsensusPixels);
        if (second is not null && second.Count * 4 >= best.Count * 3)
            return new(LocalizationFailure.CompetingLocations, votes.Count, best.Count, second.Count);

        var inliers = votes.Where(vote => vote.DistanceSquared(best.Candidate) <= ConsensusPixels * ConsensusPixels).ToArray();
        var x = priorX + inliers.Average(vote => vote.X) / _queryPixelsPerUnit;
        var y = priorY - inliers.Average(vote => vote.Y) / _queryPixelsPerUnit;
        return InChart(x, y)
            ? new(LocalizationFailure.None, votes.Count, best.Count, second?.Count ?? 0, x, y)
            : new(LocalizationFailure.NoConsensus, votes.Count, best.Count, second?.Count ?? 0);
    }

    private MinimapFix ResolveRotated(List<MinimapRotation.Match> matches, double priorX, double priorY, int half, double searchPixels)
    {
        var model = MinimapRotation.Fit(matches);
        if (model is null || double.Hypot(model.CenterX - half, model.CenterY - half) > searchPixels)
            return new(LocalizationFailure.NoConsensus, matches.Count);

        var remainder = matches.Where((_, index) => !model.Inliers[index]).ToArray();
        var rival = MinimapRotation.Fit(remainder);
        if (rival is not null && rival.Count * 4 >= model.Count * 3
            && double.Hypot(rival.CenterX - half, rival.CenterY - half) <= searchPixels)
            return new(LocalizationFailure.CompetingLocations, matches.Count, model.Count, rival.Count);

        var x = priorX + (model.CenterX - half) / _queryPixelsPerUnit;
        var y = priorY - (model.CenterY - half) / _queryPixelsPerUnit;
        return InChart(x, y)
            ? new MinimapFix(LocalizationFailure.None, matches.Count, model.Count, rival?.Count ?? 0, x, y)
                { CameraHeadingDegrees = model.Heading }
            : new(LocalizationFailure.NoConsensus, matches.Count, model.Count);
    }

    private bool InChart(double x, double y) => double.IsFinite(x) && double.IsFinite(y)
        && Math.Abs(x) <= _map.WidthUnits / 2 && Math.Abs(y) <= _map.HeightUnits / 2;

    private static bool Positive(double value) => double.IsFinite(value) && value > 0;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sift.Dispose();
        _queryMask.Dispose();
        _chart.Dispose();
    }

    private readonly record struct Offset(double X, double Y)
    {
        public double LengthSquared => X * X + Y * Y;
        public double DistanceSquared(Offset other) => new Offset(X - other.X, Y - other.Y).LengthSquared;
    }
}
