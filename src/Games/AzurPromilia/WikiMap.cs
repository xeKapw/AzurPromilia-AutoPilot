using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Apap.Core;

namespace Apap.Games.AzurPromilia;

public sealed record WikiPoint(string Id, string Map, string Layer, string Name, double X, double Y, string Hint = "", string[]? Pets = null)
{
    // Fixed nests use the scene table; respawning eggs and chests share the reborn table.
    public string? PickupId()
    {
        if (Layer is not ("refresh_egg" or "fixed_egg" or "daily_chest") || NavMeshPack.SceneIdFor(Map) is not int scene) return null;
        string prefix = Layer == "fixed_egg" ? $"{Map}/worldmap_{scene}.json:" : $"{Map}/world_reborn_pos.json:";
        if (!Id.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string source = Id[prefix.Length..];
        if (source.Length == 0 || !source.All(char.IsAsciiDigit)) return null;
        return Layer switch
        {
            "fixed_egg" => $"fixed:{source}",
            "refresh_egg" => $"promilia:{scene}:egg:{source}",
            _ => $"chest-{scene}-{source}"
        };
    }

    public WorldPoint Position(AtlasInfo atlas) => new(X * atlas.Width * atlas.MetersPerPixel / 8192,
        (8192 - Y) * atlas.Height * atlas.MetersPerPixel / 8192);
}

public sealed record WikiMap(string Version, DateTimeOffset Updated, WikiPoint[] Points, Dictionary<string, byte[]>? Icons = null)
{
    public const int SlotCount = 8;
    private static string[] Names(WikiPoint point) => point.Name.Split('、', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public string[] SpeciesNames() => Points.Where(p => p.Layer == "kibo").SelectMany(Names)
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    public static IEnumerable<string> Suggestions(string[] names, string input, IEnumerable<string> taken)
    {
        var term = input.Trim();
        return names.Except(taken, StringComparer.OrdinalIgnoreCase)
            .Where(n => n.Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n.Equals(term, StringComparison.OrdinalIgnoreCase) ? 0 : n.StartsWith(term, StringComparison.OrdinalIgnoreCase) ? 1 : 2);
    }

    public static string[] Slots(string[]? values)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var slots = new string[SlotCount];
        for (int i = 0; i < slots.Length; i++)
        {
            var value = values?.ElementAtOrDefault(i)?.Trim();
            slots[i] = value is { Length: > 0 and <= 48 } && used.Add(value) ? value : "";
        }
        return slots;
    }

    public static string Icon(string layer) => layer switch
    {
        "daily_chest" => "chest",
        "refresh_egg" or "fixed_egg" => "egg",
        _ => layer.Replace('_', '-')
    };

    public (HashSet<string> Active, long NextMs) ActiveMarks(Dictionary<string, long> marks, long nowMs)
    {
        var active = marks.Keys.ToHashSet();
        long nextMs = long.MaxValue;
        if (active.Count == 0) return (active, nextMs);
        foreach (var point in Points)
        {
            if (point.Layer is not ("kibo" or "daily_chest") || !marks.TryGetValue(point.Id, out long markedMs)) continue;
            long expiresMs = point.Layer == "kibo" ? markedMs + 900_000
                : DiscoverySnapshot.ScanStartMs(DateTimeOffset.FromUnixTimeMilliseconds(markedMs)) + 86_400_000;
            if (expiresMs <= nowMs) active.Remove(point.Id);
            else nextMs = Math.Min(nextMs, expiresMs);
        }
        return (active, nextMs);
    }

    public WikiPoint[] Marked(HashSet<string> active, string mapId, string[]? targets)
    {
        var marked = Points.Where(p => (mapId.Length == 0 || p.Map == mapId) && active.Contains(p.Id));
        return (targets == null ? marked : FilterTargets(marked, targets)).ToArray();
    }

    private IEnumerable<WikiPoint> OnAtlas(AtlasInfo atlas, HashSet<string> collected, bool hide) =>
        Points.Where(p => p.Map == atlas.Id && (!hide || !collected.Contains(p.Id)) && atlas.Contains(p.Position(atlas)));

    public IEnumerable<WikiPoint> Targets(AtlasInfo atlas, string[] targets, HashSet<string> collected) =>
        FilterTargets(OnAtlas(atlas, collected, true), targets);

