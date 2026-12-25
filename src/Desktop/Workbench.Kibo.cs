using Apap.Games.AzurPromilia;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private readonly KiboResources _kiboResources = new();
    private readonly Dictionary<string, (KiboMap Map, DateOnly Day, string Profile, long Retention,
        long Cursor, SiteCoverage Coverage)> _visits = [];

    private string[] VisitedSites(string mapId, CancellationToken cancel)
    {
        var catalog = KiboCatalog(mapId);
        if (catalog.Sites.Length == 0) return [];
        var atlas = _library.AssetsFor(mapId).Atlas;
        var profile = ProgressProfile;
        var day = GameDay.Today;
        var retention = _journal.RetentionRevision;
        lock (_visits)
        {
            if (!_visits.TryGetValue(mapId, out var entry) || entry.Day != day || entry.Profile != profile ||
                entry.Retention != retention || entry.Map != catalog)
                entry = (catalog, day, profile, retention, 0, new SiteCoverage(catalog, atlas));
            foreach (var sample in _journal.DailySamples(mapId, profile, day, entry.Cursor))
            {
                if (cancel.IsCancellationRequested) break;
                entry.Coverage.Add(sample.Run, sample.Plugin, sample.Point, sample.ScanMeters);
                entry.Cursor = sample.Id;
            }
            _visits[mapId] = entry;
            cancel.ThrowIfCancellationRequested();
            return [.. entry.Coverage.Visited];
        }
    }

    private string BundledGameContent => Path.Combine(_content, "games", GameLibrary.GameId);

    private KiboMap KiboCatalog(string mapId)
    {
        if (!GameLibrary.Supported(mapId)) return new(mapId, "", []);
        try { return _kiboResources.Catalog(_root, _library.AssetsFor(mapId).Atlas, BundledGameContent); }
        catch (Exception e) when (e is DataError or JsonException or IOException or UnauthorizedAccessException)
        {
            // A missing or damaged local atlas must not make the discovery history inaccessible.
            return new(mapId, "", []);
        }
    }

    private DiscoverySnapshot Discoveries() => _kiboResources.Snapshot(_journal, KiboCatalog);
    private bool IsNewDiscovery(long id)
    {
        // The observation is committed. A display/catalog failure must not stop the journal writer.
        try { return Discoveries().IsFirstSighting(id); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            NoteFault(error);
            return false;
        }
    }

    private ResultPage<MappedDiscovery> MappedDiscoveries(int page, int size) =>
        WithEggReceipts(_kiboResources.MapPage(Discoveries(), page, size, KiboCatalog));

    private KiboInfo KiboDetail(string mapId, long id)
    {
        var snapshot = Discoveries();
        var context = KiboResources.Lookup(_journal, snapshot, id, mapId);
        var catalog = KiboCatalog(mapId);
        var info = _kiboResources.Detail(_root, catalog, context);
        if (context == null) return info;
        var binding = _kiboResources.Association(catalog, snapshot, context.Item);
        return info with { Habitat = binding.Habitat, Association = binding.Association };
    }

    public byte[]? KiboImage(string urlPath) => _kiboResources.Image(_root, urlPath, BundledGameContent);

    public async Task<(byte[] Bytes, string ContentType)?> CursorImage(string id, CancellationToken cancel)
    {
        var bytes = await _kiboResources.CursorSprite(_root, BundledGameContent, id, cancel);
        return bytes == null ? null : (bytes, "image/png");
    }
}
