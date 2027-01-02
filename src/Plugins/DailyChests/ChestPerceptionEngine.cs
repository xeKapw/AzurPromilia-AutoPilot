using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using OpenCvSharp;

namespace Apap.Plugins.DailyChests;

public sealed record ChestVisionOptions(string ModelPath, string TemplateDirectory)
{
    public bool ReadHudRewards { get; init; } = true;
    public BossBarOptions BossBar { get; init; } = BossBarOptions.Default;
    public double ChestConfidence { get; init; } = .45;
    public double MimicConfidence { get; init; } = .65;
    public double CombatMimicConfidence { get; init; } = .50;
    public double CandidateScore { get; init; } = .25;
    public double BottomHudExcludeY { get; init; } = .87;
    public double NmsIou { get; init; } = .45;
    public int MaxDetections { get; init; } = 32;
    public double PromptScore { get; init; } = .85;
    public double PromptTextScore { get; init; } = .78;
    public double CurrencyScore { get; init; } = .69;
    public double EssenceScore { get; init; } = .90;
    public double MountOn { get; init; } = .80;
    public double MountOff { get; init; } = .67;
    public int MinDigitHeight { get; init; } = 1080;
    public int NativeDigitTemplateMinHeight { get; init; } = 1800;
    public double DenseStrokeCoverage { get; init; } = .055;
    public int DenseStrokeContrast { get; init; } = 110;
    public double DigitIou { get; init; } = .82;
    public double DigitMargin { get; init; } = .08;
    public int[] StrokeThresholds { get; init; } = [105, 120, 130];
    public long EpisodeGapMs { get; init; } = 600;
    public int InferenceThreads { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
}

/// <summary>Single consumer. No Frame reference or borrowed pixel buffer survives Inspect.</summary>
public sealed class ChestPerceptionEngine : IChestPerceptionEngine
{
    private readonly ChestVisionOptions _options;
    private readonly ReadText? _readText;
    private readonly ReadChestLabels? _labels;
    private readonly string _locale;
    private readonly ChestHud _hud;
    private readonly ChestRewardTracker _tracker;
    private readonly ChestHealthBars _bars = new();
    private readonly Mat _native = new(), _combat = new(), _resized = new();
    private readonly InferenceSession _session;
    private readonly RunOptions _run = new();
    private readonly OrtValue _tensor;
    private readonly int _width, _height;
    private ChestPerceptionSnapshot? _last;
    private long _captureId;
    private bool _inferred;
    private bool _disposed;

    public IReadOnlyList<(bool Mimic, ChestDetectionBox Box)> Detections { get; private set; } = [];
    public double LastPromptScore { get; private set; }
    public double LastPromptTextScore { get; private set; }

