using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public sealed record DuelLineup(bool Editing, int Empty, Pixel? Start = null, Pixel? Edit = null,
    Pixel? Card = null, Pixel? Slot = null, Pixel? Save = null)
{
    private const int TeamSize = 8;
    private const int CostLimit = 30;

    internal static DuelLineup? Read(Frame frame, IReadOnlyList<TextHit> words, Func<string, string, bool> matches,
        LineReader? reader, CancellationToken token)
    {
        var content = frame.Content;
        bool Has(string key, PixelRect box) => words.Any(w => box.Contains(w.Bounds.Center) && matches(key, w.Text));

        bool title = Has("duelTitle", Box(content, "left", 16, 8, 225, 61));
        var save = Box(content, "right", 972, 658, 287, 38);
        if (Has("duelSave", save) && (title || Has("duelTeam", Box(content, "right", 740, 85, 478, 58))))
            return Editor(frame, words, save.Center, reader, token);

        var edit = Box(content, "right", 1185, 640, 74, 68);
        bool canEdit = Has("duelEdit", edit);
        if (!title && !canEdit) return null;
        var start = Box(content, "center", 498, 661, 288, 39);
        if (Has("duelStart", start) && Gold(frame, start)) return new(false, 0, Start: start.Center);
        if (!canEdit && !Has("duelIncomplete", start)) return null;

        int empty = 0;
        for (int i = 0; i < TeamSize; i++)
        {
            double x = 385 + i * 106.75;
            if (IsEmpty(frame, Box(content, "right", x - 45, 469, 15, 19), Box(content, "right", x - 10, 529, 21, 21)))
                empty++;
        }
        return new(false, empty, Edit: canEdit && empty > 0 ? edit.Center : null);
    }

    // The collection is pinned left, the team right and the start button centered.
    private static PixelRect Box(PixelRect content, string anchor, double x, double y, double width, double height) =>
        new Area(anchor, x * 1.5, y * 1.5, width * 1.5, height * 1.5).Bounds(content);

    private static DuelLineup Editor(Frame frame, IReadOnlyList<TextHit> words, Pixel save, LineReader? reader,
        CancellationToken token)
    {
        var content = frame.Content;
        using var image = reader == null ? null : frame.View();
        int? ReadNumber(PixelRect area, Func<string, int?> parse)
        {
            foreach (var word in words)
                if (area.Contains(word.Bounds.Center) && word.Score >= .8 && parse(word.Text) is { } value)
                    return value;
            return image != null && area.Width > 0 && area.Height > 0 &&
                reader!.Read(image, area, token, singleLine: true) is [var line] && line.Score >= .8
                ? parse(line.Text) : null;
        }

        int occupied = 0, empty = 0;
        int? total = 0;
        Pixel? slot = null;
        for (int i = 0; i < TeamSize; i++)
        {
            int x = 781 + i % 4 * 138, y = 258 + i / 4 * 220;
            var center = Box(content, "right", x - 11, y - 11, 23, 23);
            if (White(frame, Box(content, "right", x + 44, y - 92, 15, 15)) > .6)
            {
                occupied++;
                total += ReadNumber(Box(content, "right", x - 63, y - 94, 17, 21), CardCost);
            }
            else if (IsEmpty(frame, Box(content, "right", x - 62, y - 95, 16, 20), center))
            {
                slot ??= center.Center;
                empty++;
            }
        }
        int? displayedTotal = ReadNumber(Box(content, "right", 1184, 597, 51, 21), DisplayedCost);
        if (occupied + empty != TeamSize || displayedTotal is not { } used || total != used) return new(true, empty);
        if (occupied == TeamSize) return new(true, 0, Save: save);

        // Each selected card has a white minus badge even when the card art is dark.
        // Ignore the clipped bottom row, and use the cost diamond to exclude blank cells.
        List<(Pixel Card, int Level, int Cost)> cards = [];
        for (int i = 0; i < 16; i++)
        {
            int x = 79 + i % 4 * 97, y = 163 + i / 4 * 128;
            if (White(frame, Box(content, "left", x + 30, y - 58, 15, 15)) > .6 ||
                White(frame, Box(content, "left", x - 43, y - 49, 15, 15)) < .3) continue;
            int? cost = ReadNumber(Box(content, "left", x - 44, y - 51, 16, 20), CardCost);
            int? level = ReadNumber(Box(content, "left", x - 24, y - 50, 38, 13), ReadLevel);
            if (cost is { } price && level is { } rank)
                cards.Add((Box(content, "left", x - 40, y - 52, 80, 104).Center, rank, price));
        }
        // Reserve enough cost to fill every remaining slot with visible cards.
        var cheapest = cards.OrderBy(card => card.Cost).Take(empty).ToArray();
        if (cheapest.Length < empty || cheapest.Sum(card => card.Cost) > CostLimit - used) return new(true, empty);
        int reserve = cheapest.Take(empty - 1).Sum(card => card.Cost);
        int maxCost = CostLimit - used - reserve;
        var choice = cards.Where(card => card.Cost <= maxCost)
            .OrderByDescending(card => card.Level).ThenBy(card => card.Cost).First();
        return new(true, empty, Card: choice.Card, Slot: slot);
    }

    private static int? CardCost(string text) =>
        int.TryParse(TextMatch.Compact(text), out int value) && value is > 0 and <= CostLimit ? value : null;

    private static int? ReadLevel(string text) => DuelBattle.CardLevel(text) is > 0 and var level ? level : null;

    private static int? DisplayedCost(string text)
    {
        var parts = TextMatch.Compact(text).Split('/', '／');
        return parts is [var used, var limit] && int.TryParse(limit, out int cap) && cap == CostLimit &&
            int.TryParse(used, out int value) && value is >= 0 and <= CostLimit ? value : null;
    }

    private static bool IsEmpty(Frame frame, PixelRect diamond, PixelRect center)
    {
        // A white cross in the middle without a cost diamond in the upper left.
        if (center.Width == 0 || center.Height == 0) return false;
        int half = Math.Min(center.Width, center.Height) / 9;
        return White(frame, diamond) < .2 &&
            White(frame, new(center.X, center.Center.Y - half, center.Width, half * 2 + 1)) > .25 &&
            White(frame, new(center.Center.X - half, center.Y, half * 2 + 1, center.Height)) > .25;
    }

    private static bool Gold(Frame frame, PixelRect button)
    {
        if (button.Width == 0 || button.Height == 0) return false;
        int index = button.Center.Y * frame.Stride + (button.X + button.Width / 8) * 4;
        return frame.Pixels[index + 2] > 190 && frame.Pixels[index + 1] > 145 &&
            frame.Pixels[index + 2] - frame.Pixels[index] > 70;
    }

    private static double White(Frame frame, PixelRect box)
    {
        int count = 0;
        for (int y = box.Y; y < box.Bottom; y++)
        for (int x = box.X; x < box.Right; x++)
        {
            int p = y * frame.Stride + x * 4;
            if (frame.Pixels[p] > 220 && frame.Pixels[p + 1] > 220 && frame.Pixels[p + 2] > 220) count++;
        }
        return count / (double)Math.Max(1, box.Width * box.Height);
    }
}
