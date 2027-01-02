using Apap.Core;

namespace Apap.Games.AzurPromilia.Vision;

// The nearby-target question omits the area. Cross-region prompts always name it.
public sealed record DuelTeleportPrompt(Pixel Confirm, string? DestinationArea);

public sealed record DuelRegion
{
    private const double RowPitch = 60.6;
    private const int FirstRowY = 139;

    public string Area { get; init; } = "";
    public string? OpponentName { get; init; }
    public bool ListVisible { get; init; }
    public bool AreaPicker { get; init; }
    public bool RewardPanel { get; init; }
    public bool LevelUp { get; init; }
    public Pixel? Enter { get; init; }
    public Pixel? Teleport { get; init; }
    public DuelTeleportPrompt? TeleportPrompt { get; init; }
    public Pixel? Reward { get; init; }
    public Pixel? Claim { get; init; }
    public Pixel? Dismiss { get; init; }

    public static async ValueTask<DuelRegion?> ReadAsync(Frame frame, IReadOnlyList<TextHit> words,
        Func<string, string, bool> matches, Func<PixelRect, CancellationToken, ValueTask<IReadOnlyList<TextHit>>> read,
        CancellationToken token, Func<PixelRect, IReadOnlyList<TextHit>?>? readLocal = null)
    {
        var layout = frame.Content;
        PixelRect Box(int x, int y, int w, int h, string anchor = "left", bool bottom = false)
        {
            var bounds = bottom ? layout with { Y = frame.Content.Bottom - (layout.Bottom - frame.Content.Y) } : layout;
            return new Area(anchor, x * 1.5, y * 1.5, w * 1.5, h * 1.5).Bounds(bounds).Intersect(frame.Content);
        }
        Pixel? Find(string key, PixelRect box, IReadOnlyList<TextHit>? candidates = null) =>
            (candidates ?? words).FirstOrDefault(word => box.Contains(word.Bounds.Center) &&
                matches(key, word.Text))?.Bounds.Center;
        async ValueTask<IReadOnlyList<TextHit>> ReadPanel(PixelRect box) => readLocal?.Invoke(box) is { Count: > 0 } local
            ? local : await read(box, token).ConfigureAwait(false);
        async ValueTask<Pixel?> Retry(string key, PixelRect box) => Find(key, box) ??
            Find(key, box, await ReadPanel(box).ConfigureAwait(false));

        var levelUp = Box(585, 290, 215, 70, "center");
        var close = Box(480, 575, 242, 72, "center");
        // The blue double arrow and the pale banner isolate this dialog before retrying OCR.
        bool arrow = Fraction(frame, Box(874, 410, 29, 29, "center"),
            static (r, g, b) => b - r > 18 && b - g > 7 && r > 95) > .18;
        bool banner = arrow && Fraction(frame, Box(550, 375, 70, 70, "center"), Light) > .8;
        if ((Find("duelLevelUp", levelUp) != null || banner &&
            Find("duelLevelUp", levelUp, await read(levelUp, token).ConfigureAwait(false)) != null) &&
            await Retry("duelClose", close).ConfigureAwait(false) is { } closePoint)
            return new() { LevelUp = true, Dismiss = closePoint };

        var title = Box(25, 0, 300, 68);
        var tab = Find("duelRegionTab", Box(646, 64, 310, 66, "right"));
        if (Find("duelCenter", title) != null || tab != null)
        {
            bool trainer = Find("duelTrainer", Box(964, 513, 260, 112, "right")) != null;
            bool active = Fraction(frame, Box(692, 84, 56, 20, "right"), Light) > .6;
            if (trainer || tab != null && active)
                return new() { Enter = Box(730, 245, 410, 220, "right").Center };
            return tab == null ? null : new() { Enter = tab };
        }

        var header = Box(487, 0, 306, 82, "center");
        string ReadAreaName(IReadOnlyList<TextHit> candidates)
        {
            for (int index = 1; index <= 3; index++)
                if (Find($"duelArea{index}", header, candidates) != null) return index.ToString();
            return "";
        }
        string area = ReadAreaName(words);

        var listButton = Box(1120, 500, 160, 140, "right");
        bool list = Find("duelOpponentList", listButton) != null;
        bool detail = Find("duelOpponentDetail", Box(850, 92, 430, 288, "right")) != null;
        var teleport = Box(885, 610, 395, 110, "right");
        var button = Find("duelTeleport", teleport);
        // A region name and a teleport button also occur on the ordinary map.
        bool duelMap = list || detail || Find("duelTitle", title) != null;
        if (!duelMap && (button != null || area.Length > 0))
            duelMap = await Retry("duelTitle", title).ConfigureAwait(false) != null;
        if (!duelMap) return null;

        // The tutorial asks the player to deselect this opponent, despite a visible travel button.
        if (Find("duelDeselect", Box(300, 90, 310, 340)) != null) return new() { Area = area };

        // Full-frame Windows OCR can place the text above the button. Prefer the local bounds.
        if (!list || detail)
            button = Find("duelTeleport", teleport, await ReadPanel(teleport).ConfigureAwait(false)) ?? button;
        if (detail || button != null)
        {
            if (area.Length == 0) area = ReadAreaName(await ReadPanel(header).ConfigureAwait(false));
            // The title below the name can also be all letters. Only consider the level's row.
            var nameBox = Box(955, 0, 325, 126, "right");
            string? DetailName(IReadOnlyList<TextHit> candidates)
            {
                var lines = InteractionRows.Lines(candidates, nameBox);
                var level = lines.FirstOrDefault(line => DuelBattle.LabelLevel(line, matches) > 0);
                if (level == null) return null;
                var row = new PixelRect(nameBox.X, level.Bounds.Y, level.Bounds.X - nameBox.X, level.Bounds.Height);
                return lines.FirstOrDefault(line => row.Contains(line.Bounds.Center) && line.Score >= .8 &&
                    line.Text.Length >= 2 && line.Text.All(char.IsLetter))?.Text;
            }
            string? name = DetailName(words) ?? DetailName(await ReadPanel(nameBox).ConfigureAwait(false));
            return new() { Area = area, OpponentName = name, Teleport = button };
        }

        // Only the reward badge and its panel need the desktop list scale.
        DuelRegion region = new() { Area = area };
        layout = MapBounds(frame, Box(158, 66, 49, 376));
        var level = Box(945, 35, 170, 68, "right");
        if (Find("duelRegionLevel", Box(780, 20, 462, 380, "right")) != null ||
            Fraction(frame, Box(810, 95, 32, 46, "right"), Paper) > .83 &&
            await Retry("duelRegionLevel", level).ConfigureAwait(false) != null)
        {
            bool enabled = Fraction(frame, Box(877, 651, 92, 28, "right", bottom: true),
                static (r, g, b) => r > 225 && g > 170 && r - b > 68) > .7;
            return region with
            {
                RewardPanel = true,
                Claim = enabled ? await Retry("duelRegionClaim", Box(837, 625, 376, 80, "right", bottom: true)).ConfigureAwait(false) : null,
                Dismiss = Box(320, 425, 98, 60).Center
            };
        }

        // Leave the drawer open while the player chooses a region.
        if (Fraction(frame, Box(1086, 494, 16, 82, "right"), Paper) > .83 &&
            Fraction(frame, Box(1110, 646, 48, 38, "right", bottom: true), Paper) > .83)
            return region with { AreaPicker = true };

        bool reward = Fraction(frame, Box(1221, 90, 18, 18, "right"),
            static (r, g, b) => r > 190 && r - g > 60 && r - b > 60) > .12;
        return region with
        {
            ListVisible = list || await Retry("duelOpponentList", listButton).ConfigureAwait(false) != null,
            Reward = reward ? Box(1148, 107, 84, 84, "right").Center : null
        };
    }

