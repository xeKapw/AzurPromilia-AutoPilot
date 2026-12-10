using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;

namespace Apap.Capture;

/// <summary>One local WGC helper and one consumer. Read and dispose on the owning control path.</summary>
[SupportedOSPlatform("windows")]
public sealed class NativeWindowCapture : IDisposable
{
    private readonly WindowGeometry _geometry;
    private readonly Process _host;
    private readonly EventWaitHandle _ready;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly FrameMailbox _reader;
    private bool _disposed;

    private NativeWindowCapture(WindowGeometry geometry, Process host, EventWaitHandle ready,
        MemoryMappedFile mapping, MemoryMappedViewAccessor view)
    {
        _geometry = geometry;
        _host = host;
        _ready = ready;
        _mapping = mapping;
        _view = view;
        _reader = new FrameMailbox(view, Width, Height);
    }

    public int Width => _geometry.Width;
    public int Height => _geometry.Height;

    public static async Task<NativeWindowCapture> StartAsync(nint windowHandle, string hostPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var geometry = WindowGeometry.Read(windowHandle);
        var name = $"Local\\APAP_Capture_{Guid.NewGuid():N}";
        var ready = new EventWaitHandle(false, EventResetMode.AutoReset, name + "_frame");
        Process? host = null;
        MemoryMappedFile? mapping = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            var command = new ProcessStartInfo(Path.GetFullPath(hostPath))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            var values = new long[] { geometry.Width, geometry.Height, geometry.CropX, geometry.CropY,
                geometry.SurfaceWidth, geometry.SurfaceHeight, geometry.ScreenX, geometry.ScreenY };
            command.ArgumentList.Add(((long)geometry.Handle).ToString(CultureInfo.InvariantCulture));
            command.ArgumentList.Add(name);
            command.ArgumentList.Add(name + "_frame");
            foreach (var value in values)
                command.ArgumentList.Add(value.ToString(CultureInfo.InvariantCulture));

            host = Process.Start(command) ?? throw new CaptureException(CaptureStatus.HostError, "The capture helper could not start.");
            var diagnostics = host.StandardError.ReadToEndAsync();
            var handshake = await host.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8), cancellationToken);
            if (handshake != "READY")
            {
                var details = diagnostics.IsCompletedSuccessfully ? diagnostics.Result.Trim() : handshake;
                throw new CaptureException(CaptureStatus.HostError, $"The capture helper did not become ready. {details}");
            }
            mapping = MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.Read);
            view = mapping.CreateViewAccessor(0, FrameMailbox.Capacity(geometry.Width, geometry.Height), MemoryMappedFileAccess.Read);
            return new NativeWindowCapture(geometry, host, ready, mapping, view);
        }
        catch
        {
            view?.Dispose();
            mapping?.Dispose();
            ready.Dispose();
            if (host is not null)
                Stop(host);
            throw;
        }
    }

    public CapturedFrame? ReadFrame(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfLessThan(timeout, TimeSpan.Zero);
        var started = Stopwatch.GetTimestamp();
        WaitHandle[] waitHandles = [_ready, cancellationToken.WaitHandle];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _geometry.RequireSame(WindowGeometry.Read(_geometry.Handle));
            var frame = _reader.TryRead(Stopwatch.GetTimestamp(), Stopwatch.Frequency);
            if (_host.HasExited)
                throw new CaptureException(CaptureStatus.HostError, $"The capture helper exited ({_host.ExitCode}).");
            if (frame is not null)
                return frame;

            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                return null;
            WaitHandle.WaitAny(waitHandles, (int)Math.Clamp(Math.Ceiling(remaining.TotalMilliseconds), 1, 100));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try { Stop(_host); }
        finally
        {
            _view.Dispose();
            _mapping.Dispose();
            _ready.Dispose();
        }
    }

    private static void Stop(Process host)
    {
        using (host)
        {
            try
            {
                if (!host.HasExited)
                {
                    try { host.StandardInput.WriteLine("STOP"); }
                    catch (IOException) { }
                }

                if (host.WaitForExit(500))
                    return;
                try { host.Kill(); }
                catch (InvalidOperationException) when (host.HasExited) { }
                if (!host.WaitForExit(1_000))
                    throw new CaptureException(CaptureStatus.HostError, "Could not confirm that the capture helper exited.");
            }
            finally
            {
                host.StandardOutput.Dispose();
                host.StandardError.Dispose();
                host.StandardInput.Dispose();
            }
        }
    }
}
