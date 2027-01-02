namespace Apap.Core;

// Owned by one map job for the duration of its own round loop. The original
// queue, saved workflow and protected discoveries never contain these counts.
public sealed class LineFaults
{
    public const int Limit = 3;
    private readonly Dictionary<string, int> _streaks = new(StringComparer.Ordinal);
    private long _lastSkippedRun = -1;
    public bool IgnoreErrors { get; init; }
    public bool Unresolved => !IgnoreErrors && _streaks.Count != 0;
    public bool Excluded(string id) => !IgnoreErrors && _streaks.GetValueOrDefault(id) >= Limit;
    public bool ContinueAfterPartial(long? run) => IgnoreErrors || _lastSkippedRun == run;
    public int Skip(string id, long run)
    {
        _lastSkippedRun = run;
        return _streaks[id] = _streaks.GetValueOrDefault(id) + 1;
    }
    public void Succeeded(string id) => _streaks.Remove(id);
}

public sealed record ProductionOrder(int Recipe, int Quantity, bool High = false);
public sealed record SeedOptions(bool Buy = true, bool Add = true, bool High = false, int IntervalMinutes = 120);
public sealed record HomeOptions(string[] Modules, bool Harvest, bool Repeat,
    ProductionOrder[] Craft, ProductionOrder[] Cook, ProductionOrder[] Smelt, ProductionOrder[] Textile,
    string[]? RepeatModules = null, SeedOptions? Seed = null)
{
    // Older hub drafts only had the shared switch.
    public bool Repeats(string module) => Modules.Contains(module) && (RepeatModules?.Contains(module) ?? Repeat) &&
        (module != "seed" || Seed?.Add == true);
}
public sealed record PartySlots(int? Pull = null, int? Entry = null, int? Main = null);
public sealed record FarmAxis(bool Smart, string[]? Axis = null, int Delay = 140,
    System.Text.Json.Nodes.JsonObject? Rotation = null);

public sealed record FarmOverrides(bool? Smart = null, string[]? Axis = null, int Delay = 140,
    System.Text.Json.Nodes.JsonObject? Rotation = null, bool? ShinyAxis = null,
    bool? Scan = null, double RefreshSeconds = 15, int? DeathRetryCount = null,
    bool? PatrolLanding = null, bool? RequireWorld = null, bool? PauseOnFind = null, double? MinimapScore = null, string? BossVisit = null, int? StationSeconds = null,
    string? FindAction = null, bool? FullSearch = null, bool? VerifyTeam = null, bool? IgnoreErrors = null,
    FarmAxis? BossAxis = null, bool PreferRouteAxis = false);

public sealed record CommunityBinding(string Source, string Id, string Version, string Digest, string Plan, string Grant);

public sealed record DuelOptions(bool Fill = false, bool Replace = true, bool Claim = false, int LossLimit = 2);

public sealed record Job(string Plugin, string RouteId = "", int Rounds = 1, bool Resume = false, string Category = "",
    int Recipe = 0, int Quantity = 1, int[]? Recipes = null, bool PreferHighQuality = false, bool Loop = false, int IntervalSec = 0,
    bool Rescan = false, int FightSeconds = 90, string[]? Axis = null, int Delay = 300,
    int Cooldown = 5, int Dwell = 0,
    bool Smart = false, int Soft = 0, bool Collect = true, int DeathRetryCount = 0,
    ProductionOrder[]? Orders = null, bool AutoVisit = false, string[]? Lines = null, bool MillUntilEmpty = false,
    PartySlots? Party = null, FarmOverrides? FarmSettings = null, string[]? Targets = null, HomeOptions? Home = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int Building { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int[]? VisitNests { get; init; }

    // The playlist copied into this step, independent of the plugin and the current subscription.
    public PackVersion? SourcePack { get; init; }
    public DuelOptions? Duel { get; init; }
    public CommunityBinding? Community { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReadOnly { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public JobPlan? Plan { get; init; }

    // Keep route failures on this step through workflow binding and retries, not on a shared route ID.
    [System.Text.Json.Serialization.JsonIgnore]
    public DataError? StartError { get; init; }

    // Some activities derive their targets from the preceding job's journal entries.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ReadsJournal { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public LineFaults? Faults { get; private init; }

    public Job ForRounds() => Lines is { Length: > 0 } && Rounds is 0 or > 1
        ? this with { Faults = new() { IgnoreErrors = FarmSettings?.IgnoreErrors == true } } : this;

    public bool AllLinesHeld(IReadOnlySet<string> held) =>
        Lines is { Length: > 0 } && Lines.All(id => Faults?.Excluded(id) == true ||
            FarmSettings?.FindAction != "off" && held.Contains(id));

    // Keep a partial map in the rotation; the journal still records the missed lines.
    public bool EndsWorkflowStep(string result, bool exhausted, long? run = null) => result switch
    {
        "task.partial" when Faults?.ContinueAfterPartial(run) == true => false,
        "task.partial" => Rounds != 0 || Lines == null,
        "task.failed" or "task.unavailable" => exhausted,
        _ => false
    };

    public bool SkipCompleted(IReadOnlyDictionary<string, bool>? results) =>
        Resume && Plan?.ResumeByRoute == true && results?.GetValueOrDefault(RouteId) == true;
}

public sealed record PluginSpec(string Id, string NameKey, string Version, string[] Fields, params OutputField[] Extra)
{
    public bool AllowsBindings { get; init; } = true;
    public OutputField[] Outputs => [.. OutputField.Common, .. Extra];
}
