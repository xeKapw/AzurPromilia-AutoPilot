using System.IO;

using Apap.Core;

namespace Apap.Games.AzurPromilia;

public sealed record Settings(
    DeviceOptions Device, Dictionary<string, string> Bindings, string GameLocale = "zh-CN",
    string UiLocale = "zh-CN", bool Developer = false, bool AutoRestart = false, string GameExe = "",
    string CatalogUrl = "", double TurnPixelsPerDegree = 3.2, double MiniPixelsPerMeter = 1 / Vision.MiniSearch.DefaultScale,
    double MoveMetersPerSecond = 6.5, bool ShowPreview = true,
    bool SwitchParty = true, double SwitchSeconds = 3, string PartyKeys = "1,2,3",
    bool AutoElevate = true, int RouteRetries = 2, int ReviewMeters = 40,
    string OcrEngine = "onnx", bool ExcludeFirstCore = false, string GamePriority = "original",
    int PatrolRetentionDays = 7,
    bool CalibrateFlight = false, bool RejoinFlight = false, string LauncherExe = "", bool TravelSprint = false, bool HealBetweenBosses = false,
    bool SessionClean = true, CloudSettings? Cloud = null)
{
    public TurnProfile TurnProfile() => new(Device.ProcessName.Trim().ToUpperInvariant(),
        Device.Input?.Turn ?? InputChannel.SendInput, TurnPixelsPerDegree);

    public static Settings Defaults() => new(
        new(ProcessName: "AzurPromilia", Input: new()),
        GameBindings.Defaults());

    public Settings Normalize()
    {
        var defaults = Defaults();
        var bindings = GameBindings.Normalize(Bindings);
        var options = Device ?? defaults.Device;
        string stop = string.IsNullOrWhiteSpace(options.StopKey) ? defaults.Device.StopKey : options.StopKey.Trim();
        if (string.Equals(bindings["forward"], bindings["backward"], StringComparison.OrdinalIgnoreCase))
            throw new DataError("settings.directionConflict");
        string partyKeys = PatrolRotation.NormalizeKeys(PartyKeys);
        // Keep older custom bindings intact when a preset party slot is already in use.
        bool conflict = partyKeys.Split(',').Intersect(bindings.Values.Append(stop)).Any();
        return this with
        {
            Device = options with
            {
                Input = options.Input ?? new(),
                ProcessName = string.IsNullOrWhiteSpace(options.ProcessName) ? defaults.Device.ProcessName : options.ProcessName.Trim(),
                StopKey = stop
            },
            Bindings = bindings, CatalogUrl = CatalogUrl?.Trim() ?? "", GameExe = GameExe?.Trim() ?? "",
            LauncherExe = LauncherExe?.Trim() ?? "",
            GameLocale = GameLocale is "zh-CN" or "zh-TW" or "ja-JP" ? GameLocale : throw new DataError("settings.locale"),
            UiLocale = "zh-CN", TurnPixelsPerDegree = Math.Clamp(TurnPixelsPerDegree, .1, 100),
            MiniPixelsPerMeter = Math.Clamp(MiniPixelsPerMeter, .01, 100),
            MoveMetersPerSecond = Math.Clamp(MoveMetersPerSecond, .5, 100),
            SwitchParty = SwitchParty && !conflict, PartyKeys = partyKeys,
            SwitchSeconds = PatrolRotation.NormalizeSeconds(SwitchSeconds),
            RouteRetries = Math.Clamp(RouteRetries, 0, 5), ReviewMeters = Math.Clamp(ReviewMeters, 10, 1000),
            PatrolRetentionDays = PatrolRetentionDays is 1 or 3 or 7 or 15 ? PatrolRetentionDays : 0,
            OcrEngine = GameLocale != "ja-JP" && OcrEngine is ("windows" or "hybrid") ? OcrEngine : "onnx",
            GamePriority = ProcessTuning.Priority(GamePriority) != 0 ? GamePriority : "original",
            Cloud = Cloud?.Normalize()
        };
    }
}

public sealed record CloudSettings(bool Enabled = false, string BrowserPath = "", string ProfileDirectory = "")
{
    public static string DefaultProfile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "APAP-NEXT", "cloud-browser");

    public CloudSettings Normalize() => this with
    {
        BrowserPath = (BrowserPath ?? "").Trim(),
        ProfileDirectory = string.IsNullOrWhiteSpace(ProfileDirectory) ? DefaultProfile : ProfileDirectory.Trim(),
    };
}

public sealed record GameAssets(string VisualRoot, string? ModelRoot, PageGraph Pages,
    AtlasInfo Atlas, string? MapPath, NavMeshPack? NavMesh = null)
{
    public KiboSite[] Teleports { get; internal init; } = [];
    // Boss panels have their own name checks. Never offer these pins for healing.
    public KiboSite[] BossStarts { get; internal init; } = [];
    internal Lazy<TerrainGrid?>? Relief { get; init; }
    public TerrainGrid? Terrain => Relief?.Value;
    internal string? TerrainCache { get; init; }
    internal string? BundledLocalization { get; init; }

    public Vision.MapLocator OpenLocator(Settings settings) =>
        new(MapPath ?? throw new DataError("atlas.required"), Atlas.MetersPerPixel,
            1 / settings.MiniPixelsPerMeter, TerrainCache, BundledLocalization);
}
