using System.Text.Json;

namespace Apap.Games.AzurPromilia;

public sealed record MapCatalog(string[] Levels, MapCatalog.Region[] Maps)
{
    public sealed record Region(string Id, string Card, string? LevelShape = null, int? MaxLevel = null);

    public static MapCatalog Game { get; } = Load();

    private static MapCatalog Load()
    {
        using var stream = typeof(MapCatalog).Assembly.GetManifestResourceStream("mapCatalog.json")!;
        return JsonSerializer.Deserialize<MapCatalog>(stream, JsonSerializerOptions.Web)!;
    }

    public Region? Find(string? id) => Array.Find(Maps, map => map.Id == id);

    public bool SupportsLevel(string? id, int level) => level > 0 && level <= Levels.Length &&
        Find(id) is { LevelShape: not null } map && level <= (map.MaxLevel ?? Levels.Length);
}
