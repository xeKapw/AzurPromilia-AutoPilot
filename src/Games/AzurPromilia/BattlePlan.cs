using System.Globalization;
using System.Text.Json.Nodes;
using Apap.Core;

namespace Apap.Games.AzurPromilia;

[Flags]
public enum RingAction { Off = 0, Red = 1, Gold = 2, Strip = 4, All = Red | Gold | Strip }

// Only the known battle fields affect play. Other v92 metadata stays on the route.
public sealed class BattlePlan
{
    public bool Smart { get; }
    public string[] Axis { get; }
    public int Delay { get; }
    public int Hold { get; }
    public int[] Slots { get; }
    public int Main { get; }
    // Smart rotation slots are the combat roster. Pull/entry and low-HP substitutes do not join it.
    public int CombatMask { get; }
    public int MainMask { get; }
    public int MainMs { get; }
    public int SubMs { get; }
    public int ComboSlot { get; }
    public string[] Combo { get; }
    public int AfterR { get; }
    public int AfterE { get; }
    public bool LowHp { get; }
    public bool UltSwitch { get; }
    public bool AutoBreak { get; }
    public int PullSlot { get; }
    public int AfterPull { get; }
    public RingAction Defense { get; }
    private readonly int _fightMs, _bossFightMs;
    public int FightLimitMs(bool boundBoss) => boundBoss ? _bossFightMs : _fightMs;
    private readonly HashSet<string> _disabled = [];
    private readonly Dictionary<(int Slot, string Skill), int> _recovery = [];

    public bool Enabled(string key) => !_disabled.Contains(key);
    private string Source { get; init; } = "shared";
    internal string OutputSummary => (Smart ? $"smart slots={string.Join(',', Slots)} main={Main}"
        : $"axis steps={Axis.Length}") + $" delay={Delay}ms pull={PullSlot} source={Source}";
    internal static int DefaultRecoveryMs(string key) => key switch { "E" => 2000, "R" => 5000, _ => 0 };
    public int RecoveryMs(int slot, string key) => _recovery.GetValueOrDefault((slot, key), DefaultRecoveryMs(key));

    private static readonly string[] OutputFields = ["use_q", "use_e", "use_r", "auto_ult_switch", "low_hp_switch",
        "auto_f_break", "lmb_hold_s", "skill_cooldowns", "smart_mash_chars", "smart_mash_main_char",
        "smart_mash_main_s", "smart_mash_sub_s", "smart_mash_combo_char", "smart_mash_combo",
        "smart_mash_r_after_s", "smart_mash_e_after_s", "ranged_pull_char", "ranged_pull_next_char", "dodge_ring", "ring_action",
        "boss_gold", "boss_red", "boss_strip"];
    private static readonly string[] Fields = [.. OutputFields, "target_species"];

    public static bool Valid(FarmOverrides? settings) => settings == null ||
        settings.FindAction is null or "skip" or "off" or "pause" &&
        settings.BossVisit is null or "routeVisit" or "oneVisit" or "dailyVisit" &&
        settings.StationSeconds is null or >= 30 and <= 86400 &&
        settings.DeathRetryCount is null or >= 0 and <= 2 && settings.MinimapScore is null or >= 0 and <= 1 &&
        ValidAxis(settings.Axis, settings.Delay, settings.Rotation) &&
        (settings.BossAxis is not { } boss || settings.Smart.HasValue && ValidAxis(boss.Axis, boss.Delay, boss.Rotation));

    private static bool ValidAxis(string[]? axis, int delay, JsonObject? rotation) =>
        delay is >= 40 and <= 5000 && (axis == null || BattleSequence.Valid(axis)) &&
        (rotation == null || rotation.All(pair => OutputFields.Contains(pair.Key) &&
            (!pair.Key.StartsWith("boss_", StringComparison.Ordinal) || pair.Value is JsonValue flag && flag.TryGetValue<bool>(out _))) &&
            rotation["ring_action"]?.ToString() is null or "off" or "guard" or "dodge");

    // Check before Apply creates a fallback. A manual preset without steps has no authored output.
    internal static bool HasRouteAxis(Route route) =>
        (route.Purpose != RoutePurpose.FarmShiny || route.SpatialVersion == 1) &&
        route.FarmOptions is { Smart: true } or { Axis.Length: > 0 };

