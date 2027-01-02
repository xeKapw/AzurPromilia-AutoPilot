using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

public enum ChallengeResult { Waiting, Ready, Exhausted, Kill, Unchanged, Conflict, Unreadable, Interrupted }

// The daily row moves below the weekly reward on world bosses. Only a fraction
// on the same baseline as the daily label belongs to this counter.
public sealed record BossChallenges(string Name, int Remaining)
{
    private static string Letters(string text) =>
        new(ChineseText.Simplify(text).Where(char.IsLetterOrDigit).ToArray());

    public bool Matches(string label) => Name.Length > 0 && Name == Letters(label);

    internal static InteractionRow? Option(InteractionRow[] rows, string label)
    {
        if (rows.Length < 2) return null;
        string expected = Letters(label);
        var matches = rows.Where(r => !r.Node && !r.Other && Letters(r.Text) == expected).ToArray();
        return expected.Length > 0 && matches.Length == 1 ? matches[0] : null;
    }

    internal static ChallengeResult Compare(int? before, int? after, DateOnly day, DateOnly now)
    {
        if (day != now) return ChallengeResult.Conflict;
        if (before == null || after == null) return ChallengeResult.Unreadable;
        if (before is < 0 or > 5 || after is < 0 or > 5) return ChallengeResult.Conflict;
        if (before == after) return ChallengeResult.Unchanged;
        return before - after == 1 ? ChallengeResult.Kill : ChallengeResult.Conflict;
    }

    internal static BossChallenges? Read(IReadOnlyList<TextHit> words, PixelRect panel, string[] daily)
    {
        var lines = InteractionRows.Lines(words, panel);
        var title = lines.Where(w => w.Bounds.Center.Y - panel.Y < panel.Height * .105 &&
            w.Bounds.Center.X - panel.X > panel.Width * .22).OrderBy(w => w.Bounds.X);
        string name = Letters(string.Concat(title.Select(w => w.Text)));
        if (name.Length == 0) return null;
        var labels = lines.Where(w => w.Bounds.X < panel.Center.X &&
            TextMatch.Accepts(ChineseText.Simplify(w.Text), daily)).ToArray();
        if (labels.Length != 1) return null;
        var label = labels[0].Bounds;
        var values = lines.Where(w => w.Bounds.X > panel.Center.X &&
            Math.Abs(w.Bounds.Center.Y - label.Center.Y) <= Math.Max(2, label.Height / 2))
            .OrderBy(w => w.Bounds.X);
        string row = ChineseText.Simplify(labels[0].Text);
        var key = daily.Select(TextMatch.Compact).FirstOrDefault(d => d.Length > 0 &&
            row.Contains(d, StringComparison.OrdinalIgnoreCase));
        if (key == null) return null;
        string suffix = row[(row.IndexOf(key, StringComparison.OrdinalIgnoreCase) + key.Length)..];
        var fraction = TextMatch.Compact(suffix + string.Concat(values.Select(w => w.Text)))
            .Normalize(System.Text.NormalizationForm.FormKC).Trim('?', '·', '.');
        return fraction is [>= '0' and <= '5', '/', '5'] ? new(name, fraction[0] - '0') : null;
    }
}
