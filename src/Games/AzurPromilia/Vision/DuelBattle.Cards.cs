using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

[Flags]
public enum DuelCards { None = 0, Mantis = 1, Wolf = 2, Doll = 4 }

public sealed partial record DuelBattle
{
    // Null when the current frame skipped the hand scan (no energy, panel or full field).
    // A missing name is never proof that a card is already on the field.
    public DuelCards? VisibleCards { get; init; }

    public static DuelCards CardIdentity(string? rule) => rule switch
    {
        "duelMantis" => DuelCards.Mantis,
        "duelWolf" => DuelCards.Wolf,
        "duelDoll" => DuelCards.Doll,
        _ => DuelCards.None
    };

    // Keep the trailing numeric group when OCR joins the card label and level.
    internal static int CardLevel(string text)
    {
        int end = text.Length;
        while (end > 0 && !char.IsAsciiDigit(text[end - 1])) end--;
        int start = end;
        while (start > 0 && char.IsAsciiDigit(text[start - 1])) start--;
        return int.TryParse(text.AsSpan(start, end - start), out int level) && level is >= 1 and <= 100 ? level : 0;
    }

    // Re-rank the cards actually visible at each step. A missing opener must not
    // block a short deck, and a failed deployment must not advance the order.
    private static (int Rank, string? Rule) Opener(TextHit? name, Func<string, string, bool> matches)
    {
        if (name == null || name.Score < .5) return default;
        if (matches("duelMantis", name.Text)) return (3, "duelMantis");
        if (matches("duelWolf", name.Text)) return (2, "duelWolf");
        if (matches("duelDoll", name.Text)) return (1, "duelDoll");
        return default;
    }

    // A clipped capture can shift both the centre and the scale of the opening row.
    // The dark confirmation button spans 288 HUD units and sits directly below it.
    private static Hud FirstLayout(Frame frame, Pixel confirm)
    {
        var view = frame.Content;
        double scale = view.Height / 720d;
        var standard = new Hud(frame, scale, view.Center.X, view.Y);
        if (Math.Abs(confirm.X - view.Center.X) < 5 * scale && Math.Abs(confirm.Y - view.Y - 669 * scale) < 5 * scale)
            return standard;

        int Edge(int direction)
        {
            for (int dx = (int)(110 * scale); dx < 190 * scale; dx++)
            {
                int x = confirm.X + direction * dx;
                if (x < view.X || x >= view.Right) break;
                int green = frame.Pixels[confirm.Y * frame.Stride + x * 4 + 1];
                if (green > 180) return x;
            }
            return -1;
        }
        int left = Edge(-1), right = Edge(1);
        if (left < 0 || right < 0 || Math.Abs((left + right) / 2 - confirm.X) > 5 * scale) return standard;
        double measured = (right - left - 1) / 288d;
        return new Hud(frame, measured, (left + right) / 2, confirm.Y - 669 * measured);
    }

