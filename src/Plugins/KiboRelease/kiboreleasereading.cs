using System.Text.Json;
using System.Text.RegularExpressions;
using Apap.Core;

namespace Apap.Plugins.KiboRelease;

public readonly record struct NormalizedPoint(double X, double Y);

public readonly record struct NormalizedRect(double X, double Y, double W, double H);

public sealed record KiboOcrRules(
    string ConfirmRelease,
    string QuickSelect,
    string Feed,
    string Release,
    string Sort,
    string EmptyDetail,
    string[] LockedPopup,
    string[] ShinyPopup,
    string[] FinalPopup,
    string[] RewardPopup);

public sealed record KiboReleaseRules(KiboOcrRules Ocr, string[] DefaultWhitelist)
{
    private const string ResourceName = "Apap.Plugins.KiboRelease.kiboReleaseRules.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static readonly KiboReleaseRules Shared = Load();

    private static KiboReleaseRules Load()
    {
        using var stream = typeof(KiboReleaseRules).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource: {ResourceName}");
        return JsonSerializer.Deserialize<KiboReleaseRules>(stream, JsonOptions)
            ?? throw new InvalidOperationException($"Invalid embedded resource: {ResourceName}");
    }
}

public static class KiboReleaseLayout
{
    // Top-right Kibo icon (P)
    public static readonly NormalizedPoint MenuKiboIcon = new(0.912, 0.052);

    // Bottom center release mode button in warehouse view
    public static readonly NormalizedPoint WarehouseReleaseButton = new(0.435, 0.922);

    // Bottom-right confirm release button in release mode
    public static readonly NormalizedPoint ReleaseConfirmButton = new(0.870, 0.940);

    // Cancel button center on locked / shiny / color-variant / astral confirmation popups
    public static readonly NormalizedPoint LockedPopupCancelButton = new(0.463, 0.585);

    // Confirm button on final release material return popup
    public static readonly NormalizedPoint FinalPopupConfirmButton = new(0.744, 0.805);

    // Blank area below reward popup to dismiss
    public static readonly NormalizedPoint RewardClosePoint = new(0.500, 0.800);

    // 6x5 Kibo grid center bounds
    private const double GridFirstColX = 0.095;
    private const double GridLastColX = 0.525;
    private const double GridFirstRowY = 0.145;
    private const double GridLastRowY = 0.770;
    private const int Columns = 6;
    private const int Rows = 5;

    public static NormalizedPoint GetSlotCenter(int slotIndex)
    {
        int col = slotIndex % Columns;
        int row = slotIndex / Columns;
        double x = GridFirstColX + (GridLastColX - GridFirstColX) * col / (Columns - 1);
        double y = GridFirstRowY + (GridLastRowY - GridFirstRowY) * row / (Rows - 1);
        return new NormalizedPoint(x, y);
    }

    // Bottom action bar region
    public static readonly NormalizedRect BottomBarRegion = new(0.350, 0.895, 0.590, 0.085);

    // Right detail panel status region
    public static readonly NormalizedRect RightPanelStatusRegion = new(0.700, 0.440, 0.220, 0.120);

    // Selected count label region
    public static readonly NormalizedRect SelectedCountRegion = new(0.735, 0.915, 0.065, 0.050);

    // Bottom-left page title region for flip verification
    public static readonly NormalizedRect PageTitleRegion = new(0.065, 0.912, 0.120, 0.055);

    // Right detail panel Kibo name region
    public static readonly NormalizedRect PetNameRegion = new(0.648, 0.140, 0.112, 0.055);

    // Reward popup dismiss hint region
    public static readonly NormalizedRect RewardPopupTextRegion = new(0.380, 0.690, 0.240, 0.090);

    // Six hexagon grade + value regions (12, 2, 4, 6, 8, 10 o'clock)
    public static readonly NormalizedRect[] HexGradeRegions =
    [
        new(0.670, 0.252, 0.060, 0.042), // 12 o'clock (HP)
        new(0.734, 0.338, 0.058, 0.042), // 2 o'clock (ATK)
        new(0.716, 0.450, 0.060, 0.044), // 4 o'clock (DEF)
        new(0.654, 0.498, 0.054, 0.040), // 6 o'clock
        new(0.592, 0.424, 0.058, 0.040), // 8 o'clock
        new(0.608, 0.320, 0.054, 0.042), // 10 o'clock
    ];

    // Modal popup body region
    public static readonly NormalizedRect PopupTextRegion = new(0.250, 0.280, 0.500, 0.240);
}

