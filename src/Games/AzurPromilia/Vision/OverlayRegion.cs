using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public static class OverlayRegion
{
    // Called only while a teleport is outstanding. Loading artwork can also
    // trigger the generic panel shape test. Named overlays retain their owners.
    internal static bool LoadingView(string page, string? overlay, bool minimap, bool danger, bool loading = false) =>
        !danger && !minimap && overlay is null or "ap.unknown" &&
        (loading || page is "ap.unknown" or "ap.loading" or "ap.world");

    public static bool Overview(IEnumerable<string> hits) =>
        hits.Contains("worldTitle") && !hits.Contains("mapSwitch") && !hits.Contains("adventureMap") &&
        !hits.Contains("teleport") && !hits.Contains("danger");

    public static string? Card(IEnumerable<string> hits, string target)
    {
        if (!Overview(hits)) return null;
        string? card = MapCatalog.Game.Find(target)?.Card;
        if (card != null && hits.Contains(card)) return card;
        // Older OCR profiles expose both labels without separate card keys.
        return card != null && hits.Contains("mapName." + target) &&
            MapCatalog.Game.Maps.Any(m => m.Id != target && hits.Contains("mapName." + m.Id))
            ? "mapName." + target : null;
    }

    internal static PixelRect? RetryLabel(IEnumerable<TextHit> lines, PixelRect area, string[] names)
    {
        PixelRect? found = null;
        foreach (var line in lines)
        {
            if (!area.Contains(line.Bounds.Center) || line.Score < .65) continue;
            string text = line.Text;
            if (!names.Any(name => text == name || name.Length >= 4 && text.Length == name.Length &&
                DepartureCheck.Names(text, name))) continue;
            if (found != null) return null;
            found = line.Bounds;
        }
        return found;
    }

    internal static bool WrongRegion(IEnumerable<string> hits, string target) =>
        hits.Contains("mapSwitch") && !hits.Contains("danger") && Read(hits, false) is { Length: > 0 } current &&
        MapCatalog.Game.Find(target) != null && current != target;

    // The world overview also reports mapName.* for its clickable cards, not the current region.
    // Null means no regional layer. Empty means the terrain must identify the region.
    public static string? Read(IEnumerable<string> hits, bool teleport)
    {
        if (!hits.Contains("mapSwitch") && !teleport &&
            (hits.Contains("worldTitle") || MapCatalog.Game.Maps.Any(m => hits.Contains(m.Card)))) return null;
        string region = "";
        foreach (var map in MapCatalog.Game.Maps)
        {
            if (!hits.Contains("mapName." + map.Id)) continue;
            if (region.Length != 0) return null;
            region = map.Id;
        }
        return region;
    }
}
