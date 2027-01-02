using System.Text.Json;
using System.Text.RegularExpressions;
using Apap.Core;
using static Apap.Core.CommunityArchive;
using static Apap.Games.AzurPromilia.CommunityProgram;

namespace Apap.Games.AzurPromilia;

public sealed record CommunityLayer(string Id, string Label, string MapId, string MapVersion,
    string Color, string Kind, double[][] Points);

public static class CommunityDashboard
{
    private static void Identifier(JsonElement obj, string field, HashSet<string> seen)
    {
        var id = obj.GetProperty(field).GetString()!;
        Require(id != null && Regex.IsMatch(id, @"^[a-z][a-z0-9_]{0,31}\z") && seen.Add(id));
        Require(Label(obj.GetProperty("label").GetString()));
    }

    internal static void ValidateScreen(JsonElement screen, string[]? blocks = null)
    {
        Require(screen.GetArrayLength() is >= 1 and <= 24);
        string[] layouts = ["row","split","stack","card","grid","tabs","list"];
        string[] conditions = ["always","plan","selecting","history","preview","running","focus"];
        string[] widgets = ["maps","tabs","points","history","identity","coordinates","segment","summary","controls","selectAll"];
        string[] commands = ["all","clear","retry","continue","plan","history","locate"];
        string[] fields = ["title","map","taken","total","selected","remaining","segments","number","id","x","y","z","kind","segment","status","attempts","progress","retry"];
        HashSet<string> lists = [];
        HashSet<string> placed = [];
        if (blocks != null)
        {
            layouts = ["row","split","stack","card","grid"];
            conditions = ["always"];
            commands = widgets = [];
            fields = blocks;
        }
        foreach (var group in screen.EnumerateArray())
        {
            CommunityArchive.Exact(group, "layout", "when", "items");
            string layout = group.GetProperty("layout").GetString()!;
            string when = group.GetProperty("when").GetString()!;
            Require(layouts.Contains(layout) && conditions.Contains(when));
            var items = List(group.GetProperty("items"), 8);
            foreach (string item in items)
            {
                if (blocks != null && item.StartsWith("field:", StringComparison.Ordinal))
                {
                    Require(blocks.Contains(item[6..]) && placed.Add(item[6..]));
                    continue;
                }
                if (layout == "list")
                {
                    Require(items.Length == 1 && lists.Add(item) &&
                        (item == "points" && when == "plan" || item == "history" && when == "history"));
                    continue;
                }
                if (widgets.Contains(item) && item is not ("points" or "history")) continue;
                var parts = item.Split(':', 3);
                bool button = parts[0] == "button";
                Require(button ? parts.Length == 3 && commands.Contains(parts[1]) :
                    parts.Length >= 2 && parts[0] is "title" or "strong" or "text" or "muted" or "badge");
                string text = button ? parts[2] : item[(item.IndexOf(':') + 1)..];
                Require(CommunityArchive.Label(text) && !Regex.Replace(text, @"\{([a-z0-9_]+)\}",
                    m => fields.Contains(m.Groups[1].Value) ? "" : m.Value).Any(c => c is '{' or '}'));
            }
        }
        Require(blocks == null || placed.Count == blocks.Length);
    }

    internal static void Validate(JsonElement view, HashSet<string> required)
    {
        Exact(view, "source", "tabs", "layers");
        var tabs = view.GetProperty("tabs");
        Require(tabs.GetArrayLength() is >= 1 and <= 8);
        var keys = new HashSet<string>();
        int maps = 0;
        foreach (var tab in tabs.EnumerateArray())
        {
            bool custom = tab.TryGetProperty("screen", out var screen);
            Exact(tab, custom ? ["label", "blocks", "screen"] : ["label", "blocks"]);
            Require(Label(tab.GetProperty("label").GetString()));
            var blocks = tab.GetProperty("blocks");
            Require(blocks.GetArrayLength() is >= 1 and <= 16);
            foreach (var block in blocks.EnumerateArray())
            {
                Identifier(block, "key", keys);
                void Fields(params string[] extra) => Exact(block, ["key", "label", "kind", .. extra]);
                switch (block.GetProperty("kind").GetString())
                {
                    case "toggle":
                    case "text":
                        Fields("initial");
                        Scalar(block, block.GetProperty("initial"));
                        break;
                    case "number":
                        Fields("min", "max", "initial");
                        Require(block.GetProperty("min").GetInt32() >= 0 && block.GetProperty("max").GetInt32() <= 1_000_000);
                        Scalar(block, block.GetProperty("initial"));
                        break;
                    case "select":
                        Fields("choices", "initial");
                        List(block.GetProperty("choices"), 32);
                        Scalar(block, block.GetProperty("initial"));
                        break;
                    case "checklist":
                    case "queue":
                        Fields("choices");
                        List(block.GetProperty("choices"), 128);
                        break;
                    case "table":
                        Fields("columns", "rows");
                        int width = List(block.GetProperty("columns"), 8).Length;
                        var rows = block.GetProperty("rows");
                        Require(rows.GetArrayLength() is >= 1 and <= 512);
                        foreach (var row in rows.EnumerateArray())
                            Require(row.GetArrayLength() == width && row.EnumerateArray().All(c => Label(c.GetString())));
                        break;
                    case "note":
                        Fields("text");
                        Require(Label(block.GetProperty("text").GetString(), 500));
                        break;
                    case "codex":
                        Fields();
                        required.Add("codex.read");
                        break;
                    case "map":
                        Fields();
                        maps++;
                        break;
                    default: throw new DataError("community.schema");
                }
            }
            if (custom) ValidateScreen(screen, blocks.EnumerateArray().Select(b => b.GetProperty("key").GetString()!).ToArray());
        }

        var layers = view.GetProperty("layers");
        Require(layers.GetArrayLength() <= 64 && maps == (layers.GetArrayLength() == 0 ? 0 : 1));
        if (maps == 1) required.Add("map.layer");
        var ids = new HashSet<string>();
        int remaining = 4096;
        foreach (var layer in layers.EnumerateArray())
        {
            Exact(layer, "id", "label", "mapId", "mapVersion", "color", "kind", "points");
            Identifier(layer, "id", ids);
            Require(layer.GetProperty("mapId").GetString() is "sprout-valley" or "felis");
            Require(Label(layer.GetProperty("mapVersion").GetString()));
            Require(layer.GetProperty("color").GetString() is { } color && Regex.IsMatch(color, @"^#[0-9a-fA-F]{6}\z"));
            int min = layer.GetProperty("kind").GetString() switch
            {
                "pins" => 1, "line" => 2, "area" => 3, _ => throw new DataError("community.schema")
            };
            var points = layer.GetProperty("points");
            Require(points.GetArrayLength() >= min && points.GetArrayLength() <= remaining);
            remaining -= points.GetArrayLength();
            foreach (var point in points.EnumerateArray())
                Require(point.GetArrayLength() == 2 && point.EnumerateArray().All(v => v.GetDouble() is >= 0 and <= 32768));
        }
    }

