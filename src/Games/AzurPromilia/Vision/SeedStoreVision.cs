using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public static class SeedStoreVision
{
    private const string Locale = "zh-CN";
    private sealed record Layout(Dictionary<string, Area> Areas, Dictionary<string, string[]> Words);
    private static readonly Lazy<Layout> Rules = new(() => JsonFile.Read<Layout>(Path.Combine(
        AppContext.BaseDirectory, "content", "games", GameLibrary.GameId, "visual", Locale, "seed-store.json")));

    public static async ValueTask<Dictionary<string, PixelRect>> ReadAsync(Frame frame, ReadText readText, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var rules = Rules.Value;
        PixelRect Box(string key) => rules.Areas[key].Bounds(frame.Content);
        async ValueTask<bool> Matches(string key)
        {
            var box = Box(key);
            if (box.Width < 2 || box.Height < 2) return false;
            var lines = await readText(frame, box, Locale, token).ConfigureAwait(false);
            return TextMatch.Accepts(string.Concat(lines.Select(line => line.Text)), rules.Words[key]);
        }

        Dictionary<string, PixelRect> hits = [];
        // The round button has two short lines of text. Verify its yellow fill plus the warehouse title.
        var add = Box("add");
        if (Fraction(frame, add, yellow: true) > .45 && await Matches("store").ConfigureAwait(false))
        {
            hits["add"] = add;
            // Keep the cursor off the centre when checking the mark after toggling.
            double mark = Fraction(frame, Box("toggle"), yellow: false);
            if (mark >= .10) hits["high"] = Box("toggleEdge");
            else if (mark == 0) hits["low"] = Box("toggleEdge");
        }
        else if (await Matches("manage").ConfigureAwait(false)) hits["manage"] = Box("manageIcon");
        else if (await Matches("hut").ConfigureAwait(false)) hits["hut"] = Box("hutIcon");
        return hits.Values.All(box => box.Width > 0 && box.Height > 0) ? hits : [];
    }

    private static double Fraction(Frame frame, PixelRect box, bool yellow)
    {
        int count = 0;
        for (int y = box.Y; y < box.Bottom; y++)
        for (int x = box.X; x < box.Right; x++)
        {
            int i = y * frame.Stride + x * 4;
            int b = frame.Pixels[i], g = frame.Pixels[i + 1], r = frame.Pixels[i + 2];
            if (yellow ? r > 200 && g > 165 && g - b > 55 : Math.Max(r, Math.Max(g, b)) > 150) count++;
        }
        return (double)count / (box.Width * box.Height);
    }
}
