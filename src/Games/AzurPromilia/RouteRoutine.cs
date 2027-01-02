using Apap.Core;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Apap.Games.AzurPromilia.CommunityProgram;

namespace Apap.Games.AzurPromilia;

// A bounded decision table. Only the caller can supply observations and perform an action.
// Matching rows are tried in order, so a primitive may decline when its safety checks fail.
public sealed class RouteRoutine
{
    private static readonly Dictionary<string, (string[] Facts, string[] Actions)> Events = new()
    {
        ["order"] = ([], ["nearest","catalog"]),
        ["travel"] = (["near","sameArea"], ["link","teleport"]),
        ["blocked"] = (["connected","retried","launch"], ["reposition","rescue","review","stop"]),
        ["hover"] = (["front","last","probed","mountedOnly","other","shifted","persistent","misaligned","box"], ["orient","probe","scan","land","review","descend","finish"]),
        ["ground"] = (["front","last","probed","stepped","other"], ["probe","scan","step","finish"]),
        ["enemy"] = (["mimic","newBar","blind"], ["fight","review","ignore"]),
        ["attack"] = (["offCenter","skillReady","ultimateReady"], ["turn","ultimate","skill","attack"]),
        ["lost"] = (["quiet","prompt","combat","attacked","expired"], ["pickup","search","wait","review"]),
        ["after"] = (["confirmed","battle","empty","review"], ["continue","clearLaunch","teleport"]),
        ["journal"] = (["detected","battle","empty"], ["empty","review","unconfirmed"]),
    };
    private static readonly Dictionary<string, (int Min, int Max)> Limits = new()
    {
        ["linkExtraM"] = (0, 600),
        ["hoverCm"] = (10, 150),
        ["probeMs"] = (750, 2200),
        ["rewardMs"] = (3000, 12000),
        ["lostMs"] = (1500, 10000),
        ["battleMs"] = (10000, 45000),
        ["skillMs"] = (4000, 15000),
        ["maxPress"] = (1, 5),
        ["maxMoves"] = (1, 9),
        ["heightWeight"] = (0, 200),
    };

    private static readonly string[] FlowFacts = ["flying","ground","near","reachable","tooClose","far","stalled","probed","other","mountedOnly","deepened","stepped","front","last","drift","corrected","rescued","offPad","heightGap"];
    private static readonly string[] FlowActions = ["lower","face","move","nudge","sidestep","restart","reacquire","deepen","search","review","align","measure","descend","lift","orient"];
    private static readonly Dictionary<string, (int Min, int Max)> Tuning = new()
    {
        ["reachCm"] = (140, 240),
        ["probeDepthCm"] = (50, 500),
        ["maxCorrections"] = (0, 2),
        ["reacquireCm"] = (350, 1200),
        ["landingMoves"] = (1, 5),
        ["landingExtraMoves"] = (0, 3),
        ["landingMarginCm"] = (50, 75),
        ["canopyGapCm"] = (0, 60),
        ["brakeLeadCm"] = (0, 100),
        ["fixSpreadCm"] = (20, 45),
        ["approachMs"] = (8000, 35000),
        ["movePercent"] = (40, 90),
        ["settleMs"] = (180, 600),
        ["ultimateMs"] = (8000, 30000),
        ["faceRetryMs"] = (60, 120),
        ["turnBudgetMs"] = (250, 1200),
        ["chestScorePct"] = (45, 95),
    };

    private sealed record Rule(string Action, string[] Yes, string[] No, string? Next)
    {
        public bool Matches(string[] facts) => Yes.All(facts.Contains) && !No.Any(facts.Contains);
    }
    private readonly Dictionary<string, Rule[]> rules = [];
    private readonly Dictionary<string, int> values = [];
    public int Get(string key, int fallback) => values.GetValueOrDefault(key, fallback);
    public JsonElement? Ui { get; }
    public JsonElement? Screen { get; }
    public bool DirectFacing { get; }
    public bool DirectDescent { get; }
    public bool VerifyDeparture { get; }
    private readonly Dictionary<string, Rule[]>? flow;
    public string[] Controls { get; }
    public string[] Retry { get; }
    public string[] Priority { get; }
    public sealed record Approach((int East, int North)[] Via, int ExtraM, int EntryM);
    private readonly Dictionary<string, Approach> approaches = [];
    public Approach? ApproachFrom(string? from, string to) =>
        from == null || approaches.Count == 0 ? null : approaches.GetValueOrDefault($"{from}>{to}");

