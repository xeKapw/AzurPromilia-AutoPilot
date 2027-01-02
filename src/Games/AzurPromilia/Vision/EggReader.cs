using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

public sealed class EggReader : IDisposable
{
    private readonly EggWords _words;
    private readonly Mat _icon;
    private readonly GameSession _game;

    public EggReader(string content, GameSession game)
    {
        _game = game;
        _words = EggWords.Load(content, game.Settings.GameLocale);
        _icon = LoadPickupIcon(content);
    }

    internal static Mat LoadPickupIcon(string content) =>
        Cv2.ImDecode(File.ReadAllBytes(Path.Combine(content, "icons", "common", "pickup-row.png")), ImreadModes.Grayscale);

    private static PixelRect Area(PixelRect c, int x, int y, int w, int h, bool left = false)
    {
        double k = c.Height / 1080d;
        int x0 = left ? c.X : c.Center.X - (int)Math.Round(960 * k);
        return new PixelRect(x0 + (int)Math.Round(x * k), c.Y + (int)Math.Round(y * k),
            (int)Math.Round(w * k), (int)Math.Round(h * k)).Intersect(c);
    }

    public EggPrompt Prompt(Frame frame) => ReadPickup(frame, _icon);

    internal static EggPrompt ReadPickup(Frame frame, Mat icon, int? targetY = null)
    {
        // Cover two rows above the single-item prompt and three below the two-item prompt.
        const int left = 1148, width = 52, pad = 22;
        const int top = EggPrompt.FirstY - 2 * EggPrompt.Pitch - pad;
        const int height = EggPrompt.SecondY + 3 * EggPrompt.Pitch + pad - top;
        var area = Area(frame.Content, left, top, width, height);
        if (area.Width < 20 || area.Height < 1 ||
            area.Width != (int)Math.Round(width * frame.Content.Height / 1080d)) return default;
        using var image = frame.View();
        using var crop = image.Crop(area);
        using var gray = crop.Gray();
        using var normalized = new Mat();
        Cv2.Resize(gray, normalized, new Size(width, height));
        using var mask = new Mat();
        Cv2.AdaptiveThreshold(normalized, mask, 255, AdaptiveThresholdTypes.MeanC,
            ThresholdTypes.BinaryInv, 25, 17);

        // Search the entire column so neither a highlighted icon nor a shifted row is clipped.
        using var matches = new Mat();
        Cv2.MatchTemplate(mask, icon, matches, TemplateMatchModes.CCoeffNormed);
        Span<(double Score, int X, int Y)> icons = stackalloc (double, int, int)[7];
        int count = 0;
        while (count < icons.Length)
        {
            Cv2.MinMaxLoc(matches, out _, out double score, out _, out var hit);
            if (score < EggPrompt.MinScore) break;
            icons[count++] = (score, left + hit.X + icon.Width / 2, top + hit.Y + icon.Height / 2);
            using var row = matches.RowRange(Math.Max(0, hit.Y - EggPrompt.Pitch / 2),
                Math.Min(matches.Rows, hit.Y + EggPrompt.Pitch / 2 + 1));
            row.SetTo(Scalar.All(0));
        }
        return targetY is { } y ? EggPrompt.ForRow(icons[..count], y) : EggPrompt.FromIcons(icons[..count]);
    }

    private ValueTask<IReadOnlyList<TextHit>> LabelText(Frame frame, PixelRect area, CancellationToken token) =>
        _game.RecheckText(frame, area, token) is { Count: > 0 } local
            ? ValueTask.FromResult(local) : _game.ReadHudText(frame, area, _game.Settings.GameLocale, token);

    public async ValueTask<bool> MineOpen(Frame frame, CancellationToken token)
    {
        var box = _words.MineArea;
        var area = new Area("right", box.X, box.Y, box.Width, box.Height).Bounds(frame.Content);
        if (area.Width == 0 || area.Height == 0) return false;
        return _words.MineVisible(await LabelText(frame, area, token).ConfigureAwait(false), area);
    }

    public async ValueTask<EggPrompt> MinePrompt(Frame frame, CancellationToken token)
    {
        var icon = Prompt(frame);
        if (!icon.Selected) return default;
        var box = _words.PickupRows;
        var area = Area(frame.Content, box.X, box.Y, box.Width, box.Height);
        if (area.Width == 0 || area.Height == 0) return default;
        return _words.MineChoice(icon, await LabelText(frame, area, token).ConfigureAwait(false), area, frame.Content);
    }

    public async ValueTask<bool> SameCard(Frame frame, string name, CancellationToken token)
    {
        var area = Area(frame.Content, 768, 685, 384, 96);
        if (area.Width == 0 || area.Height == 0) return false;
        return _words.SameCard(await LabelText(frame, area, token).ConfigureAwait(false), area, name);
    }

    private async ValueTask<string> ReadLine(Frame frame, PixelRect region, bool loot, CancellationToken token)
    {
        var hits = await _game.ReadHudText(frame, region, _game.Settings.GameLocale, token).ConfigureAwait(false);
        var first = _words.Match(hits, region, loot);
        // A system hit can still miss the element suffix. Prefer the local model on reward labels.
        return _words.Match(_game.RecheckText(frame, region, token), region, loot) ?? first ?? "";
    }

    public async ValueTask<(string Line, PixelRect Area)> ReadCard(Frame frame, CancellationToken token)
    {
        var center = Area(frame.Content, 768, 410, 384, 379);
        return (await ReadLine(frame, center, false, token).ConfigureAwait(false), center);
    }

    public async ValueTask<EggReceipt> Reward(Frame frame, CancellationToken token, EggReceipt? before = null)
    {
        var (card, center) = await ReadCard(frame, token).ConfigureAwait(false);
        var side = Area(frame.Content, 25, 490, 355, 280, true);
        // Capture both regions for the baseline. A new central card takes priority
        // over side loot, and an occupied baseline cannot yield a new side receipt.
        if (before != null && !before.NeedsLootRead(card))
            return new(card, "", center, side);
        return new(card, await ReadLine(frame, side, true, token).ConfigureAwait(false), center, side);
    }

    public string? Name(string line, string? previous = null) => _words.Name(line, previous);

    public static byte[]? Evidence(Frame frame, PixelRect region)
    {
        try { return Encode(frame, region); }
        catch (Exception e) when (e is OpenCVException or ArgumentException or ObjectDisposedException) { return null; }
    }

    private static byte[] Encode(Frame frame, PixelRect region)
    {
        using var view = frame.View();
        using var crop = view.Crop(region);
        using var bgr = new Mat();
        Cv2.CvtColor(crop, bgr, ColorConversionCodes.BGRA2BGR);
        return bgr.ToBytes(".jpg", [new ImageEncodingParam(ImwriteFlags.JpegQuality, 88)]);
    }

    public void Dispose() => _icon.Dispose();
}