    internal static (bool Selected, Pixel? Card, string? Rule, int Slot, DuelCards Visible) FirstPick(Frame frame, Pixel confirm,
        IReadOnlyList<TextHit> words, Func<string, string, bool> matches, LineReader? reader, CancellationToken token)
    {
        var hud = FirstLayout(frame, confirm);
        using var image = reader == null ? null : frame.View();
        (int Priority, int Level, int Role) best = default;
        int bestIndex = -1, selected = -1;
        string? bestRule = null;
        DuelCards visible = DuelCards.None;
        for (int i = 0; i < 8; i++)
        {
            double center = 266 + 106.5 * i;
            int level = 0, role = 0;
            (int Rank, string? Rule) opener = default;
            foreach (var word in words)
            {
                var (x, y) = hud.Position(word);
                if (Math.Abs(x - center) > 45) continue;
                if (y is >= 577 and < 592)
                {
                    var candidate = Opener(word, matches);
                    if (candidate.Rank > opener.Rank) opener = candidate;
                }
                if (y is >= 606 and <= 618) level = Math.Max(level, LabelLevel(word, matches));
                if (y is >= 592 and <= 605)
                {
                    int rank = matches("duelMelee", word.Text) ? 3 : matches("duelTank", word.Text) ? 2 :
                        matches("duelRanged", word.Text) ? 1 : 0;
                    role = Math.Max(role, rank);
                }
            }
            if (opener.Rank == 0 && image != null)
            {
                var name = ReadLine(image, hud.Region(center - 41, 578, 82, 16), reader!, token);
                opener = Opener(name, matches);
            }
            visible |= CardIdentity(opener.Rule);
            if (opener.Rank == 0 && level == 0 && image != null)
            {
                var label = hud.Region(center - 15, 606, 30, 12);
                level = ReadFirstLevel(label);
                if (level == 0) level = ReadFirstLevel(hud.Region(center - 17, 604, 29, 14));
            }

            // Require a single bright, downward selection marker above the cards.
            // The OCR centre of the button can differ by a couple of pixels between engines.
            int marker = Math.Max(hud.Color(center, 462).G, hud.Color(center, 464).G);
            if (marker > hud.Color(center, 455).G + 24 && marker > hud.Color(center, 470).G + 20)
            {
                if (selected >= 0) return default;
                selected = i;
            }
            if (opener.Rank == 0 && level == 0) continue;
            var score = (opener.Rank, level, role);
            if (score.CompareTo(best) > 0) (best, bestIndex, bestRule) = (score, i, opener.Rule);
        }
        if (selected < 0) return (false, null, null, 0, visible);
        // The selected card is also shown at double size on the left. Its name
        // can still be legible when the small line under the selection arrow is lost.
        if (selected != bestIndex || bestRule == null)
        {
            var preview = hud.Region(296, 344, 140, 24);
            (int Rank, string? Rule) large = default;
            foreach (var word in words)
            {
                if (!preview.Contains(word.Bounds.Center)) continue;
                var candidate = Opener(word, matches);
                if (candidate.Rank > large.Rank) large = candidate;
            }
            if (large.Rank == 0 && image != null) large = Opener(ReadLine(image, preview, reader!, token), matches);
            visible |= CardIdentity(large.Rule);
            if (large.Rank > 0 && large.Rank >= best.Priority) return (true, null, large.Rule, selected + 1, visible);
        }
        if (bestIndex < 0) return (false, null, null, 0, visible);
        Pixel? target = selected == bestIndex ? null : hud.Point(266 + 106.5 * bestIndex, 550);
        return (selected == bestIndex, target, bestRule, bestIndex + 1, visible);

        int ReadFirstLevel(PixelRect area) => ReadLine(image!, area, reader!, token) is { } line ? LabelLevel(line, matches) : 0;
    }

    internal static int LabelLevel(TextHit line, Func<string, string, bool> matches)
    {
        if (line.Score < .8) return 0;
        var text = TextMatch.Compact(line.Text);
        int digits = text.Length;
        while (digits > 0 && char.IsAsciiDigit(text[digits - 1])) digits--;
        return matches("duelLevelPrefix", text[..digits]) &&
            int.TryParse(text.AsSpan(digits), out int level) && level is >= 1 and <= 100 ? level : 0;
    }

    private static TextHit? ReadLine(Mat image, PixelRect area, LineReader reader, CancellationToken token) =>
        area.Width > 0 && area.Height > 0 && reader.Read(image, area, token, singleLine: true) is [var line] ? line : null;

    // Names and levels tilt with the card. Rectify only the unreadable line,
    // preserving native resolution rather than scaling down the whole fan.
    private static TextHit? ReadTilted(Mat image, Hud hud, int offset, double x, double y, int w, int h,
        LineReader reader, CancellationToken token)
    {
        var center = hud.Point(x, y);
        int width = (int)Math.Round(w * hud.Scale), height = (int)Math.Round(h * hud.Scale);
        if (width < 1 || height < 1) return null;
        using var rotation = Cv2.GetRotationMatrix2D(new(center.X, center.Y), offset * 2.75, 1);
        rotation.Set(0, 2, rotation.At<double>(0, 2) + width / 2 - center.X);
        rotation.Set(1, 2, rotation.At<double>(1, 2) + height / 2 - center.Y);
        using var label = new Mat();
        Cv2.WarpAffine(image, label, rotation, new(width, height), InterpolationFlags.Linear);
        return ReadLine(label, new(0, 0, width, height), reader, token);
    }

