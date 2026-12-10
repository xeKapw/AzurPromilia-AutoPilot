using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Apap.Capture;
using Apap.Localization;
using Apap.Maps;
using OpenCvSharp;

const string Usage = """
    Apap.Localization.Probe <map-id> <map.png> <prior-x> <prior-y> image <screenshot> [search-m]
    Apap.Localization.Probe <map-id> <map.png> <prior-x> <prior-y> window <HWND decimal> <capture-host.exe> [search-m]
    用已知位置附近的北向小地图估算 XY。window 只读采样 10 秒。
    """;
if (args.Length == 1 && args[0] == "--help")
{
    Console.WriteLine(Usage);
    return 0;
}

if (args.Length < 6 || MapCatalog.Official.Find(args[0]) is not { } map
    || !TryNumber(args[2], out var x) || !TryNumber(args[3], out var y))
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var mode = args[4];
var required = mode switch { "image" => 6, "window" => 7, _ => 0 };
var radius = 60.0;
if (required == 0 || args.Length < required || args.Length > required + 1
    || (args.Length > required && !TryNumber(args[required], out radius)) || radius is <= 0 or > 250)
{
    Console.Error.WriteLine(Usage);
    return 2;
}

var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
try
{
    using var chart = Cv2.ImRead(args[1], ImreadModes.Grayscale);
    using var localizer = new MinimapLocalizer(chart, map);
    var headingMatcher = LoadHeading(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
    if (mode == "image")
    {
        using var screenshot = Cv2.ImRead(args[5], ImreadModes.Color);
        var fix = localizer.Locate(screenshot, x, y, radius);
        screenshot.GetArray(out Vec3b[] pixels);
        var flightHud = FlightHud.Read(MemoryMarshal.AsBytes(pixels.AsSpan()), screenshot.Width, screenshot.Height);
        Console.WriteLine(JsonSerializer.Serialize(new { fix, headingDegrees = MinimapHeading.Read(screenshot),
            arrow = headingMatcher?.Read(screenshot), flightHud }, json));
        return fix.Accepted ? 0 : 1;
    }

    if (!long.TryParse(args[5], NumberStyles.None, CultureInfo.InvariantCulture, out var handle)
        || handle <= 0 || handle > nint.MaxValue)
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    using var capture = await NativeWindowCapture.StartAsync((nint)handle, args[6]);
    var time = Stopwatch.StartNew();
    var acceptedFrames = 0;
    while (time.Elapsed < TimeSpan.FromSeconds(10))
    {
        var captured = capture.ReadFrame(TimeSpan.FromMilliseconds(250));
        if (captured is null)
            continue;

        using var frame = Mat.FromPixelData(capture.Height, capture.Width, MatType.CV_8UC3, captured.Bgr.ToArray());
        var fix = localizer.Locate(frame, x, y, radius);
        var heading = MinimapHeading.Read(frame);
        var publicationAgeMs = Stopwatch.GetElapsedTime(captured.PublishedTicks).TotalMilliseconds;
        var sourceAgeMs = captured.SourceQpcTicks is long source ? Stopwatch.GetElapsedTime(source).TotalMilliseconds : (double?)null;
        var fresh = sourceAgeMs is >= 0 and <= 500;
        if (fresh && fix.Accepted)
        {
            x = fix.X!.Value;
            y = fix.Y!.Value;
            acceptedFrames++;
        }

        Console.WriteLine(JsonSerializer.Serialize(new { captured.Sequence, publicationAgeMs, sourceAgeMs, fresh, fix,
            headingDegrees = heading, arrow = headingMatcher?.Read(frame), flightHud = FlightHud.Read(captured.Bgr.Span, capture.Width, capture.Height) }, json));
        await Task.Delay(250);
    }
    return acceptedFrames > 0 ? 0 : 1;
}
catch (Exception error) when (error is IOException or ArgumentException or Win32Exception or TimeoutException
    or UnauthorizedAccessException or OpenCVException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static bool TryNumber(string text, out double value) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
    && double.IsFinite(value);

static MinimapArrowMatcher? LoadHeading(string directory)
{
    var spriteFile = Path.Combine(directory, "arrow_sprite_bgr.png");
    var alphaFile = Path.Combine(directory, "arrow_sprite_alpha.png");
    if (!File.Exists(spriteFile) || !File.Exists(alphaFile))
        return null;
    using var sprite = Cv2.ImDecode(File.ReadAllBytes(spriteFile), ImreadModes.Color);
    using var alpha = Cv2.ImDecode(File.ReadAllBytes(alphaFile), ImreadModes.Grayscale);
    return new MinimapArrowMatcher(sprite, alpha);
}
