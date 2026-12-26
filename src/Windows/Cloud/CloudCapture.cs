using System.Buffers;
using System.Diagnostics;
using Apap.Core;

namespace Apap.Windows;

// Cloud capture: CDP Page.captureScreenshot (jpeg) -> WinRT BitmapDecoder -> BGRA8 -> Frame.
// The page forces a 1920x1080 viewport (CloudBrowser.PrepareAsync), so a decoded frame is already
// 1:1 with game coordinates: full-frame Content, fixed stride, nothing scaled or cropped. A decoded
// size other than 1920x1080 is a failed frame, never something to stretch.
public sealed partial class CloudDevice
{
    private const int Stride = GameWidth * 4;
    private const int FrameBytes = GameWidth * GameHeight * 4;
    // 100 ms between captures (~10 fps). The cloud canvas repaints at the stream rate and the patrol
    // loop accepts a page observed within 1.5 s (Execution.PageCurrent); one decode already spends
    // most of that budget, so a shorter interval would only queue work. OverlayInterval raises the floor.
    private const int FrameIntervalMs = 100;
    private const int JpegQuality = 75;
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
    private Frame? _latest;
    private CancellationTokenSource? _captureLife;
    private Task _captureLoop = Task.CompletedTask;
    private long _sequence;
    private int _running;
    private int _stopped;
    private long _retryAt;

    // Latest published frame for one caller reference; the caller disposes it.
    internal Frame? RetainLatest()
    {
        EnsureCapture();
        if (!Connected) return null;
        lock (_slot) return _latest?.Retain();
    }

    internal bool CaptureReady => Connected;

    internal Task WaitCaptureAsync() => _captureLoop;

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
        var page = _browser?.Page;
        if (_closing || page is not { IsOpen: true }) throw new DataError("device.noFrame");
        return CaptureFrameAsync(page, cancel).GetAwaiter().GetResult();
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
        lock (_slot) { previous = _latest; _latest = null; Unbind(); }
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
        if (Volatile.Read(ref _running) != 0 || Volatile.Read(ref _stopped) != 0 || _closing || !Connected || !Ready) return;
        if (Environment.TickCount64 < Volatile.Read(ref _retryAt)) return;
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;
        try
        {
            lock (_slot)
            {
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
        long windowMark = Stopwatch.GetTimestamp();
        try
        {
            var browser = _browser;
            if (_closing || browser is not { IsOpen: true }) return;
            bool surface;
            try { surface = await browser.HasSurfaceAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch (Exception error) when (error is not OutOfMemoryException) { surface = false; }
            if (!surface)
            {
                // Not in the stream yet: back off instead of probing the page on every frame request.
                Volatile.Write(ref _retryAt, Environment.TickCount64 + SurfaceRetryMs);
                return;
            }
            Report("device.captureInit", $"cloud {GameWidth}x{GameHeight}");

            while (!token.IsCancellationRequested)
            {
                var page = _browser?.Page;
                if (_closing || page is not { IsOpen: true }) break;
                var watch = Stopwatch.StartNew();
                Frame? frame = null;
                Exception? problem = null;
                try { frame = await CaptureFrameAsync(page, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error) when (error is not OutOfMemoryException) { problem = error; }

                if (frame is null)
                {
                    failures++;
                    // A failed capture breaks the binding: the next good frame starts a new one.
                    DropLatest();
                    if (failures == 1 || failures % NoFrameLogEvery == 0)
                        Report(ProblemKey(problem), $"failures={failures} {ProblemDetail(problem)}");
                }
                else
                {
                    if (failures > 0) Report("device.captureRecovered", $"after={failures}");
                    failures = 0;
                    dark = IsDark(frame.Pixels) ? dark + 1 : 0;
                    if (dark == BlackLogAfter) Report("device.black", $"frames={dark}");
                    PublishFrame(frame);
                    frames++;
                    long span = Stopwatch.GetTimestamp() - windowMark;
                    if (span * TimestampToSeconds >= RateWindowSeconds)
                    {
                        Report("cloud.captureRate", $"{frames / (span * TimestampToSeconds):0.0} fps frames={frames}");
                        frames = 0;
                        windowMark = Stopwatch.GetTimestamp();
                    }
                }

                int interval = Math.Max(FrameIntervalMs, OverlayInterval);
                int spent = (int)watch.ElapsedMilliseconds;
                if (spent >= interval) continue;
                try { await Task.Delay(interval - spent, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            lock (_slot) if (ReferenceEquals(_captureLife, life)) _captureLife = null;
            Volatile.Write(ref _running, 0);
            DropLatest();
            try { life.Dispose(); }
            catch (ObjectDisposedException) { }
        }
    }

    // One capture round trip: screenshot, decode, validate, copy into a pooled frame buffer.
    private async Task<Frame> CaptureFrameAsync(CloudCdp page, CancellationToken token)
    {
        string data = await page.CaptureScreenshotAsync(JpegQuality, ShotTimeoutMs, token).ConfigureAwait(false);
        byte[] jpeg = Convert.FromBase64String(data);
        var image = await DecodeAsync(jpeg).WaitAsync(DecodeTimeout, token).ConfigureAwait(false);
        if (image.Width != GameWidth || image.Height != GameHeight || image.Pixels.Length != FrameBytes)
            throw new DataError("device.noFrame",
                new InvalidDataException($"decoded {image.Width}x{image.Height} bytes={image.Pixels.Length}"));
        byte[] pixels = ArrayPool<byte>.Shared.Rent(FrameBytes);
        Buffer.BlockCopy(image.Pixels, 0, pixels, 0, FrameBytes);
        return new Frame(0, Interlocked.Increment(ref _sequence), Environment.TickCount64,
            GameWidth, GameHeight, Stride, pixels, new PixelRect(0, 0, GameWidth, GameHeight), CaptureMode.Cloud);
    }

    // WinRT is fully qualified on purpose: inside Apap.Windows a bare Windows.Graphics.* would be
    // resolved relative to this namespace. DataWriter is the only writer of IBuffer here, because
    // byte[].AsBuffer() no longer exists; DetachPixelData hands back the decoded BGRA8 bytes.
    private static async Task<(int Width, int Height, byte[] Pixels)> DecodeAsync(byte[] jpeg)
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
        var pixels = await decoder.GetPixelDataAsync(
            global::Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            global::Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
            new global::Windows.Graphics.Imaging.BitmapTransform(),
            global::Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation,
            global::Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, pixels.DetachPixelData());
    }

    // The single publication point. A binding is issued one capture id when its first frame arrives and
    // keeps it until the stream breaks, which is what GameDevice.Publish does: every frame of one
    // binding shares the id, so Send keeps accepting actions recognised on any of those frames.
    private void PublishFrame(Frame frame)
    {
        Frame? previous;
        lock (_slot)
        {
            long captureId = Volatile.Read(ref _captureId);
            if (captureId == 0)
            {
                captureId = Interlocked.Increment(ref _captureBindings);
                BindCapture(captureId);
            }
            frame.CaptureId = captureId;
            previous = _latest;
            _latest = frame;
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
