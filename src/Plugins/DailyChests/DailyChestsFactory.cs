using Apap.Core;
using Apap.Games.AzurPromilia;
using System.Text.Json;

namespace Apap.Plugins.DailyChests;

/// <summary>
/// Resolves local read-only config, ONNX model, and 4K template assets and assembles
/// a fully isolated DailyChestsActivity without leaking resources on partial initialization failure.
/// </summary>
public static class DailyChestsFactory
{
    public sealed record Plan(ChestMapPlanConfig Config, ChestPlannerOptions Options, ChestRoutePlanner Planner,
        IReadOnlyList<PlannedChestSegment> Segments, IReadOnlyDictionary<WorldPoint, string> Labels,
        string ModelPath, string TemplateDir);

    private static string? BakedPath(string mapId, string contentRoot, string userDataRoot) =>
        FirstExisting(Path.Combine(userDataRoot, "daily-chests", $"{mapId}.baked.json"),
            Path.Combine(contentRoot, "games", "azur-promilia", "daily-chests", $"{mapId}.baked.json"));

    public static bool HasBakedStaticNav(string mapId, string contentRoot, string userDataRoot) =>
        BakedPath(ChestCoordinateTransform.NormalizeMapId(mapId), contentRoot, userDataRoot) != null;

    public static Plan ReadPlan(AtlasInfo atlas, NavMeshPack? mesh, string contentRoot, string userDataRoot,
        Func<string, string>? translateBoss = null, string locale = "zh-CN")
    {
        string mapId = ChestCoordinateTransform.NormalizeMapId(atlas.Id);
        string? configPath = FirstExisting(
            Path.Combine(userDataRoot, "daily-chests", $"{mapId}.chests.json"),
            Path.Combine(contentRoot, "games", "azur-promilia", "daily-chests", $"{mapId}.chests.json"));
        if (configPath == null) throw new DataError("dailyChests.configMissing");
        string modelPath = FirstExisting(
            Path.Combine(userDataRoot, "daily-chests", "best.onnx"),
            Path.Combine(contentRoot, "games", "azur-promilia", "daily-chests", "best.onnx"))
            ?? throw new DataError("dailyChests.modelMissing");
        string templateDir = FirstExistingDirectory(
            Path.Combine(userDataRoot, "daily-chests", "templates", "zh-CN"),
            Path.Combine(contentRoot, "games", "azur-promilia", "daily-chests", "templates", "zh-CN"))
            ?? throw new DataError("dailyChests.templatesMissing");
        string json = File.ReadAllText(configPath);
        var (config, options) = ChestCoordinateTransform.ParseMapPlanConfigJson(json);
        if (translateBoss != null) config = config.TranslateBosses(translateBoss, locale);
        Dictionary<string, ChestBakedStaticNav>? baked = null;
        if (mesh == null && BakedPath(mapId, contentRoot, userDataRoot) is { } path)
            baked = new() { [mapId] = ChestBakedStaticNav.ParseJson(File.ReadAllText(path), mapId) };
        var planner = new ChestRoutePlanner([config], options, baked);
        var segments = planner.BuildSegments(mapId, atlas, mesh, []);
        var labels = new Dictionary<WorldPoint, string>();
        using var doc = JsonDocument.Parse(json);
        var pins = doc.RootElement.GetProperty("teleports");
        for (int i = 0; i < config.Teleports.Length; i++)
        {
            var tp = config.Teleports[i];
            var landing = ChestCoordinateTransform.MapUnitsToWorld(
                atlas, tp.EffectiveLandingMapUnitX, tp.EffectiveLandingMapUnitY);
            string? label = pins[i].TryGetProperty("label", out var value) ? value.GetString() : null;
            labels[landing] = string.IsNullOrWhiteSpace(label) ? tp.Name : label;
        }
        return new(config, options, planner, segments, labels, modelPath, templateDir);
    }

