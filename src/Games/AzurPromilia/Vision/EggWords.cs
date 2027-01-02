using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public readonly record struct EggPrompt(int Rows, int Offset)
{
    internal const int FirstY = 569, SecondY = 623, Pitch = SecondY - FirstY;
    internal const double MinScore = .66;
    public int IconX { get; init; }
    public int IconY { get; init; }
    public double Score { get; init; }
    public bool Selected => Rows > 0 && Offset == 0;
    public int Wheel => -120 * Math.Sign(Offset);

    // Highlighted icons move left from x=1178 to x=1170. Y varies with the list.
    // When only unselected icons are visible, Y is a hint for a single wheel notch.
    internal static EggPrompt FromIcons(ReadOnlySpan<(double Score, int X, int Y)> icons)
    {
        int rows = 0;
        EggPrompt best = default;
        foreach (var (score, x, y) in icons)
        {
            if (!(score >= MinScore)) continue;
            int offset = (int)Math.Round((y - SecondY) / (double)Pitch);
            if (Math.Abs(x - 1170) <= 3) offset = 0;
            else if (offset == 0) offset = 1;
            if (rows == 0 || Math.Abs(offset) < Math.Abs(best.Offset) ||
                Math.Abs(offset) == Math.Abs(best.Offset) && score > best.Score)
                best = new(0, offset) { IconX = x, IconY = y, Score = score };
            rows++;
        }
        return best with { Rows = rows };
    }

    // The name and the pickup icon share a row. When a different row is
    // highlighted, its actual Y gives the wheel direction even in a tall list.
    internal static EggPrompt ForRow(ReadOnlySpan<(double Score, int X, int Y)> icons, int targetY)
    {
        var selected = FromIcons(icons);
        var target = default(EggPrompt);
        int error = Pitch / 2;
        foreach (var (score, x, y) in icons)
        {
            int dy = Math.Abs(y - targetY);
            if (dy >= error || score < MinScore) continue;
            error = dy;
            target = FromIcons([(score, x, y)]) with { Rows = selected.Rows };
        }
        if (target.Rows != 0 && !target.Selected && selected.Selected)
            target = target with { Offset = Math.Sign(target.IconY - selected.IconY) };
        return target;
    }

    public bool TryPickup(int fallbacks, int scrolls) => Selected ||
        Rows > 0 && fallbacks < 2 && (Math.Abs(IconX - 1178) > 3 || scrolls > fallbacks);
}

public sealed record EggReceipt(string Card, string Loot, PixelRect Center, PixelRect Side)
{
    internal bool NeedsLootRead(string card) => Loot.Length == 0 && (Card.Length != 0 || card.Length == 0);

    public PixelRect? ChangedFrom(EggReceipt before) =>
        Card.Length != 0 && before.Card.Length == 0 ? Center :
        Loot.Length != 0 && before.Loot.Length == 0 ? Side : null;
}

internal sealed record EggWords(string[] Egg, string[] Loot, string[] Deny, PixelRect PickupRows = default,
    string? MinePickup = null, string? MineTitle = null, PixelRect MineArea = default)
{
    internal static EggWords Load(string content, string locale) => JsonFile.Read<EggWords>(
        Path.Combine(content, "visual", locale == "ja-JP" ? locale : "zh-CN", "egg.json"));

    internal bool MineVisible(IReadOnlyList<TextHit> hits, PixelRect area) =>
        MineTitle is { Length: > 0 } && InteractionRows.Lines(hits, area)
            .Any(line => line.Score >= .7 && ChineseText.Simplify(line.Text).Contains(MineTitle, StringComparison.Ordinal));

    // A mine and an egg share the pickup glyph. Only the highlighted row gives a selection
    // anchor. Use the egg's vertical displacement from that row for a single wheel notch.
    internal EggPrompt MineChoice(EggPrompt prompt, IReadOnlyList<TextHit> hits, PixelRect area, PixelRect content)
    {
        if (!prompt.Selected || content.Height <= 0) return default;
        foreach (var line in InteractionRows.Lines(hits, area))
        {
            bool egg = MinePickup is { Length: > 0 } ? line.Text.Contains(MinePickup) : Egg.Any(line.Text.Contains);
            if (!egg || line.Score < .65) continue;
            double delta = (line.Bounds.Center.Y - content.Y) * 1080d / content.Height - prompt.IconY;
            int offset = (int)Math.Round(delta / EggPrompt.Pitch);
            if (Math.Abs(delta - offset * EggPrompt.Pitch) <= 14) return prompt with { Offset = offset };
        }
        return default;
    }

    internal string? Match(IReadOnlyList<TextHit> hits, PixelRect area, bool loot) =>
        InteractionRows.Lines(hits.Where(h => h.Score >= .5), area)
            .Where(l => loot || Math.Abs(l.Bounds.Center.X - area.Center.X) < area.Width * .32)
            .Select(l => l.Text).FirstOrDefault(t => Egg.Any(t.Contains) &&
                !Deny.Any(t.Contains) && (!loot || Loot.Any(t.Contains)));

    // A retry requires a fresh, complete name on the card's centred label.
    // Never fill missing text from the receipt or accept a pickup/loot notice.
    internal bool SameCard(IReadOnlyList<TextHit> hits, PixelRect area, string expected)
    {
        var lines = InteractionRows.Lines(hits, area);
        if (lines is not [{ Score: >= .70 } line] || Math.Abs(line.Bounds.Center.X - area.Center.X) > area.Width * .12 ||
            Math.Abs(line.Bounds.Center.Y - area.Center.Y) > area.Height * .22) return false;
        string text = line.Text.Normalize(System.Text.NormalizationForm.FormKC).Replace('.', '·');
        return ExtractName(text) == text && text.Replace('-', '·') == expected.Replace('-', '·');
    }

    public string? Name(string line, string? previous = null)
    {
        var current = ExtractName(line);
        // A partial reread can drop the rarity prefix or the element suffix.
        return current == null || previous?.Contains(current, StringComparison.Ordinal) == true ? previous : current;
    }

    private string? ExtractName(string line)
    {
        string name = TextMatch.Compact(line).Normalize(System.Text.NormalizationForm.FormKC);
        if (name.Length > 64 || Deny.Any(name.Contains)) return null;
        foreach (var prefix in Loot)
            if (name.StartsWith(prefix, StringComparison.Ordinal))
                name = name[prefix.Length..].TrimStart(':', '+');
        int i = name.Length;
        while (i > 0 && char.IsAsciiDigit(name[i - 1])) i--;
        if (i > 0 && name[i - 1] is 'x' or 'X' or '×' or '*') name = name[..(i - 1)];
        name = name.Trim('[', ']', '【', '】').Replace('.', '·');
        return name.Length is > 1 and <= 40 && Egg.Any(t => name.Contains(t) && name != t) ? name : null;
    }
}
