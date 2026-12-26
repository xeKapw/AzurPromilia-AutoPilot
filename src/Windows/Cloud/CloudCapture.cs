using System.Diagnostics;
using Apap.Core;

namespace Apap.Windows;

// Native stream or viewport JPEG -> 1920x1080 BGRA8 recognition frame.
public sealed partial class CloudDevice
{
    private const int Stride = GameWidth * 4;
    private const int FrameBytes = GameWidth * GameHeight * 4;
    private const int FrameIntervalMs = 100;
    private const int IdleIntervalMs = 1000;
    private const int JpegQuality = 86;
    private long _prepareUntil;

    public void PrepareForTask()
    {
        Interlocked.Exchange(ref _prepareUntil, Environment.TickCount64 + 2000);
        WakeCapture();
    }

    private readonly SemaphoreSlim _captureWake = new(0, 1);
    private void WakeCapture()
    {
        if (_captureWake.CurrentCount == 0)
            try { _captureWake.Release(); } catch (SemaphoreFullException) { }
    }
    private const int ShotTimeoutMs = 8000;
    private static readonly TimeSpan DecodeTimeout = TimeSpan.FromSeconds(5);
    // A dead page fails on every tick: log the first failure and then every Nth, not ten lines a second.
    private const int NoFrameLogEvery = 10;
    // Dark frames are normal while the stream starts; only a sustained run is worth a log line.
    private const int BlackLogAfter = 15;
    private const int DarkLumaLimit = 8;
    private const int DarkSampleStep = 8192;
    private const int SurfaceRetryMs = 1000;
    private const int ReusableFrameMs = 300;
    private const double RateWindowSeconds = 10.0;
    private static readonly double TimestampToSeconds = 1.0 / Stopwatch.Frequency;

    private readonly object _slot = new();
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private Frame? _latest;
    private byte[]? _previewJpeg;
    private volatile bool _previewVisible;

    // Expose only the last published capture while the read-only view is on screen.
    // The recognition loop has already decoded this JPEG. No second shot or encode.
    public byte[]? PreviewJpeg
    {
        get { lock (_slot) return _previewVisible && Ready ? _previewJpeg : null; }
    }

    public void SetPreview(bool visible)
    {
        lock (_slot)
        {
            if (_previewVisible == visible) return;
            _previewVisible = visible;
            _previewJpeg = null;
        }
        if (visible) WakeCapture();
    }

    private CancellationTokenSource? _captureLife;
    private Task _captureLoop = Task.CompletedTask;
    private long _sequence;
    private double _surfaceStamp;
    private CloudSurface? _lastSurface;
    private volatile GameDisplaySize? _loadingSize;

    // Never substitute the viewport or the fixed recognition buffer for stream pixels.
    public GameDisplaySize? StreamSize
    {
        get
        {
            if (!Connected) return null;
            if (Phase == CloudPhase.Loading) return _loadingSize;
            lock (_slot)
                return Phase == CloudPhase.Play && _surfaceStamp != 0 &&
                    _lastSurface is { VideoWidth: > 0, VideoHeight: > 0 } source
                    ? new(source.VideoWidth, source.VideoHeight) : null;
        }
    }

    private long _lastFrameAt;
    private int _running;
    private int _stopped;

    // Latest published frame for one caller reference; the caller disposes it.
    internal Frame? RetainLatest()
    {
        EnsureCapture();
        if (!Ready) return null;
        lock (_slot) return _latest?.Retain();
    }

    internal bool CaptureReady => Connected && Phase == CloudPhase.Play;

    internal Task WaitCaptureAsync() { lock (_slot) return _captureLoop; }

    // A single shot takes the freshest published frame when it is still current; otherwise it pays
    // one round trip of its own and never touches the published slot or the bound capture id.
    // Failure is reported to the caller as device.noFrame, the same key the local device uses.
    internal Frame CaptureSingle(DeviceOptions options, CancellationToken cancel)
    {
        if (Connected)
        {
            lock (_slot)
                if (_latest is { } latest && Environment.TickCount64 - latest.CapturedMs <= ReusableFrameMs &&
                    latest.Retain() is { } kept) return kept;
        }
        var browser = _browser;
        if (_closing || browser is not { IsOpen: true }) throw new DataError("device.noFrame");
        return CaptureSerializedAsync(browser, cancel).GetAwaiter().GetResult().Frame;
    }

    // Stop is synchronous and never waits for a CDP round trip: shutdown calls it inline. The frame
    // slot is dropped here so no reader keeps a picture from a page that is going away.
    internal void StopCapture()
    {
        // Sticky: shutdown calls this once and the device never publishes again.
        Volatile.Write(ref _stopped, 1);
        CancellationTokenSource? life;
        lock (_slot) { life = _captureLife; _captureLife = null; }
        try { life?.Cancel(); }
        catch (ObjectDisposedException) { }
        DropLatest();
    }

