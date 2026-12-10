using System.Diagnostics;
using System.Runtime.InteropServices;
using Apap.Capture;
using Apap.Localization;
using Apap.Maps;
using Apap.Patrol;
using Apap.Server;
using OpenCvSharp;

namespace ApapNativeDesktop;

/// <summary>Owns a read-only WGC observation job for one game window in this Windows session.</summary>
internal sealed class GameLocalizationProbe(string dataRoot, string captureHost) : ILocalizationProbe, IAsyncDisposable
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaximumSourceAge = TimeSpan.FromMilliseconds(500);
    private readonly string _assets = Path.Combine(Path.GetFullPath(dataRoot), "assets", "map");
    private readonly Lock _sync = new();
    private LocalizationProbeStatus _status = new("idle");
    private CancellationTokenSource? _cancellation;
    private Task? _job;
    private bool _disposed;

    public LocalizationProbeStatus Status => Volatile.Read(ref _status);

    public bool TryStart(RoutePlan route, bool cameraUp)
    {
        lock (_sync)
        {
            if (_disposed || _job is { IsCompleted: false })
                return false;

            _cancellation?.Dispose();
            _cancellation = new CancellationTokenSource();
            var status = new LocalizationProbeStatus("starting", route.MapId, route.Id, CameraUp: cameraUp,
                MapName: MapCatalog.Official.Find(route.MapId)?.Name, RouteName: route.Name);
            var cancellationToken = _cancellation.Token;
            Publish(status);
            _job = Task.Run(() => ScanAsync(route, status, cancellationToken));
            return true;
        }
    }

    public void RequestStop()
    {
        lock (_sync)
        {
            if (Status.Phase is not ("starting" or "scanning"))
                return;
            Publish(Status with { Phase = "stopping", Sample = null });
            _cancellation?.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? job;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            RequestStop();
            job = _job;
        }
        if (job is not null)
            await job.ConfigureAwait(false);
        _cancellation?.Dispose();
    }

    private async Task ScanAsync(RoutePlan route, LocalizationProbeStatus status, CancellationToken cancellationToken)
    {
        try
        {
            var map = MapCatalog.Official.Find(route.MapId) ?? throw new InvalidOperationException("找不到对应的地图标定。");
            var window = FindGameWindow();
            using var chart = ReadAsset($"{map.Id}.png", ImreadModes.Grayscale);
            using var sprite = ReadAsset("arrow_sprite_bgr.png", ImreadModes.Color);
            using var alpha = ReadAsset("arrow_sprite_alpha.png", ImreadModes.Grayscale);
            using var localizer = new MinimapLocalizer(chart, map);
            var heading = new MinimapArrowMatcher(sprite, alpha);
            if (!File.Exists(captureHost))
                throw new FileNotFoundException("安装目录缺少 WGC 截图组件。请使用包含截图组件的 C# 桌面包。");
            using var capture = await NativeWindowCapture.StartAsync(window, captureHost, cancellationToken).ConfigureAwait(false);
            var priorX = route.Waypoints[0].X;
            var priorY = route.Waypoints[0].Y;
            status = status with { Phase = "scanning" };

            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = capture.ReadFrame(FrameTimeout, cancellationToken);
                var sample = frame is null ? null : Observe(frame, capture.Width, capture.Height, localizer, heading, priorX, priorY, status.CameraUp);
                if (sample?.X is double x && sample.Y is double y)
                {
                    priorX = x;
                    priorY = y;
                }
                lock (_sync)
                {
                    if (!cancellationToken.IsCancellationRequested)
                        Publish(status with { Sample = sample, Error = sample is null ? "暂时没有带有效采集时间的新帧。" : null });
                }
                await Task.Delay(SampleInterval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Publish(status with { Phase = "failed", Sample = null, Error = error.Message });
            return;
        }
        Publish(status with { Phase = "stopped", Sample = null });
    }

    private Mat ReadAsset(string name, ImreadModes mode)
    {
        // ImDecode accepts bytes read by .NET, including paths containing non-ASCII characters.
        var path = Path.Combine(_assets, name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"assets/map 缺少 {name}。请使用已有的地图资源文件。");
        var image = Cv2.ImDecode(File.ReadAllBytes(path), mode);
        if (!image.Empty())
            return image;
        image.Dispose();
        throw new InvalidDataException($"无法解码地图资源 {name}。");
    }

    private static LocalizationProbeSample? Observe(CapturedFrame frame, int width, int height,
        MinimapLocalizer position, MinimapArrowMatcher heading, double priorX, double priorY, bool cameraUp)
    {
        if (frame.SourceQpcTicks is not long source || !IsFresh(Stopwatch.GetElapsedTime(source)))
            return null;
        var pixels = MemoryMarshal.TryGetArray(frame.Bgr, out var bytes) && bytes.Offset == 0
            ? bytes.Array! : frame.Bgr.ToArray();
        using var image = Mat.FromPixelData(height, width, MatType.CV_8UC3, pixels);
        var fix = cameraUp ? position.LocateCameraUp(image, priorX, priorY, 60) : position.Locate(image, priorX, priorY, 60);
        var direction = heading.Read(image);
        var characterHeading = direction.HeadingDegrees;
        if (cameraUp)
            characterHeading = characterHeading is double arrow && fix.CameraHeadingDegrees is double camera
                ? (camera + arrow + 270) % 360 : null;
        var flightHud = FlightHud.Read(frame.Bgr.Span, width, height);
        var age = Stopwatch.GetElapsedTime(source);
        if (!IsFresh(age))
            return null;
        return new LocalizationProbeSample(frame.Sequence, age.TotalMilliseconds, flightHud.ToString(), fix.X, fix.Y,
            characterHeading, fix.CameraHeadingDegrees, fix.Accepted ? null : fix.Failure.ToString(), direction.Reason);
    }

    private static bool IsFresh(TimeSpan age) => age >= TimeSpan.Zero && age < MaximumSourceAge;

    private void Publish(LocalizationProbeStatus status) => Volatile.Write(ref _status, status);

    private static nint FindGameWindow()
    {
        using var current = Process.GetCurrentProcess();
        var windows = new HashSet<nint>();
        foreach (var name in new[] { "AzurPromilia", "AzurPromiliaJP" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId == current.SessionId && process.MainWindowHandle is var window && window != 0)
                            windows.Add(window);
                    }
                    catch (InvalidOperationException) { } // A game closing during enumeration is no longer a candidate.
                }
            }
        }
        return windows.Count == 1 ? windows.Single() : throw new InvalidOperationException(
            windows.Count == 0 ? "本 Windows 会话没有找到蓝色星原游戏窗口。" : "本 Windows 会话有多个蓝色星原游戏窗口，请保留一个。");
    }
}
