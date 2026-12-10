using System.Buffers.Binary;

namespace Apap.Maps;

public delegate byte[] PngOverviewRenderer(Stream source, int width, int height);

public sealed record MapOverviewStatus(string State, string? DisplayRevision = null, string? Error = null)
{
    public bool Available => State == "ready";
}

/// <summary>Reads explicitly chosen local assets and retains only one encoded preview per official map.</summary>
public sealed class MapOverviewCatalog
{
    public const int OverviewSize = 512;
    private const int MaxImageDimension = 8192;
    private const long MaxFileSize = 300_000_000;
    private static ReadOnlySpan<byte> PngHeader => [137, 80, 78, 71, 13, 10, 26, 10, 0, 0, 0, 13, 73, 72, 68, 82];

    private readonly string _directory;
    private readonly PngOverviewRenderer _renderer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _decoder = new(1, 1);
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    public MapOverviewCatalog(string dataRoot, PngOverviewRenderer renderer)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        _directory = Path.Combine(Path.GetFullPath(dataRoot), "assets", "map");
        _renderer = renderer;
    }

    public MapOverviewStatus Status(MapCalibration map)
    {
        var job = FindOrQueue(map);
        if (job is null)
            return new("unavailable");
        if (!job.Work.IsCompleted)
            return new("preparing", job.Revision);
        if (job.Work.IsCompletedSuccessfully && job.Work.Result is not null)
            return new("ready", job.Revision);

        return new("failed", job.Revision, "底图无法解码，或尺寸与地图标定不一致。");
    }

    public byte[]? ReadTile(MapCalibration map, string? revision)
    {
        var job = FindOrQueue(map);
        if (job is null || revision != job.Revision || !job.Work.IsCompletedSuccessfully)
            return null;
        return job.Work.Result;
    }

    private Job? FindOrQueue(MapCalibration map)
    {
        lock (_gate)
        {
            // IDs come from the compiled catalog, never directly from HTTP path components.
            var source = Identify(Path.Combine(_directory, map.Id + ".png"));
            if (source is null)
            {
                if (_jobs.Remove(map.Id, out var removed))
                    removed.Supersede();
                return null;
            }
            if (_jobs.TryGetValue(map.Id, out var previous) && previous.Source == source)
                return previous;
            previous?.Supersede();

            var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            var job = new Job(source, Guid.NewGuid().ToString("N"), Task.Run(() => Render(source, map, token)), cancellation);
            _jobs[map.Id] = job;
            return job;
        }
    }

    private Source? Identify(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || IsLink(file.Attributes)
                || IsLink(File.GetAttributes(_directory)) || IsLink(File.GetAttributes(Path.GetDirectoryName(_directory)!)))
                return null;
            return new Source(file.FullName, file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsLink(FileAttributes attributes) => (attributes & FileAttributes.ReparsePoint) != 0;

    private async Task<byte[]?> Render(Source source, MapCalibration map, CancellationToken cancellation)
    {
        try { await _decoder.WaitAsync(cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        try
        {
            if (cancellation.IsCancellationRequested || Identify(source.Path) != source)
                return null;

            using var stream = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 24 or > MaxFileSize)
                return null;
            var size = ReadSize(stream, map);
            stream.Position = 0;
            var preview = _renderer(stream, size.Width, size.Height);
            return !cancellation.IsCancellationRequested && preview.Length > 0 && Identify(source.Path) == source ? preview : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        finally
        {
            _decoder.Release();
        }
    }

    private static (int Width, int Height) ReadSize(Stream stream, MapCalibration map)
    {
        Span<byte> header = stackalloc byte[24];
        stream.ReadExactly(header);
        var width = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
        var height = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
        if (!header[..PngHeader.Length].SequenceEqual(PngHeader)
            || width is < 1 or > MaxImageDimension || height is < 1 or > MaxImageDimension
            || width * map.HeightUnits != height * map.WidthUnits)
            throw new InvalidDataException("PNG header or map aspect ratio is invalid.");
        return (width, height);
    }

    private sealed record Source(string Path, long Size, DateTime LastWrite, DateTime Created);
    private sealed record Job(Source Source, string Revision, Task<byte[]?> Work, CancellationTokenSource Cancellation)
    {
        public void Supersede()
        {
            Cancellation.Cancel();
            _ = Work.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), Cancellation,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