    // The desktop list can be smaller than a height-scaled 720p HUD. Measure the card
    // backgrounds between the portraits and names to align the reward controls.
    private static PixelRect MapBounds(Frame frame, PixelRect strip)
    {
        var content = frame.Content;
        List<double> centers = [];
        int start = strip.Y;
        for (int y = strip.Y; y < strip.Bottom; y++)
        {
            if (Fraction(frame, new(strip.X, y, strip.Width, 1), Paper) >= .32) continue;
            int height = y - start;
            if (height >= content.Height * .04 && height <= content.Height * .08)
                centers.Add((start + y) / 2.0);
            start = y + 1;
        }
        if (centers.Count is < 2 or > 5) return content;
        double pitch = (centers[^1] - centers[0]) / (centers.Count - 1);
        if (pitch < content.Height * .06 || pitch > content.Height * .10) return content;
        for (int i = 1; i < centers.Count; i++)
            if (Math.Abs(centers[i] - centers[i - 1] - pitch) > pitch * .12) return content;

        // Find the shared right edge even if OCR missed a name or merged adjacent rows.
        int right = Math.Min(content.Right, strip.Right + 2 * strip.Width);
        int top = (int)centers[0], span = (int)centers[^1] - top;
        while (right > strip.Center.X && Fraction(frame, new(right - 1, top, 1, span), Paper) < .5) right--;
        if (right <= strip.Center.X) return content;

        double scale = pitch / RowPitch;
        int left = (int)Math.Round(right - 278 * scale);
        int y0 = (int)Math.Round(centers[0] - FirstRowY * scale);
        return new(left, y0, content.Width - 2 * (left - content.X), (int)Math.Round(720 * scale));
    }

    private static bool Light(int r, int g, int b) => r > 220 && g > 218 && b > 210;
    private static bool Paper(int r, int g, int b) => r > 171 && g > 163 && r - b is > 7 and < 44 && r - g < 25;

    private static double Fraction(Frame frame, PixelRect box, Func<int, int, int, bool> matches)
    {
        int count = 0;
        for (int y = box.Y; y < box.Bottom; y++)
        for (int x = box.X; x < box.Right; x++)
        {
            int i = y * frame.Stride + x * 4;
            if (matches(frame.Pixels[i + 2], frame.Pixels[i + 1], frame.Pixels[i])) count++;
        }
        return count / (double)Math.Max(1, box.Width * box.Height);
    }
}