    private static IEnumerable<WikiPoint> FilterTargets(IEnumerable<WikiPoint> points, string[] targets,
        string[]? visible = null, string[]? slots = null)
    {
        var layers = targets.Where(t => t.Length > 0 && !t.Contains(':') && !t.StartsWith("discovery.", StringComparison.Ordinal)).ToList();
        var species = targets.Where(t => t.StartsWith("kibo:", StringComparison.Ordinal)).Select(t => t[5..]).ToArray();
        bool all = layers.Contains("kibo");
        if (visible != null)
        {
            layers.AddRange(visible);
            if (visible.Contains("kibo"))
            {
                if (slots == null) all = true;
                else species = [.. species, .. slots];
            }
        }
        if (!all && species.Length > 0) layers.Add("kibo");
        return layers.Count == 0 ? [] : Filter(points, [.. layers], all ? null : species);
    }

    public IEnumerable<WikiPoint> Select(AtlasInfo atlas, string[] layers, string[]? slots, HashSet<string> collected, bool hide,
        string[]? extra = null) => extra is { Length: > 0 }
        ? FilterTargets(OnAtlas(atlas, collected, hide), extra, layers, slots)
        : layers.Length == 0 ? [] : Filter(OnAtlas(atlas, collected, hide), layers, slots);

    private static IEnumerable<WikiPoint> Filter(IEnumerable<WikiPoint> points, string[] layers, string[]? slots)
    {
        var active = layers.ToHashSet();
        var selected = slots?.Where(n => !string.IsNullOrWhiteSpace(n)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var point in points)
        {
            if (!active.Contains(point.Layer)) continue;
            if (point.Layer != "kibo" || selected == null) { yield return point; continue; }
            var names = Names(point);
            if (!selected.Overlaps(names)) continue;
            // Keep the full spawn description, but draw only the selected portraits at shared sites.
            if (names.Length > 1 && point.Pets is { } pets && pets.Length == names.Length)
                yield return point with { Pets = pets.Where((_, i) => selected.Contains(names[i])).ToArray() };
            else yield return point;
        }
    }
}

public static class WikiDownload
{
    private const string Base = "https://promilia.wiki/interactive-map/";
    private static readonly HttpClient Web = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(25), MaxResponseContentBufferSize = 4 * 1024 * 1024 };

    // Data scripts are containers only. Never evaluate remote JavaScript.
    private static async Task<JsonElement> Metadata(string file, CancellationToken cancel)
    {
        var text = await Web.GetStringAsync(Base + "js/" + file, cancel);
        return JsonSerializer.Deserialize<JsonElement>(text[text.IndexOf('{')..(text.LastIndexOf('}') + 1)]);
    }