    private void ReadApproaches(JsonElement routes)
    {
        Require(routes.GetPropertyCount() is >= 1 and <= 64);
        foreach (var item in routes.EnumerateObject())
        {
            Require(Regex.IsMatch(item.Name, @"^(?:chest-[0-9]{1,4}-[0-9]{1,9}|tp-[a-z0-9-]{1,20})>chest-[0-9]{1,4}-[0-9]{1,9}\z"));
            var route = item.Value;
            CommunityArchive.Exact(route, "via", "extraM", "entryM");
            int extra = route.GetProperty("extraM").GetInt32(), entry = route.GetProperty("entryM").GetInt32();
            var via = route.GetProperty("via");
            Require(extra is >= 0 and <= 30 && entry is >= 0 and <= 8 && via.GetArrayLength() is >= 1 and <= 5);
            var points = via.EnumerateArray().Select(point =>
            {
                CommunityArchive.Exact(point, "east", "north");
                int east = point.GetProperty("east").GetInt32(), north = point.GetProperty("north").GetInt32();
                Require(east is >= -200 and <= 200 && north is >= -200 and <= 200);
                return (east, north);
            }).ToArray();
            approaches.Add(item.Name, new(points, extra, entry));
        }
    }
    // Skip object inference when no rule depends on it and an isolated
    // object detection would be ignored, regardless of the kind of F press.
    public bool UsesMimicModel => rules["enemy"].Any(r => r.Yes.Contains("mimic") || r.No.Contains("mimic")) ||
        Decide("enemy", "mimic") != "ignore" || Decide("enemy", "mimic", "blind") != "ignore";