    // Build a private execution copy. The same route can also appear in another job without overrides.
    public static Route Apply(Route route, FarmOverrides? settings)
    {
        if (settings == null) return route;
        route = route with { FindAction = settings.FindAction ?? (settings.PauseOnFind switch
        {
            true => "pause", false => "skip", null => route.FindAction
        }) };
        if (route.Purpose == RoutePurpose.FarmShiny) return route;
        if (settings.BossVisit is "dailyVisit" or "oneVisit")
        {
            bool daily = settings.BossVisit == "dailyVisit";
            route = route with { Points = [.. route.Points.Select(p => p.Station is { Mode: not "normal" } area
                ? p with { Station = area with { BossCampKills = daily ? 5 : 1, BossDailyLimit = 5, BossRespawnS = 60 } }
                : p)] };
        }
        bool authored = settings.PreferRouteAxis && HasRouteAxis(route);
        var preset = route.FarmOptions ?? new FarmPreset(true, null, 140, 0, 1);
        var rotation = preset.Rotation?.DeepClone().AsObject() ?? new JsonObject();
        if (!authored && settings.Smart is { } smart)
        {
            var profile = route.V92Profile?.DeepClone().AsObject();
            foreach (var key in OutputFields)
            {
                profile?.Remove(key);
                if (settings.Rotation?[key] is { } value) rotation[key] = value.DeepClone();
                else rotation.Remove(key);
            }
            preset = preset with { Smart = smart, Axis = settings.Axis, Delay = settings.Delay };
            route = route with { V92Profile = profile };
        }
        return route with { UseRouteAxis = authored, BossAxis = authored ? null : settings.BossAxis, FarmOptions = preset with {
            Rotation = rotation, ShinyAxis = settings.ShinyAxis ?? preset.ShinyAxis,
            PatrolLanding = settings.PatrolLanding ?? preset.PatrolLanding,
            DeathRetryCount = settings.DeathRetryCount ?? preset.DeathRetryCount,
            RequireWorld = settings.RequireWorld ?? preset.RequireWorld,
            PauseOnFind = settings.PauseOnFind ?? preset.PauseOnFind,
            MinimapScore = settings.MinimapScore ?? preset.MinimapScore } };
    }

    public static JsonObject Extract(JsonObject profile)
    {
        var settings = new JsonObject();
        foreach (string field in Fields)
            if (profile[field] is { } node) settings[field] = node.DeepClone();
        return settings;
    }

