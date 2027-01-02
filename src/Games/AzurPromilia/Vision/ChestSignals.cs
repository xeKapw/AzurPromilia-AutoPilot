using Apap.Core;
using Apap.Games.AzurPromilia.Farm;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

// Use the same pickup icon geometry as egg collection and the same HP slots
// as farming. Text disambiguates adjacent rows with an identical icon.
public sealed class ChestSignals : IDisposable
{
    private readonly Mat _icon, _text;
    private readonly Mat _bgr = new(), _scaled = new();

    public ChestSignals(string content, string templates)
    {
        using var source = Cv2.ImDecode(File.ReadAllBytes(Path.Combine(templates, "prompt.png")), ImreadModes.Grayscale);
        if (source.Width < 92 || source.Height < 28) throw new DataError("dailyChests.invalidTemplate");
        using var text = new Mat(source, new Rect(52, 4, 40, 24));
        _text = text.Clone();
        _icon = EggReader.LoadPickupIcon(Path.Combine(content, "games", "azur-promilia"));
    }

    public (EggPrompt Target, bool Other) Menu(Frame frame, bool visible, double threshold)
    {
        var c = frame.Content;
        double scale = c.Height / 1035.0;
        if (scale <= 0 || c.Width / scale < 1650) return default;
        // Crop before resizing. Keep all seven possible rows on ultrawide screens.
        var rect = new PixelRect(c.Center.X + (int)Math.Round(186 * scale), c.Y + (int)Math.Round(402 * scale),
            (int)Math.Round(135 * scale), (int)Math.Round(384 * scale)).Intersect(c);
        if (rect.Width < 1 || rect.Height < 1) return default;
        using var image = frame.View();
        using var crop = image.Crop(rect);
        using var gray = crop.Gray();
        using var normalized = new Mat();
        Cv2.Resize(gray, normalized, new Size(135, 384), 0, 0, InterpolationFlags.Area);
        using var scores = new Mat();
        Cv2.MatchTemplate(normalized, _text, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double peak, out _, out var at);
        if (peak >= threshold)
        {
            int y = (int)Math.Round((402 + at.Y + _text.Height / 2) * 1080.0 / 1035);
            var target = EggReader.ReadPickup(frame, _icon, y);
            if (target.Rows > 0) return (target, target.Rows > 1);
        }
        var icons = EggReader.ReadPickup(frame, _icon);
        return visible && icons.Rows == 1 ? (icons, false) : (default, icons.Rows > 0);
    }

    public (double X, double Y, double Width, double Height)[] Bars(Frame frame)
    {
        if (frame.Content.Width < 640 || frame.Content.Height < 360) return [];
        using var view = frame.View();
        using var area = view.Crop(frame.Content);
        Cv2.CvtColor(area, _bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.Resize(_bgr, _scaled, new Size(1920, 1080));
        return EnemyBars.Detect(_scaled).Where(b => !b.FixedBar && !b.RequiresLock)
            .Select(b => (b.CenterX / 1920, b.CenterY / 1080, b.TotalWidth / 1920d, b.Height / 1080d)).ToArray();
    }

    public void Dispose()
    {
        _icon.Dispose();
        _text.Dispose();
        _bgr.Dispose();
        _scaled.Dispose();
    }
}