public sealed record ScreenSnapshot(
    bool IsWarehouseNormal,
    bool IsReleaseMode,
    bool HasPetDetailPanel,
    bool IsLockedPopup,
    bool IsFinalReleasePopup,
    int SelectedCount,
    string PageFingerprint,
    string BottomBarRaw = "",
    bool IsRewardPopup = false,
    bool IsShinyPopup = false);

public sealed record HexGradeResult(string[] Grades, bool IsReliable, string DebugDetail = "")
{
    public bool HasAnySOrAbove =>
        Grades.Any(g => g is "S" or "SS" or "SSS");

    public string Summary => IsReliable
        ? string.Join("/", Grades)
        : (string.IsNullOrEmpty(DebugDetail) ? string.Join("/", Grades) : DebugDetail);
}

public sealed class KiboWhitelist
{
    public static string[] DefaultNames => KiboReleaseRules.Shared.DefaultWhitelist;

    private readonly string[] _entries;

    public int Count => _entries.Length;

    private KiboWhitelist(string[] entries)
    {
        _entries = entries;
    }

    public static KiboWhitelist FromList(IEnumerable<string>? names)
    {
        IEnumerable<string> combined = names is null
            ? DefaultNames
            : DefaultNames.Concat(names);

        var entries = combined
            .Select(line => line?.Trim() ?? "")
            .Where(line => line.Length > 0)
            .Select(NormalizeName)
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new KiboWhitelist(entries);
    }

    public string? Match(string? ocrName)
    {
        if (_entries.Length == 0 || string.IsNullOrWhiteSpace(ocrName))
            return null;

        string normalized = NormalizeName(ocrName);
        if (normalized.Length == 0)
            return null;

        foreach (var entry in _entries)
        {
            if (normalized.Contains(entry, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }

    private static string NormalizeName(string text) =>
        new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());
}

public interface IKiboReleaseHost : IDisposable
{
    void PressKey(RunContext run, string key);
    void ClickNormalized(RunContext run, Frame frame, NormalizedPoint point);
    ValueTask<ScreenSnapshot> InspectScreenAsync(Frame frame, CancellationToken cancel);
    ValueTask<string> ReadPetNameAsync(Frame frame, CancellationToken cancel);
    ValueTask<HexGradeResult> ReadHexGradesAsync(Frame frame, CancellationToken cancel);
}

public static partial class KiboReleaseGradeParser
{
    public static string? ParseSingleGrade(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return null;

        string normalized = rawText.Trim().ToUpperInvariant();
        var match = GradeRegex().Match(normalized);
        return match.Success ? match.Groups[1].Value : null;
    }

    public static HexGradeResult ParseAllSix(IEnumerable<string?> rawTexts)
    {
        var grades = new List<string>(6);
        var details = new List<string>(6);
        int index = 0;
        bool allValid = true;

        foreach (var text in rawTexts)
        {
            var g = ParseSingleGrade(text);
            string shown = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (g is null)
            {
                allValid = false;
                details.Add($"{index}:'{shown}'->?");
            }
            else
            {
                grades.Add(g);
                details.Add($"{index}:'{shown}'->{g}");
            }
            index++;
        }

        bool isReliable = allValid && grades.Count == 6;
        return new HexGradeResult([.. grades], isReliable, string.Join(" | ", details));
    }

    public static int ParseSelectedCount(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return 0;

        var match = DigitsRegex().Match(rawText);
        return match.Success && int.TryParse(match.Value, out int count) ? count : 0;
    }

    private static bool ContainsAny(string? text, string[] keywords) =>
        !string.IsNullOrWhiteSpace(text) && keywords.Any(text.Contains);

    public static bool IsLockedPopupText(string? text) =>
        ContainsAny(text, KiboReleaseRules.Shared.Ocr.LockedPopup);

    public static bool IsShinyPopupText(string? text) =>
        ContainsAny(text, KiboReleaseRules.Shared.Ocr.ShinyPopup);

    public static bool IsFinalReleasePopupText(string? text) =>
        ContainsAny(text, KiboReleaseRules.Shared.Ocr.FinalPopup);

    public static bool IsRewardPopupText(string? text) =>
        ContainsAny(text, KiboReleaseRules.Shared.Ocr.RewardPopup);

    [GeneratedRegex(@"(?:^|[^A-Z])(SSS|SS|S|A|B|C|D)(?=[^A-Z]|$)")]
    private static partial Regex GradeRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex DigitsRegex();
}