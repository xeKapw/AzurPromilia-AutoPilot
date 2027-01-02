using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Apap.Core;

namespace Apap.Games.AzurPromilia;

// Coordinates are fractions of the source map, from its north-west corner.
public readonly record struct SusuPosition(double X, double Y)
{
    public WorldPoint Position(AtlasInfo atlas) => new(X * atlas.Width * atlas.MetersPerPixel,
        Y * atlas.Height * atlas.MetersPerPixel);
}

// Zero denotes a transfer. Exits and branch endpoints do not count as route targets.
public readonly record struct SusuPoint(double X, double Y, int Number, SusuPosition? Exit = null,
    SusuPosition[]? Branches = null, string? Name = null)
{
    public WorldPoint Position(AtlasInfo atlas) => new SusuPosition(X, Y).Position(atlas);
}

public sealed record SusuRoute(string Id, string MapId, string Kind, string Area, SusuPoint[][] Legs, int[]? SegmentStarts = null)
{
    private static readonly string[] SegmentColors =
    [
        "#7fb8ff", "#b28cff", "#ff8fb4", "#ff9a5c", "#ffd95c", "#7fd98a", "#6fd8e8",
        "#268ba0", "#2c9478", "#9cb52c", "#b8871a", "#d13c46", "#b548c4", "#4f5fd6"
    ];

    public string[] Colors => Enumerable.Range(0, Legs.Length).Select(Color).ToArray();
    public int SegmentCount => SegmentStarts?.Length ?? Legs.Length;

    public IEnumerable<int> SegmentLegs(int segment)
    {
        if (segment < 0 || segment >= SegmentCount) yield break;
        int start = SegmentStarts?[segment] ?? segment;
        int end = segment + 1 == SegmentCount ? Legs.Length : SegmentStarts?[segment + 1] ?? segment + 1;
        for (int i = start; i < end; i++) yield return i;
    }

    public string Color(int index)
    {
        if (SegmentStarts is { } starts)
        {
            // Several legs can share an upstream segment if it contains transfers.
            int segment = Array.BinarySearch(starts, index);
            return SegmentColors[(segment >= 0 ? segment : ~segment - 1) % SegmentColors.Length];
        }
        return Kind switch
        {
            "chest" => "#ffd700",
            "egg" => "#ee82ee",
            "eggThief" => "#ff7f50",
            _ => SegmentColors[index % SegmentColors.Length]
        };
    }
}