    public static IActivity Create(
        GameSession game,
        AtlasInfo atlas,
        string contentRoot,
        string userDataRoot,
        IDailyChestLedger ledger,
        DailyChestsCombatBridge combatBridge,
        TurnCalibration? turnCalibration = null,
        DateTimeOffset? utcNow = null,
        string? segmentId = null,
        Plan? plan = null,
        ReadText? readText = null,
        string locale = "zh-CN", ReadChestLabels? labels = null, Func<Guid, int, Frame, bool>? captureView = null)
    {
        plan ??= ReadPlan(atlas, game.NavMesh, contentRoot, userDataRoot);

        var (mapConfig, plannerOptions, planner, baseline, _, modelPath, templateDir) = plan;

        var now = utcNow ?? DateTimeOffset.UtcNow;
        var cycleDate = ledger.ResolveCycleDate(now);
        var completed = ledger.CompletedChestIds(cycleDate);

        var planned = DailyChestSelection.ForRun(planner, atlas, game.NavMesh, baseline, segmentId, completed);
        var sharedSegments = new List<PlannedChestSegment>(planned);

        // Provide consistent takeoff ground elevation matching planner teleports (falls back to NavMeshPack).
        var baked = planner.Baked(atlas, game.NavMesh);
        var tpElevations = new Dictionary<WorldPoint, double>();
        foreach (var tp in mapConfig.Teleports)
        {
            double? height = baked?.TryGetTeleportElevation(tp.Name, out double z) == true ? z : tp.ElevationMeters;
            if (height is { } elev && double.IsFinite(elev))
                tpElevations[ChestCoordinateTransform.MapUnitsToWorld(
                    atlas, tp.EffectiveLandingMapUnitX, tp.EffectiveLandingMapUnitY)] = elev;
        }

        ChestPerceptionEngine? vision = null;
        ChestHandoffController? handoff = null;
        try
        {
            if (Environment.GetEnvironmentVariable("APAP_MIMIC_SANDBOX") == "1")
            {
                vision = new ChestPerceptionEngine(new ChestVisionOptions(modelPath, templateDir) { MimicConfidence = 0.45 }, readText, locale, labels);
                return new MimicSandboxActivity(game, atlas, vision, new ChestHandoffOptions { Flight = plannerOptions }, turnCalibration, combatBridge);
            }
            vision = new ChestPerceptionEngine(new ChestVisionOptions(modelPath, templateDir), readText, locale, labels);
            var policy = new ChestCheckpointPolicy();
            var handoffOptions = new ChestHandoffOptions
            {
                Flight = plannerOptions,
                LaunchLiftMeters = plannerOptions.TakeoffInitialLiftMeters,
                MinForwardMs = 180,
                BakedStandingZ = baked == null ? null : baked.TryGetStandingZ,
                BakedTouchdownFloorZ = baked == null ? null : baked.TryGetTouchdownFloorZ,
                BakedSafeDismountRadii = baked == null ? null : baked.TryGetSafeDismountRadii,
                TakeoffGroundZ = seg =>
                {
                    if (seg.Route.Points.Length == 0) return null;
                    var p0 = seg.Route.Points[0].Position;
                    foreach (var kv in tpElevations)
                        if (kv.Key.DistanceTo(p0) < 1.0) return kv.Value;
                    return game.NavMesh?.TryGroundHeight(atlas, p0, out float g) == true ? g : null;
                }
            };
            handoff = new ChestHandoffController(game, atlas, sharedSegments, vision, policy, handoffOptions, turnCalibration)
                { CaptureView = captureView };
            return new DailyChestsActivity(game, atlas, sharedSegments, handoff, ledger, now, planner, combatBridge,
                ChestFlightMath.MountedTeleportLift(plannerOptions.TakeoffInitialLiftMeters), plannerOptions);
        }
        catch
        {
            if (handoff != null) handoff.Dispose();
            else vision?.Dispose();
            throw;
        }
    }

    private static string? FirstExisting(params string[] paths)
    {
        foreach (string p in paths)
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
        return null;
    }

    private static string? FirstExistingDirectory(params string[] paths)
    {
        foreach (string p in paths)
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p)) return p;
        return null;
    }
}