    private static (Pixel? Card, bool Ranged, string? Rule, DuelCards Visible) Hand(Hud hud, int[] offsets,
        IReadOnlyList<TextHit> words, Func<string, string, bool> matches, Mat? image, LineReader? reader, CancellationToken token)
    {
        (int Priority, int Level, bool Recommended) best = default;
        (Pixel? Card, bool Ranged, string? Rule) choice = default;
        DuelCards visible = DuelCards.None;
        foreach (int offset in offsets)
        {
            double markerY = MarkerY(offset);
            double levelX = 638.5 + 48.4 * offset, levelY = 671.2 + 1.17 * offset * offset - .32 * offset;
            double angle = offset * 2.75 * Math.PI / 180;
            double nameX = levelX + 27 * Math.Sin(angle), nameY = levelY - 27 * Math.Cos(angle);
            (int Rank, string? Rule) opener = default;
            int level = 0;
            bool recommended = false, ranged = false;
            foreach (var word in words)
            {
                var (x, y) = hud.Position(word);
                if (opener.Rank == 0 && Math.Abs(x - nameX) < 46 && Math.Abs(y - nameY) < 11)
                    opener = Opener(word, matches);
                if (Math.Abs(y - levelY) < 11 && Math.Abs(x - levelX) < 38)
                    level = Math.Max(level, CardLevel(word.Text));
                if (Math.Abs(x - levelX) < 48 && y > levelY - 32 && y < levelY)
                    ranged |= matches("duelRanged", word.Text) || matches("duelSupport", word.Text);
                if (Math.Abs(x - 640 - 57 * offset) < 42 && y > markerY - 75 && y < markerY)
                    recommended |= matches("duelRecommend", word.Text);
            }
            if (image != null && opener.Rank == 0)
            {
                var name = ReadTilted(image, hud, offset, nameX, nameY, 86, 17, reader!, token);
                opener = Opener(name, matches);
                if (opener.Rank == 0 && best.Priority == 0 && level == 0 &&
                    ReadTilted(image, hud, offset, levelX, levelY, 30, 12, reader!, token) is { } label)
                    level = CardLevel(label.Text);
            }
            visible |= CardIdentity(opener.Rule);
            recommended |= RecommendationBadge(hud, offset);
            var score = (opener.Rank, level, recommended);
            if (choice.Card != null && score.CompareTo(best) <= 0) continue;
            best = score;
            bool backRow = opener.Rule == "duelDoll" || opener.Rule == null && (ranged || BackRowIcon(hud, levelX, levelY, offset));
            choice = (hud.Point(640 + 52 * offset, levelY - 71), backRow, opener.Rule);
        }
        return (choice.Card, choice.Ranged, choice.Rule, visible);
    }

    // The raised white badge and orange thumb remain visible if OCR drops the caption.
    private static bool RecommendationBadge(Hud hud, int offset)
    {
        int white = 0, orange = 0;
        for (int dx = -40; dx <= 40; dx += 2)
        for (int dy = -8; dy <= 8; dy += 2)
        {
            var (r, g, b) = hud.Color(640 + 57 * offset + dx, 491 + 1.42 * offset * offset + dy);
            if (r > 220 && g > 220 && b > 220) white++;
            if (r > 200 && g is > 95 and < 192 && b < 100) orange++;
        }
        return white >= 180 && orange >= 30;
    }

    private static bool BackRowIcon(Hud hud, double x, double y, int offset)
    {
        // The role badge survives even when the small, rotated label is unreadable.
        // Bow = orange, healer = green, support = purple.
        double angle = offset * 2.75 * Math.PI / 180;
        int hits = 0;
        for (int dx = -32; dx <= -26; dx++)
        for (int dy = -16; dy <= -11; dy++)
        {
            var (r, g, b) = hud.Color(x + dx * Math.Cos(angle) - dy * Math.Sin(angle),
                y + dx * Math.Sin(angle) + dy * Math.Cos(angle));
            if (r > 124 && r - g > 32 && g - b > 17 || g > 96 && g - r > 25 && g - b > 25 ||
                b > 100 && b - g > 16 && r - g > 5) hits++;
        }
        return hits >= 5;
    }
}