    private void DropLatest()
    {
        Frame? previous;
        lock (_slot) { previous = _latest; _latest = null; _previewJpeg = null; _surfaceStamp = 0; Unbind(); }
        previous?.Dispose();
    }

    // A lost picture ends the binding: input is refused (capture id 0) until a frame of the next binding
    // arrives under a newly issued id, so an action recognised on the old stream can never drive the new one.
    private void Unbind()
    {
        if (Volatile.Read(ref _captureId) != 0) BindCapture(0);
    }

    // The phase a connection reports is only the one ConnectAsync happened to observe: the page can
    // enter the stream later with nobody probing again. So the loop is armed by the first frame request
    // of a ready connection and starts only after the injected guard reports a stable surface.
    private void EnsureCapture()
    {
        if (Volatile.Read(ref _running) != 0 || Volatile.Read(ref _stopped) != 0 || _closing ||
            !Connected || Phase != CloudPhase.Play) return;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
        try
        {
            lock (_slot)
            {
                if (!CaptureReady || Volatile.Read(ref _stopped) != 0 || _closing)
                {
                    Volatile.Write(ref _running, 0);
                    return;
                }
                var life = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
                _captureLife = life;
                _captureLoop = Task.Run(() => RunCaptureAsync(life));
            }
        }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task RunCaptureAsync(CancellationTokenSource life)
    {
        var token = life.Token;
        int failures = 0, dark = 0, frames = 0;
        bool announced = false;
        long windowMark = Stopwatch.GetTimestamp();
        try
        {
            var browser = _browser;
            if (_closing || browser is not { IsOpen: true }) return;

            while (!token.IsCancellationRequested)
            {
                var page = _browser?.Page;
                if (_closing || page is not { IsOpen: true }) break;
                var watch = Stopwatch.StartNew();
                Frame? frame = null;
                byte[] jpeg = [];
                Exception? problem = null;

                try
                {
                    if (Phase == CloudPhase.Play) (frame, jpeg) = await CaptureSerializedAsync(browser, token).ConfigureAwait(false);
                    else break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error) when (error is not OutOfMemoryException) { problem = error; }

                if (token.IsCancellationRequested || !CaptureReady || browser != _browser)
                {
                    frame?.Dispose();
                    break;
                }
                if (frame is null)
                {
                    failures++;
                    MarkSurface(false);
                    DropLatest();
                    if (failures == 1 || failures % NoFrameLogEvery == 0)
                        Report(ProblemKey(problem), $"failures={failures} {ProblemDetail(problem)}");
                }
                else
                {
                    if (failures > 0) Report("device.captureRecovered", $"after={failures}");
                    failures = 0;
                    dark = IsDark(frame.Pixels) ? dark + 1 : 0;
                    if (dark >= BlackLogAfter)
                    {
                        if (dark == BlackLogAfter) Report("device.black", $"frames={dark}");
                        MarkSurface(false);
                        DropLatest();
                        frame.Dispose();
                        frame = null;
                    }
                    else
                    {
                        if (!announced)
                        {
                            announced = true;
                            Report("device.captureInit", $"cloud {GameWidth}x{GameHeight}");
                        }
                        MarkSurface(true);
                        PublishFrame(frame, jpeg);
                    }
                }
                if (frame is not null)
                {
                    frames++;
                    long span = Stopwatch.GetTimestamp() - windowMark;
                    if (span * TimestampToSeconds >= RateWindowSeconds)
                    {
                        double fps = frames / (span * TimestampToSeconds);
                        Interlocked.Exchange(ref _fpsBits, BitConverter.DoubleToInt64Bits(fps));
                        var surface = _lastSurface;
                        var source = surface?.NativeVideo == true ? "video" : "viewport";
                        var video = surface?.TotalVideoFrames is long total
                            ? $" videoTotal={total} videoDropped={surface.DroppedVideoFrames}" : "";
                        Report("cloud.captureRate", $"{fps:0.0} fps frames={frames} source={source} " +
                            $"stream={surface?.VideoWidth}x{surface?.VideoHeight} view={surface?.Width:0}x{surface?.Height:0}{video} " +
                            $"preview={_previewVisible} keyRenewals={Interlocked.Read(ref _keyRenewals)}/{Interlocked.Read(ref _keyRenewalAttempts)}");
                        frames = 0;
                        windowMark = Stopwatch.GetTimestamp();
                    }
                }

                int interval = frame == null ? SurfaceRetryMs :
                    Volatile.Read(ref _owner) != 0 || Environment.TickCount64 < Interlocked.Read(ref _prepareUntil)
                        ? FrameIntervalMs : _previewVisible ? 140 : IdleIntervalMs;
                int spent = (int)watch.ElapsedMilliseconds;
                if (spent >= interval) continue;
                try { await _captureWake.WaitAsync(interval - spent, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            lock (_slot) if (ReferenceEquals(_captureLife, life)) _captureLife = null;
            Interlocked.Exchange(ref _fpsBits, 0);
            MarkSurface(false);
            DropLatest();
            Volatile.Write(ref _running, 0);
            try { life.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task<(Frame Frame, byte[] Jpeg)> CaptureSerializedAsync(ICloudBrowser browser, CancellationToken token)
    {
        await _captureGate.WaitAsync(token).ConfigureAwait(false);
        try { return await CaptureFrameAsync(browser, token).ConfigureAwait(false); }
        finally { _captureGate.Release(); }
    }

    private async Task<(Frame Frame, byte[] Jpeg)> CaptureFrameAsync(ICloudBrowser browser, CancellationToken token)
    {
        var before = await browser.SurfaceAsync(token).ConfigureAwait(false)
            ?? throw new DataError("device.noFrame");
        double previousStamp;
        lock (_slot) previousStamp = _surfaceStamp;
        if (previousStamp != 0 && previousStamp != before.Stamp) DropLatest();
        long capturedMs = Environment.TickCount64;
        string data = await browser.Page.CaptureScreenshotAsync(JpegQuality, ShotTimeoutMs, before, token).ConfigureAwait(false);
        var after = await browser.SurfaceAsync(token).ConfigureAwait(false);
        if (after is null || !before.Matches(after))
            throw new DataError("device.noFrame", new InvalidDataException("surface changed during capture"));
        byte[] jpeg = Convert.FromBase64String(data);
        var image = await DecodeAsync(jpeg, GameWidth, GameHeight).WaitAsync(DecodeTimeout, token).ConfigureAwait(false);
        if (image.Width != GameWidth || image.Height != GameHeight || image.Pixels.Length != FrameBytes)
            throw new DataError("device.noFrame",
                new InvalidDataException($"decoded {image.Width}x{image.Height} bytes={image.Pixels.Length}"));
        lock (_slot) { _surfaceStamp = after.Stamp; _lastSurface = after; }
        return (new Frame(0, Interlocked.Increment(ref _sequence), capturedMs,
            GameWidth, GameHeight, Stride, image.Pixels, new PixelRect(0, 0, GameWidth, GameHeight), CaptureMode.Cloud, pooled: false), jpeg);
    }

    // WinRT is fully qualified on purpose: inside Apap.Windows a bare Windows.Graphics.* would be
    // resolved relative to this namespace. DataWriter is the only writer of IBuffer here, because
    // byte[].AsBuffer() no longer exists; DetachPixelData hands back the decoded BGRA8 bytes.
    private static async Task<(int Width, int Height, byte[] Pixels)> DecodeAsync(byte[] jpeg, int width, int height)
    {
        using var stream = new global::Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var writer = new global::Windows.Storage.Streams.DataWriter(stream))
        {
            writer.WriteBytes(jpeg);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var decoder = await global::Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var transform = new global::Windows.Graphics.Imaging.BitmapTransform
        {
            ScaledWidth = (uint)width,
            ScaledHeight = (uint)height,
        };
        var pixels = await decoder.GetPixelDataAsync(
            global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            global::Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            transform,
            global::Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            global::Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        byte[] data = pixels.DetachPixelData();
        if (data.Length != width * height * 4)
            throw new DataError("device.noFrame", new InvalidDataException($"scaled bytes={data.Length}"));
        return (width, height, data);
    }

    // The single publication point. A binding is issued one capture id when its first frame arrives and
    // keeps it until the stream breaks, which is what GameDevice.Publish does: every frame of one
    // binding shares the id, so Send keeps accepting actions recognised on any of those frames.
    private void PublishFrame(Frame frame, byte[] jpeg)
    {
        Frame? previous;
        lock (_slot)
        {
            Interlocked.Exchange(ref _lastFrameAt, frame.CapturedMs);
            long captureId = Volatile.Read(ref _captureId);
            if (captureId == 0)
            {
                captureId = Interlocked.Increment(ref _captureBindings);
                BindCapture(captureId);
            }
            frame.CaptureId = captureId;
            previous = _latest;
            _latest = frame;
            _previewJpeg = _previewVisible ? jpeg : null;
        }
        previous?.Dispose();
    }

    // A frame is dark when every sampled pixel is near black; one bright sample clears it. Sampling
    // every 8 KiB keeps the check free next to the decode.
    private static bool IsDark(byte[] pixels)
    {
        var span = pixels.AsSpan(0, FrameBytes);
        for (int i = 0; i + 3 < span.Length; i += DarkSampleStep)
        {
            int luma = span[i] * 29 + span[i + 1] * 150 + span[i + 2] * 77;
            if (luma > DarkLumaLimit * 256) return false;
        }
        return true;
    }

    private static string ProblemKey(Exception? error) => error is DataError problem ? problem.Key : "device.noFrame";

    private static string ProblemDetail(Exception? error) => error switch
    {
        null => "",
        DataError { InnerException: { } inner } => $"{inner.GetType().Name}:{inner.Message}",
        DataError problem => problem.Key,
        _ => $"{error.GetType().Name}:{error.Message}",
    };
}