    private static void Scalar(JsonElement block, JsonElement value)
    {
        bool Between(int min, int max) => value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var n) && n >= min && n <= max;
        Require(block.GetProperty("kind").GetString() switch
        {
            "toggle" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "text" => value.ValueKind == JsonValueKind.String && (value.GetString() == "" || Label(value.GetString())),
            "number" => Between(block.GetProperty("min").GetInt32(), block.GetProperty("max").GetInt32()),
            "select" => Between(0, block.GetProperty("choices").GetArrayLength() - 1),
            _ => false
        });
    }

    private static IEnumerable<JsonElement> Blocks(JsonElement view) =>
        view.GetProperty("tabs").EnumerateArray().SelectMany(tab => tab.GetProperty("blocks").EnumerateArray());

    public static HashSet<string> Ids(JsonElement value, IReadOnlySet<string>? allowed)
    {
        Require(value.ValueKind == JsonValueKind.Array);
        var seen = new HashSet<string>();
        foreach (var item in value.EnumerateArray())
            Require(item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } id &&
                seen.Add(id) && (allowed == null || allowed.Contains(id)));
        return seen;
    }

    // The view has passed Parse. Restore can check the state before the codex catalog is loaded.
    public static void ValidateState(JsonElement view, JsonElement state, IReadOnlySet<string>? codexIds)
    {
        Require(state.ValueKind == JsonValueKind.Object);
        int expected = 0;
        foreach (var block in Blocks(view))
        {
            var kind = block.GetProperty("kind").GetString();
            if (kind is "note" or "table") continue;
            expected++;
            Require(state.TryGetProperty(block.GetProperty("key").GetString()!, out var value));
            switch (kind)
            {
                case "checklist":
                case "queue":
                    int count = block.GetProperty("choices").GetArrayLength();
                    Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= count &&
                        (kind != "queue" || value.GetArrayLength() == count));
                    var seen = new HashSet<int>();
                    foreach (var item in value.EnumerateArray())
                        Require(item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var i) &&
                            i >= 0 && i < count && seen.Add(i));
                    break;
                case "codex":
                    Ids(value, codexIds);
                    break;
                case "map":
                    Ids(value, LayerIds(view));
                    break;
                default:
                    Scalar(block, value);
                    break;
            }
        }
        Require(state.GetPropertyCount() == expected);
    }

    private static HashSet<string> LayerIds(JsonElement view) =>
        view.GetProperty("layers").EnumerateArray().Select(l => l.GetProperty("id").GetString()!).ToHashSet();

    public static bool MatchesAtlas(CommunityLayer layer, AtlasInfo atlas)
    {
        if (layer == null || layer.MapId != atlas.Id || layer.MapVersion != atlas.Version ||
            layer.Points is not { Length: > 0 and <= 4096 } points) return false;
        int minimum = layer.Kind switch { "pins" => 1, "line" => 2, "area" => 3, _ => int.MaxValue };
        if (points.Length < minimum) return false;
        foreach (var p in points)
            if (p is not [>= 0 and <= 32768, >= 0 and <= 32768] || !atlas.Contains(new(p[0], p[1])))
                return false;
        return true;
    }

    public static CommunityLayer[] Selected(JsonElement view, JsonElement state)
    {
        if (view.GetProperty("source").GetString() != "dashboard" || state.ValueKind != JsonValueKind.Object) return [];
        foreach (var block in Blocks(view))
        {
            if (block.GetProperty("kind").GetString() != "map") continue;
            if (!state.TryGetProperty(block.GetProperty("key").GetString()!, out var value)) return [];
            var selected = Ids(value, LayerIds(view));
            return [.. view.GetProperty("layers").EnumerateArray()
                .Where(l => selected.Contains(l.GetProperty("id").GetString()!))
                .Select(l => l.Deserialize<CommunityLayer>(JsonSerializerOptions.Web)!)];
        }
        return [];
    }
}
