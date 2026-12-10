using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Apap.Capture;

const string usage = "Usage: Apap.Capture.Probe <window handle, decimal or 0xhex> [seconds: 1-120] [capture host path]";
if (args is ["--help"])
{
    Console.WriteLine(usage);
    return 0;
}

var seconds = 15;
if (args.Length is < 1 or > 3 || !TryParseWindow(args[0], out var handle)
    || (args.Length >= 2 && (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out seconds)
        || seconds is < 1 or > 120)))
{
    Console.Error.WriteLine(usage);
    return 2;
}

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("This probe requires Windows Graphics Capture.");
    return 1;
}

return await RunAsync(handle, seconds, args.Length == 3 ? args[2] : "native/apap_capture_host.exe");

static bool TryParseWindow(string text, out nint hwnd)
{
    var hex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    var value = hex ? text.AsSpan(2) : text.AsSpan();
    if (long.TryParse(value, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
        CultureInfo.InvariantCulture, out var number) && number > 0 && number <= nint.MaxValue)
    {
        hwnd = (nint)number;
        return true;
    }

    hwnd = 0;
    return false;
}

[SupportedOSPlatform("windows")]
static async Task<int> RunAsync(nint hwnd, int seconds, string hostPath)
{
    using var cancelled = new CancellationTokenSource();
    ConsoleCancelEventHandler onCancel = (_, args) => { args.Cancel = true; cancelled.Cancel(); };
    Console.CancelKeyPress += onCancel;
    try
    {
        using var capture = await NativeWindowCapture.StartAsync(hwnd, hostPath, cancelled.Token);
        Console.WriteLine($"Window 0x{hwnd:X}: {capture.Width}x{capture.Height}; sampling for {seconds} seconds.");
        var elapsed = Stopwatch.StartNew();
        var nextReport = 1.0;
        var count = 0;
        var changes = 0;
        var noFramePolls = 0;
        var maxGapMs = 0.0;
        var skippedSequences = 0UL;
        long? previousPublished = null;
        var previousSequence = 0UL;
        uint? previousSample = null;
        try
        {
            while (seconds - elapsed.Elapsed.TotalSeconds is > 0 and var remaining)
            {
                var frame = capture.ReadFrame(TimeSpan.FromSeconds(Math.Min(0.2, remaining)), cancelled.Token);
                if (frame is null)
                    noFramePolls++;
                else
                {
                    count++;
                    if (previousPublished is long previous)
                    {
                        maxGapMs = Math.Max(maxGapMs, Stopwatch.GetElapsedTime(previous, frame.PublishedTicks).TotalMilliseconds);
                        skippedSequences += frame.Sequence - previousSequence - 1;
                    }
                    previousPublished = frame.PublishedTicks;
                    previousSequence = frame.Sequence;
                    var sample = SampleImage(frame.Bgr.Span, capture.Width, capture.Height);
                    if (previousSample is { } old && old != sample)
                        changes++;
                    previousSample = sample;
                }

                if (elapsed.Elapsed.TotalSeconds >= nextReport)
                {
                    Console.WriteLine($"{elapsed.Elapsed.TotalSeconds:F1}s  frames={count}  sample_changes={changes}  no_frame_polls={noFramePolls}");
                    nextReport += 1;
                }
            }
        }
        finally
        {
            Console.WriteLine($"Total frames={count}; sample changes={changes}; timeouts={noFramePolls}; "
                + $"skipped sequences={skippedSequences}; "
                + (count > 1 ? $"max interval between observed frames={maxGapMs:F1} ms." : "insufficient frames to compute an interval."));
        }

        return count >= 2 ? 0 : 1;
    }
    catch (OperationCanceledException) when (cancelled.IsCancellationRequested)
    {
        return 130;
    }
    catch (CaptureException error)
    {
        Console.Error.WriteLine($"{error.Status}: {error.Message}");
        return 1;
    }
    catch (Exception error) when (error is IOException or Win32Exception or TimeoutException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
    finally
    {
        Console.CancelKeyPress -= onCancel;
    }
}

static uint SampleImage(ReadOnlySpan<byte> pixels, int width, int height)
{
    var sample = 2166136261u;
    for (var y = 0; y < height; y += Math.Max(1, height / 36))
    for (var x = 0; x < width; x += Math.Max(1, width / 64))
    {
        var index = (y * width + x) * 3;
        sample = unchecked((sample ^ pixels[index]) * 16777619u);
        sample = unchecked((sample ^ pixels[index + 1]) * 16777619u);
        sample = unchecked((sample ^ pixels[index + 2]) * 16777619u);
    }
    return sample;
}
