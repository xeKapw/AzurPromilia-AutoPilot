using System.Text.Json.Nodes;
using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void BattleRotations()
    {
        var controls = GameBindings.Defaults();
        Check(controls.CombatPress("attack", 45) == new InputAction(InputKind.Press, "LButton", 45) &&
            controls.CombatPress("counter", 420) == new InputAction(InputKind.Press, "RButton", 420),
            "default attack and counter use mouse buttons");
        controls["attack"] = "G";
        controls["counter"] = "V";
        controls["interact"] = "H";
        Check(GameBindings.Normalize(controls).CombatPress("attack", 2400) == new InputAction(InputKind.Tap, "G", 2400) &&
            GameBindings.Normalize(controls).CombatPress("counter", 420) == new InputAction(InputKind.Tap, "V", 420) &&
            GameBindings.Normalize(controls)["combo"] == "F", "keyboard attack duration, counter and separate combo");
        controls.Remove("combo");
        controls.Remove("counter");
        Check(GameBindings.Normalize(controls)["combo"] == "H" && GameBindings.Normalize(controls)["counter"] == "RButton",
            "legacy combo inherits interaction and counter defaults to right mouse");
        static JsonObject Profile(string s) => JsonNode.Parse(s)!.AsObject();
        var atlas = new AtlasInfo("felis", "3", 800, 600, .25);
        ConversionMap Map(string id) => new(atlas, [], [new(102, 70)]);
        const string source = """
            {"name":"axis","map_id":"felis","actions_version":1,
             "farm_profile":{"actions":["1","lmb","lmb_hold","SHIFT","f","wait05","wait1","wait:0.05","R"],
             "lmb_hold_s":2.4,"smart_mash":false,"use_q":false,"skill_cooldowns":{"1":{"e":3.5}},
             "ranged_pull_char":"2","ranged_pull_next_char":1,"scan_switch_enabled":true,"refresh_interval_s":7.5,
             "smart_mash_combo_char":2,"smart_mash_combo":["lmb","wait1","r","lmb_hold"],"smart_mash_e_after_s":0},
             "waypoints":[{"x":8,"y":20},{"x":20,"y":20,"farm_seconds":10,"ground_arrival":true}]}
            """;
        var converted = RouteConversion.Read(source, "felis", Map, mixed: true).Single();
        var mixed = converted.Route!;
        Check(BattlePlan.ShinyOutput(mixed) == null &&
            mixed.FarmOptions is { PatrolLanding: false, ShinyAxis: false, PauseOnFind: false, RequireWorld: false },
            "imported rotations never silently opt S into mixed enhancements");
        var overrides = new FarmOverrides(false, ["E", "attack"], 250, Profile("""{"use_r":false}"""),
            ShinyAxis: true, Scan: false, DeathRetryCount: 2, PauseOnFind: true);
        var single = mixed with { Points = [new(10, 20, Station: new(30, 0, Mode: "boss", BossCampKills: 1))] };
        var daily = BattlePlan.Apply(single, new(BossVisit: "dailyVisit"));
        Check(daily.Points[0].Station is { BossCampKills: 5, BossDailyLimit: 5, BossRespawnS: 60 } &&
            single.Points[0].Station!.BossCampKills == 1 &&
            BattlePlan.Apply(daily, new(BossVisit: "oneVisit")).Points[0].Station!.BossCampKills == 1 &&
            !BattlePlan.Valid(new(StationSeconds: 29)), "daily camping overrides only the execution copy");
        var configured = BattlePlan.Apply(mixed, overrides);
        Check(configured.FindAction == "pause" && mixed.FindAction == "skip" &&
            BattlePlan.Apply(configured, new(PauseOnFind: false)).FindAction == "skip" &&
            !BattlePlan.Valid(new(FindAction: "other")), "old queue flags migrate without disabling protection");
        foreach (string mode in new[] { "skip", "pause", "off" })
        {
            var choice = new FarmOverrides(FindAction: mode, PauseOnFind: true);
            var batch = new Job("farm_shiny", Lines: ["a"], FarmSettings: choice);
            Check(BattlePlan.Valid(choice) && BattlePlan.Apply(mixed, choice).FindAction == mode &&
                BattlePlan.Apply(mixed with { Purpose = RoutePurpose.FarmShiny }, choice).FindAction == mode &&
                batch.AllLinesHeld(new HashSet<string> { "a" }) == (mode != "off"),
                $"encounter policy across mixed and native S routes and repeated jobs: {mode}");
        }
        var configuredPlan = BattlePlan.ShinyOutput(configured);
        Check(configuredPlan is { Smart: false, Delay: 250 } && configuredPlan.Axis.SequenceEqual(["E", "attack"]) &&
            configuredPlan.RecoveryMs(1, "Q") == 0 && configuredPlan.Enabled("Q") && !configuredPlan.Enabled("R") && configuredPlan.PullSlot == 0 &&
            configured.FarmOptions is { DeathRetryCount: 2, PauseOnFind: true },
            "shared settings replace output independently of inherited v92 skills and walking scans");
        Check(BattlePlan.ShinyOutput(mixed) == null &&
            BattlePlan.Apply(mixed, null) == mixed && BattlePlan.Apply(mixed with { Purpose = RoutePurpose.FarmShiny }, overrides)
                .FarmOptions == mixed.FarmOptions, "runtime copies preserve originals and native S");
        var scanOnly = BattlePlan.Apply(mixed, new FarmOverrides(Scan: true, RefreshSeconds: 0));
        Check(scanOnly.FarmOptions!.Axis == mixed.FarmOptions!.Axis && !scanOnly.FarmOptions.Rotation!.ContainsKey("scan_switch_enabled"),
            "obsolete scan settings have no effect on the execution copy");
        Check(BattlePlan.Valid(overrides) && !BattlePlan.Valid(overrides with { Axis = ["unknown"] }) &&
            !BattlePlan.Valid(overrides with { MinimapScore = 1.1 }) && !BattlePlan.Valid(overrides with { DeathRetryCount = 3 }),
            "reject invalid shared settings");
        var enabled = mixed with { FarmOptions = mixed.FarmOptions! with { ShinyAxis = true } };
        Check(BattlePlan.ShinyOutput(enabled) is { Smart: false } shared && shared.Axis[0] == "1" &&
            BattlePlan.ShinyOutput(enabled with { Purpose = RoutePurpose.FarmShiny }) == null,
            "only explicitly opted-in mixed S can borrow line output");
        var plan = new BattlePlan(MixedRoute.NormalBattle(mixed), mixed.V92Profile, true, Profile("""{"use_r":false}"""));
        Check(plan.Axis.SequenceEqual(["1","attack","hold","Shift","F","wait:0.5","wait:1","wait:0.05","R"]) &&
            plan.Delay == 140 && plan.Hold == 2000 && converted.Notes.Contains("convert.holdLimit"), "manual v92 token normalization");
        Check(!plan.Enabled("Q") && !plan.Enabled("R") && plan.Enabled("E") && plan.RecoveryMs(1,"E") == 3500 &&
            plan.RecoveryMs(2,"E") == 2000 && plan.AfterE == 0 && plan.ComboSlot == 2 &&
            plan.Combo.SequenceEqual(["attack","wait:1","hold"]), "explicit editor changes override only the selected v92 fields");
        var original = RouteConversion.Read(source, "felis", Map).Single().Route!;
        FarmAxisSelection(original, mixed, overrides);
        var groundSettings = overrides with { Rotation = Profile("""{"skill_cooldowns":{"1":{"e":0}}}""") };
        var localRoute = BattlePlan.Apply(original, groundSettings);
        var localPlan = new BattlePlan(new Job("farm", Smart: true, Cooldown: 10, FarmSettings: groundSettings),
            overrides: localRoute.FarmOptions!.Rotation);
        Check(!localPlan.Smart && localPlan.Delay == 250 && localPlan.Axis.SequenceEqual(["E","attack"]) &&
            localPlan.RecoveryMs(1,"E") == 0 && localPlan.RecoveryMs(2,"E") == 2000 && localPlan.RecoveryMs(1,"R") == 5000 &&
            groundSettings.Rotation!["skill_cooldowns"]!["2"] == null, "ground and mixed settings ignore the old key timer and use the same recovery defaults");
        var personal = new Job("farm", Smart: true, Party: new(Pull: 0, Main: 3));
        var selected = new BattlePlan(personal, mixed.V92Profile, true, Profile("""{"smart_mash_chars":[1,2]}"""));
        Check(selected.PullSlot == 0 && selected.AfterPull == 1 && selected.Main == 3 &&
            selected.Slots.SequenceEqual([3,1,2]), "a personal main joins the rotation, zero disables pull and null inherits entry");
        Check(new BattlePlan(personal, mixed.V92Profile).PullSlot == 2 && BattlePlan.LineParty(original) == null,
            "batch overrides are confined to mixed ordinary combat");
        Check(BattlePlan.LineParty(mixed) is { Pull: 2, Entry: 1, Main: null },
            "manual line summary exposes pull and entry only");
        Check(plan.PullSlot == 2 && plan.AfterPull == 1 && plan.Defense == RingAction.Off && !converted.Notes.Contains("convert.species"),
            "numeric and text pull slots import without unsupported field warning");
        Check(!BattlePlan.Extract(mixed.V92Profile!).ContainsKey("refresh_interval_s"), "ignore imported walk timers");
        var tagged = source.Replace("\"scan_switch_enabled\":true", "\"target_species\":[\"A\",\"B\"]");
        var tags = RouteConversion.Read(tagged, "felis", Map).Single();
        Check(tags.Notes.Contains("convert.species") && tags.Route?.FarmOptions?.Rotation?["target_species"]?[1]?.ToString() == "B", "species remain labels in ordinary imports");
        var duo = new BattlePlan(new Job("farm", Smart: true), overrides:
            Profile("""{"smart_mash_chars":[1,3],"smart_mash_main_char":3,"ranged_pull_char":2}"""));
        var solo = new BattlePlan(new Job("farm", Smart: true), overrides:
            Profile("""{"smart_mash_chars":[2],"smart_mash_main_char":1}"""));
        Check(duo.CombatMask == 5 && duo.MainMask == 4 && solo.CombatMask == 2 && solo.MainMask == 0 &&
            plan.CombatMask == 7 && plan.MainMask == 0, "ignore pull slots, unselected mains and stale manual settings");
        var edited = new BattlePlan(new Job("farm"), mixed.V92Profile, true,
            Profile("""{"ranged_pull_char":0,"dodge_ring":true}"""));
        Check(edited.PullSlot == 0 && edited.AfterPull == 1 && edited.Defense == RingAction.All, "migrate enabled defense");
        var guard = overrides with { Rotation = Profile("""{"ring_action":"guard"}""") };
        var normal = BattlePlan.Apply(original, guard);
        Check(new BattlePlan(personal, normal.V92Profile, overrides: normal.FarmOptions?.Rotation).Defense == RingAction.All &&
            new BattlePlan(personal, overrides: Profile("""{"ring_action":"dodge"}""")).Defense == RingAction.All,
            "ordinary fights accept either ring action through the common rotation");
        Check(BattlePlan.Valid(guard) && BattlePlan.ShinyOutput(BattlePlan.Apply(mixed, guard))?.Defense == RingAction.All &&
            BattlePlan.ShinyOutput(BattlePlan.Apply(mixed, guard with { ShinyAxis = false })) == null,
            "S inherits ring defense only when sharing the rotation");
        Check(new BattlePlan(personal, Profile("""{"dodge_ring":true}"""), overrides: Profile("""{"ring_action":"off"}"""))
                .Defense == RingAction.Off && !BattlePlan.Valid(guard with { Rotation = Profile("""{"ring_action":"attack"}""") }),
            "explicit off replaces legacy dodge and unknown ring actions are rejected");
        Check(new BattlePlan(personal, overrides: Profile("""{"ring_action":"guard","boss_gold":false,"boss_strip":false}""")).Defense == RingAction.Red &&
            !BattlePlan.Valid(guard with { Rotation = Profile("""{"boss_strip":"on"}""") }), "independent boss cues and boolean validation");
        var standalone = new BattlePlan(new Job("farm"), overrides: original.FarmOptions?.Rotation);
        Check(standalone.PullSlot == 2 && standalone.AfterPull == 1, "pull settings survive standalone conversion");
        Check(new BattlePlan(new Job("farm"), Profile("""{"ranged_pull_char":"W","ranged_pull_next_char":4}"""))
            is { PullSlot: 0, AfterPull: 0 }, "only party slots may supply the opening switches");
        Check(original.FarmOptions?.Rotation?["use_q"]?.GetValue<bool>() == false &&
            original.FarmOptions.Rotation["actions"] == null, "standalone preset keeps whitelisted settings only");
        Check(BattleSequence.Valid(Enumerable.Repeat("hold", 48).ToArray()) &&
            !BattleSequence.Valid(Enumerable.Repeat("hold", 49).ToArray()) &&
            BattleSequence.Valid(["wait:10", "wait:0.05", "4"]) &&
            !BattleSequence.Valid(["wait:10.001"]) && !BattleSequence.Valid(["wait:NaN"]) &&
            !BattleSequence.Valid(["wait:1e0"]) && !BattleSequence.Valid(["wait:0.049"]) &&
            !BattleSequence.Valid(["F5"]) && !BattleSequence.Valid([null!]), "action allowlist and wait bounds");
        var ready = new BattleReading(true, true, true, 180, 1, .9, .8, 0, 1);
        var dark = ready with { Q = false, E = false, R = false };
        var onlyMain = new BattlePlan(new Job("farm", Smart: true), Profile("""{"smart_mash_chars":[2],"smart_mash_main_char":2}"""));
        Check(new BattleSequence().Next(onlyMain, dark with { Active = 3 }, 1000)?.Key == "2",
            "a scanning party member outside the output rotation hands off to the chosen main");
        var axis = new BattleSequence();
        var manual = new BattlePlan(new Job("farm", Axis: ["hold","wait:0.5","Shift","F","Q"], Delay: 180));
        Check(axis.Next(manual, dark, 0) is { Key: "hold", Duration: 650 } &&
            axis.Next(manual, dark, 829) == null && axis.Next(manual, dark, 830) == null &&
            axis.Next(manual, dark, 1329) == null && axis.Next(manual, dark, 1330)?.Key == "Shift" &&
            axis.Next(manual, dark, 1510)?.Key == "F" && axis.Next(manual, dark, 1690)?.Key == "attack",
            "hold releases before the gap, wait adds no key, dark Q becomes a basic attack");
        manual = new(new Job("farm", Axis: ["E", "2", "E", "1", "E"], Delay: 180));
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "E" &&
            axis.Next(manual, dark, 180)?.Key == "2" &&
            axis.Next(manual, ready with { Active = 2 }, 830)?.Key == "attack" &&
            axis.Next(manual, ready with { Active = 2 }, 1999) == null &&
            axis.Next(manual, ready with { Active = 2 }, 2000)?.Key == "E" &&
            axis.Next(manual, dark with { Active = 2 }, 2180)?.Key == "1" &&
            axis.Next(manual, ready, 2830)?.Key == "attack" && axis.Next(manual, ready, 4000)?.Key == "E",
            "a switch cannot cancel the previous cast or consume the next skill");
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "E", "start the first rotation with E");
        axis.Restart();
        Check(axis.FreeToLock(100) && axis.Next(manual, ready, 100)?.Key == "attack" &&
            axis.Next(manual, ready, 280)?.Key == "attack" && axis.Next(manual, ready, 2000)?.Key == "E",
            "a fresh lock cancels the old verification and resets the cursor while preserving recovery");
        axis = new();
        var smart = new BattlePlan(new Job("farm", Smart: true));
        Check(axis.Next(smart, ready, 0)?.Key == "attack" && axis.Next(smart, ready, 249)?.Key == "attack" &&
            axis.Next(smart, ready, 389)?.Key == "E" && axis.Next(smart, ready, 938) == null &&
            axis.Next(smart, ready with { Brightness = 145 }, 939)?.Key == "attack" &&
            axis.Next(smart, ready with { Q = false }, 1079)?.Key == "attack" &&
            axis.Next(smart, ready with { Q = false }, 1636)?.Key == "attack" &&
            axis.Next(smart, ready, 1789)?.Key == "attack" && axis.Next(smart, ready, 2389)?.Key == "R",
            "a darkened E is not repeated and R waits for the full two seconds");
        Check(axis.AwaitingHud(2500, 2500) && axis.Next(smart, dark, 3800)?.Key == "attack" &&
            !axis.AwaitingHud(3801, 3801), "animation hides skills without losing the rotation");
        axis = new();
        Check(axis.Next(smart, ready, 0)?.Key == "attack" && axis.Next(smart, ready, 250)?.Key == "E" &&
            axis.Next(smart, ready, 800)?.Key == "E" && axis.Next(smart, ready, 940)?.Key == "attack" &&
            axis.Next(smart, ready with { Q = false }, 1405)?.Key == "attack" &&
            axis.Next(smart, ready with { Q = false }, 2000)?.Key == "attack" &&
            axis.Next(smart, ready, 2200)?.Key == "attack" && axis.Next(smart, ready, 2800)?.Key == "R", "the single bright E retry restarts the R gap");
        var direct = new BattlePlan(new Job("farm", Axis: ["E", "R", "F"], Delay: 100));
        var spentE = ready with { E = false };
        var afterOpener = new BattlePlan(new Job("farm", Axis: ["R", "attack"]));
        axis = new();
        Check(axis.OpeningHit(afterOpener, true, 300) == "E" && axis.OpeningHit(afterOpener, true, 415) == null,
            "the S opener honors the shared action interval");
        axis.ProtectCast(afterOpener, 1, "E", 300);
        axis.Restart();
        Check(axis.Next(afterOpener, spentE, 950)?.Key == "attack" && axis.Next(afterOpener, spentE, 2299) == null &&
            axis.Next(afterOpener, spentE, 2300)?.Key == "R", "S opener carries recovery into the shared rotation");
        axis = new();
        Check(axis.Next(direct, ready, 0)?.Key == "E" && axis.Next(direct, spentE, 180)?.Key == "attack" &&
            axis.Next(direct, spentE, 605)?.Key == "attack" && axis.Next(direct, spentE, 1999) == null &&
            axis.Next(direct, spentE, 2000)?.Key == "R" && axis.Next(direct, dark, 2260)?.Key == "F",
            "a manual R keeps its place while basics fill E recovery");
        axis = new();
        Check(axis.Next(direct, ready, 0)?.Key == "E" && axis.Next(direct, ready, 180) is { Key: "E", Retry: true } &&
            axis.Next(direct, spentE, 2179) == null && axis.Next(direct, spentE, 2180)?.Key == "R",
            "manual E retry protects its own wind-up");
        axis = new();
        Check(axis.Next(direct, ready, 0)?.Key == "E" && axis.Next(direct, dark, 180)?.Key == "attack" &&
            axis.Next(direct, dark, 2000)?.Key == "attack" && axis.Next(direct, dark, 2100)?.Key == "F",
            "a dark R at the end of recovery becomes a basic attack");
        var intervening = new BattlePlan(new Job("farm", Axis: ["E", "Q", "R"], Delay: 100));
        axis = new();
        Check(axis.Next(intervening, ready, 0)?.Key == "E" && axis.Next(intervening, spentE, 620)?.Key == "attack" &&
            axis.Next(intervening, spentE, 2000)?.Key == "Q" &&
            axis.Next(intervening, spentE with { Q = false }, 2180)?.Key == "R",
            "Q waits for E, then adds no further recovery");
        var custom = Profile("""{"skill_cooldowns":{"1":{"q":4,"e":0.4,"r":0.7},"2":{"e":0.8,"r":0}}}""");
        var cross = new BattlePlan(new Job("farm", Axis: ["E", "2", "R", "E", "R"], Delay: 100), custom);
        Check(cross.RecoveryMs(1, "Q") == 0 && cross.RecoveryMs(2, "R") == 0 &&
            cross.RecoveryMs(3, "R") == 5000 && cross.RecoveryMs(3, "E") == 2000,
            "Q ignores old timers and missing slots inherit the new defaults");
        axis = new();
        var second = ready with { Active = 2 };
        Check(axis.Next(cross, ready, 0)?.Key == "E" && axis.Next(cross, spentE, 180)?.Key == "2" &&
            axis.Next(cross, second, 830)?.Key == "R" && axis.Next(cross, second with { R = false }, 1090)?.Key == "E" &&
            axis.Next(cross, second with { E = false }, 1270)?.Key == "attack" && axis.Next(cross, second, 1890)?.Key == "R",
            "each cast reads the acting member's setting, including zero and intervals below the old minimum");
        var quick = new BattlePlan(new Job("farm", Smart: true), custom);
        axis = new();
        Check(axis.Next(quick, ready, 0)?.Key == "attack" && axis.Next(quick, ready, 250)?.Key == "E" &&
            axis.Next(quick, spentE, 510)?.Key == "attack" && axis.Next(quick, spentE, 650)?.Key == "R" &&
            axis.Next(quick, ready with { R = false }, 800)?.Key == "attack" &&
            axis.Next(quick, ready with { R = false }, 1350)?.Key == "E",
            "smart E and R each honor custom recovery and fresh icons without hard-coded skill gaps");
        axis = new();
        Check(axis.Next(quick, ready, 0)?.Key == "attack" && axis.Next(quick, ready, 250)?.Key == "E" &&
            axis.Next(quick, spentE, 650)?.Key == "R", "no forced extra attack when the first fresh frame is already due");
        var noE = new BattlePlan(new Job("farm", Smart: true), Profile("""{"use_e":false}"""));
        axis = new();
        Check(axis.OpeningHit(noE, true, 0) == "attack" && axis.OpeningHit(null, null, 500) == "attack",
            "S never opens with a disabled or unreadable E");
        axis = new();
        Check(axis.Next(noE, dark with { Q = true }, 0)?.Key == "attack" &&
            axis.Next(noE, spentE, 140)?.Key == "attack" && axis.Next(noE, spentE, 600)?.Key == "Q" &&
            axis.Next(noE, spentE with { Q = false }, 740)?.Key == "R", "a ready R follows Q at the normal action interval");
        axis = new();
        var fallback = new BattlePlan(new Job("farm", Axis: ["E", "R", "Q"], Delay: 100));
        var unreadable = ready with { E = null, R = null, Q = null };
        Check(axis.Next(fallback, unreadable, 0)?.Key == "attack" && axis.Next(fallback, unreadable, 100)?.Key == "attack" &&
            axis.Next(fallback, unreadable, 200)?.Key == "attack", "unreadable icons never authorize a manual cast");
        axis = new();
        Check(axis.Next(direct, ready, 0)?.Key == "E", "E before automatic lock transfer");
        axis.Restart();
        var ult = new BattlePlan(new Job("farm", Axis: ["R"], Delay: 100));
        Check(axis.Next(ult, ready, 605)?.Key == "attack" && axis.Next(ult, ready, 2000)?.Key == "R",
            "a fresh target cannot shorten the E gap");
        var swapUlt = new BattlePlan(new Job("farm", Axis: ["E", "attack"], Delay: 100),
            Profile("""{"auto_ult_switch":true}"""));
        axis = new();
        var litTwo = spentE with { UltMask = 2 };
        Check(axis.Next(swapUlt, ready, 0)?.Key == "E" && axis.Next(swapUlt, litTwo, 605)?.Key == "attack" &&
            axis.Next(swapUlt, litTwo, 2000)?.Key == "2" &&
            axis.Next(swapUlt, ready with { Active = 2 }, 2650)?.Key == "R",
            "background R does not switch away mid-E and still needs foreground confirmation");
        smart = new(new Job("farm", Smart: true), Profile("""
            {"low_hp_switch":true,"auto_ult_switch":true,"smart_mash_main_s":2,"smart_mash_sub_s":1}
            """));
        var critical = dark with { First = .28, UltMask = 4 };
        axis = new();
        Check(smart.AutoBreak && axis.TryBreak(0) && !axis.TryBreak(260) &&
            axis.Next(smart, critical, 259) == null &&
            axis.Next(smart, critical, 261)?.Key == "2", "break first, then the healthiest surviving slot");
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "E" && axis.TryBreak(80) &&
            axis.Next(manual, ready, 340)?.Key == "2" && !axis.TryBreak(679) && axis.TryBreak(680),
            "a separate prompt cancels only the pending retry, preserving the manual cursor and prompt interval");
        axis = new();
        Check(axis.Next(smart, dark with { Second = 0 }, 0)?.Key == "attack" &&
            axis.Next(smart, dark with { Second = 0 }, 2000)?.Key == "3", "skip a missing slot");
        axis = new();
        Check(axis.Next(smart, dark with { UltMask = 4 }, 0)?.Key == "3" &&
            axis.Next(smart, ready with { Active = 3 }, 650)?.Key == "R", "background ultimate needs foreground confirmation");
        axis = new();
        Check(axis.Next(smart, dark with { UltMask = 4 }, 0)?.Key == "3" &&
            axis.Next(smart, ready, 650)?.Key == "attack", "no blind ultimate when the old character is still visible");
        axis = new();
        smart = new(new Job("farm", Smart: true), mixed.V92Profile);
        Check(axis.Next(smart, dark with { Active = 2 }, 0)?.Key == "attack" &&
            axis.Next(smart, dark with { Active = 2 }, 140) == null &&
            axis.Next(smart, dark with { Active = 2 }, 1140)?.Key == "hold", "smart short combo keeps custom waits");

        var two = ready with { Active = 2 };
        var unknown = ready with { Active = 0 };
        axis = new();
        Check(axis.Next(new(new Job("farm", Axis: ["2","Q"])), ready, 0)?.Key == "2" &&
            axis.Next(new(new Job("farm", Axis: ["2","Q"])), ready with { Active = 3 }, 2050)?.Key == "attack" &&
            axis.PendingSlot == null, "do not retry over a change to a third character");
        manual = new(new Job("farm", Axis: ["2", "E", "Q", "1", "E"], Delay: 180));
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "2" && !axis.FreeToLock(650) &&
            axis.Next(manual, two with { CapturedMs = 649 }, 700) == null &&
            axis.Next(manual, ready, 710)?.Key == "attack" &&
            axis.Next(manual, two, 920)?.Key == "E" && axis.Next(manual, two with { E = false }, 1100)?.Key == "attack" &&
            axis.Next(manual, two, 2920)?.Key == "Q",
            "a late switch leaves both skills for the arriving character, even when an early picture arrives late");
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "2" && axis.Next(manual, ready, 650)?.Key == "attack" &&
            axis.Next(manual, ready, 1200)?.Key == "attack" && axis.Next(manual, ready, 1999)?.Key == "attack" &&
            axis.Next(manual, ready, 2000) is { Key: "2", Retry: true } &&
            axis.Next(manual, ready, 2650)?.Key == "attack" && axis.FreeToLock(2830) &&
            axis.Next(manual, ready, 2830)?.Key == "attack" && axis.Next(manual, ready, 3010)?.Key == "attack" &&
            axis.Next(manual, ready, 3190)?.Key == "1" && axis.Next(manual, ready, 3840)?.Key == "E",
            "one failed retry substitutes basic attacks until the next numbered section, with no phantom cooldown");
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "2" && axis.Next(manual, unknown, 650)?.Key == "attack" &&
            axis.Next(manual, unknown, 1200)?.Key == "attack" &&
            axis.Next(manual, two, 1380)?.Key == "E", "an obscured badge cannot trigger a second tap or spend a skill");
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "2" && axis.TryBreak(540) &&
            axis.Next(manual, two, 799) == null && axis.Next(manual, two, 800)?.Key == "E",
            "an intervening break respects both waits without taking a numbered skill");
        axis = new();
        Check(axis.Next(manual, ready, 0)?.Key == "2", "a transfer can interrupt an outstanding switch");
        axis.Restart();
        Check(axis.FreeToLock(1) && axis.Next(manual, two, 1) is { Key: "2", Retry: false },
            "a new target starts with the first token without an inherited retry");
        var safe = new BattlePlan(new Job("farm", Axis: ["1", "R", "2", "E"], Delay: 180),
            Profile("""{"low_hp_switch":true}"""));
        axis = new();
        var saved = two with { First = .2 };
        Check(axis.Next(safe, ready with { First = .2 }, 0)?.Key == "2" &&
            axis.Next(safe, saved, 650)?.Key == "attack" && axis.Next(safe, saved, 830)?.Key == "attack" &&
            axis.Next(safe, saved, 1010)?.Key == "2" && axis.Next(safe, saved, 1660)?.Key == "E",
            "low-health protection survives the next explicit selection and does not redirect its R");
        Check(new BattleSequence().Next(manual, ready with { Second = 0 }, 0)?.Key == "attack" &&
            new BattleSequence().Next(manual, ready with { Second = .2 }, 0)?.Key == "2" &&
            new BattleSequence().Next(new(new Job("farm", Axis: ["4"])), ready, 0)?.Key == "4",
            "skip unavailable members, honor opt-out for living members and preserve the legacy fourth key");

        var opener = new BattlePlan(new Job("farm", Axis: ["Q"], Delay: 180), Profile("""{"ranged_pull_next_char":2}"""));
        axis = new();
        Check(!axis.RequestEntry(opener, two, 0) && !axis.RequestEntry(opener, ready with { Second = 0 }, 0) &&
            axis.RequestEntry(opener, ready, 0) && !axis.FreeToLock(720) &&
            axis.Next(opener, ready, 2000) is { Key: "2", Retry: true } && axis.Next(opener, two, 2650)?.Key == "Q",
            "the opening switch shares the same confirmation and leaves the manual axis intact");
        axis = new();
        Check(axis.RequestEntry(opener, ready, 0) && axis.Next(opener, ready, 2000)?.Key == "2" &&
            axis.Next(opener, ready, 2650)?.Key == "attack" && axis.Next(opener, ready, 2830)?.Key == "attack" &&
            axis.Next(opener, two, 3010)?.Key == "Q", "a late opener can take over without redirecting Q to the puller");
        axis = new();
        Check(axis.RequestEntry(opener, ready, 0) && axis.Next(opener, ready, 2000)?.Key == "2" &&
            axis.Next(opener, ready, 2650)?.Key == "attack" && axis.Next(opener, ready, 2830)?.Key == "attack" &&
            axis.Next(opener, ready, 5650)?.Key == "Q",
            "a failed opener cannot silence an unnumbered rotation indefinitely");
        axis = new();
        Check(!axis.RequestEntry(opener, ready with { Second = 0 }, 0) &&
            axis.Next(opener, ready with { Second = 0 }, 0)?.Key == "Q",
            "an unavailable opener leaves an unnumbered rotation to the active member");
        axis = new();
        var shortAxis = new BattlePlan(new Job("farm", Axis: ["2","E"], Delay: 180));
        Check(axis.Next(shortAxis, ready, 0)?.Key == "2" && axis.Next(shortAxis, ready, 2000)?.Key == "2" &&
            axis.Next(shortAxis, ready, 2650)?.Key == "attack" && axis.Next(shortAxis, ready, 2830)?.Key == "attack" &&
            axis.Next(shortAxis, ready, 3010)?.Key == "attack" && axis.Next(shortAxis, ready, 5500)?.Key == "attack" &&
            axis.Next(shortAxis, ready, 5680)?.Key == "2", "a very short manual loop cannot hammer the failed slot");
        axis = new();
        var rescue = new BattlePlan(new Job("farm", Smart: true), Profile("""{"low_hp_switch":true}"""));
        Check(axis.Next(rescue, critical, 0)?.Key == "2" && axis.Next(rescue, critical, 2000)?.Key == "2" &&
            axis.Next(rescue, critical, 2650)?.Key == "attack" && axis.Next(rescue, critical, 3200)?.Key == "3",
            "a failed switch does not block the remaining healthy substitute");

        var automatic = new BattlePlan(new Job("farm", Axis: ["attack"], Delay: 180),
            Profile("""{"smart_mash_chars":[1],"auto_ult_switch":true,"skill_cooldowns":{"2":{"r":9}}}"""));
        var charged = ready with { UltMask = 2 };
        axis = new();
        Check(axis.Next(automatic, charged, 0)?.Key == "2" &&
            axis.Next(automatic, charged, 650)?.Key == "attack" &&
            axis.Next(automatic, charged, 2000) is { Key: "2", Retry: true } &&
            axis.Next(automatic, charged, 2650)?.Key == "attack" &&
            axis.Next(automatic, charged, 5700)?.Key == "2" && axis.Next(automatic, two, 6350)?.Key == "R",
            "unconfirmed automatic selection does not consume the eight-second ultimate cooldown");
        axis.Restart();
        Check(axis.Next(automatic, charged, 14400)?.Key == "attack" &&
            axis.Next(automatic, charged, 15350)?.Key == "2",
            "manual auto-ultimate honors the casting slot recovery and ignores hidden smart rotation preferences");
        axis = new();
        Check(axis.Next(automatic, charged, 0)?.Key == "2" &&
            axis.Next(automatic, two with { R = false }, 650)?.Key == "attack",
            "a confirmed new member with a dark R cannot cast from a cached background indicator");
        axis = new();
        smart = new(new Job("farm", Smart: true), Profile("""{"smart_mash_main_s":2,"smart_mash_sub_s":1}"""));
        Check(axis.Next(smart, dark, 0)?.Key == "attack" && axis.Next(smart, dark, 2000)?.Key == "2" &&
            axis.Next(smart, ready, 2450) == null && axis.Next(smart, two, 2650)?.Key == "attack" &&
            axis.Next(smart, dark with { Active = 2 }, 3440)?.Key == "attack" &&
            axis.Next(smart, dark with { Active = 2 }, 3650)?.Key == "3",
            "the outgoing skill glow and the switch delay are not part of the arriving member's turn");
        axis = new();
        Check(axis.Next(smart, unknown, 0)?.Key == "attack" && axis.Next(smart, unknown, 600)?.Key == "attack" &&
            axis.Next(smart, ready, 740)?.Key == "attack" && axis.Next(smart, ready, 990)?.Key == "E",
            "an unrecognized party does not assume slot one or accumulate glow time");
        axis = new();
        Check(axis.Next(smart, ready, 0)?.Key == "attack" && axis.Next(smart, ready, 250)?.Key == "E" &&
            axis.Next(smart, ready with { Brightness = 162, CapturedMs = 509 }, 530) == null &&
            axis.Next(smart, ready with { Brightness = 162 }, 540)?.Key == "attack",
            "an 18-point drop at the 260 ms check releases a basic attack without waiting for the retry");
        axis = new();
        Check(axis.Next(smart, ready, 0)?.Key == "attack" && axis.Next(smart, ready, 250)?.Key == "E" &&
            axis.Next(smart, ready, 510) == null && axis.Next(smart, ready, 799) == null &&
            axis.Next(smart, ready, 800) is { Key: "E", Retry: true } &&
            axis.Next(smart, ready, 940)?.Key == "attack", "a still-lit E waits for 550 ms and retries once");
        foreach (string key in new[] { "Q", "E", "R" })
        {
            int recheck = key == "R" ? 260 : 180;
            var one = new BattlePlan(new Job("farm", Axis: [key,"F"], Delay: 180));
            axis = new();
            Check(axis.Next(one, ready, 0)?.Key == key && axis.Next(one, ready, recheck - 1) == null &&
                axis.Next(one, ready, recheck) is { Retry:true } repeat && repeat.Key == key &&
                axis.Next(one, ready, recheck + 650)?.Key == "F", "bounded manual retry for " + key);
            axis = new();
            Check(axis.Next(one, ready, 0)?.Key == key && axis.Next(one, two, 650)?.Key == "F",
                "never replay a pending " + key + " on a different member");
        }
        var cinematic = new BattlePlan(new Job("farm", Axis: ["R","E"], Delay: 180));
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && axis.AwaitingHud(400, 400) &&
            !axis.ConfirmHud(true, 700) && !axis.ConfirmHud(true, 700) &&
            !axis.ConfirmHud(false, 740) && axis.AwaitingHud(740, 740) &&
            !axis.ConfirmHud(true, 2100) && axis.ConfirmHud(true, 2140) && axis.HudVisible(2140, 2140),
            "R ignores isolated flashes and duplicate captures before HUD recovery");
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && axis.AwaitingHud(600, 600) &&
            axis.AwaitingHud(6000, 6000) && axis.HudVisible(6030, 6030) && !axis.HudVisible(6031, 6031) &&
            axis.Next(cinematic, two, 6032) == null && axis.Next(cinematic, two, 6379) == null &&
            axis.Next(cinematic, two, 6380)?.Key == "E",
            "R animation time starts on disappearance and returning HUD guards the next E across a slot change");
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && axis.AwaitingHud(747, 747) &&
            axis.AwaitingHud(2515, 2515) && axis.HudVisible(3100, 3200) &&
            axis.Next(cinematic, ready, 3549)?.Key == "attack" &&
            axis.Next(cinematic, ready, 4999) == null && axis.Next(cinematic, ready, 5000)?.Key == "E",
            "A1 late R disappearance survives the former obstruction timeout and resumes the same axis");
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && !axis.HudVisible(1050, 1250) &&
            axis.AwaitingHud(1200, 1400) && axis.AwaitingHud(6500, 6700) && !axis.AwaitingHud(6500, 6701),
            "late analysis uses capture for the onset and a fixed expiry even on a repeated observation");
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && !axis.AwaitingHud(1201, 1300),
            "late unrelated obstruction cannot start an ultimate animation");
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && axis.AwaitingHud(150, 150) && !axis.AwaitingHud(5651, 5651),
            "a prolonged hidden HUD cannot renew the animation window");
        axis = new();
        Check(axis.Next(cinematic, ready, 0)?.Key == "R" && axis.Next(cinematic, ready with { R = false }, 650)?.Key == "attack" &&
            axis.Next(cinematic, ready with { R = false }, 5000)?.Key == "E",
            "a visible manual rotation fills R recovery with attacks and keeps E queued");
    }
}