public sealed record SusuCatalog(DateTimeOffset Updated, SusuRoute[] Routes, int Version = 1)
{
    private static readonly HttpClient Web = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All
    })
    {
        BaseAddress = new Uri("https://lsxy.ffsusu.com/data/"), Timeout = TimeSpan.FromSeconds(25),
        MaxResponseContentBufferSize = 4 * 1024 * 1024
    };

    public static async Task<SusuCatalog> Fetch(CancellationToken cancel)
    {
        var files = await Task.WhenAll(Web.GetByteArrayAsync("map.json", cancel),
            Web.GetByteArrayAsync("routes.json", cancel)).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        return Parse(files[0], files[1]);
    }

    public SusuCatalog Checked()
    {
        if (Updated == default || Routes is not { Length: > 0 and <= 128 }) throw new InvalidDataException();
        var ids = new HashSet<string>();
        int count = 0;
        foreach (var route in Routes)
        {
            if (route == null || route.Id is not { Length: > 0 and <= 64 } || !ids.Add(route.Id) ||
                MapCatalog.Game.Find(route.MapId) == null || route.Kind is not ("all" or "chest" or "egg" or "eggThief") ||
                route.Area is not { Length: <= 64 } || route.Legs is not { Length: > 0 }) throw new InvalidDataException();
            if (route.SegmentStarts is { } starts)
            {
                if (starts.Length == 0 || starts[0] != 0) throw new InvalidDataException();
                for (int i = 1; i < starts.Length; i++)
                    if (starts[i] <= starts[i - 1] || starts[i] >= route.Legs.Length) throw new InvalidDataException();
            }
            int number = 0;
            foreach (var leg in route.Legs)
            {
                if (leg is not { Length: > 0 } || leg[^1].Number == 0) throw new InvalidDataException();
                for (int i = 0; i < leg.Length; i++)
                {
                    var p = leg[i];
                    if (++count > 20000 || p.X is not (>= 0 and <= 1) || p.Y is not (>= 0 and <= 1) ||
                        (p.Number == 0 ? i != 0 : p.Number != ++number)) throw new InvalidDataException();
                    if (p.Exit is { } exit) CheckPosition(exit);
                    if (p.Branches is { } branches)
                        foreach (var branch in branches) CheckPosition(branch);
                }
            }
        }
        return this;

        void CheckPosition(SusuPosition p)
        {
            if (++count > 20000 || !double.IsFinite(p.X) || !double.IsFinite(p.Y)) throw new InvalidDataException();
        }
    }

    public static SusuCatalog Parse(byte[] mapJson, byte[] routesJson)
    {
        using var data = JsonDocument.Parse(routesJson);
        var index = data.RootElement;
        if (!index.TryGetProperty("key", out var sourceKey) || sourceKey.ValueKind != JsonValueKind.String ||
            !string.Equals(sourceKey.GetString(), Convert.ToHexStringLower(SHA256.HashData(mapJson)), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Susu map digest mismatch.");
        using var map = JsonDocument.Parse(mapJson);
        var root = map.RootElement;
        if (root.GetProperty("format").GetString() != "apmap/4") throw new InvalidDataException();
        var areas = root.GetProperty("map").GetProperty("areas").EnumerateArray().ToDictionary(a => a.GetProperty("id").GetInt32());
        var names = root.GetProperty("i18n").GetProperty("text").GetProperty("c")[0];
        var entityNames = root.TryGetProperty("entities", out var entityTable)
            ? new SpotTable(entityTable).Values("name").Select(Name).ToArray() : [];
        var spots = ReadSpots(root, areas);
        var scenes = index.GetProperty("scenes");
        var routes = new List<SusuRoute>();
        foreach (var region in MapCatalog.Game.Maps)
        {
            if (NavMeshPack.SceneIdFor(region.Id) is not int scene) continue;
            var source = scenes.GetProperty(scene.ToString(CultureInfo.InvariantCulture));
            var projection = new Projection(areas[scene * 1000]);
            foreach (var entry in source.GetProperty("all").EnumerateObject())
            {
                string prefix = $"@all/{scene}/";
                if (!entry.Name.StartsWith(prefix, StringComparison.Ordinal) || !int.TryParse(entry.Name.AsSpan(prefix.Length), out int id) ||
                    areas[id].GetProperty("sceneId").GetInt32() != scene) throw new InvalidDataException();
                string area = Name(areas[id].GetProperty("name")) ?? "";
                var legs = new List<SusuPoint[]>();
                int number = 0;
                foreach (var part in entry.Value.EnumerateArray())
                    Append(legs, ref number, part[0], part.GetArrayLength() > 1 ? part[1] : default, default);
                routes.Add(new(entry.Name, region.Id, "all", area, legs.ToArray(), Enumerable.Range(0, legs.Count).ToArray()));
            }
            foreach (var entry in source.GetProperty("defaults").EnumerateArray())
            {
                var id = entry.GetProperty("id").GetString()!;
                string kind = id.Split('/')[0].TrimStart('@');
                if (kind is not ("chest" or "egg" or "eggThief")) continue;
                if (id != $"@{kind}/{scene}") throw new InvalidDataException();
                var legs = new List<SusuPoint[]>();
                var segmentStarts = new List<int>();
                int number = 0;
                foreach (var part in entry.GetProperty("segs").EnumerateArray())
                {
                    segmentStarts.Add(legs.Count);
                    part.TryGetProperty("s", out var start);
                    part.TryGetProperty("v", out var via);
                    Append(legs, ref number, part.GetProperty("o"), start, via);
                }
                routes.Add(new(id, region.Id, kind, "", legs.ToArray(), segmentStarts.ToArray()));
            }

            SusuPoint Resolve(JsonElement key, int number)
            {
                var name = key.GetString()!;
                if (name.StartsWith("transfer.", StringComparison.Ordinal) != (number == 0) ||
                    !spots.TryGetValue((scene, name), out var spot)) throw new InvalidDataException();
                double wx = spot.X / 100d, wz = spot.Z / 100d;
                var point = projection.Project(wx, wz);
                SusuPosition? exit = spot.Exit.ValueKind == JsonValueKind.Array && spot.Exit.GetArrayLength() >= 3
                    ? Offset(spot.Exit[0], spot.Exit[2]) : null;
                var branches = spot.Links.ValueKind == JsonValueKind.Array
                    ? spot.Links.EnumerateArray().Where(link => link.ValueKind == JsonValueKind.Array && link.GetArrayLength() >= 2)
                        .Select(link => Offset(link[0], link[1])).ToArray() : null;
                string? label = number != 0 && (uint)spot.Entity < (uint)entityNames.Length ? entityNames[spot.Entity] : null;
                return new(point.X, point.Y, number, exit, branches is { Length: > 0 } ? branches : null, label);

                SusuPosition Offset(JsonElement dx, JsonElement dz) => projection.Project(wx + dx.GetDouble(), wz + dz.GetDouble());
            }

            // v[i] is a teleport before target i+1. Never draw a line across a transfer.
            void Append(List<SusuPoint[]> legs, ref int number, JsonElement order, JsonElement start, JsonElement via)
            {
                int length = order.GetArrayLength();
                bool hasVia = via.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                if (length == 0 || hasVia && via.GetArrayLength() != length - 1) throw new InvalidDataException();
                var leg = new List<SusuPoint>();
                for (int i = 0; i < length; i++)
                {
                    var transfer = i == 0 ? start : hasVia ? via[i - 1] : default;
                    if (transfer.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        if (leg.Count != 0) legs.Add(leg.ToArray());
                        leg.Clear();
                        leg.Add(Resolve(transfer, 0));
                    }
                    leg.Add(Resolve(order[i], ++number));
                }
                legs.Add(leg.ToArray());
            }
        }
        return new SusuCatalog(DateTimeOffset.UtcNow, routes.ToArray(), Version: 2).Checked();

        string? Name(JsonElement token)
        {
            if (token.ValueKind != JsonValueKind.String) return null;
            string? value = token.GetString();
            if (value?.StartsWith('@') == true && int.TryParse(value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int id))
                value = id < names.GetArrayLength() ? names[id].GetString() : null;
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
    }

    private sealed class Projection(JsonElement canvas)
    {
        private readonly JsonElement _offset = canvas.GetProperty("mapOffset");
        private readonly JsonElement _size = canvas.GetProperty("sceneSize");
        private readonly (double Sin, double Cos) _angle = Math.SinCos(canvas.GetProperty("mapRotation").GetDouble() * Math.PI / 180);

        public SusuPosition Project(double wx, double wz)
        {
            double x = wx - _offset[0].GetDouble(), z = wz - _offset[1].GetDouble();
            return new(.5 + (x * _angle.Cos + z * _angle.Sin) / _size[0].GetDouble(),
                .5 - (z * _angle.Cos - x * _angle.Sin) / _size[1].GetDouble());
        }
    }

    private readonly record struct Spot(int X, int Z, int Entity, JsonElement Exit, JsonElement Links);

    private static Dictionary<(int, string), Spot> ReadSpots(JsonElement root, Dictionary<int, JsonElement> areas)
    {
        var challengeGeometry = new Dictionary<int, (JsonElement Exit, JsonElement Links)>();
        if (root.TryGetProperty("entityExtra", out var extras) && extras.TryGetProperty("challenge", out var challenge))
        {
            var table = new SpotTable(challenge);
            var entities = table.Numbers("e");
            var exits = table.Values("end");
            var links = table.Values("links");
            for (int i = 0; i < table.Count; i++) challengeGeometry.Add(entities[i], (exits[i], links[i]));
        }

        var spots = new Dictionary<(int, string), Spot>();
        foreach (var family in root.GetProperty("spots").EnumerateObject())
        {
            bool scoped = family.Name is "chest" or "exploreChallenge" or "kiboPuzzle" or "wumi" or "oculus";
            if (!scoped && family.Name is not ("reading" or "collection" or "repair" or "dailyChest" or "eggNest" or "transfer")) continue;
            var table = new SpotTable(family.Value);
            int[] wx = table.Numbers("wx"), wz = table.Numbers("wz"), area = table.Numbers("area"), scene = table.Numbers("scene");
            int[]? ids = table.IsDelta("id") ? table.Numbers("id") : null;
            var keys = table.Values("id");
            var entities = table.Has("e") ? table.Numbers("e") : null;
            bool isChallenge = family.Name is "exploreChallenge" or "kiboPuzzle";
            var exits = family.Name == "oculus" ? table.Values("end") : null;
            var links = family.Name == "chest" ? table.Values("links") : null;
            for (int i = 0; i < table.Count; i++)
            {
                int sid = scene[i] != 0 ? scene[i] : areas[area[i]].GetProperty("sceneId").GetInt32();
                string id = ids == null ? keys[i].ToString() : ids[i].ToString(CultureInfo.InvariantCulture);
                string key = family.Name + "." + id + (scoped ? $"~{sid}" : "");
                int entity = entities?[i] ?? -1;
                (JsonElement exit, JsonElement branchLinks) = isChallenge
                    ? challengeGeometry.GetValueOrDefault(entity) : (exits?[i] ?? default, links?[i] ?? default);
                spots.Add((sid, key), new(wx[i], wz[i], entity, exit, branchLinks));
            }
        }
        return spots;
    }

    // The upstream tables use dense values, deltas and sparse index/value pairs.
    private sealed class SpotTable(JsonElement table)
    {
        public int Count { get; } = table.GetProperty("$n").GetInt32();
        private readonly Dictionary<string, JsonElement> _columns = table.GetProperty("$col").EnumerateArray()
            .Select(k => k.GetString()!).Zip(table.GetProperty("c").EnumerateArray()).ToDictionary();
        private readonly HashSet<string?> _deltas = table.TryGetProperty("$d", out var deltas)
            ? deltas.EnumerateArray().Select(k => k.GetString()).ToHashSet() : [];

        public bool Has(string name) => _columns.ContainsKey(name);
        public bool IsDelta(string name) => _deltas.Contains(name) && _columns.GetValueOrDefault(name).ValueKind == JsonValueKind.Array;

        public JsonElement[] Values(string name)
        {
            if (Count is < 0 or > 50000) throw new InvalidDataException();
            var values = new JsonElement[Count];
            if (!_columns.TryGetValue(name, out var column)) return values;
            if (column.ValueKind == JsonValueKind.Object && column.TryGetProperty("$s", out var pairs))
            {
                for (int i = 0; i < pairs.GetArrayLength(); i += 2) values[pairs[i].GetInt32()] = pairs[i + 1];
                return values;
            }
            if (column.GetArrayLength() != Count) throw new InvalidDataException();
            int index = 0;
            foreach (var value in column.EnumerateArray()) values[index++] = value;
            return values;
        }

        public int[] Numbers(string name)
        {
            var values = Values(name);
            var numbers = new int[Count];
            bool delta = IsDelta(name);
            int prior = 0;
            for (int i = 0; i < Count; i++)
            {
                if ((name is "area" or "scene") && values[i].ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
                int number = values[i].GetInt32();
                numbers[i] = prior = delta ? checked(prior + number) : number;
            }
            return numbers;
        }
    }
}
