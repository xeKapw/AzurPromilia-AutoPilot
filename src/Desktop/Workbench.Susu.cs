using Apap.Games.AzurPromilia;

namespace Apap.Desktop;

internal readonly record struct SusuSegmentSelection(string RouteId, int Segment);

internal sealed record SusuLayer(SusuCatalog Catalog, AtlasInfo Atlas, SusuSegmentSelection[] Selection)
{
    public (SusuPoint[] Points, string Color)[] Legs { get; } = Catalog.Routes.Where(r => r.MapId == Atlas.Id)
        .SelectMany(r => Selection.Where(s => s.RouteId == r.Id).Select(s => s.Segment).Order().SelectMany(r.SegmentLegs)
            .Select(i => (r.Legs[i], r.Color(i)))).ToArray();
}

internal sealed partial class Workbench
{
    private volatile SusuCatalog? _susu;
    private int _downloadingSusu;
    private string SusuFile => Path.Combine(_root, "cache", "susu-routes.json");

    private (OverlayOptions Options, bool? SusuOverlayEnabled, int? SusuCount) OverlaySnapshot()
    {
        var profiles = _overlayOptions;
        var segments = profiles.SusuSegments;
        var options = DisplayOverlay(profiles) with { SusuSegments = segments, SusuProfile = null };
        bool? enabled = profiles.SusuProfile is { } preset ? preset.Enabled && preset.Mini : null;
        int? count = _susu is { } catalog
            ? segments?.Count(s => catalog.Routes.Any(r => r.Id == s.RouteId && s.Segment < r.SegmentCount)) ?? 0 : null;
        return (options, enabled, count);
    }

    private void LoadSusu()
    {
        try
        {
            if (File.Exists(SusuFile)) _susu = JsonFile.Read<SusuCatalog>(SusuFile).Checked();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or DataError or JsonException or UnauthorizedAccessException)
        {
            NoteFault(error);
        }
    }

    private async Task<SusuCatalog> UpdateSusu(CancellationToken cancel)
    {
        if (_child) throw new DataError("session.guard.overlay");
        if (Interlocked.Exchange(ref _downloadingSusu, 1) != 0) throw new DataError("atlas.busy");
        try
        {
            var catalog = await SusuCatalog.Fetch(cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            JsonFile.Save(SusuFile, catalog);
            lock (_control) _susu = catalog;
            return catalog;
        }
        catch (Exception error) when (!cancel.IsCancellationRequested)
        {
            NoteFault(error);
            throw new DataError("susu.updateFailed", error);
        }
        finally { Interlocked.Exchange(ref _downloadingSusu, 0); }
    }

    // Edit only the requested map. Keep concurrent hotkey and window changes.
    private void SelectSusu(string mapId, SusuSegmentSelection[] segments, bool show)
    {
        lock (_control)
        {
            if (_susu is not { } catalog || !GameLibrary.Supported(mapId)) throw new DataError("susu.reload");
            var routes = catalog.Routes.Where(r => r.MapId == mapId).ToDictionary(r => r.Id);
            if (segments.Length > routes.Values.Sum(r => r.SegmentCount) || segments.Any(s => s.RouteId == null ||
                !routes.TryGetValue(s.RouteId, out var route) || s.Segment < 0 || s.Segment >= route.SegmentCount))
                throw new DataError("susu.reload");
            var current = _overlayOptions;
            var other = (current.SusuSegments ?? []).Where(s => !routes.ContainsKey(s.RouteId));
            var next = show && segments.Length > 0
                ? (current.SusuProfile ?? current.WithSusuDefaults()) with { Enabled = true, Mini = true } : current;
            SaveOverlay(next, susuSegments: other.Union(segments).ToArray());
        }
    }
}
