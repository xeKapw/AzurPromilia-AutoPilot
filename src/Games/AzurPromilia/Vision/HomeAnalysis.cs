using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

// Cache identities only. Selection, brightness, stock and queue always come from the current frame.
internal sealed class MillLabels
{
    private readonly Dictionary<int, (int Recipe, PixelRect Area, byte[] Pixels)> cards = [];
    public void Clear() => cards.Clear();

    public int Match(Frame frame, int slot, PixelRect area)
    {
        if (!cards.TryGetValue(slot, out var card) || card.Area != area) return -1;
        int bytes = area.Width * 4;
        for (int y = 0; y < area.Height; y++)
            if (!frame.Pixels.AsSpan((area.Y + y) * frame.Stride + area.X * 4, bytes)
                .SequenceEqual(card.Pixels.AsSpan(y * bytes, bytes))) return -1;
        return card.Recipe;
    }

    public void Remember(Frame frame, int slot, PixelRect area, int recipe)
    {
        int bytes = area.Width * 4;
        byte[] copy = new byte[bytes * area.Height];
        for (int y = 0; y < area.Height; y++)
            frame.Pixels.AsSpan((area.Y + y) * frame.Stride + area.X * 4, bytes).CopyTo(copy.AsSpan(y * bytes));
        cards[slot] = (recipe, area, copy);
    }
}

internal sealed partial class ScreenAnalysis
{
    private bool localMill;
    private int Px(double n) => (int)Math.Round(n * scale);
    private PixelRect PointAt(int x, int y) => new(x - 1, y - 1, 2, 2);

