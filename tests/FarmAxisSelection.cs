using System.Text.Json;
using System.Text.Json.Nodes;
using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void FarmAxisSelection(Route ground, Route mixed, FarmOverrides local)
    {
        var boss = new FarmAxis(true, Delay: 92, Rotation: JsonNode.Parse("""
            {"smart_mash_chars":[3],"smart_mash_main_char":3,"use_e":false,"boss_red":true,
             "skill_cooldowns":{"3":{"r":1.2}}}
            """)!.AsObject());
        var split = local with { BossAxis = boss, FindAction = "pause" };
        var prefer = split with { PreferRouteAxis = true };
        Check(BattlePlan.HasRouteAxis(mixed) && BattlePlan.HasRouteAxis(ground) &&
            !BattlePlan.HasRouteAxis(ground with { FarmOptions = null }) &&
            !BattlePlan.HasRouteAxis(mixed with { Purpose = RoutePurpose.FarmShiny }) &&
            BattlePlan.HasRouteAxis(mixed with { Purpose = RoutePurpose.FarmShiny, SpatialVersion = 1 }),
            "show the built-in axis badge only on lines capable of using the stored rotation");
        Check(BattlePlan.Valid(split) && BattlePlan.Valid(prefer) &&
            !BattlePlan.Valid(split with { BossAxis = boss with { Delay = 39 } }) &&
            !BattlePlan.Valid(split with { BossAxis = boss with { Axis = ["X"] } }) &&
            !BattlePlan.Valid(split with { BossAxis = boss with { Rotation = new() { ["target_species"] = "x" } } }) &&
            !BattlePlan.Valid(split with { BossAxis = boss with { Rotation = new() { ["boss_red"] = "yes" } } }) &&
            !BattlePlan.Valid(new(BossAxis: boss)), "validate both axes with the same output whitelist and action limits");
        var shared = BattlePlan.Apply(mixed, local);
        Check(BattlePlan.ShinyOutput(shared, true) is { Smart: false, Delay: 250, Axis: ["E", "attack"] },
            "no separate boss axis keeps the old shared output");
        var applied = BattlePlan.Apply(mixed, split);
        Check(BattlePlan.ShinyOutput(applied) is { Smart: false, Delay: 250, Axis: ["E", "attack"] } normal &&
            !normal.Enabled("R") && normal.Enabled("E") &&
            BattlePlan.ShinyOutput(applied, true) is { Smart: true, Main: 3, MainMask: 4, CombatMask: 4, Delay: 92 } separate &&
            separate.Enabled("R") && separate.Enabled("Q") && !separate.Enabled("E") && separate.PullSlot == 0 &&
            separate.RecoveryMs(3, "R") == 1200 && separate.Defense == RingAction.Red &&
            separate.FightLimitMs(true) == 300000, "mixed S can switch roster, timing, skills and defense without inheriting ordinary or v92 fields");
        Check(BattlePlan.ShinyOutput(BattlePlan.Apply(mixed, prefer with { ShinyAxis = false }), true) == null &&
            BattlePlan.ShinyOutput(BattlePlan.Apply(mixed with { Purpose = RoutePurpose.FarmShiny }, split), true) == null,
            "S built-in output remains independent unless explicitly shared on mixed lines");
        var byRoute = BattlePlan.Apply(mixed, prefer);
        Check(byRoute.FindAction == "pause" && byRoute.FarmOptions is { DeathRetryCount: 2, ShinyAxis: true } &&
            BattlePlan.ShinyOutput(byRoute, true) is { Smart: false, Delay: 140, PullSlot: 2 } imported &&
            !imported.Enabled("Q") && imported.Axis.SequenceEqual(mixed.FarmOptions!.Axis!) &&
            BattlePlan.ShinyOutput(byRoute)!.Axis.SequenceEqual(imported.Axis),
            "route priority preserves imported v92 rotation on both targets and still applies local general preferences");
        var job = new Job("farm", FightSeconds: 73, Smart: false, Axis: ["Q"], FarmSettings: prefer);
        var authored = ground with { FarmOptions = ground.FarmOptions! with { Smart = true, Delay = 450, Axis = null } };
        var selected = BattlePlan.Apply(authored, prefer);
        Check(BattlePlan.ForStation(job, selected, false) is { Smart: true, Delay: 450, PullSlot: 2 } &&
            BattlePlan.ForStation(job, selected, true) is { Smart: true, Delay: 450, PullSlot: 2 } first &&
            first.FightLimitMs(true) == 73000 && !first.Enabled("Q"),
            "standalone jobs respect smart route priority including delay, with their own timeout");
        foreach (var route in new[] { ground with { FarmOptions = null },
            ground with { FarmOptions = ground.FarmOptions! with { Smart = false, Axis = null } } })
        {
            var fallback = BattlePlan.Apply(route, prefer);
            Check(BattlePlan.ForStation(job, fallback, false) is { Smart: false, Delay: 250, Axis: ["E", "attack"] } &&
                BattlePlan.ForStation(job, fallback, true) is { Smart: true, Delay: 92, MainMask: 4 } other &&
                other.FightLimitMs(true) == 73000, "missing route output falls back independently, never to a generated preset");
        }
        var manual = split with { BossAxis = new(false, ["3", "R", "wait:0.5", "hold"], 380) };
        var roundTrip = JsonSerializer.Deserialize<FarmOverrides>(JsonSerializer.Serialize(manual, JsonSerializerOptions.Web), JsonSerializerOptions.Web);
        var copy = BattlePlan.Apply(mixed, roundTrip);
        Check(BattlePlan.ForStation(MixedRoute.NormalBattle(copy), copy, true) is
            { Smart: false, Axis: ["3", "R", "wait:0.5", "hold"], Delay: 380 } &&
            !JsonSerializer.Serialize(copy).Contains("BossAxis") && mixed.BossAxis == null &&
            mixed.FarmOptions is { ShinyAxis: false } && mixed.V92Profile?["use_q"]?.ToString() == "false",
            "manual Boss steps survive the job wire format, stay off route files and leave the source intact");
    }
}