    public RouteRoutine(JsonElement routine)
    {
        string[] fields = ["version", "events", "limits", "controls", "retry", "priority"];
        bool hasUi = routine.TryGetProperty("ui", out var ui);
        var keys = fields.ToList();
        if (hasUi) keys.Add("ui");
        if (routine.TryGetProperty("screen", out var screen))
        {
            keys.Add("screen");
            CommunityDashboard.ValidateScreen(screen);
            Screen = screen.Clone();
        }
        if (routine.TryGetProperty("flow", out var graph))
        {
            keys.Add("flow");
            flow = ReadFlow(graph);
        }
        if (routine.TryGetProperty("tuning", out var tuning))
        {
            keys.Add("tuning");
            foreach (var item in tuning.EnumerateObject())
            {
                int number = item.Value.GetInt32();
                Require(Tuning.TryGetValue(item.Name, out var range) && number >= range.Min && number <= range.Max);
                values.Add(item.Name, number);
            }
        }
        DirectFacing = Get("turnBudgetMs", 0) > 0 &&
            flow?.Values.Any(rows => rows.Any(row => row.Action == "orient")) == true;
        // A direct approach without a hover step uses the item's absolute Z.
        DirectDescent = DirectFacing && flow!["start"].Any(row => row.Action == "descend") &&
            !flow["start"].Any(row => row.Action == "lower");
        VerifyDeparture = DirectDescent && flow!.Values.Any(rows => rows.Any(row => row.Action == "measure"));
        if (routine.TryGetProperty("approaches", out var routes))
        {
            keys.Add("approaches");
            ReadApproaches(routes);
        }
        CommunityArchive.Exact(routine, [.. keys]);
        if (hasUi)
        {
            CommunityArchive.Exact(ui, "mapOrder", "header", "details", "arrows");
            Require(List(ui.GetProperty("mapOrder"), 2).All(x => x is "sprout-valley" or "felis"));
            var header = List(ui.GetProperty("header"), 3);
            Require(header.Length == 3 && header.All(x => x is "maps" or "tabs" or "controls"));
            Require(List(ui.GetProperty("details"), 3).All(x => x is "identity" or "coordinates" or "segment"));
            Require(ui.GetProperty("arrows").GetString() is "current" or "off");
            Ui = ui.Clone();
        }
        Require(routine.GetProperty("version").GetInt32() == 1);
        var events = routine.GetProperty("events");
        var limits = routine.GetProperty("limits");
        CommunityArchive.Exact(events, [.. Events.Keys]);
        CommunityArchive.Exact(limits, [.. Limits.Keys]);
        foreach (var (key, (min, max)) in Limits)
        {
            int value = limits.GetProperty(key).GetInt32();
            Require(value >= min && value <= max);
            values.Add(key, value);
        }
        foreach (var (key, (facts, actions)) in Events)
            rules[key] = ReadRows(List(events.GetProperty(key), 12), facts, actions);
        Controls = List(routine.GetProperty("controls"), 4);
        Require(Controls.All(x => x is "all" or "clear" or "continue" or "retry"));
        Retry = List(routine.GetProperty("retry"), 3);
        Require(Retry.All(x => x is "unopened" or "review" or "empty"));
        var priority = routine.GetProperty("priority");
        Priority = priority.GetArrayLength() == 0 ? [] : List(priority, 100);
        Require(Priority.All(x => x.Length <= 32 && x.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')));
    }

    private static Rule[] ReadRows(string[] rows, string[] facts, string[] actions, string[]? states = null)
    {
        Require(!rows[^1].Contains(':'));
        return rows.Select(row =>
        {
            var halves = row.Split(':');
            var target = halves[^1].Split('@');
            Require(halves.Length <= 2 && actions.Contains(target[0]) &&
                (target.Length == 1 || target.Length == 2 && states?.Contains(target[1]) == true));
            string[] terms = halves.Length == 1 ? [] : halves[0].Split('+');
            string[] names = terms.Select(t => t.StartsWith('!') ? t[1..] : t).ToArray();
            Require(names.All(facts.Contains) && names.Distinct().Count() == names.Length);
            return new Rule(target[0], [.. terms.Where(t => !t.StartsWith('!'))],
                [.. terms.Where(t => t.StartsWith('!')).Select(t => t[1..])], target.ElementAtOrDefault(1));
        }).ToArray();
    }

    private static Dictionary<string, Rule[]> ReadFlow(JsonElement graph)
    {
        Require(graph.GetPropertyCount() is >= 1 and <= 16);
        var names = graph.EnumerateObject().Select(p => p.Name).ToArray();
        Require(names.Contains("start") && names.All(n => Regex.IsMatch(n, @"^[a-z][a-zA-Z0-9_]{0,23}\z") &&
            n is not ("constructor" or "prototype")));
        var parsed = graph.EnumerateObject().ToDictionary(p => p.Name,
            p => ReadRows(List(p.Value, 16), FlowFacts, FlowActions, names));
        HashSet<string> reached = [];
        void Visit(string key)
        {
            if (!reached.Add(key)) return;
            foreach (var rule in parsed[key]) if (rule.Next != null) Visit(rule.Next);
        }
        Visit("start");
        Require(reached.Count == names.Length);
        return parsed;
    }

    // Compatibility for packages that predate author-defined approach states.
    private static readonly Dictionary<string, Rule[]> DefaultFlow = ReadFlow(JsonSerializer.SerializeToElement(
        new Dictionary<string, string[]> {
            ["start"] = ["flying+near:lower","face","move","far:sidestep","nudge","!reachable:reacquire",
                "!reachable:review","flying:lower","search@scan"],
            ["scan"] = ["drift:restart@start","drift:reacquire@start","drift:review","probed:deepen","search"]
        }));

    // No transitions are executed here. The host advances only after accepting one action on a fresh frame.
    public static IEnumerable<(string Action, string Next)> Steps(RouteRoutine? routine, string state, params string[] facts)
    {
        foreach (var rule in (routine?.flow ?? DefaultFlow)[state])
            if (rule.Matches(facts)) yield return (rule.Action, rule.Next ?? state);
    }

    public IEnumerable<string> Choices(string key, params string[] facts)
    {
        foreach (var rule in rules[key])
            if (rule.Matches(facts)) yield return rule.Action;
    }

    public string Decide(string key, params string[] facts) => Choices(key, facts).First();
}
