using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public static class SeedShopVision
{
    private const string Locale = "zh-CN";
    private sealed record Rules(Dictionary<string, string> Words, string[] Insufficient, Dictionary<string, int[]> Regions);
    private static readonly Lazy<Rules> Config = new(() => JsonFile.Read<Rules>(Path.Combine(
        AppContext.BaseDirectory, "content", "games", GameLibrary.GameId, "visual", Locale, "seed-shop.json")));

    public static async ValueTask<Dictionary<string, PixelRect>> ReadAsync(Frame frame, ReadText readText,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Dictionary<string, PixelRect> result = [];
        var rules = Config.Value;
        var words = rules.Words;
        // Reference coordinates are client pixels at 1600 x 900, without the window chrome.
        PixelRect Box(int x, int y, int w, int h, string anchor = "left") =>
            new Area(anchor, x * 1.2, y * 1.2, w * 1.2, h * 1.2).Bounds(frame.Content);
        async ValueTask<IReadOnlyList<TextHit>> Read(string key, string anchor = "center")
        {
            var r = rules.Regions[key];
            var box = Box(r[0], r[1], r[2], r[3], anchor);
            if (box.Width == 0 || box.Height == 0) return [];
            return await readText(frame, box, Locale, token).ConfigureAwait(false);
        }
        static string Text(TextHit hit) => hit.Text.Replace(" ", "");
        TextHit? Find(IEnumerable<TextHit> hits, string key) => hits.FirstOrDefault(h => Text(h) == words[key]);
        bool Shortage(IEnumerable<TextHit> hits)
        {
            var notice = hits.FirstOrDefault(h => rules.Insufficient.Any(Text(h).Contains));
            if (notice == null) return false;
            result["insufficient"] = notice.Bounds;
            return true;
        }

        var title = Find(await Read("shop", "left"), "shop");
        if (title == null)
        {
            var dialog = await Read("dialog");
            if (Shortage(dialog)) return result;
            if (Find(dialog, "confirm") is { } confirm && Box(910, 520, 260, 65, "center").Contains(confirm.Bounds.Center))
            {
                foreach (string key in new[] { "homeConfirm", "homeLeave" })
                    if (dialog.Any(h => Text(h).Contains(words[key]) && Box(600, 407, 400, 82, "center").Contains(h.Bounds.Center)))
                        result[key] = confirm.Bounds;
                return result;
            }
            if (Find(await Read("hud", "right"), "homeLeave") is { } leave)
            {
                result["homeInside"] = leave.Bounds;
                // The floating NPC name is not an interaction row.
                if (Find(await Read("interact"), "shop") is { } row &&
                    Box(998, 440, 130, 96, "center").Contains(row.Bounds.Center))
                    result["shopInteract"] = row.Bounds;
                return result;
            }
            var reward = await Read("reward");
            // All seed icons share a cream sack rim and brown drawstring down the left side.
            if (Find(reward, "reward") != null && Find(reward, "close") is { } close &&
                Fraction(frame, Box(773, 420, 32, 8, "center"), static (r, g, b) => r > 201 && g > 186 && r > b + 8) > .45 &&
                Fraction(frame, Box(763, 435, 13, 29, "center"), static (r, g, b) => r > b + 18 && g < 175) > .18 &&
                reward.Any(h => Box(750, 483, 100, 40, "center").Contains(h.Bounds.Center) && Number(Text(h)) > 0))
                result["reward"] = close.Bounds;
            return result;
        }

        result["shop"] = title.Bounds;
        if (Shortage(await Read("notice"))) return result;
        var cards = await Read("cards", "left");
        var detail = await Read("detail", "right");
        IEnumerable<TextHit> At(IEnumerable<TextHit> hits, PixelRect rect) => hits.Where(h => rect.Contains(h.Bounds.Center));
        int Daily(IEnumerable<TextHit> hits)
        {
            string prefix = words["daily"];
            string? label = hits.Select(Text).FirstOrDefault(t => t.StartsWith(prefix, StringComparison.Ordinal));
            return label == null ? 0 : Number(label[prefix.Length..].TrimStart(':', '：'));
        }

        // Purchased items move behind the free card. Its position distinguishes a cleared list from a scrolled one.
        int[] columns = [149, 298, 448, 597];
        if (Find(At(cards, Box(90, 366, 118, 28)), "free") != null &&
            columns.All(x => Find(At(cards, Box(x - 48, 269, 96, 46)), "soldOut") != null))
        {
            result["soldOut"] = Box(82, 215, 581, 179);
            return result;
        }

        // A selected card has a circular minus badge. Reject any additional visible selections.
        bool Selected(int x, int y) => Fraction(frame, Box(x - 62, y - 12, 19, 24),
            static (r, g, b) => r > 230 && g > 228 && b > 190) > .5 &&
            Fraction(frame, Box(x - 60, y - 3, 14, 6), static (r, g, b) => r < 65 && g < 65 && b < 65) > .25;
        var selected = (from y in new[] { 229, 424, 619, 814 } from x in columns where Selected(x, y) select (x, y)).ToArray();
        if (selected.Length > 1 || selected.Length == 1 && selected[0].y != 229) return result;
        var buy = Find(At(detail, Box(1270, 812, 230, 55, "right")), "buy");
        foreach (int x in columns)
        {
            if (selected.Length == 1 && selected[0].x != x) continue;
            // A cyan daily badge with a dark header means selection is still animating.
            if (selected.Length == 0 && Fraction(frame, Box(x - 44, 332, 88, 16),
                static (r, g, b) => b > 190 && g > 145 && b > r + 65) > .2 &&
                Fraction(frame, Box(x - 50, 218, 100, 25),
                static (r, g, b) => r > 165 && g > 165 && b > 165) < .5) return result;
            int limit = Daily(At(cards, Box(x - 57, 327, 114, 25)));
            int price = Amount(At(cards, Box(x - 35, 368, 70, 25)));
            if (limit == 0 || price == 0 || !Gold(frame, Box(x - 22, 374, 20, 14))) continue;
            if (selected.Length == 0)
            {
                if (buy == null && At(cards, Box(x - 65, 216, 130, 33)).Any(h => Text(h).Contains(words["seed"])))
                    result["offer"] = Box(x - 50, 254, 100, 70);
                return result;
            }

            if (buy == null || !At(detail, Box(1010, 605, 270, 40, "right")).Any(h => Text(h).Contains(words["seed"])) ||
                Daily(At(detail, Box(1350, 605, 130, 40, "right"))) != limit || Find(detail, "cost") == null ||
                !Gold(frame, Box(908, 830, 20, 19, "right"))) return result;
            int quantity = Amount(At(detail, Box(1190, 745, 105, 36, "right")));
            if (quantity == 0) quantity = Amount(await Read("quantity", "right"));
            // The footer is the total for the entire cart, including off-screen items.
            var charges = Box(924, 818, 340, 44, "right");
            int total = Amount(At(detail, charges));
            if (Fraction(frame, Box(928, 828, 56, 22, "right"),
                static (r, g, b) => r > 175 && g < 115 && b < 115) > .03)
            {
                result["insufficient"] = charges;
                return result;
            }
            if (quantity == 0 || total != (long)price * quantity) return result;
            if (quantity < limit && Find(detail, "max") is { } max) result["max"] = max.Bounds;
            if (quantity == limit && Amount(At(cards, Box(x + 27, 216, 38, 35))) == quantity)
                result["buy"] = buy.Bounds;
            return result;
        }
        return result;
    }

    private static int Number(string text) => text.All(char.IsAsciiDigit) && int.TryParse(text, out int n) ? n : 0;
    private static int Amount(IEnumerable<TextHit> hits) => hits.ToArray() is [var hit] ? Number(hit.Text.Trim()) : 0;

    private static bool Gold(Frame frame, PixelRect region) => Fraction(frame, region,
        static (r, g, b) => r > 180 && g > 130 && r > b + 45 && g > b + 20) > .15;

    private static double Fraction(Frame frame, PixelRect box, Func<int, int, int, bool> matches)
    {
        int count = 0;
        var pixels = frame.Pixels;
        for (int y = box.Y; y < box.Bottom; y++)
        for (int x = box.X; x < box.Right; x++)
        {
            int i = y * frame.Stride + x * 4;
            if (matches(pixels[i + 2], pixels[i + 1], pixels[i])) count++;
        }
        return count / (double)Math.Max(1, box.Width * box.Height);
    }
}
