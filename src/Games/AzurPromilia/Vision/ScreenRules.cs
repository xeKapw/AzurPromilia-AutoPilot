using System.Text.Json;
using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

internal sealed record Area(string Anchor, double X, double Y, double W, double H)
{
    public PixelRect Bounds(PixelRect content)
    {
        double scale = content.Height / 1080.0;
        double sx = Anchor == "stretch" ? content.Width / 1920.0 : scale;
        double left = Anchor switch
        {
            "right" => content.Right - 1920 * scale,
            "center" => content.Center.X - 960 * scale,
            _ => content.X
        };
        return new PixelRect((int)Math.Round(left + sx * X), (int)Math.Round(content.Y + Y * scale),
            (int)Math.Round(sx * W), (int)Math.Round(scale * H)).Intersect(content);
    }
}

internal sealed record TextRule(string[] Positive, string[]? Negative = null, string Area = "all",
    bool Exact = false, string? Fragment = null);

internal sealed record Shape(string Area, double MinScore, int Width = 0, int Height = 0,
    int[][]? Strokes = null, string? File = null, int HighlightFloor = 0, bool Alpha = false, bool EitherPolarity = false);
internal sealed record HudProfile(double CenterX, double CenterY, double Radius, double ArcDeg);
internal sealed record OcrFiles(string? Recognition = null, string? Detection = null, string? Alphabet = null,
    int Height = 48, int Width = 384, int DetectionSide = 960, bool Space = true);

internal sealed class ScreenRules : IDisposable
{
    private sealed class Pack
    {
        public Dictionary<string, string[]> Products { get; init; } = [];
        public HudProfile? Hud { get; init; }
        public ScreenSignature[]? Pages { get; init; }
        public ScreenSignature[]? Overlays { get; init; }
        public Dictionary<string, Area> Areas { get; init; } = [];
        public Dictionary<string, Shape> Shapes { get; init; } = [];
        public Dictionary<string, TextRule> Words { get; init; } = [];
        public Dictionary<string, TextRule> Duel { get; init; } = [];
        public OcrFiles? Ocr { get; init; }
    }

    public Dictionary<string, string[]> Products { get; init; } = [];
    public required string Locale { get; init; }
    public required HudProfile Hud { get; init; }
    public required ScreenSignature[] Pages { get; init; }
    public required ScreenSignature[] Overlays { get; init; }
    public required Dictionary<string, Area> Areas { get; init; }
    public required Dictionary<string, TextRule> Words { get; init; }
    public Dictionary<string, TextRule> Duel { get; private set; } = [];
    public OcrFiles? Ocr { get; private set; }
    public Dictionary<string, (Shape Rule, Mat Pattern)> Templates { get; } = [];

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.Strict,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private static Pack Read(string dir)
    {
        try
        {
            byte[] data = File.ReadAllBytes(Path.Combine(dir, "screens.json"));
            return JsonSerializer.Deserialize<Pack>(data, Options) ?? throw new InvalidDataException("vision.rules");
        }
        catch (JsonException e) { throw new InvalidDataException("vision.rules", e); }
    }