    public static async Task<WikiMap> Fetch(CancellationToken cancel)
    {
        var html = await Web.GetStringAsync(Base + "index.html", cancel);
        var file = Regex.Match(html, @"js/(regional-map-registry(?:\.[a-f0-9]+)?\.js)\b").Groups[1].Value;
        if (file.Length == 0) throw new InvalidDataException();
        var docs = await Task.WhenAll(new[] { file, "tc-system-types.js", "cn-fixed-egg-data.js", "cn-playable-guides.js" }
            .Select(name => Metadata(name, cancel)));
        var points = new List<WikiPoint>();
        var versions = new List<string>();
        foreach (var (key, map) in new[] { ("tc-100000", "sprout-valley"), ("tc-101000", "felis") })
        {
            var entry = docs[0].GetProperty("maps").GetProperty(key);
            string url = entry.GetProperty("officialData").GetProperty("url").GetString()!;
            if (entry.GetProperty("width").GetInt32() != 8192 || entry.GetProperty("height").GetInt32() != 8192 ||
                !Regex.IsMatch(url, @"\Ahttps://static\.promilia\.wiki/interactive-map/data/h/[a-f0-9]+\.js\z")) throw new InvalidDataException();
            var script = (await Web.GetStringAsync(url, cancel)).Trim();
            string prefix = $"window.TCMapData.receive(\"{key}\",\"";
            if (!script.StartsWith(prefix, StringComparison.Ordinal) || !script.EndsWith("\");", StringComparison.Ordinal)) throw new InvalidDataException();
            using var compressed = new MemoryStream(Convert.FromBase64String(script[prefix.Length..^3]));
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            var buffer = new byte[65536];
            int n;
            while ((n = gzip.Read(buffer)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                if (bytes.Length + n > 32 * 1024 * 1024) throw new InvalidDataException();
                bytes.Write(buffer, 0, n);
            }
            bytes.Position = 0;
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.GetProperty("mapId").GetString() != key) throw new InvalidDataException();
            versions.Add(root.GetProperty("sourceVersion").GetString()!);
            var rows = Parse(map, root.GetProperty("points"), docs[1], docs[2], docs[3].GetProperty("notes"));
            if (new[] { "kibo", "chest", "challenge", "refresh_egg" }.Any(layer => !rows.Any(p => p.Layer == layer))) throw new InvalidDataException();
            points.AddRange(rows);
        }
        var manifest = await Metadata("kibo-art-manifest.js", cancel);
        var icons = new Dictionary<string, byte[]>();
        var names = points.Select(p => WikiMap.Icon(p.Layer)).Concat(points.SelectMany(p => p.Pets ?? [])
            .Where(id => Field(manifest, id).ToString() == $"icons/kibo/{id}.webp")).Distinct().ToArray();
        if (names.Length > 512) throw new InvalidDataException();
        await Parallel.ForEachAsync(names, new ParallelOptions { MaxDegreeOfParallelism = 5, CancellationToken = cancel },
            async (name, token) =>
            {
                bool pet = char.IsDigit(name[0]);
                string path = pet ? $"icons/kibo/{name}.webp" : $"assets/game-map-icons/pins/{name}.png";
                if (name == "reading") path += "?v=book-open-1";
                try
                {
                    var data = await Web.GetByteArrayAsync(Base + path, token);
                    if (data.Length is < 24 or > 262144 || !(pet ? data.AsSpan(8, 4).SequenceEqual("WEBP"u8) :
                        data.AsSpan(1, 3).SequenceEqual("PNG"u8))) throw new InvalidDataException();
                    lock (icons) icons.Add(name, data);
                }
                catch (Exception error) when (pet && !token.IsCancellationRequested &&
                    error is HttpRequestException or OperationCanceledException or InvalidDataException)
                {
                    // Use the Wiki's generic Kibo pin when the optional portrait is unavailable.
                }
            });
        return new(string.Join(" / ", versions.Distinct()), DateTimeOffset.UtcNow, points.ToArray(), icons);
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    public static WikiPoint[] Parse(string map, JsonElement rows, JsonElement types, JsonElement eggs, JsonElement guides)
    {
        var result = new Dictionary<string, WikiPoint>();
        var paths = rows.EnumerateArray().Select(p => p.GetProperty("id").GetString()!).Where(id => id.Contains(":path:"))
            .Select(id => id.Split(":path:")[0]).ToHashSet();
        foreach (var row in rows.EnumerateArray())
        {
            string id = row.GetProperty("id").GetString()!, kind = row.GetProperty("category").GetString()!;
            var raw = Field(row, "raw");
            string play = Field(raw, "expandId").ToString();
            var egg = Field(eggs, id);
            var layer = egg.ValueKind == JsonValueKind.Object ? "fixed_egg" : kind switch
            {
                "chest" or "daily_chest" or "astraxiom" or "wumi" or "viewpoint" or "reading" or "refresh_egg" => kind,
                "letter" or "fine_book" => "reading",
                "repair_building" => "repair",
                "kibo_puzzle" or "puzzle_wind" or "puzzle_water" or "puzzle_thunder" => "kibo_puzzle",
                "challenge" or "playable" when Field(Field(types, "altarParents"), play).ValueKind == JsonValueKind.Number => "altar_part",
                "challenge" or "exploration_challenge" => "challenge",
                "playable" => "other_play",
                "capturable_kibo" when !paths.Contains(id) => "kibo",
                "kibo_spawn" => "kibo",
                _ => null
            };
            if (layer == null) continue;
            var pos = row.GetProperty("map");
            double x = pos.GetProperty("lng").GetDouble(), y = pos.GetProperty("lat").GetDouble();
            if (!(x >= 0 && x < 8192 && y > 0 && y <= 8192)) continue;
            var note = Field(guides, id);
            string name = Field(egg, "name").GetStringOrNull() ?? Field(note, "title").GetStringOrNull() ?? row.GetProperty("displayName").GetString()!;
            if (kind == "playable" && note.ValueKind == JsonValueKind.Undefined)
                name = Field(Field(types, "types"), Field(Field(types, "play"), play).ToString()).GetStringOrNull() ?? name;
            string key = map + "/" + id;
            var entries = Field(Field(row, "capture"), "entries");
            var pets = layer == "kibo" && entries.ValueKind == JsonValueKind.Array ? entries.EnumerateArray()
                .Select(e => Field(e, "petId").ToString()).Where(id => id.Length == 6 && id.All(char.IsAsciiDigit))
                .Distinct().Take(4).ToArray() : null;
            result[key] = new(key, map, layer, name, x, y, Field(note, "action").ToString(), pets);
        }
        return result.Values.ToArray();
    }

    private static string? GetStringOrNull(this JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