    private (int R, int G, int B) ColorAt(int x, int y)
    {
        if (!content.Contains(new(x, y))) return default;
        int i = y * frame.Stride + x * 4;
        return (frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i]);
    }

    private readonly List<(int Slot, int Recipe)> _recipeLabels = [];
    private readonly List<(string Kind, PixelRect Box)> _buildingNames = [];
    private bool scanSmelt;
    private static readonly string[] Facilities = ["bench", "studio", "pot", "kitchen", "spinner", "weaver"];
    private string? Module => hits.ContainsKey("benchTitle") || hits.ContainsKey("studioTitle") ? "craft" :
        hits.ContainsKey("potTitle") || hits.ContainsKey("kitchenTitle") ? "cook" :
        hits.ContainsKey("spinnerTitle") || hits.ContainsKey("weaverTitle") ? "textile" : null;
    private bool Smelting => Module != null || hits.ContainsKey("furnaceTitle") || hits.ContainsKey("foundryTitle");

    private void HomeLine(string text, PixelRect box, string scope)
    {
        if (scope == "batchTime")
        {
            int duration = HomeSchedule.Duration(text, rules.Words["duration"].Positive);
            if (duration > 0) hits["eggTime." + duration] = box;
            return;
        }
        if (scope is "recipes" or "smeltRecipes" or "product" || scope == "all" && hits.ContainsKey("millTitle"))
        {
            var grid = Area(Smelting ? "smeltRecipes" : "recipes");
            bool card = grid.Contains(box.Center) && (box.Center.X - grid.X) % Px(345) < Px(170);
            if (card || Area("product").Contains(box.Center))
            {
                for (int i = 0; i < 7; i++)
                {
                    string key = (Smelting ? "metal" : "product") + i;
                    if (!rules.Words.TryGetValue(key, out var rule)) continue;
                    if (!card && rule.Positive.Any(name => text.EndsWith(name, StringComparison.Ordinal))) hits[key] = box;
                    if (!card || !rule.Positive.Contains(text)) continue;
                    int col = (box.Center.X - grid.X) / Px(345);
                    int row = (box.Center.Y - grid.Y) / Px(142);
                    _recipeLabels.Add((2 * row + col, i));
                }
            }
        }
        if (Area("queue").Contains(box.Center) || scope == "duration")
        {
            int seconds = HomeSchedule.Duration(text, rules.Words["duration"].Positive);
            if (seconds > 0)
            {
                if (Area("queue").Contains(box.Center))
                {
                    int row = (int)Math.Round(((box.Center.Y - content.Y) / scale - 615) / 100);
                    if (row is >= 0 and < 4) hits[$"clock{row}.{seconds}"] = box;
                }
                else if (scope == "duration")
                {
                    // The font's flat-topped 3 is often read as 5. Check its diagonal and open left edge.
                    if (seconds % 3600 == 3000 && text.Contains("50", StringComparison.Ordinal) && MinuteThree())
                        seconds -= 1200;
                    hits[$"eggTime.{seconds}"] = box;
                }
            }
        }
        if ((scope == "cookAmount" || Area("amount").Contains(box.Center)) && int.TryParse(text, out int count) && count > 0)
            hits["amount." + count] = box;
        if (!Area("buildingList").Contains(box.Center)) return;
        if (scanSmelt && scope == "all")
            foreach (var kind in Facilities.Append("furnace").Append("foundry"))
                if (rules.Words.TryGetValue(kind + "Title", out var title) && title.Positive.Contains(text))
                    _buildingNames.Add((kind, box));
        if (!text.StartsWith('N')) return;
        string number = text[1..].TrimStart('O', '0', '.', '．');
        if (int.TryParse(number, out int id) && id > 0) hits["buildingNo." + id] = box;
    }

    private bool MinuteThree()
    {
        var area = Area("duration");
        bool Ink(int x, int y)
        {
            var (r, g, b) = ColorAt(area.X + Px(x), area.Y + Px(y));
            return r > 158 && g > 158 && r - b > 15;
        }
        for (int x = 56; x <= 60; x++)
        {
            if (Ink(x - 1, 18) || !Ink(x, 18) || !Ink(x + 8, 18)) continue;
            if (!Ink(x, 21) && !Ink(x + 1, 22) && Ink(x + 5, 21) && Ink(x + 4, 22) &&
                Ink(x + 3, 24) && Ink(x + 8, 27) && Ink(x + 4, 31)) return true;
        }
        return false;
    }

    private void Slot(string name, PixelRect box)
    {
        int row = (int)Math.Round(((box.Center.Y - content.Y) / scale - 600) / 100);
        if (row is < 0 or > 3) return;
        hits[name + row] = box;
        if (name != "readySlot") return;
        int x = content.Center.X - Px(522), y = content.Y + Px(568 + 100 * row);
        int white = 0, amber = 0;
        for (int j = -12; j <= 12; j++)
        for (int i = -14; i <= 14; i++)
        {
            var (r, g, b) = ColorAt(x + Px(i), y + Px(j));
            if (r > 225 && g > 222 && b > 200) white++;
            if (r > 125 && r - b > 55 && g > b + 20) amber++;
        }
        if (white >= 65 && amber >= 90) hits["basket" + row] = PointAt(x, y);
    }

    private async ValueTask HomeControls(CancellationToken token)
    {
        if (!localMill) await HomeNavigation(token).ConfigureAwait(false);
        if (hits.ContainsKey("hatchTitle") || hits.ContainsKey("millTitle") || Smelting)
            await RecognizeText("queue", token).ConfigureAwait(false);
        await ProductionControls(token).ConfigureAwait(false);
    }

    private async ValueTask HomeNavigation(CancellationToken token)
    {
        if (Shape("guideBook") is { } guide) hits["guideBook"] = guide;
        if (Shape("kiboManage") is { } kibo && Shape("manageIcon") is { } manage)
        {
            hits["kiboManage"] = kibo;
            hits["manage"] = manage;
        }
        if (Shape("buildingCheck") is { } check) hits["buildingCheck"] = check;
        if (scanSmelt && hits.ContainsKey("produce") && !Smelting)
            await RecognizeText("facility", token).ConfigureAwait(false);
        if ((hits.ContainsKey("millTitle") || Smelting) && !hits.ContainsKey("produce"))
            await RecognizeText("startAction", token).ConfigureAwait(false);
        if (hits.ContainsKey("produce") && Shape("millInside") is { } stone) hits["millTitle"] = stone;
        if (hits.ContainsKey("sale") != hits.ContainsKey("manage"))
            await RecognizeText("homeTools", token).ConfigureAwait(false);
        if (hits.ContainsKey("sale") && !hits.ContainsKey("manage"))
        {
            var label = Area("manageLabel");
            int ink = 0, paper = 0, wood = 0;
            for (int dy = -12; dy <= 12; dy += 2)
            for (int dx = -44; dx <= 44; dx += 2)
            {
                var (r, g, b) = ColorAt(label.Center.X + Px(dx), label.Center.Y + Px(dy));
                if (r < 140 && g < 140 && b < 140) ink++;
                if (r > 201 && g > 199 && b > 189) paper++;
                (r, g, b) = ColorAt(label.Center.X + Px(dx - 116), label.Center.Y + Px(dy + 15));
                if (r > g + 15 && g > b + 14) wood++;
            }
            if (ink > 85 && paper > 220 && wood > 80) hits["manage"] = label;
        }
        if (hits.ContainsKey("menuBadge"))
        {
            await RecognizeText("homeEntry", token).ConfigureAwait(false);
            if (!hits.ContainsKey("homeEntry"))
            {
                var entry = Area("homeEntry");
                // The icon is white at rest and cyan on hover. Check the four label glyphs below it too.
                int white = 0, dark = 0;
                for (int dx = -18; dx <= 18; dx++)
                for (int dy = -15; dy <= 15; dy++)
                {
                    var (r, g, b) = ColorAt(entry.Center.X + Px(dx), entry.Center.Y + Px(dy - 34));
                    if (r > 175 && g > 190 && b > 190) white++;
                    if (r < 100 && g < 125 && b < 150) dark++;
                }
                int[] glyphs = new int[4];
                for (int dx = -48; dx < 48; dx++)
                for (int dy = -11; dy <= 11; dy++)
                {
                    var (r, g, b) = ColorAt(entry.Center.X + Px(dx), entry.Center.Y + Px(dy));
                    if (r > 180 && g > 180 && b > 180) glyphs[(dx + 48) / 24]++;
                }
                if (white > 100 && dark > 90 && glyphs.All(n => n is > 45 and < 340)) hits["homeEntry"] = entry;
            }
            if (hits.ContainsKey("homeEntry"))
                hits["homeEntry"] = PointAt(Area("homeEntry").Center.X, Area("homeEntry").Center.Y - Px(34));
        }
        if (hits.ContainsKey("buildingCheck") || hits.ContainsKey("farmTab") && hits.Keys.Any(k => k.StartsWith("buildingNo.", StringComparison.Ordinal)))
        {
            hits["buildingList"] = Area("buildingList");
            if (Shape("millIcon") is { } mill) hits["mill.template"] = mill;
            Buildings();
        }
    }

    private async ValueTask ProductionControls(CancellationToken token)
    {
        if (hits.ContainsKey("hatchTitle"))
        {
            if (!hits.ContainsKey("readySlot0") && !hits.ContainsKey("idleSlot0") &&
                !hits.Keys.Any(k => k.StartsWith("clock0.", StringComparison.Ordinal)))
                await RecognizeText("firstClock", token).ConfigureAwait(false);
            await RecognizeText("duration", token).ConfigureAwait(false);
            if (!hits.ContainsKey("incubate") && hits.ContainsKey("duration"))
                await RecognizeText("startAction", token).ConfigureAwait(false);
            Eggs();
        }
        if ((hits.ContainsKey("millTitle") || Smelting) && hits.ContainsKey("produce"))
        {
            MillQueue();
            if (rules.Areas.ContainsKey("batchTime")) await RecognizeText("batchTime", token).ConfigureAwait(false);
            if (rules.Areas.ContainsKey("batchTime") && !hits.Keys.Any(k => k.StartsWith("eggTime.", StringComparison.Ordinal)))
            {
                var time = Area("batchTime");
                // The discounted duration pulses on a dark button. Exclude the crossed-out original below it.
                var line = new PixelRect(time.X, time.Bottom - Px(27), time.Width, Px(27)).Intersect(content);
                HomeLine(await ReadCard(line, 1, token, clock: true).ConfigureAwait(false), line, "batchTime");
            }
            if (Module is { } module)
            {
                await Catalog(module, token).ConfigureAwait(false);
                return;
            }
            if (!Smelting && !hits.ContainsKey("qualityHigh") && !hits.ContainsKey("qualityLow"))
                await RecognizeText("qualityToggle", token).ConfigureAwait(false);
            if (!Enumerable.Range(0, 7).Any(i => hits.ContainsKey((Smelting ? "metal" : "product") + i)))
                await RecognizeText("product", token).ConfigureAwait(false);
            CheckMaterial(Area("millMaterial"));
            if (Smelting)
            {
                CheckMaterial(Area("secondMaterial"));
                hits["minus"] = Area("minus");
            }
            string region = Smelting ? "smeltRecipes" : "recipes";
            var grid = Area(region);
            PixelRect Label(int i) => new PixelRect(grid.X + Px(18 + 345 * (i % 2)), grid.Y + Px(54 + 142 * (i / 2)),
                Px(116), Px(35)).Intersect(content);
            var cache = localMill && !Smelting ? millLabels : null;
            int reused = 0;
            if (cache != null)
                for (int i = 0; i < 7; i++)
                {
                    int id = cache.Match(frame, i, Label(i));
                    if (id < 0) continue;
                    _recipeLabels.Add((i, id));
                    reused |= 1 << i;
                }
            if (_recipeLabels.Count < 7 || cache == null)
                await RecognizeText(region, token).ConfigureAwait(false);
            for (int i = 0; i < (hits.ContainsKey("furnaceTitle") ? 4 : 7); i++)
            {
                if (_recipeLabels.Any(label => label.Slot == i)) continue;
                var label = Label(i);
                if (label.Width < 4 || label.Height < 4) continue;
                string name = await ReadCard(label, 1, token).ConfigureAwait(false);
                HomeLine(name, label, "recipes");
                if (Smelting || _recipeLabels.Any(entry => entry.Slot == i)) continue;
                // Repeat an isolated glyph to give the recognizer enough context for one line.
                var glyph = new PixelRect(label.X + Px(6), label.Y, Px(24), label.Height).Intersect(label);
                if (glyph.Width < 4) continue;
                string text = await ReadCard(glyph, 5, token).ConfigureAwait(false);
                if (text.Length >= 3 && text.All(c => c == text[0])) HomeLine(text[..1], label, "recipes");
            }
            var slots = MillView.RecipesBySlot(_recipeLabels);
            if (cache != null && slots.All(id => id < 0)) cache.Clear();
            if (cache != null)
                for (int i = 0; i < slots.Length; i++)
                    if ((reused & (1 << i)) == 0 && slots[i] >= 0 && Label(i) is { Width: >= 4, Height: >= 4 } label)
                        cache.Remember(frame, i, label, slots[i]);
            int[] brightness = new int[7];
            for (int i = 0; i < 7; i++)
            {
                int x = grid.X + Px(161 + 345 * (i % 2)), y = grid.Y + Px(70 + 142 * (i / 2));
                int recipe = slots[i];
                if (recipe >= 0) hits["recipe" + recipe] = PointAt(x, y);
                int sum = 0, samples = 0;
                for (int dx = -110; dx <= -48; dx += 3)
                for (int dy = -34; dy <= -12; dy += 3)
                {
                    var (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
                    sum += r + g + b;
                    samples++;
                }
                brightness[i] = sum / (3 * samples);
                int gold = 0;
                for (int dx = -120; dx <= 120; dx += 4)
                for (int dy = -65; dy <= -57; dy++)
                {
                    var (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
                    if (r > 210 && g > 180 && r - b > 50) gold++;
                }
                if (gold > 75 && recipe >= 0) hits["selectedRecipe" + recipe] = hits["recipe" + recipe];
            }
            int reference = brightness.Max();
            for (int i = 0; i < brightness.Length; i++)
                if (slots[i] >= 0 && reference - brightness[i] > 10) hits["dimmed" + slots[i]] = hits["recipe" + slots[i]];
            foreach (string key in new[] { "minimum", "maximum", "plus" }) hits[key] = Area(key);
            await RecognizeText("amount", token).ConfigureAwait(false);
            CheckOne(Area("amount"));
        }
    }

    private void CheckOne(PixelRect box)
    {
        var center = box.Center;
        int ink = 0, outside = 0;
        for (int dx = -43; dx <= 43; dx++)
        for (int dy = -10; dy <= 10; dy++)
        {
            if (ColorAt(center.X + Px(dx), center.Y + Px(dy)).G > 150) continue;
            if (Math.Abs(dx) <= 4) ink++;
            else outside++;
        }
        if (ink >= 22 && outside < 4) hits["amount.1"] = box;
    }

    private void CheckMaterial(PixelRect stock)
    {
        int red = 0;
        for (int y = stock.Y; y < stock.Bottom; y++)
        for (int x = stock.X; x < stock.Right; x++)
        {
            var (r, g, b) = ColorAt(x, y);
            int delta = r - Math.Min(g, b);
            if (r >= 120 && delta * 255 >= 100 * r && Math.Abs(g - b) * 3 <= delta) red++;
        }
        if (red > 0 && red >= stock.Width * stock.Height * 0.004) hits["shortage"] = stock;
    }

    private string[] CardLines(IReadOnlyList<TextHit> words, PixelRect dialog)
    {
        var sorted = words.Where(w => dialog.Contains(w.Bounds.Center)).OrderBy(w => w.Bounds.Center.Y).ToArray();
        List<string> rows = [];
        for (int i = 0; i < sorted.Length;)
        {
            int start = i++;
            while (i < sorted.Length && sorted[i].Bounds.Center.Y - sorted[start].Bounds.Center.Y <= Px(16)) i++;
            rows.Add(MatchText(string.Concat(sorted[start..i].OrderBy(w => w.Bounds.X).Select(w => w.Text))));
        }
        return [.. rows];
    }

    private async ValueTask CheckHatchCard(CancellationToken token)
    {
        if (!rules.Words.TryGetValue("confirmCard", out var confirm) || confirm.Negative is not { Length: > 0 } blocked) return;
        var band = Area(confirm.Area);
        if (band.Width < 2 || band.Height < 2) return;
        IReadOnlyList<TextHit> words;
        if (scale >= .8) words = await ReadArea(frame, pixels, band, true, token).ConfigureAwait(false);
        else
        {
            int w = (int)Math.Round(band.Width / scale), h = (int)Math.Round(band.Height / scale);
            using var enlarged = new Frame(frame.WindowId, frame.Sequence, frame.CapturedMs, w, h, w * 4,
                new byte[w * h * 4], new(0, 0, w, h), frame.Source, pooled: false);
            using var image = enlarged.View();
            using var crop = new Mat(pixels, new Rect(band.X, band.Y, band.Width, band.Height));
            Cv2.Resize(crop, image, new Size(w, h), interpolation: InterpolationFlags.Cubic);
            var result = await ReadArea(enlarged, image, enlarged.Content, true, token).ConfigureAwait(false);
            words = result.Select(hit => hit with { Bounds = new PixelRect(band.X + Px(hit.Bounds.X),
                band.Y + Px(hit.Bounds.Y), Px(hit.Bounds.Width), Px(hit.Bounds.Height)) }).ToArray();
        }
        if (HatchCard.Blocked(screenCardLines, blocked) || HatchCard.Blocked(CardLines(words, band), blocked))
            cardReview = "matched";
        var buttons = words.Where(w => w.Bounds.Center.X > band.Center.X && w.Bounds.Center.Y > band.Center.Y &&
            TextMatch.Accepts(MatchText(w.Text), confirm.Positive, confirm.Negative, exact: true)).ToArray();
        if (buttons.Length != 1) { cardReview ??= "button"; return; }
        hits["confirmCard"] = buttons[0].Bounds;
        hits["cardPrompt"] = band;
    }

    private async ValueTask<string> ReadCard(PixelRect label, int copies, CancellationToken token, bool clock = false)
    {
        int width = label.Width * copies * 2, height = label.Height * 2;
        byte[] data = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            var (_, g, _) = ColorAt(label.X + x / 2 % label.Width, label.Y + y / 2);
            int p = (y * width + x) * 4;
            data[p] = data[p + 1] = data[p + 2] = (byte)Math.Clamp(clock ? (g - 52) * 9 : (g - 90) * 2, 0, 255);
            data[p + 3] = 255;
        }
        using var enlarged = new Frame(frame.WindowId, frame.Sequence, frame.CapturedMs, width,
            height, width * 4, data, new(0, 0, width, height), frame.Source, pooled: false);
        using var image = enlarged.View();
        var lines = await ReadArea(enlarged, image, enlarged.Content, allowFallback: true, token).ConfigureAwait(false);
        return MatchText(TextMatch.Compact(string.Concat(lines.Select(line => line.Text))));
    }

    private void MillQueue()
    {
        if (rules.Templates.TryGetValue("millIdle", out var idle))
        {
            var queue = Area(idle.Rule.Area);
            for (int i = 0; i < 4; i++)
            {
                var row = new PixelRect(queue.X, content.Y + Px(550 + i * 100), Px(125), Px(95)).Intersect(content);
                if (Raster.Template(pixels, row, idle.Pattern, idle.Rule, scale) is { } slot)
                    hits["idleSlot" + i] = slot;
            }
        }
        if (MillBasket() is { } ready)
        {
            hits["readySlot"] = hits["readySlot0"] = ready;
            hits["basket0"] = Smelting ? ready : Area("millClaim");
        }
    }

    internal PixelRect? MillBasket() => content.Width >= 2 && content.Height >= 2 &&
        rules.Templates.TryGetValue("millCollect", out var basket)
        ? Raster.Template(pixels, Area(basket.Rule.Area), basket.Pattern, basket.Rule, scale * 0.75) : null;

    private void Buildings()
    {
        // A neighbouring NO label anchors the row even when a product covers the target's own label.
        var anchors = hits.Where(h => h.Key.StartsWith("buildingNo.", StringComparison.Ordinal)).OrderBy(h => h.Value.Y).ToArray();
        int last = int.MinValue / 2;
        foreach (var anchor in anchors)
        {
            int y = anchor.Value.Center.Y + Px(116);
            if (y - last < Px(80) || y > content.Y + Px(852)) continue;
            last = y;
            var row = anchors.Where(a => Math.Abs(a.Value.Center.Y - anchor.Value.Center.Y) < Px(30));
            int first = HomeSchedule.RowStart(row.Select(a => (int.Parse(a.Key[11..]),
                (int)Math.Round(((a.Value.X - content.Center.X) / scale + 740) / 346))));
            if (first == 0) continue;
            hits["row." + first] = anchor.Value;
            if (HomeSchedule.AtListTop(first, (anchor.Value.Center.Y - Area("buildingList").Y) / scale))
                hits["buildingTop"] = anchor.Value;
            Cells(first, y);
            foreach (int direction in new[] { -1, 1 })
            {
                int adjacent = y + direction * Px(308);
                if (first + direction * 4 > 0 && adjacent >= content.Y + Px(230) && adjacent <= content.Y + Px(852) &&
                    !anchors.Any(a => Math.Abs(a.Value.Center.Y + Px(116) - adjacent) < Px(30)))
                    Cells(first + direction * 4, adjacent);
            }
        }

        void Cells(int first, int y)
        {
            for (int col = 0; col < 4; col++)
            {
                int x = content.Center.X + Px(-655 + 346 * col);
                int nest = 0, stone = 0;
                for (int dx = -13; dx <= 13; dx += 4)
                for (int dy = -23; dy <= 6; dy += 3)
                {
                    var (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
                    if (g > 218 && r > 155 && g - b > 32) nest++;
                    if (dy < -15 ? r > 180 && g > 130 && r - b > 60 : b >= r && b < 180 && r > 55) stone++;
                }
                var (red, green, blue) = ColorAt(x - Px(13), y + Px(24));
                var top = ColorAt(x, y - Px(23));
                string? kind = nest >= 38 && red > blue && green < 140 ? "hatch" :
                    stone >= 36 && top.R - top.B > 65 && top.R > 185 ? "mill" : null;
                hits[$"cell.{first + col}"] = PointAt(x, y);
                if (scanSmelt)
                {
                    var name = _buildingNames.FirstOrDefault(n => Math.Abs(n.Box.Center.X - x + Px(60)) < Px(56) &&
                        Math.Abs(n.Box.Center.Y - y + Px(90)) < Px(24)).Kind;
                    if ((name ?? FacilityIcon(x, y) ?? SmeltIcon(x, y)) is { } unit)
                    {
                        hits[$"{unit}.{first + col}"] = PointAt(x, y);
                        kind = null;
                    }
                }
                if (kind != null) hits[$"{kind}.{first + col}"] = PointAt(x, y);
            }
        }
    }

    private string? FacilityIcon(int x, int y)
    {
        var cell = new PixelRect(x - Px(66), y - Px(61), Px(132), Px(115)).Intersect(content);
        foreach (string kind in Facilities)
            if (rules.Templates.TryGetValue(kind + "Icon", out var icon) &&
                Raster.Template(pixels, cell, icon.Pattern, icon.Rule, scale) != null) return kind;
        return null;
    }

    private string? SmeltIcon(int x, int y)
    {
        // The furnace has a clay body below a dark opening; the foundry has a molten pool and a grey chimney.
        int clay = 0, opening = 0, pool = 0, chimney = 0;
        for (int dx = -12; dx <= 12; dx += 2)
        for (int dy = -6; dy <= 6; dy += 2)
        {
            var (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
            if (r > 180 && r > g && g - b > 32) clay++;
            if (r > 210 && g is > 80 and < 213 && b < 85) pool++;
            (r, g, b) = ColorAt(x + Px(dx), y + Px(dy - 22));
            if (r > g + 28 && g < 110) opening++;
            (r, g, b) = ColorAt(x + Px(dx - 21), y + Px(dy - 36));
            if (r < 165 && Math.Abs(r - g) < 20 && Math.Abs(g - b) < 20) chimney++;
        }
        if (pool >= 15 && chimney >= 25) return "foundry";
        return clay >= 45 && opening >= 12 ? "furnace" : null;
    }

    private void Eggs()
    {
        var grid = Area("eggGrid");
        for (int i = 0; i < 25; i++)
        {
            int x = grid.X + Px(64 + 127 * (i % 5)), y = grid.Y + Px(74 + 148.5 * (i / 5));
            int marks = 0, shell = 0, active = 0, waiting = 0, halo = 0;
            for (int dx = -12; dx <= 12; dx += 2)
            for (int dy = -12; dy <= 12; dy += 2)
            {
                var (r, g, b) = ColorAt(x + Px(30 + dx), y + Px(-37 + dy));
                if (Math.Min(r, Math.Min(g, b)) < 182 || Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 35) marks++;
                (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 48) shell++;
            }
            for (int dx = -32; dx <= 32; dx += 2)
            for (int dy = 26; dy <= 40; dy += 2)
            {
                var (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
                if (g > r + 12 && g > b + 30 && g > 140) active++;
                if (r > 215 && g is > 138 and < 205 && b < 120) waiting++;
            }
            for (int dx = -14; dx <= 14; dx++)
            for (int dy = -43; dy <= -33; dy++)
            {
                var (r, g, b) = ColorAt(x + Px(dx), y + Px(dy));
                if (r > 235 && g > 208 && b < 205 && r - b > 36) halo++;
            }
            var point = PointAt(x, y);
            if (marks >= 9) hits["marked" + i] = point;
            if (active >= 100) hits["activeEgg" + i] = point;
            else if (waiting >= 85) hits["waitingEgg" + i] = point;
            else if (marks < 9 && shell > 45) hits["egg" + i] = point;
            if (halo >= 30) hits["selectedEgg" + i] = point;
        }
    }
}
