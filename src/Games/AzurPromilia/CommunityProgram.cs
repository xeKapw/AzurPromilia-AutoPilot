using System.Text.Json;
using System.Text.RegularExpressions;
using Apap.Core;
using static Apap.Core.CommunityArchive;

namespace Apap.Games.AzurPromilia;

// A manual program can request one built-in job. Only the host can start it after confirmation.
public sealed record CommunityProgram(string[] Capabilities, Dictionary<string, JsonElement> Actions,
    JsonElement? View, bool Presets = false, int SchemaVersion = 1, JsonElement[]? Plans = null, string? Workspace = null)
{
    public RouteRoutine? Routine { get; init; }

    internal static void Require(bool valid, string reason = "community.schema")
    {
        if (!valid) throw new DataError(reason);
    }

    private static IEnumerable<(string, JsonElement)> Fields(JsonElement obj, int limit)
    {
        Require(obj.GetPropertyCount() <= limit);
        foreach (var item in obj.EnumerateObject())
        {
            Require(item.Name is not ("constructor" or "prototype") &&
                Regex.IsMatch(item.Name, @"^[a-zA-Z][a-zA-Z0-9_]{0,31}\z"));
            yield return (item.Name, item.Value);
        }
    }

    internal static string[] List(JsonElement value, int limit)
    {
        Require(value.GetArrayLength() > 0 && value.GetArrayLength() <= limit);
        var items = value.EnumerateArray().Select(i => i.GetString()!).ToArray();
        Require(items.All(i => Label(i)) && items.Distinct().Count() == items.Length);
        return items;
    }

    private static JsonElement[] ParsePlans(JsonElement items, HashSet<string> required)
    {
        Require(items.GetArrayLength() is >= 1 and <= 8);
        required.Add("workflow.add");
        var ids = new HashSet<string>();
        foreach (var plan in items.EnumerateArray())
        {
            Require(plan.GetProperty("id").GetString() is { } id &&
                Regex.IsMatch(id, @"^[a-z][a-z0-9_]{0,31}\z") && ids.Add(id));
            Require(Label(plan.GetProperty("label").GetString()));
            var op = plan.GetProperty("op").GetString();
            switch (op)
            {
                case "task.daily":
                case "task.mail":
                    Exact(plan, "id", "label", "op");
                    break;
                case "task.patrol":
                    Exact(plan, "id", "label", "op", "routeId", "mapId");
                    Require(plan.GetProperty("mapId").GetString() is "sprout-valley" or "felis");
                    Require(plan.GetProperty("routeId").GetString() is { } route &&
                        Regex.IsMatch(route, @"^builtin-[a-f0-9]{12}\z"));
                    break;
                case "task.home":
                    string[] fields = ["id", "label", "op", "module", "revisit"];
                    var module = plan.GetProperty("module").GetString();
                    if (module == "mill")
                    {
                        Exact(plan, [.. fields, "recipe", "quantity"]);
                        Require(plan.GetProperty("recipe").GetInt32() is >= 0 and <= 6 &&
                            plan.GetProperty("quantity").GetInt32() is >= 1 and <= 99);
                    }
                    else
                    {
                        Require(module == "hatch");
                        Exact(plan, fields);
                    }
                    if (plan.GetProperty("revisit").GetBoolean()) required.Add("home.revisit");
                    break;
                default: throw new DataError("community.schema");
            }
            required.Add(op);
        }
        return [.. items.EnumerateArray()];
    }

    public static CommunityProgram Parse(JsonElement p)
    {
        try
        {
            int schemaVersion = p.GetProperty("schemaVersion").GetInt32();
            Require(schemaVersion is 1 or 2);
            var permissions = p.GetProperty("capabilities");
            var caps = permissions.GetArrayLength() == 0 ? Array.Empty<string>() : List(permissions, 16);
            var required = new HashSet<string>();
            var keys = new List<string> { "schemaVersion", "capabilities" };
            bool presets = p.TryGetProperty("presets", out var option);
            var actions = new Dictionary<string, JsonElement>();
            JsonElement[]? plans = null;
            if (p.TryGetProperty("plans", out var items))
            {
                Require(schemaVersion == 2);
                keys.Add("plans");
                plans = ParsePlans(items, required);
            }
            if (p.TryGetProperty("view", out var view))
            {
                keys.Add("view");
                required.Add("state.write");
                var source = view.GetProperty("source").GetString();
                if (source == "dashboard" && schemaVersion == 2)
                    CommunityDashboard.Validate(view, required);
                else if (source == "codex")
                {
                    required.Add("codex.read");
                    Exact(view, "source", "filters", "sort");
                    Require(List(view.GetProperty("filters"), 7).All(f => f is "unowned" or "owned" or "unreached"
                        or "needStarBond" or "variant" or "normal" or "watched"));
                    Require(view.GetProperty("sort").GetString() is "id" or "name" or "missing");
                }
                else
                {
                    Exact(view, "source", "groups", "slots", "choices");
                    Require(source == "draft" && view.GetProperty("slots").GetInt32() is >= 1 and <= 4);
                    List(view.GetProperty("groups"), 16);
                    List(view.GetProperty("choices"), 32);
                }
            }
            if (p.TryGetProperty("actions", out var all))
            {
                keys.Add("actions");
                if (presets)
                {
                    Require(option.ValueKind == JsonValueKind.True);
                    keys.Add("presets");
                    required.Add("state.write");
                }
                foreach (var (name, action) in Fields(all, 8))
                {
                    string[] fields = ["label", "sources", "entry", "nodes", "parameters", "outputs"];
                    Exact(action, action.TryGetProperty("outputLabels", out _) ? [.. fields, "outputLabels"] : fields);
                    Require(Label(action.GetProperty("label").GetString()) &&
                        List(action.GetProperty("sources"), 1)[0] == "manual");
                    actions.Add(name, action);
                }
                Require(actions.Count > 0);
            }
            else if (plans == null && view.ValueKind == JsonValueKind.Undefined)
            {
                keys.AddRange(["entry", "nodes", "parameters", "outputs"]);
                actions.Add("main", p);
            }
            string? workspace = null;
            if (p.TryGetProperty("workspace", out var layout))
            {
                workspace = layout.GetString();
                Require(workspace == "chestRoute" && all.ValueKind == JsonValueKind.Object && !presets &&
                    view.ValueKind == JsonValueKind.Undefined);
                keys.Add("workspace");
            }
            RouteRoutine? routine = null;
            if (p.TryGetProperty("routine", out var rules))
            {
                Require(schemaVersion == 2 && workspace != null);
                keys.Add("routine");
                routine = new RouteRoutine(rules);
            }
            Exact(p, [.. keys]);
            foreach (var action in actions.Values) ValidateAction(action, required, actions, schemaVersion);
            Require(required.SetEquals(caps), "community.permission");
            if (workspace != null)
                Require(plans == null && actions.Values.All(a => a.GetProperty("parameters").GetPropertyCount() == 0 &&
                    a.GetProperty("nodes").GetPropertyCount() == 1 &&
                    a.GetProperty("nodes").GetProperty(a.GetProperty("entry").GetString()!).GetProperty("op").GetString() == "task.chests"));
            return new(caps, actions, view.ValueKind == JsonValueKind.Undefined ? null : view, presets, schemaVersion, plans, workspace) { Routine = routine };
        }
        catch (Exception e) when (e is InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
        { throw new DataError("community.schema", e); }
    }

    private static bool Typed(JsonElement value, string? kind) => kind switch
    {
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
        _ => false
    };

    private static void CheckValue(JsonElement p, JsonElement value)
    {
        Require(Typed(value, p.GetProperty("type").GetString()), "community.range");
        if (value.ValueKind == JsonValueKind.Number)
            Require(p.GetProperty("min").GetInt32() <= value.GetInt32() &&
                value.GetInt32() <= p.GetProperty("max").GetInt32(), "community.range");
    }

    // Singleton intervals also evaluate concrete arguments. Validate every possible intermediate result on import.
    private readonly record struct Interval(long Min, long Max, bool Boolean = false)
    {
        public string Kind => Boolean ? "boolean" : "integer";
        public object Value => Boolean ? Min != 0 : (int)Min;
    }

    private static Interval Expression(JsonElement e, JsonElement parameters, Func<JsonElement, Interval>? read = null, int depth = 0)
    {
        Require(depth <= 4);
        if (Typed(e, "integer")) return new(e.GetInt32(), e.GetInt32());
        if (Typed(e, "boolean")) return e.GetBoolean() ? new(1, 1, true) : new(0, 0, true);
        if (e.TryGetProperty("param", out var name))
        {
            Exact(e, "param");
            var value = parameters.GetProperty(name.GetString()!);
            if (value.ValueKind != JsonValueKind.Object) return Expression(value, parameters);
            return value.GetProperty("type").GetString() == "boolean" ? new(0, 1, true)
                : new(value.GetProperty("min").GetInt32(), value.GetProperty("max").GetInt32());
        }
        if (e.TryGetProperty("ref", out _) && read != null) return read(e);
        Exact(e, "fn", "left", "right");
        var a = Expression(e.GetProperty("left"), parameters, read, depth + 1);
        var b = Expression(e.GetProperty("right"), parameters, read, depth + 1);
        Require(!a.Boolean && !b.Boolean);
        string? fn = e.GetProperty("fn").GetString();
        if (fn == "ceilDiv") Require(b.Min > 0, "community.range");
        long Apply(long x, long y) => fn switch
        {
            "add" => x + y, "sub" => x - y, "mul" => x * y,
            "min" => Math.Min(x, y), "max" => Math.Max(x, y),
            "ceilDiv" => x / y + (x % y > 0 ? 1 : 0),
            "gte" => x >= y ? 1 : 0,
            _ => throw new DataError("community.schema")
        };
        long[] bounds = [Apply(a.Min, b.Min), Apply(a.Min, b.Max), Apply(a.Max, b.Min), Apply(a.Max, b.Max)];
        Require(bounds.Min() >= int.MinValue && bounds.Max() <= int.MaxValue, "community.range");
        return new(bounds.Min(), bounds.Max(), fn == "gte");
    }

    internal static readonly string[] WorldSignals = ["combat", "bossBar", "skillHud", "mounted", "flying", "interact"];
    public sealed record SceneRequest(string[] Pages, int TimeoutMs, int StableFrames,
        IReadOnlyDictionary<string, bool>? Where = null, bool ReportMismatch = false, LocationRequest? Location = null);
    public sealed record LocationRequest(string MapId, string MapVersion, WorldPoint? Target, double RadiusM);
    public sealed record LocationResult(string MapId, string MapVersion, double X, double Y, double? DistanceM);
    public sealed record SceneResult(string Page, bool? Matched = null, LocationResult? Location = null);

    private static string MapId(JsonElement node)
    {
        string? map = node.GetProperty("mapId").GetString();
        Require(MapCatalog.Game.Find(map) != null);
        return map!;
    }

    private static LocationRequest Location(JsonElement node, JsonElement parameters)
    {
        string map = MapId(node);
        string version = node.GetProperty("mapVersion").GetString()!;
        Require(Label(version));
        if (!node.TryGetProperty("target", out var target)) return new(map, version, null, 0);
        Exact(target, "x", "y", "radiusM");
        double Number(string field, double min, double max)
        {
            var value = target.GetProperty(field);
            if (value.ValueKind == JsonValueKind.Object)
            {
                Exact(value, "param");
                var range = Expression(value, parameters);
                Require(!range.Boolean && range.Min >= min && range.Max <= max, "community.range");
                return range.Min;
            }
            Require(value.ValueKind == JsonValueKind.Number && value.GetDouble() >= min &&
                value.GetDouble() <= max, "community.range");
            return value.GetDouble();
        }
        int maxRadius = node.GetProperty("op").GetString() == "nav.goto" ? 60 : 5000;
        return new(map, version, new(Number("x", 0, 32768), Number("y", 0, 32768)), Number("radiusM", 1, maxRadius));
    }

    public Route Destination(string entry, string key, JsonElement args, AtlasInfo atlas, string routeId)
    {
        var node = ValidateArgs(entry, args).GetProperty("nodes").GetProperty(key);
        Require(node.GetProperty("op").GetString() == "nav.goto" && Capabilities.Contains("nav.goto"), "community.permission");
        var location = Location(node, args);
        Require(atlas.Id == location.MapId && atlas.Version == location.MapVersion, "route.version");
        var point = location.Target!.Value;
        // Stop radii use route units. Reject a radius that Checked would silently clamp.
        double radius = location.RadiusM * atlas.UnitsPerMeter;
        Require(atlas.Contains(point) && radius is >= .5 and <= 60, "community.range");
        string name = FormattableString.Invariant($"({point.X}, {point.Y})");
        return new(routeId, name, atlas.Id, atlas.Version, 1, [new(point.X, point.Y, Radius: radius)]);
    }

    public sealed record TaskQuery(string Action, string Node, int MaxAgeSec);
    public sealed record TaskResult(string Status, long AttemptId, long DurationMs, int Retry,
        int? Count, int? Total, int? Skipped, bool? Received = null)
    {
        public static TaskResult? From(ModuleLog log)
        {
            if (log.Status is not ("task.done" or "task.partial" or "task.unavailable" or "task.failed" or "task.stopped"))
                return null;
            int? Number(string name) => log.Outputs.GetValueOrDefault(name) as int?;
            bool? received = log.Outputs.GetValueOrDefault("result") switch
            {
                "reward.received" => true, "reward.none" => false, _ => null
            };
            return new(log.Status[5..], log.AttemptId, log.DurationMs, log.Retry, Number("count"), Number("total"),
                Number("skipped"), received);
        }
    }

    private static TaskQuery Query(JsonElement node) => new(node.GetProperty("action").GetString()!,
        node.GetProperty("node").GetString()!, node.TryGetProperty("maxAgeSec", out var age) ? age.GetInt32() : 3600);

    private static string[] ResultRoutes(JsonElement node, JsonElement parameters, Dictionary<string, JsonElement> actions)
    {
        string[] fields = ["op", "action", "node", "routes"];
        bool limited = node.TryGetProperty("maxAgeSec", out var age);
        Exact(node, limited ? [.. fields, "maxAgeSec"] : fields);
        if (limited) Require(Typed(age, "integer"), "community.range");
        var query = Query(node);
        Require(query.MaxAgeSec is >= 1 and <= 3600, "community.range");
        var source = actions[query.Action];
        Require(source.GetProperty("nodes").GetProperty(query.Node).GetProperty("op").GetString()
            is "nav.goto" or "task.patrol" or "task.daily" or "task.mail");
        foreach (var p in source.GetProperty("parameters").EnumerateObject())
            Require(parameters.GetProperty(p.Name).GetProperty("type").GetString() == p.Value.GetProperty("type").GetString());
        var routes = node.GetProperty("routes");
        Exact(routes, "done", "partial", "unavailable", "failed", "stopped", "missing");
        return [.. routes.EnumerateObject().Select(f => f.Value.GetString()!)];
    }

    private sealed record Reading(int Attempt = 0, SceneResult? Scene = null, TaskResult? Task = null);

    // A null reading checks every possible value on import. A missing result is a real reading with no payload.
    private static Interval Reference(JsonElement e, JsonElement source, Dictionary<string, JsonElement> actions,
        Reading? reading, int schemaVersion)
    {
        var op = source.GetProperty("op").GetString();
        var field = e.GetProperty("field").GetString();
        bool task = op == "task.result";
        bool locate = op == "nav.locate";
        bool targeted = locate && source.TryGetProperty("target", out _);
        Require(task || op is "scene.wait" or "scene.select" or "scene.match" or "nav.locate");
        bool reward = task && actions[source.GetProperty("action").GetString()!].GetProperty("nodes")
            .GetProperty(source.GetProperty("node").GetString()!).GetProperty("op").GetString() is "task.daily" or "task.mail";
        var result = reading?.Task;
        Interval Flag(bool value)
        {
            Exact(e, "ref", "field");
            return reading == null ? new(0, 1, true) : value ? new(1, 1, true) : new(0, 0, true);
        }
        if (field == "available") return Flag(result != null || reading?.Scene != null);
        if (field == "matched" && (targeted || op == "scene.match")) return Flag(reading?.Scene?.Matched == true);
        if (field == "received" && reward) return Flag(result?.Received == true);
        if (field == "nothingToClaim" && reward) return Flag(result?.Received == false);
        if (field == "attempt" && !task)
        {
            Exact(e, "ref", "field");
            return reading == null ? new(1, Limit(source, "attempts")) : new(reading.Attempt, reading.Attempt);
        }
        Exact(e, "ref", "field", "fallback");
        int fallback = e.GetProperty("fallback").GetInt32();
        double? number = field switch
        {
            "distanceM" when targeted => reading?.Scene?.Location?.DistanceM,
            "x" when locate && schemaVersion == 2 => reading?.Scene?.Location?.X,
            "y" when locate && schemaVersion == 2 => reading?.Scene?.Location?.Y,
            "durationSec" when task => result?.DurationMs / 1000d,
            "retry" when task => result?.Retry,
            "count" when task => result?.Count,
            "total" when task => result?.Total,
            "skipped" when task && !reward => result?.Skipped,
            _ => throw new DataError("community.schema")
        };
        int max = field == "retry" ? 5 : int.MaxValue;
        if (reading == null) return new(Math.Min(0, fallback), Math.Max(max, fallback));
        int n = IntegerResult(field!, number, max, fallback);
        return new(n, n);
    }

    internal static int IntegerResult(string field, double? number, int max, int fallback)
    {
        if (number is not >= 0 || number > max) return fallback;
        return field is "x" or "y" ? (int)Math.Round(number.Value, MidpointRounding.AwayFromZero)
            : (int)Math.Ceiling(number.Value);
    }

    private static int Limit(JsonElement node, string key)
    {
        if (!node.TryGetProperty(key, out var value)) return 1;
        Require(Typed(value, "integer") && value.GetInt32() is >= 1 and <= 3, "community.range");
        return value.GetInt32();
    }

    private static Dictionary<SceneResult, string> Routes(JsonElement node, int schemaVersion, out Dictionary<string, bool>? where)
    {
        where = null;
        string? op = node.GetProperty("op").GetString();
        var fields = new List<string> { "op", "timeoutMs", "onTimeout" };
        if (op != "nav.locate" && node.TryGetProperty("stableFrames", out _)) fields.Add("stableFrames");
        if (node.TryGetProperty("attempts", out _)) fields.Add("attempts");
        var routes = new Dictionary<SceneResult, string>();
        if (op is "scene.match" or "nav.locate")
        {
            bool locate = op == "nav.locate";
            bool target = locate && node.TryGetProperty("target", out _);
            if (node.TryGetProperty("onMismatch", out var other))
            {
                fields.Add("onMismatch");
                Require((!locate || target) && other.ValueKind == JsonValueKind.String);
                routes.Add(new("ap.world", false), other.GetString()!);
            }
            if (locate)
            {
                if (target) fields.Add("target");
                Exact(node, [.. fields, "mapId", "mapVersion", "onMatch"]);
                routes.Add(new("ap.world", target ? true : null), node.GetProperty("onMatch").GetString()!);
                return routes;
            }
            Exact(node, [.. fields, "where", "onMatch"]);
            where = new();
            foreach (var (name, value) in Fields(node.GetProperty("where"), WorldSignals.Length + 1))
            {
                Require(name == "enemyBar" ? schemaVersion == 2 && value.ValueKind == JsonValueKind.True
                    : WorldSignals.Contains(name) && Typed(value, "boolean"));
                where.Add(name, value.GetBoolean());
            }
            bool flying = where.GetValueOrDefault("flying");
            Require(where.Count > 0 && (!flying || where.GetValueOrDefault("mounted", true)));
            Require(where.GetValueOrDefault("combat", true) || !(where.GetValueOrDefault("bossBar") || where.ContainsKey("enemyBar")));
            Require(!where.GetValueOrDefault("skillHud") || !(flying || where.GetValueOrDefault("mounted")));
            routes.Add(new("ap.world", true), node.GetProperty("onMatch").GetString()!);
            return routes;
        }
        if (op == "scene.wait")
        {
            Exact(node, [.. fields, "page", "onMatch"]);
            routes.Add(new(node.GetProperty("page").GetString()!), node.GetProperty("onMatch").GetString()!);
        }
        else
        {
            Require(op == "scene.select");
            Exact(node, [.. fields, "routes"]);
            foreach (var route in node.GetProperty("routes").EnumerateObject())
                routes.Add(new(route.Name), route.Value.GetString()!);
            Require(routes.Count >= 2);
        }
        Require(routes.Keys.All(r => r.Page is "ap.world" or "ap.menu" or "ap.map" or "ap.region" ||
            schemaVersion == 2 && r.Page is "ap.mail" or "ap.daily" or "ap.title"));
        return routes;
    }

    private static void ValidateAction(JsonElement action, HashSet<string> required, Dictionary<string, JsonElement> actions,
        int schemaVersion)
    {
        var parameters = action.GetProperty("parameters");
        foreach (var (_, p) in Fields(parameters, 32))
        {
            if (p.GetProperty("type").GetString() == "integer") Exact(p, "type", "label", "min", "max", "default");
            else
            {
                Exact(p, "type", "label", "default");
                Require(p.GetProperty("type").GetString() == "boolean" && Typed(p.GetProperty("default"), "boolean"));
            }
            Require(Label(p.GetProperty("label").GetString()));
            CheckValue(p, p.GetProperty("default"));
        }
        var outputs = action.GetProperty("outputs");
        foreach (var (name, kind) in Fields(outputs, 16))
            Require(!OutputField.Common.Any(f => f.Key == name) && kind.GetString() is "integer" or "boolean");

        if (action.TryGetProperty("outputLabels", out var labels))
        {
            Require(labels.GetPropertyCount() == outputs.GetPropertyCount());
            foreach (var (name, _) in Fields(outputs, 16)) Require(Label(labels.GetProperty(name).GetString()));
        }
        var graph = new Dictionary<string, (int Cost, string[] Next)>();
        var nodes = action.GetProperty("nodes");
        foreach (var (key, node) in Fields(nodes, 128))
        {
            var op = node.GetProperty("op").GetString();
            if (op == "task.result")
            {
                required.Add("task.read");
                graph[key] = (0, ResultRoutes(node, parameters, actions));
                continue;
            }
            if (op is "task.daily" or "task.mail")
            {
                Exact(node, "op");
                Require(outputs.GetPropertyCount() == 0);
                required.Add(op);
                graph[key] = (0, []);
                continue;
            }
            if (op == "nav.goto")
            {
                Exact(node, "op", "mapId", "mapVersion", "target");
                Require(outputs.GetPropertyCount() == 0);
                Location(node, parameters);
                required.Add(op);
                graph[key] = (0, []);
                continue;
            }
            if (op == "task.chests")
            {
                Exact(node, "op", "mapId", "limit", "distanceCm", "fanDeg");
                Require(outputs.GetPropertyCount() == 0 && MapId(node) is "sprout-valley" or "felis");
                Require(node.GetProperty("limit").GetInt32() is >= 1 and <= 50 &&
                    node.GetProperty("distanceCm").GetInt32() is >= 100 and <= 180 &&
                    node.GetProperty("fanDeg").GetInt32() is >= 20 and <= 65);
                required.Add(op);
                graph[key] = (0, []);
                continue;
            }
            if (op == "task.patrol")
            {
                Exact(node, "op", "mapId", "routeId");
                MapId(node);
                Require(outputs.GetPropertyCount() == 0 && node.GetProperty("routeId").GetString() is { } route &&
                    Regex.IsMatch(route, @"^[a-zA-Z0-9_-]{1,96}\z"));
                required.Add("task.patrol");
                graph[key] = (0, []);
                continue;
            }
            if (op == "finish")
            {
                Exact(node, "op", "status", "values");
                Require(node.GetProperty("status").GetString() is "success" or "partial");
                var values = node.GetProperty("values");
                Require(values.GetPropertyCount() == outputs.GetPropertyCount());
                graph[key] = (0, []);
                continue;
            }
            if (op == "branch")
            {
                Exact(node, "op", "condition", "onTrue", "onFalse");
                graph[key] = (0, [node.GetProperty("onTrue").GetString()!, node.GetProperty("onFalse").GetString()!]);
                continue;
            }
            var routes = Routes(node, schemaVersion, out _);
            if (op == "nav.locate") Location(node, parameters);
            required.Add(op == "nav.locate" ? "nav.read" : "scene.read");
            Limit(node, "stableFrames");
            var time = node.GetProperty("timeoutMs");
            if (time.ValueKind == JsonValueKind.Object)
            {
                Exact(time, "param");
                Require(parameters.TryGetProperty(time.GetProperty("param").GetString()!, out var p) &&
                    p.GetProperty("type").GetString() == "integer" && p.GetProperty("min").GetInt32() >= 1000, "community.range");
                time = p.GetProperty("max");
            }
            Require(Typed(time, "integer") && time.GetInt32() is >= 1000 and <= 10000, "community.range");
            graph[key] = (time.GetInt32() * Limit(node, "attempts"), [.. routes.Values, node.GetProperty("onTimeout").GetString()!]);
        }
        var seen = new Dictionary<string, int>();
        var order = new Stack<string>();
        int Walk(string key)
        {
            Require(key != null && graph.ContainsKey(key), "community.graph");
            if (seen.TryGetValue(key!, out int prior))
            {
                Require(prior >= 0, "community.graph");
                return prior;
            }
            seen[key!] = -1;
            var (cost, next) = graph[key!];
            int longest = cost + next.Select(Walk).DefaultIfEmpty().Max();
            order.Push(key!);
            return seen[key!] = longest;
        }
        int duration = Walk(action.GetProperty("entry").GetString()!);
        Require(duration <= 30000 && seen.Count == graph.Count, "community.graph");
        // Reverse postorder visits every predecessor before its successors. Intersect at joins.
        var priorNodes = new Dictionary<string, HashSet<string>> { [order.Peek()] = [] };
        foreach (string key in order)
        {
            var prior = priorNodes[key];
            Interval Read(JsonElement e)
            {
                string id = e.GetProperty("ref").GetString()!;
                Require(prior.Contains(id), "community.graph");
                return Reference(e, nodes.GetProperty(id), actions, null, schemaVersion);
            }
            var node = nodes.GetProperty(key);
            if (node.GetProperty("op").GetString() == "branch")
                Require(Expression(node.GetProperty("condition"), parameters, Read).Boolean);
            if (node.GetProperty("op").GetString() == "finish")
                foreach (var (name, kind) in Fields(outputs, 16))
                    Require(Expression(node.GetProperty("values").GetProperty(name), parameters, Read).Kind == kind.GetString());
            prior.Add(key);
            foreach (var next in graph[key].Next)
                if (priorNodes.TryGetValue(next, out var shared)) shared.IntersectWith(prior);
                else priorNodes.Add(next, new(prior));
        }
    }

    public void ValidatePresets(JsonElement state)
    {
        Require(Presets, "community.permission");
        Require(state.ValueKind == JsonValueKind.Object && state.GetPropertyCount() <= Actions.Count);
        foreach (var (id, list) in Fields(state, 8))
        {
            Require(list.ValueKind == JsonValueKind.Array && list.GetArrayLength() is >= 1 and <= 8);
            foreach (var args in list.EnumerateArray()) ValidateArgs(id, args);
        }
    }

    private JsonElement ValidateArgs(string id, JsonElement args)
    {
        if (!Actions.TryGetValue(id, out var action)) throw new DataError("community.schema");
        var parameters = action.GetProperty("parameters");
        Require(args.ValueKind == JsonValueKind.Object && args.GetPropertyCount() == parameters.GetPropertyCount());
        foreach (var (name, p) in Fields(parameters, 32))
        {
            Require(args.TryGetProperty(name, out var value));
            CheckValue(p, value);
        }
        return action;
    }

    public async Task<JsonElement> Run(string id, JsonElement args,
        Func<SceneRequest, CancellationToken, Task<SceneResult?>>? observe, CancellationToken token,
        Func<TaskQuery, TaskResult?>? readTask = null)
    {
        var action = ValidateArgs(id, args);
        var nodes = action.GetProperty("nodes");
        string key = action.GetProperty("entry").GetString()!;
        var observations = new List<object>();
        var readings = new Dictionary<string, Reading>();
        Interval Read(JsonElement e)
        {
            string id = e.GetProperty("ref").GetString()!;
            return Reference(e, nodes.GetProperty(id), Actions, readings[id], SchemaVersion);
        }
        for (int i = 0; i < nodes.GetPropertyCount(); i++)
        {
            token.ThrowIfCancellationRequested();
            var node = nodes.GetProperty(key);
            string? op = node.GetProperty("op").GetString();
            if (op == "task.result")
            {
                if (readTask == null || !Capabilities.Contains("task.read")) throw new DataError("community.permission");
                var query = Query(node);
                var task = readTask(query);
                readings.Add(key, new(Task: task));
                observations.Add(new { node = key, action = query.Action, sourceNode = query.Node, task });
                key = node.GetProperty("routes").GetProperty(task?.Status ?? "missing").GetString()!;
                continue;
            }
            if (op is "task.chests" or "task.patrol" or "nav.goto" or "task.daily" or "task.mail")
            {
                Require(Capabilities.Contains(op), "community.permission");
                return JsonSerializer.SerializeToElement(new { op, status = "confirmation", node = key, values = new { }, observations },
                    JsonSerializerOptions.Web);
            }
            if (op == "finish")
            {
                var values = node.GetProperty("values").EnumerateObject()
                    .ToDictionary(f => f.Name, f => Expression(f.Value, args, Read).Value);
                return JsonSerializer.SerializeToElement(new { op, status = node.GetProperty("status"), values, observations },
                    JsonSerializerOptions.Web);
            }
            if (op == "branch")
            {
                bool pass = Expression(node.GetProperty("condition"), args, Read).Min != 0;
                key = node.GetProperty(pass ? "onTrue" : "onFalse").GetString()!;
                continue;
            }
            var location = op == "nav.locate" ? Location(node, args) : null;
            if (observe == null || !Capabilities.Contains(location != null ? "nav.read" : "scene.read"))
                throw new DataError("community.permission");
            var time = node.GetProperty("timeoutMs");
            int ms = time.ValueKind == JsonValueKind.Number ? time.GetInt32() :
                args.GetProperty(time.GetProperty("param").GetString()!).GetInt32();
            var routes = Routes(node, SchemaVersion, out var where);
            var request = new SceneRequest([.. routes.Keys.Select(r => r.Page).Distinct()], ms,
                location != null ? 2 : Limit(node, "stableFrames"), where, node.TryGetProperty("onMismatch", out _), location);
            int attempts = Limit(node, "attempts");
            SceneResult? result = null;
            for (int attempt = 1; attempt <= attempts && result == null; attempt++)
            {
                token.ThrowIfCancellationRequested();
                result = await observe(request, token).ConfigureAwait(false);
                readings[key] = new(attempt, result);
                observations.Add(location != null ? new { node = key, attempt, page = result?.Page,
                    matched = result?.Matched, location = result?.Location } :
                    where == null ? new { node = key, attempt, page = result?.Page } :
                    new { node = key, attempt, page = result?.Page, matched = result?.Matched });
            }
            key = result == null ? node.GetProperty("onTimeout").GetString()! : routes[result with { Location = null }];
        }
        throw new DataError("community.graph");
    }
}