    public ChestPerceptionEngine(ChestVisionOptions options, ReadText? readText = null, string locale = "zh-CN",
        ReadChestLabels? labels = null)
    {
        _options = options;
        _readText = readText;
        _labels = labels;
        _locale = locale;
        _tracker = new(options.EpisodeGapMs);
        _hud = new(options);
        try
        {
            options.BossBar.Validate();
            if (options.EpisodeGapMs <= 0 || !ChestAmountParser.ValidHeights(options.MinDigitHeight, options.NativeDigitTemplateMinHeight) ||
                options.MaxDetections < 1 || options.DenseStrokeContrast is < 1 or > 255 ||
                options.StrokeThresholds.Length == 0 || options.InferenceThreads < 1 ||
                new[] { options.CandidateScore, options.BottomHudExcludeY, options.NmsIou, options.ChestConfidence, options.MimicConfidence, options.CombatMimicConfidence,
                    options.PromptScore, options.PromptTextScore, options.CurrencyScore, options.EssenceScore, options.MountOn, options.MountOff,
                    options.DigitIou, options.DigitMargin, options.DenseStrokeCoverage }.Any(s => !double.IsFinite(s) || s is <= 0 or > 1) ||
                options.BottomHudExcludeY < 0.5)
                throw new DataError("dailyChests.invalidVisionOptions");
            _hud.Load();
            using var config = new SessionOptions { IntraOpNumThreads = options.InferenceThreads };
            _session = new InferenceSession(options.ModelPath, config);
            var shape = _session.InputMetadata.Single().Value.Dimensions;
            if (shape is not [1, 3, > 0, > 0]) throw new DataError("dailyChests.invalidModel");
            (_height, _width) = (shape[2], shape[3]);
            _tensor = OrtValue.CreateAllocatedTensorValue(OrtAllocator.DefaultInstance,
                TensorElementType.Float, [1, 3, _height, _width]);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tensor?.Dispose();
        _run.Dispose();
        _session?.Dispose();
        _hud.Dispose();
        _bars.Dispose();
        _native.Dispose();
        _combat.Dispose();
        _resized.Dispose();
    }

    public void ResetForNewRun()
    {
        _last = null;
        Detections = [];
        LastPromptScore = 0;
        LastPromptTextScore = 0;
        _tracker.Reset();
    }

    public BossBarOptions BossBar => _options.BossBar;

    public static BossBarReading DetectBossHpBar(Frame frame, BossBarOptions? options = null) =>
        (options ?? BossBarOptions.Default).Measure(frame.Pixels, frame.Width, frame.Height, frame.Stride);

    public ChestPerceptionSnapshot Inspect(Frame frame, Scene scene, long nowMs) => Inspect(frame, scene, nowMs, true);

    public ChestPerceptionSnapshot Inspect(Frame frame, Scene scene, long nowMs, bool detectObjects)
    {
        var prior = Prepare(frame, nowMs, detectObjects, out var hud, out long stamp);
        return prior ?? Complete(frame, scene, stamp, detectObjects, hud, null);
    }

    public ValueTask<ChestPerceptionSnapshot> InspectAsync(Frame frame, Scene scene, long nowMs, CancellationToken cancel = default)
        => InspectAsync(frame, scene, nowMs, true, cancel);

    public ValueTask<ChestPerceptionSnapshot> InspectAsync(Frame frame, Scene scene, long nowMs, bool detectObjects,
        CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        var prior = Prepare(frame, nowMs, detectObjects, out var hud, out long stamp);
        if (prior != null) return ValueTask.FromResult(prior);
        if (_labels != null && _readText != null)
            return WithLabelsAsync(frame, scene, stamp, detectObjects, hud, cancel);
        if (hud.Currency && hud.Amount == null && hud.LowRoi.Width > 0 && _readText != null)
            return WithOcrAsync(frame, scene, stamp, detectObjects, hud, cancel);
        return ValueTask.FromResult(Complete(frame, scene, stamp, detectObjects, hud, null));
    }

    private async ValueTask<ChestPerceptionSnapshot> WithLabelsAsync(Frame frame, Scene scene, long stamp,
        bool detectObjects, ChestHud.Reading hud, CancellationToken cancel)
    {
        var labels = await _labels!(frame, _readText!, hud.Prompt, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        int? amount = ChestAmountParser.ParseYuniAmount(labels.Amounts);
        return Complete(frame, scene, stamp, detectObjects, hud with
        {
            Prompt = labels.Prompt, PromptScore = !hud.Prompt && labels.Prompt ? 1 : hud.PromptScore,
            Currency = amount.HasValue, Amount = null, LowRoi = default, Essence = labels.Essence
        }, amount);
    }

    private async ValueTask<ChestPerceptionSnapshot> WithOcrAsync(Frame frame, Scene scene, long stamp,
        bool detectObjects, ChestHud.Reading hud, CancellationToken cancel)
    {
        using var image = _hud.OcrImage(_native, hud.LowRoi);
        var hits = await _readText!(image, image.Content, _locale, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        return Complete(frame, scene, stamp, detectObjects, hud, hits == null ? null : ChestAmountParser.ParseYuniAmount(hits));
    }

    private ChestPerceptionSnapshot? Prepare(Frame frame, long nowMs, bool detectObjects, out ChestHud.Reading hud, out long stamp)
    {
        hud = default;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_captureId != frame.CaptureId || _last is { } previous &&
            (previous.NativeHeight != frame.Height || previous.NativeWidth != frame.Width))
        {
            _captureId = frame.CaptureId;
            _last = null;
            _tracker.ChangeSource();
        }
        stamp = frame.CapturedMs > 0 ? frame.CapturedMs : nowMs;
        if (_last is { } prior && (frame.Sequence > 0 && frame.Sequence <= prior.FrameSequence ||
            stamp <= prior.CapturedMs))
        {
            if (!detectObjects || _inferred) return prior;
            if (frame.Sequence == prior.FrameSequence && stamp == prior.CapturedMs)
            {
                // Upgrade a HUD-only pass on the same frame without reissuing OCR or replaying the tracker.
                var (chest, mimic, combatMimic) = DetectObjects(true);
                return _last = prior with { BestChest = chest, BestMimic = mimic, CombatMimic = combatMimic };
            }
        }
        using var pixels = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Pixels, frame.Stride);
        Cv2.CvtColor(pixels, _native, ColorConversionCodes.BGRA2BGR);
        hud = _hud.Read(_native);
        return null;
    }

    private ChestPerceptionSnapshot Complete(Frame frame, Scene scene, long stamp, bool detectObjects,
        ChestHud.Reading hud, int? ocr)
    {
        int? amount = hud.Amount ?? ocr;
        if (!amount.HasValue && hud.LowRoi.Width > 0) amount = _hud.ReadEnlarged(_native, hud.LowRoi);
        var reward = _options.ReadHudRewards
            ? _tracker.Observe(frame.Sequence, stamp, hud.Currency, amount, hud.Essence)
            : new RewardEvidence();
        if ((hud.LowRoi.Width > 0 || ocr.HasValue) && reward.YuniAmount.HasValue)
            reward = reward with { EvidenceSource = ocr.HasValue ? "currency_ocr" : "digit_bank_enlarged" };
        if (_native.Height != 1080)
        {
            int combatW = Math.Max(1, (int)Math.Round(_native.Width * 1080.0 / _native.Height));
            Cv2.Resize(_native, _combat, new Size(combatW, 1080), 0, 0,
                _native.Height < _options.NativeDigitTemplateMinHeight ? InterpolationFlags.Cubic : InterpolationFlags.Area);
        }
        var hp = _bars.Detect(_native.Height == 1080 ? _native : _combat);
        var (chest, mimic, combatMimic) = DetectObjects(detectObjects);
        LastPromptScore = hud.PromptScore;
        LastPromptTextScore = hud.PromptTextScore;
        return _last = new(frame.Sequence, stamp, frame.Width, frame.Height, hud.Prompt, hud.Mount, scene.Flying,
            chest, mimic, hp, reward, DetectBossHpBar(frame, BossBar).Hit, combatMimic);
    }

    private (ChestDetectionBox? Chest, ChestDetectionBox? Mimic, ChestDetectionBox? CombatMimic) DetectObjects(bool detectObjects)
    {
        Detections = detectObjects ? Infer() : [];
        _inferred = detectObjects;
        var chest = Detections.FirstOrDefault(d => !d.Mimic && d.Box.Confidence >= _options.ChestConfidence).Box;
        var mimic = Detections.FirstOrDefault(d => d.Mimic && d.Box.Confidence >= _options.MimicConfidence).Box;
        var combatMimic = mimic ?? Detections.FirstOrDefault(d => d.Mimic && d.Box.Confidence >= _options.CombatMimicConfidence).Box;
        return (chest, mimic, combatMimic);
    }

    private static void Suppress(Mat image, Rect roi)
    {
        roi = roi.Intersect(new Rect(0, 0, image.Width, image.Height));
        if (roi.Width <= 0 || roi.Height <= 0) return;
        using var area = new Mat(image, roi);
        using var thumb = new Mat();
        Cv2.Resize(area, thumb, new Size(Math.Max(1, roi.Width / 75), Math.Max(1, roi.Height / 75)),
            0, 0, InterpolationFlags.Area);
        Cv2.Resize(thumb, area, roi.Size, 0, 0, InterpolationFlags.Linear);
    }

    private List<(bool Mimic, ChestDetectionBox Box)> Infer()
    {
        int w = _native.Width, h = _native.Height;
        double ratio = 1035.0 / h;
        int pad = (int)Math.Floor((1920 - Math.Round(w * ratio)) / 2);
        int X(int x) => Math.Clamp((int)Math.Round((x - pad) / ratio), 0, w);
        int Y(int y) => (int)Math.Round(y / ratio);
        var nativeBars = _bars.Detect(_native);
        Suppress(_native, Rect.FromLTRB(X(1068), Y(515), X(1475), Y(580)));
        int dx = (int)Math.Round(380 * (h / 2070.0));
        foreach (var bar in nativeBars)
        {
            int x = (int)Math.Round(bar.CenterX * w), y = (int)Math.Round(bar.CenterY * h);
            Suppress(_native, Rect.FromLTRB(x - dx, y - Y(65), x + dx, y + (int)Math.Round(21 * (h / 2070.0))));
        }
        var rect = Rect.FromLTRB(X(240), Y(50), X(1680), Y(986));
        using var crop = new Mat(_native, rect);
        double scale = Math.Min((double)_width / crop.Width, (double)_height / crop.Height);
        int rw = (int)Math.Round(crop.Width * scale), rh = (int)Math.Round(crop.Height * scale);
        int left = (_width - rw) / 2, top = (_height - rh) / 2;
        Cv2.Resize(crop, _resized, new Size(rw, rh), 0, 0, InterpolationFlags.Linear);
        var rgb = _tensor.GetTensorMutableDataAsSpan<float>();
        var data = _resized.AsSpan<Vec3b>();
        const float unit = 1f / 255;
        rgb.Fill(114 * unit);
        int plane = _height * _width;
        for (int y = 0; y < rh; y++)
        {
            int dst = (y + top) * _width + left;
            for (int x = 0; x < rw; x++, dst++)
            {
                var p = data[y * rw + x];
                rgb[dst] = p.Item2 * unit;
                rgb[plane + dst] = p.Item1 * unit;
                rgb[2 * plane + dst] = p.Item0 * unit;
            }
        }
        using var outputs = _session.Run(_run, _session.InputNames, [_tensor], _session.OutputNames);
        var result = outputs.First();
        if (result.GetTensorTypeAndShape().Shape is not [1, 6, > 0]) throw new DataError("dailyChests.invalidModel");
        var raw = result.GetTensorDataAsSpan<float>();
        int n = raw.Length / 6;
        var candidates = new List<(bool Mimic, ChestDetectionBox Box)>();
        double MapX(double x) => (Math.Clamp((x - left) / scale, 0, rect.Width) + rect.Left) / w;
        double MapY(double y) => (Math.Clamp((y - top) / scale, 0, rect.Height) + rect.Top) / h;
        for (int i = 0; i < n; i++)
        {
            float a = raw[4 * n + i], b = raw[5 * n + i];
            if (Math.Max(a, b) <= _options.CandidateScore) continue;
            double cx = raw[i], cy = raw[i + n], dx2 = raw[i + 2 * n] * .5, dy2 = raw[i + 3 * n] * .5;
            double l = MapX(cx - dx2), r = MapX(cx + dx2), t = MapY(cy - dy2), bottom = MapY(cy + dy2);
            var box = new ChestDetectionBox((l + r) / 2, (t + bottom) / 2, r - l, bottom - t, Math.Max(a, b));
            bool isMimic = b > a;
            if (box.IsValid && (isMimic || ChestFlightMath.IsAboveBottomHud(box, _options.BottomHudExcludeY)))
                candidates.Add((isMimic, box));
        }
        var kept = new List<(bool Mimic, ChestDetectionBox Box)>();
        foreach (var d in candidates.OrderByDescending(d => d.Box.Confidence))
        {
            if (kept.Any(k => k.Mimic == d.Mimic && IoU(k.Box, d.Box) > _options.NmsIou)) continue;
            kept.Add(d);
            if (kept.Count >= _options.MaxDetections) break;
        }
        return kept;
    }

    public static double IoU(ChestDetectionBox a, ChestDetectionBox b)
    {
        static double Overlap(double x, double y, double w, double v) =>
            Math.Max(0, Math.Min(Math.Min(w, v), (w + v) / 2 - Math.Abs(x - y)));
        double intersection = Overlap(a.CenterX, b.CenterX, a.Width, b.Width) *
            Overlap(a.CenterY, b.CenterY, a.Height, b.Height);
        return intersection <= 0 ? 0 : intersection / (a.Width * a.Height + b.Width * b.Height - intersection);
    }
}