    public static ScreenRules Load(string root, string locale, bool loadPatterns = true)
    {
        if (string.IsNullOrEmpty(locale) || locale.Length > 35 || locale.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'))
            throw new InvalidDataException("vision.locale");
        string common = Path.Combine(root, "common"), variant = Path.Combine(root, GameLibrary.ResourceLocale(locale));
        var basis = Read(common);
        var pack = File.Exists(Path.Combine(variant, "screens.json")) ? Read(variant) : null;
        var rules = new ScreenRules
        {
            Locale = locale,
            Products = pack?.Products ?? [],
            Hud = pack?.Hud ?? basis.Hud ?? throw new InvalidDataException("vision.hud"),
            Ocr = pack?.Ocr ?? basis.Ocr,
            Pages = basis.Pages ?? [],
            Overlays = basis.Overlays ?? [],
            Areas = basis.Areas,
            Words = basis.Words
        };
        if (pack != null)
        {
            rules.Duel = pack.Duel;
            foreach (var (key, area) in pack.Areas) rules.Areas[key] = area;
            foreach (var (key, words) in pack.Words) rules.Words[key] = words;
        }
        if (locale == "ja-JP")
        {
            var japanese = Read(Path.Combine(root, locale));
            if (pack == null || !pack.Words.Keys.All(japanese.Words.ContainsKey))
                throw new InvalidDataException("vision.locale");
            foreach (var (key, words) in japanese.Words) rules.Words[key] = words;
            rules.Duel = japanese.Duel;
        }
        rules.Validate();
        if (!loadPatterns) return rules;
        try
        {
            rules.LoadPatterns(basis, common);
            if (pack != null) rules.LoadPatterns(pack, variant);
            return rules;
        }
        catch
        {
            rules.Dispose();
            throw;
        }
    }

    private void Validate()
    {
        if (Hud.Radius <= 2 || Hud.CenterX < Hud.Radius || Hud.CenterY < Hud.Radius ||
            Hud.CenterX + Hud.Radius > 1920 || Hud.CenterY + Hud.Radius > 1080 ||
            Hud.ArcDeg is <= 0 or >= 180)
            throw new InvalidDataException("vision.hud");

        foreach (string key in new[] { "all", "menu", "keys", "enemy", "centerPanel", "viewport", "detailView" })
            if (!Areas.ContainsKey(key)) throw new InvalidDataException("vision.area");
        foreach (var (key, area) in Areas)
            if (string.IsNullOrWhiteSpace(key) || area is null ||
                area.Anchor is not ("left" or "right" or "center" or "stretch") ||
                area.W is < 1 or > 1920 || area.H is < 1 or > 1080 ||
                area.X >= 1920 || area.Y >= 1080 || area.X + area.W <= 0 || area.Y + area.H <= 0)
                throw new InvalidDataException("vision.area");

        static bool Blanks(string[]? entries) => entries?.Any(string.IsNullOrWhiteSpace) == true;
        HashSet<string> ids = new(StringComparer.Ordinal);
        if (Pages.Length == 0) throw new InvalidDataException("vision.pages");
        foreach (var item in Pages.Concat(Overlays))
            if (item is null || !PackFiles.ValidName(item.Id) || !item.Id.StartsWith("ap.", StringComparison.Ordinal)
                || !ids.Add(item.Id) || item.Any is { Length: 0 }
                || (item.Any == null && item.All is not { Length: > 0 })
                || Blanks(item.All) || Blanks(item.Any) || Blanks(item.Exclude))
                throw new InvalidDataException("vision.signature");

        foreach (var (key, rule) in Words.Concat(Duel))
            if (string.IsNullOrWhiteSpace(key) || rule is null || string.IsNullOrWhiteSpace(rule.Area) || !Areas.ContainsKey(rule.Area)
                || rule.Positive is not { Length: > 0 } || Blanks(rule.Positive) || Blanks(rule.Negative))
                throw new InvalidDataException("vision.words");
        if (Ocr != null && (!PackFiles.ValidName(Ocr.Detection) || !PackFiles.ValidName(Ocr.Recognition)
            || !PackFiles.ValidName(Ocr.Alphabet)))
            throw new InvalidDataException("vision.ocr");
    }

    private void LoadPatterns(Pack pack, string dir)
    {
        foreach (var (name, rule) in pack.Shapes)
        {
            if (string.IsNullOrWhiteSpace(name) || rule is null || string.IsNullOrWhiteSpace(rule.Area) || !Areas.TryGetValue(rule.Area, out var area)
                || rule.MinScore is <= 0 or > 1 || rule.HighlightFloor is < 0 or > 254)
                throw new InvalidDataException("vision.shape");
            using var pattern = CreatePattern(rule, dir);
            if (rule.Alpha && (pattern.Empty() || pattern.Channels() != 4)) continue;
            if (pattern.Empty() || pattern.Width > Math.Min(512, area.W) || pattern.Height > Math.Min(512, area.H))
                throw new InvalidDataException("vision.shapeSize");
            // CCOEFF_NORMED reports a perfect match everywhere for a constant pattern.
            using var channels = pattern.Reshape(1);
            Cv2.MinMaxLoc(channels, out double min, out double max);
            if (min == max) throw new InvalidDataException("vision.shapeContrast");
            if (Templates.Remove(name, out var previous)) previous.Pattern.Dispose();
            Templates[name] = (rule, pattern.Clone());
        }
    }

    private static Mat CreatePattern(Shape rule, string dir)
    {
        if (rule.File is { } file)
        {
            if (rule.Strokes != null || !PackFiles.ValidName(file) ||
                Path.GetExtension(file) is not (".png" or ".jpg" or ".jpeg"))
                throw new InvalidDataException("vision.shapeFile");
            string path = Path.Combine(dir, file);
            if (!File.Exists(path))
                path = Path.Combine(dir, "..", "..", "icons", Path.GetFileName(dir), file);
            if (!File.Exists(path) && rule.Alpha) return new Mat();
            if (!File.Exists(path)) throw new InvalidDataException("vision.shapeFile");
            try { return Cv2.ImDecode(File.ReadAllBytes(path), rule.Alpha ? ImreadModes.Unchanged : ImreadModes.Grayscale); }
            catch (OpenCVException e) { throw new InvalidDataException("vision.shapeFile", e); }
        }

        if (rule.Width is < 2 or > 512 || rule.Height is < 2 or > 512 ||
            rule.Strokes is not { Length: > 0 } || rule.Strokes.Any(line =>
                line is not { Length: 5 } || (uint)line[0] >= rule.Width || (uint)line[2] >= rule.Width ||
                (uint)line[1] >= rule.Height || (uint)line[3] >= rule.Height ||
                line[4] is not (-1 or >= 1 and <= 64)))
            throw new InvalidDataException("vision.strokes");

        var image = new Mat(rule.Height, rule.Width, MatType.CV_8UC1, Scalar.Black);
        foreach (var line in rule.Strokes)
        {
            Point a = new(line[0], line[1]), b = new(line[2], line[3]);
            if (line[4] < 0) Cv2.Rectangle(image, a, b, Scalar.White, -1);
            else Cv2.Line(image, a, b, Scalar.White, line[4], LineTypes.AntiAlias);
        }
        return image;
    }

    public void Dispose()
    {
        foreach (var (_, pattern) in Templates.Values) pattern.Dispose();
        Templates.Clear();
    }
}
