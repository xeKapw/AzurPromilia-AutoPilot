using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public readonly record struct EggPrompt(int Rows, int Offset)
{
    internal const int Above = 2, Below = 3;
    public bool Selected => Rows > 0 && Offset == 0;
    public int Wheel => -120 * Math.Sign(Offset);

    // The highlighted row stays put while the options move through it.
    internal static EggPrompt FromScores(ReadOnlySpan<double> scores)
    {
        int rows = 0, nearest = 0;
        for (int i = 0; i < scores.Length; i++)
        {
            if (!(scores[i] >= .66)) continue;
            int offset = i - Above;
            if (rows == 0 || Math.Abs(offset) < Math.Abs(nearest)) nearest = offset;
            rows++;
        }
        return new(rows, nearest);
    }
}

public sealed record EggReceipt(string Card, string Loot, PixelRect Center, PixelRect Side)
{
    public PixelRect? ChangedFrom(EggReceipt before) =>
        Card.Length != 0 && before.Card.Length == 0 ? Center :
        Loot.Length != 0 && before.Loot.Length == 0 ? Side : null;
}

internal sealed record EggWords(string[] Egg, string[] Loot, string[] Deny)
{
    internal static EggWords Load(string content, string locale) => JsonFile.Read<EggWords>(
        Path.Combine(content, "visual", locale == "ja-JP" ? locale : "zh-CN", "egg.json"));

    internal string? Match(IReadOnlyList<TextHit> hits, PixelRect area, bool loot) =>
        InteractionRows.Lines(hits.Where(h => h.Score >= .5), area)
            .Where(l => loot || Math.Abs(l.Bounds.Center.X - area.Center.X) < area.Width * .32)
            .Select(l => l.Text).FirstOrDefault(t => Egg.Any(t.Contains) &&
                !Deny.Any(t.Contains) && (!loot || Loot.Any(t.Contains)));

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
