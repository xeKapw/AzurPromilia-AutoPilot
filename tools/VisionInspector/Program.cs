using Apap.Core;
using Apap.Games.AzurPromilia.Farm;
using Apap.Games.AzurPromilia.Vision;
using Apap.Windows;
using OpenCvSharp;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

static string? Option(string[] args, string key)
{
    int index = Array.IndexOf(args, key);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

static double Number(string? value, double fallback) =>
    double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
        ? result : fallback;

static IEnumerable<string> Inputs(string input)
{
    if (input == "-")
    {
        while (Console.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) yield return line;
    }
    else if (Directory.Exists(input))
    {
        foreach (var file in Directory.EnumerateFiles(input).Order(StringComparer.OrdinalIgnoreCase))
            if (Path.GetExtension(file).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp")
                yield return file;
    }
    else yield return input;
}

static void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));

static bool IsDataError(Exception exception) => exception is IOException or InvalidDataException or
    UnauthorizedAccessException or OpenCVException or JsonException or ArgumentException or
    DllNotFoundException or TypeInitializationException;

static async Task<int> Inspect(string[] args)
{
    string? input = Option(args, "--input");
    string root = Option(args, "--visual") ?? "content/games/azur-promilia/visual";
    string locale = Option(args, "--locale") ?? "zh-CN";
    string? map = Option(args, "--map");
    if (args.Contains("--camera-atlas") && map != null && Option(args, "--output") is { } output)
        return CameraAtlas.Build(map, output, Number(Option(args, "--meters-per-pixel"), .256348),
            Number(Option(args, "--mini-meters-per-pixel"), .5845), Option(args, "--camera-cache"));
    bool cropped = args.Contains("--crop");
    if (input == null || cropped && map == null)
    {
        Emit(new { error = "vision.args" });
        return 2;
    }

    if (args.Contains("--lock-star"))
    {
        int runs = (int)Math.Clamp(Number(Option(args, "--runs"), 1), 1, 1000);
        int inspected = 0;
        foreach (string path in Inputs(input))
        {
            using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
            if (image.Width != 1920 || image.Height != 1080)
            {
                Emit(new { file = Path.GetFileName(path), error = "vision.size" });
                return 2;
            }
            var times = new double[runs];
            if (runs > 1) for (int i = 0; i < 20; i++) LockStar.Find(image);
            OpenCvSharp.Point? hit = null;
            for (int i = 0; i < runs; i++)
            {
                long start = Stopwatch.GetTimestamp();
                hit = LockStar.Find(image);
                times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Array.Sort(times);
            Emit(new { file = Path.GetFileName(path), x = hit?.X, y = hit?.Y, runs,
                medianMs = times[runs / 2], p95Ms = times[(int)Math.Ceiling(runs * .95) - 1] });
            inspected++;
        }
        return inspected > 0 ? 0 : 2;
    }

    double atlasScale = Number(Option(args, "--meters-per-pixel"), .256348);
    double miniScale = Number(Option(args, "--mini-meters-per-pixel"), .5845);
    WorldPoint? anchor = Option(args, "--near")?.Split(',') is [var x, var y]
        ? new WorldPoint(Number(x, 0), Number(y, 0)) : null;
    using var atlas = map is null ? null : new MapLocator(map, atlasScale, miniScale);
    string? models = Option(args, "--models");
    bool boxesOnly = !cropped && args.Contains("--combat-boxes");
    using var sensor = cropped || boxesOnly ? null : new GameVision(root, locale, GameDevice.ReadTextAsync, models,
        ocrEngine: Option(args, "--ocr") ?? (models is not null ? "onnx" : "windows"));
    int failures = 0, count = 0;
    foreach (var path in Inputs(input))
    {
        count++;
        string file = Path.GetFileName(path);
        try
        {
            using var frame = GameVision.Photograph(File.ReadAllBytes(path));
            if (args.Contains("--read-crop") && sensor != null)
            {
                var words = await sensor.ReadHudText(frame, frame.Content, locale, CancellationToken.None);
                Emit(new { file, lines = InteractionRows.Lines(words, frame.Content) });
                continue;
            }
            if (boxesOnly)
            {
                using var reader = new CombatOverlayReader(root, locale, models, GameDevice.ReadTextAsync);
                var at = Stopwatch.GetTimestamp();
                var boxes = reader.Read(frame, args.Contains("--names"), args.Contains("--unpaired"));
                Emit(new { file, frame.Width, frame.Height, elapsedMs = Stopwatch.GetElapsedTime(at).TotalMilliseconds,
                    boxes = boxes.Select(b => new { b.Label, b.Area, b.Detail, style = b.Style.ToString(), b.Circle }) });
                continue;
            }
            var start = Stopwatch.GetTimestamp();
            if (!cropped && args.Contains("--lock-crop"))
            {
                using var image = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Pixels, frame.Stride);
                using var bgr = new Mat();
                Cv2.CvtColor(image, bgr, ColorConversionCodes.BGRA2BGR);
                Emit(new { file, locked = sensor!.ReadLockCrop(frame), fast = LockStar.Find(bgr).HasValue });
                continue;
            }
            if (!cropped && args.Contains("--combat-only"))
            {
                var marks = sensor!.ReadCombat(frame);
                Emit(new { file, frame.Width, frame.Height, locked = marks?.Locked, combo = marks?.Combo,
                    bar = BossBar.Read(frame, bossSite: args.Contains("--boss-site")), hud = BossBar.SkillHudVisible(frame),
                    elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds });
                continue;
            }
            Scene? scene = null;
            MiniFix? mini = null;
            MapFix? fix = null;
            if (cropped)
            {
                int diameter = (int)Math.Round(Math.Min(frame.Width, frame.Height) * Number(Option(args, "--diameter-ratio"), 1));
                var region = new PixelRect((frame.Width - diameter) / 2, (frame.Height - diameter) / 2, diameter, diameter);
                mini = atlas!.LocateMini(frame, region, anchor, args.Contains("--wide"));
            }
            else
            {
                scene = await sensor!.ObserveAsync(frame, Option(args, "--previous"), Option(args, "--target"), CancellationToken.None,
                    args.Contains("--boss-challenges") ? TeleportRead.Challenges :
                    args.Contains("--boss-detail") ? TeleportRead.Boss :
                    args.Contains("--node-options") ? TeleportRead.Options : TeleportRead.None,
                    farm: args.Contains("--farm"));
                if (atlas != null)
                {
                    mini = atlas.LocateMini(frame, scene, anchor, args.Contains("--wide"));
                    if (scene.Page is "ap.map" or "ap.region" || args.Contains("--register"))
                        fix = atlas.LocateMap(frame, scene);
                }
            }
            double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (args.Contains("--precise") && atlas != null && scene != null)
            {
                long fitStart = Stopwatch.GetTimestamp();
                var refined = mini?.Position is { } seed
                    ? atlas.LocatePrecise(frame, scene, seed, CancellationToken.None) : null;
                Emit(new { file, scene.Page, seed = mini?.Position, precise = refined?.Position,
                    score = mini?.Score, fitMs = Stopwatch.GetElapsedTime(fitStart).TotalMilliseconds });
            }
            else if (args.Contains("--inspect-anchor"))
            {
                var center = frame.Content.Center;
                Emit(new { file, scene?.Page, scene?.Overlay, button = scene?.Hits.ContainsKey("teleport"),
                    title = scene?.Hits.ContainsKey("teleportTitle"), origin = fix?.Unproject(center),
                    scene?.Challenges, fix?.Inliers,
                    options = scene?.Interactions.Length,
                    projected = anchor is { } point ? fix?.Project(point) : null, elapsedMs });
            }
            else Emit(new { file, frame.Width, frame.Height, scene, mini, fix, elapsedMs });
        }
        catch (Exception e) when (IsDataError(e))
        {
            Emit(new { file, error = "vision.read", kind = e.GetType().Name });
            failures++;
        }
    }
    if (count > 0) return failures == 0 ? 0 : 1;
    Emit(new { error = "vision.empty" });
    return 2;
}

try
{
    return await Inspect(args);
}
catch (Exception e) when (IsDataError(e))
{
    Emit(new { error = "vision.config", kind = e.GetType().Name });
    return 2;
}