    private static int Seconds(JsonNode? node, int fallback, int min, int max)
    {
        if (node is not JsonValue v || !double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture,
            out double n) || !double.IsFinite(n)) return fallback;
        return (int)Math.Clamp(Math.Round(n * 1000), min, max);
    }

    private static int Slot(JsonNode? node) => node?.ToString() switch { "1" => 1, "2" => 2, "3" => 3, _ => 0 };

    // The caller supplies an execution copy from Apply. Standalone jobs can still carry
    // their own axis, so resolve both the key sequence and its rotation together here.
    internal static BattlePlan ForStation(Job job, Route route, bool boss)
    {
        bool mixed = route.Purpose == RoutePurpose.Mixed;
        if (boss && route.BossAxis is { } axis)
            return new(job with { Party = null, FarmSettings = new(axis.Smart, axis.Axis, axis.Delay) },
                null, mixed, axis.Rotation) { Source = "boss" };
        if (route.UseRouteAxis && route.FarmOptions is { } preset)
            return new(job with { Party = null, FarmSettings = new(preset.Smart, preset.Axis, Math.Clamp(preset.Delay, 40, 5000)) },
                route.V92Profile, mixed, preset.Rotation) { Source = "route" };
        return new(job, route.V92Profile, mixed, route.FarmOptions?.Rotation);
    }

    internal static BattlePlan? ShinyOutput(Route route, bool boss = false) =>
        route.Purpose == RoutePurpose.Mixed && route.FarmOptions is { ShinyAxis: true }
            ? ForStation(MixedRoute.NormalBattle(route), route, boss) : null;

    internal static PartySlots? LineParty(Route route)
    {
        if (route.Purpose != RoutePurpose.Mixed || !route.Points.Any(p => p.Station?.Combat == "normal")) return null;
        bool mobs = route.Points.Any(p => p.Station is { Combat: "normal", Mode: not "boss" });
        int Read(string key) => Slot(route.FarmOptions?.Rotation?[key] ?? route.V92Profile?[key]);
        return new(mobs ? Read("ranged_pull_char") : null, mobs ? Read("ranged_pull_next_char") : null,
            route.FarmOptions?.Smart == false ? null : Math.Max(1, Read("smart_mash_main_char")));
    }

    public BattlePlan(Job job, JsonObject? profile = null, bool mixed = false, JsonObject? overrides = null)
    {
        JsonNode? Field(string key) => overrides?[key] ?? profile?[key];
        bool Flag(string key, bool fallback = true) =>
            Field(key) is JsonValue value && value.TryGetValue<bool>(out var enabled) ? enabled : fallback;
        var party = mixed ? job.Party : null;

        // A mixed line borrows a default job. Standalone jobs have a user-selected limit.
        _fightMs = job.FightSeconds * 1000;
        _bossFightMs = mixed ? Math.Max(_fightMs, 300_000) : _fightMs;
        Smart = job.FarmSettings?.Smart ?? job.Smart;
        Axis = (job.FarmSettings?.Smart != null ? job.FarmSettings.Axis : job.Axis) ?? ["attack"];
        Delay = job.FarmSettings is { Smart: not null } shared ? shared.Delay : mixed ? Math.Clamp(job.Delay, 40, 5000) : Smart ? 140 : job.Delay;
        // InputLoop owns the two second safety limit, including when capture stalls.
        Hold = Seconds(Field("lmb_hold_s"), 650, 150, 2000);
        Slots = Field("smart_mash_chars") is JsonArray chars
            ? [.. chars.Select(Slot).Where(n => n > 0).Distinct().DefaultIfEmpty(1)] : [1, 2, 3];
        Main = party?.Main ?? Math.Max(1, Slot(Field("smart_mash_main_char")));
        if (Smart && party?.Main != null && !Slots.Contains(Main)) Slots = [Main, .. Slots];
        CombatMask = Smart ? Slots.Aggregate(0, (mask, slot) => mask | (1 << (slot - 1))) : 7;
        MainMask = Smart && (Field("smart_mash_main_char") != null || party?.Main != null)
            ? CombatMask & (1 << (Main - 1)) : 0;
        MainMs = Seconds(Field("smart_mash_main_s"), 24000, 2000, 600000);
        SubMs = Seconds(Field("smart_mash_sub_s"), 6000, 1000, 600000);
        ComboSlot = Slot(Field("smart_mash_combo_char"));
        Combo = Field("smart_mash_combo") is JsonArray combo
            ? [.. combo.OfType<JsonValue>().Select(v => BattleSequence.Normalize(v.ToString()))
                .Where(s => s is "attack" or "hold" || BattleSequence.WaitMs(s) > 0).Take(24)] : [];
        AfterR = Seconds(Field("smart_mash_r_after_s"), 4500, 0, 10000);
        AfterE = Seconds(Field("smart_mash_e_after_s"), 2500, 0, 10000);
        LowHp = Flag("low_hp_switch", false);
        UltSwitch = Flag("auto_ult_switch", false) && Flag("use_r");
        AutoBreak = Flag("auto_f_break");
        PullSlot = party?.Pull ?? Slot(Field("ranged_pull_char"));
        AfterPull = party?.Entry ?? Slot(Field("ranged_pull_next_char"));
        bool enabled = Field("ring_action")?.ToString() switch
        {
            "guard" or "dodge" => true,
            null => Flag("dodge_ring", false),
            _ => false
        };
        Defense = (Flag("boss_gold", enabled) ? RingAction.Gold : 0) |
            (Flag("boss_red", enabled) ? RingAction.Red : 0) |
            (Flag("boss_strip", enabled) ? RingAction.Strip : 0);
        // Keep the persisted field name for existing profiles. Readiness always comes from the HUD.
        var recovery = Field("skill_cooldowns") as JsonObject;
        foreach (var skill in new[] { "Q", "E", "R" })
        {
            string key = skill.ToLowerInvariant();
            if (!Flag("use_" + key)) _disabled.Add(skill);
            if (skill == "Q") continue;
            for (int slot = 1; slot <= 3; slot++)
                if (recovery?[slot.ToString(CultureInfo.InvariantCulture)] is JsonObject row && row[key] is { } value)
                    _recovery[(slot, skill)] = Seconds(value, DefaultRecoveryMs(skill), 0, 10000);
        }
    }
}
