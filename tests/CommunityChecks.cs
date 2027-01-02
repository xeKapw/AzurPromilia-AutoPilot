using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Apap.Core;
using Apap.Games.AzurPromilia.Vision;
using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void InvalidCommunity(Action run, string field, string reason = "community.schema")
    {
        try { run(); }
        catch (DataError e) when (e.Key == reason) { return; }
        throw new InvalidOperationException("community accepted " + field);
    }

    private static void PlanChecks()
    {
        const string body = """
            {"schemaVersion":2,"capabilities":["workflow.add","task.patrol","task.daily","task.mail","task.home","home.revisit"],
             "plans":[{"id":"route","label":"Route","op":"task.patrol","mapId":"felis","routeId":"builtin-23c77363242e"},
              {"id":"daily","label":"Daily","op":"task.daily"},{"id":"mail","label":"Mail","op":"task.mail"},
              {"id":"mill","label":"Mill","op":"task.home","module":"mill","revisit":true,"recipe":6,"quantity":99},
              {"id":"hatch","label":"Hatch","op":"task.home","module":"hatch","revisit":false}]}
            """;
        static CommunityProgram Parse(string raw) => CommunityProgram.Parse(JsonElement.Parse(raw));
        var only = Parse(body);
        Check(only.Plans is { Length: 5 } && only.Plans[3].GetProperty("id").GetString() == "mill" &&
            only.Actions.Count == 0 && only.View == null, "plans preserve order without manual action");
        foreach (var cap in only.Capabilities)
        {
            var copy = JsonNode.Parse(body)!;
            copy["capabilities"]!.AsArray().RemoveAt(Array.IndexOf(only.Capabilities, cap));
            InvalidCommunity(() => Parse(copy.ToJsonString()), cap, "community.permission");
        }

        var noVisit = body.Replace("true", "false");
        InvalidCommunity(() => Parse(noVisit), "unneeded revisit", "community.permission");
        Parse(noVisit.Replace(",\"home.revisit\"", "").Replace("\"recipe\":6", "\"recipe\":0")
            .Replace("\"quantity\":99", "\"quantity\":1").Replace("felis", "sprout-valley"));
        foreach (var (from, to) in new (string, string)[] {
            ("\"schemaVersion\":2", "\"schemaVersion\":1"), ("\"daily\"", "\"mail\""), ("\"daily\"", "\"Daily\""),
            ("\"Daily\"", "\" \""), ("\"task.daily\"}", "\"task.daily\",\"rounds\":1}"),
            ("\"task.mail\"}", "\"nav.goto\"}"), ("builtin-", "local-"), ("23c77363242e", "23C77363242e"),
            ("felis", "other"), ("\"hatch\",\"revisit\"", "\"seed\",\"revisit\""),
            ("false", "false,\"recipe\":0"), ("true", "true,\"interval\":1"), ("true", "1"),
            ("\"recipe\":6,", ""), ("\"recipe\":6", "\"recipe\":7"), ("\"recipe\":6", "\"recipe\":1.5"),
            ("\"quantity\":99", "\"quantity\":0"), ("\"quantity\":99", "\"quantity\":100") })
            InvalidCommunity(() => Parse(body.Replace(from, to)), from);

        string Batch(int count) => JsonSerializer.Serialize(new { schemaVersion = 2,
            capabilities = new[] { "workflow.add", "task.mail" },
            plans = Enumerable.Range(0, count).Select(i => new { id = $"p{i}", label = "Mail", op = "task.mail" }) });
        Parse(Batch(8));
        InvalidCommunity(() => Parse(Batch(0)), "empty plans");
        InvalidCommunity(() => Parse(Batch(9)), "too many plans");
        const string mixed = """
            {"schemaVersion":2,"capabilities":["workflow.add","task.mail","state.write","codex.read"],
             "plans":[{"id":"mail","label":"Mail","op":"task.mail"}],
             "view":{"source":"codex","filters":["owned"],"sort":"id"},
             "actions":{"open":{"label":"Mail","sources":["manual"],"entry":"go",
             "nodes":{"go":{"op":"task.mail"}},"parameters":{},"outputs":{}}}}
            """;
        var program = Parse(mixed);
        Check(program.Plans?.Length == 1 && program.Actions.Count == 1 && program.View.HasValue, "combined plans");
        InvalidCommunity(() => Parse(mixed.Replace("manual", "workflow")), "workflow action source");
        var job = new Job("rewards", Category: "mail") { Community = new("local", "demo", "1", "digest", "mail", "grant") };
        InvalidCommunity(() => PlaylistRoutes.Open(job, "pack"), "playlist open", "community.permission");
        InvalidCommunity(() => PlaylistRoutes.Bind(job, id => id), "playlist bind", "community.permission");
        var step = new FlowStep("mail", 1, 1, 0, false, 0, false);
        void Validate(FlowStep entry) => new Workflow("a", "a", "", [new(1, 0, [entry])], 0)
            .ValidateRules([job], [new("rewards", "mail", "1", [])]);
        Validate(step);
        InvalidCommunity(() => Validate(step with { Repeats = 2 }), "repeat", "community.permission");
        var stale = JsonElement.Parse("[\"gone\"]");
        Check(CommunityDashboard.Ids(stale, null).Contains("gone"), "load stale codex selection");
        InvalidCommunity(() => CommunityDashboard.Ids(stale, new HashSet<string>()), "save stale codex selection");
    }


    private static void DashboardChecks()
    {
        const string body = """
            {"schemaVersion":2,"capabilities":["state.write","codex.read","map.layer","task.mail"],
             "presets":true,"actions":{"mail":{"label":"Mail","sources":["manual"],"entry":"go",
             "nodes":{"go":{"op":"task.mail"}},"parameters":{},"outputs":{}}},
             "view":{"source":"dashboard","tabs":[{"label":"A","blocks":[
              {"key":"t","label":"T","kind":"toggle","initial":false},
              {"key":"n","label":"N","kind":"number","min":1,"max":1000000,"initial":1},
              {"key":"s","label":"S","kind":"select","choices":["a","b"],"initial":0},
              {"key":"x","label":"X","kind":"text","initial":""},
              {"key":"c","label":"C","kind":"checklist","choices":["a","b"]},
              {"key":"q","label":"Q","kind":"queue","choices":["a","b"]}]},
              {"label":"B","blocks":[
              {"key":"r","label":"R","kind":"table","columns":["a","b"],"rows":[["a","a"]]},
              {"key":"h","label":"H","kind":"note","text":"Note"},
              {"key":"d","label":"D","kind":"codex"},
              {"key":"m","label":"M","kind":"map"}]}],
             "layers":[{"id":"a","label":"A","mapId":"felis","mapVersion":"1","color":"#ffFF00",
              "kind":"pins","points":[[0,0]]},
              {"id":"b","label":"B","mapId":"sprout-valley","mapVersion":"2","color":"#012345",
              "kind":"line","points":[[0,32768],[1.5,2]]}]}}
            """;
        const string saved = """{"t":true,"n":2,"s":1,"x":"","c":[1],"q":[1,0],"d":["101"],"m":["b"]}""";
        static JsonElement Json(string raw) => JsonSerializer.Deserialize<JsonElement>(raw);
        static CommunityProgram Parse(string raw) => CommunityProgram.Parse(Json(raw));
        const string simple = """
            {"schemaVersion":2,"capabilities":["state.write"],"view":{"source":"dashboard","layers":[],
             "tabs":[{"label":"A","blocks":[{"key":"a","kind":"note","label":"A","text":"OK"}]}]}}
            """;
        var layout = simple.Replace("\"blocks\"", """
            "screen":[{"layout":"grid","when":"always","items":["field:a","badge:{a}"]}],"blocks"
            """);
        Check(Parse(layout).View != null, "dashboard SDK layout");
        InvalidCommunity(() => Parse(layout.Replace("field:a", "field:z")), "unknown control");
        InvalidCommunity(() => Parse(layout.Replace("{a}", "{b}")), "unknown binding");
        InvalidCommunity(() => Parse(layout.Replace("field:a", "text:label")), "cannot hide saved field");
        var plain = Parse(simple).View!.Value;
        CommunityDashboard.ValidateState(plain, Json("{}"), null);
        Check(CommunityDashboard.Selected(plain, Json("{}")).Length == 0, "dashboard without layers");
        InvalidCommunity(() => Parse(simple.Replace("note","map").Replace(",\"text\":\"OK\"", "")), "map without layers");
        string Caps(int n) => simple.Replace("[\"state.write\"]", JsonSerializer.Serialize(
            Enumerable.Range(0, n).Select(i => $"cap{i}")));
        InvalidCommunity(() => Parse(Caps(16)), "reserved capacity", "community.permission");
        InvalidCommunity(() => Parse(Caps(17)), "capability limit");

        var program = Parse(body);
        var view = program.View!.Value;
        Check(program.SchemaVersion == 2 && program.Presets, "dashboard version and presets");
        foreach (var cap in program.Capabilities)
        {
            var copy = JsonNode.Parse(body)!;
            copy["capabilities"]!.AsArray().RemoveAt(Array.IndexOf(program.Capabilities, cap));
            InvalidCommunity(() => Parse(copy.ToJsonString()), cap, "community.permission");
        }
        InvalidCommunity(() => Parse(body.Replace("[\"state.write\"", "[\"scene.read\",\"state.write\"")), "extra", "community.permission");
        foreach (var (from, to) in new (string, string)[] {
            ("\"schemaVersion\":2", "\"schemaVersion\":1"), ("\"key\":\"m\"", "\"key\":\"n\""),
            ("\"key\":\"m\"", "\"key\":\"M\""), ("\"kind\":\"map\"", "\"kind\":\"codex\""),
            ("\"initial\":false", "\"initial\":1"), ("\"min\":1", "\"min\":2"), ("\"initial\":0", "\"initial\":2"),
            ("\"initial\":\"\"", "\"initial\":\"\\u202e\""), ("[\"a\",\"b\"]", "[\"a\",\"a\"]"),
            ("[[\"a\",\"a\"]]", "[[\"a\"]]"), ("\"id\":\"b\"", "\"id\":\"a\""),
            ("\"line\"", "\"area\""), ("32768", "32769"), ("32768", "1e500"),
            ("#012345", "#123"), ("\"felis\"", "\"other\""), ("\"source\":", "\"extra\":0,\"source\":") })
            InvalidCommunity(() => Parse(body.Replace(from, to)), from);

        string Points(int count) => body.Replace("[[0,0]]", "[" + string.Join(",", Enumerable.Repeat("[0,0]", count)) + "]");
        Parse(Points(4094));
        InvalidCommunity(() => Parse(Points(4095)), "total points");
        var state = Json(saved);
        CommunityDashboard.ValidateState(view, state, null);
        CommunityDashboard.ValidateState(view, state, new HashSet<string> { "101" });
        InvalidCommunity(() => CommunityDashboard.ValidateState(view, state, new HashSet<string>()), "empty catalog");
        foreach (var (from, to) in new (string, string)[] {
            ("true", "0"), ("\"n\":2", "\"n\":0"), ("\"s\":1", "\"s\":2"), ("\"\"", "\"\\n\""),
            ("[1]", "[1,1]"), ("[1,0]", "[1]"), ("[1,0]", "[1,1]"), ("[1,0]", "[1,2]"),
            ("[\"101\"]", "[101]"), ("[\"101\"]", "[\"101\",\"101\"]"), ("[\"b\"]", "[\"z\"]"),
            ("[\"b\"]", "[\"b\",\"b\"]"), ("\"t\":true,", ""), ("{", "{\"h\":0,") })
            InvalidCommunity(() => CommunityDashboard.ValidateState(view, Json(saved.Replace(from, to)), null), from);
        var layer = CommunityDashboard.Selected(view, state).Single();
        Check(layer.Id == "b" && layer.MapVersion == "2" && layer.Points[1][0] == 1.5, "saved layer");
        Check(CommunityDashboard.Selected(view, Json(saved.Replace("[\"b\"]", "[]"))).Length == 0, "no layers selected");
    }


    private static void CommunityChecks()
    {
        PlanChecks();
        DashboardChecks();
        string Sample(string name)
        {
            using var stream = typeof(Program).Assembly.GetManifestResourceStream("community." + name)!;
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        var world = Sample("world-ready");
        var host = new Version(1, 0, 0);
        byte[] Package(string body, string member = "plugin.json", string? checksum = null, string id = "example.world-ready",
            string minHost = "0.0.0")
        {
            var meta = new
            {
                id, title = "World", author = "Author", description = "Read only",
                type = "plugin", game = "azur-promilia", mapId = "", locale = "zh-CN", minHost,
                version = "1.0.0", files = new Dictionary<string, string>
                { ["plugin.json"] = checksum ?? CommunityArchive.Hash(Encoding.UTF8.GetBytes(body)) }
            };
            using var bytes = new MemoryStream();
            using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
            {
                void Add(string name, string content)
                {
                    using var stream = zip.CreateEntry(name).Open();
                    stream.Write(Encoding.UTF8.GetBytes(content));
                }
                Add("manifest.json", JsonSerializer.Serialize(meta));
                Add(member, body);
            }
            return bytes.ToArray();
        }
        CommunityProgram Read(string body, bool publish = false, string member = "plugin.json", string? checksum = null)
        {
            var parsed = CommunityArchive.Parse(Package(body, member, checksum), "azur-promilia", host, "zh-CN", publish);
            return CommunityProgram.Parse(parsed.Program);
        }
        void Reject(Action action, string reason, string field)
        {
            try { action(); }
            catch (DataError error)
            {
                Check(error.Key == reason, $"community {field}: {error.Key} expected {reason}");
                return;
            }
            throw new InvalidOperationException("accepted " + field);
        }

        Check(!PackFiles.Supports("plugin") && new[] { "route", "map", "visual", "strategy", "playlist" }
            .All(PackFiles.Supports), "legacy resource types remain independent");
        Check(Read(world).Actions.ContainsKey("main"), "manual shorthand");
        Check(Read(Sample("codex-list")).Capabilities.Contains("codex.read"), "catalog permission");
        Check(Read(Sample("home-drafts")).View?.GetProperty("slots").GetInt32() == 4, "slot draft");
        Reject(() => Read(world, true), "community.localOnly", "minHost");
        var future = Package(world, id: "author.world", minHost: "2.0.0");
        Check(CommunityArchive.ParseSubmission(future).Manifest.Id == "author.world", "submission independent of installed host");
        Reject(() => CommunityArchive.Parse(future, "azur-promilia", host, "zh-CN", true), "pack.compatibility", "install future version");
        Reject(() => CommunityArchive.ParseSubmission(Package(world)), "community.localOnly", "submit example");
        Reject(() => CommunityArchive.ParseSubmission(Package(world, "../plugin.json")), "community.archive", "submit unrelated archive");
        Reject(() => Read(world, member: "../plugin.json"), "community.archive", "member");
        Reject(() => Read(world, checksum: new string('0', 64)), "community.digest", "member digest");
        Reject(() => Read(world.Insert(1, "\"entry\":\"observe\",")), "community.schema", "duplicate");
        string material = Sample("material-plan");
        string guide = Sample("scene-guide");
        string signals = Sample("world-signals");
        string nav = Sample("map-check"), patrolRequest = Sample("patrol-request");
        string direct = Sample("chest-direct");
        var upcoming = JsonNode.Parse(direct)!;
        upcoming["routine"]!["futureRoute"] = true;
        var submitted = CommunityArchive.ParseSubmission(Package(upcoming.ToJsonString(), id: "author.route", minHost: "0.2.12"));
        Reject(() => CommunityProgram.Parse(submitted.Program), "community.schema", "unsupported route field at install");
        var release = Package(direct, id: "author.route", minHost: "0.2.12");
        Reject(() => CommunityArchive.Parse(release, "azur-promilia", new Version(0, 2, 11), "zh-CN", true),
            "pack.compatibility", "older release");
        Check(CommunityProgram.Parse(CommunityArchive.Parse(release, "azur-promilia", new Version(0, 2, 12), "zh-CN", true)
            .Program).Routine != null, "target release accepts the route");
        var chests = Read(direct);
        Check(chests.SchemaVersion == 2 && chests.Workspace == "chestRoute", "direct chest board");
        var rules = chests.Routine!;
        Check(rules.Decide("travel", "near") == "link" && rules.Decide("travel") == "teleport" &&
            rules.Decide("lost", "expired") == "review" &&
            rules.Choices("attack", "skillReady").SequenceEqual(["skill", "attack"]), "external route decisions");
        Check(Read(direct.Replace("near:link", "sameArea:link")).Routine!.Decide("travel", "near") == "teleport",
            "package changes behavior");
        Check(rules.Screen?.GetArrayLength() > 2 && rules.Get("reachCm", 0) == 215, "screen and tuning from package");
        Check(RouteRoutine.Steps(rules, "start", "flying", "near").First().Action == "lower" &&
            RouteRoutine.Steps(rules, "start").Last() == ("search", "scan") &&
            RouteRoutine.Steps(rules, "scan", "probed", "flying").First() == ("descend", "start") &&
            RouteRoutine.Steps(rules, "scan", "probed", "flying", "other").Single().Action == "search",
            "state transitions and command priority from package");
        var pointFirst = Read(direct.Replace("flying+near:lower", "flying+near:orient")).Routine!;
        Check(!rules.DirectFacing && pointFirst.DirectFacing && !pointFirst.DirectDescent &&
            RouteRoutine.Steps(pointFirst, "start", "flying", "near").First().Action == "orient",
            "only flow orientation with a turn budget opts in to direct facing");
        string directDrop = direct.Replace("flying+near:lower",
            "flying+near:orient\",\"flying+near+!deepened:descend");
        var dropRules = Read(directDrop).Routine!;
        ChestApproachChecks(directDrop, dropRules);
        Check(dropRules.DirectDescent && !dropRules.VerifyDeparture &&
            Read(directDrop.Replace("flying+probed+!other:descend@start",
                "flying+heightGap:measure@start")).Routine!.VerifyDeparture, "departure verification requires measure");
        Check(rules.Decide("enemy", "newBar") == "fight" && !rules.UsesMimicModel &&
            Read(direct.Replace("\"ignore\"", "\"review\"")).Routine!.UsesMimicModel, "optional mimic model");
        Check(rules.Choices("hover", "box", "misaligned").SequenceEqual(["scan","finish"]) &&
            rules.Choices("hover", "box").SequenceEqual(["probe","scan","finish"]) &&
            rules.Choices("hover", "box", "other").SequenceEqual(["scan","finish"]) &&
            rules.Choices("attack", "ultimateReady", "skillReady").SequenceEqual(["ultimate","skill","attack"]),
            "orientation, nearby prompts and combat priority");
        Reject(() => Read(direct.Replace("ultimateMs\": 15000", "ultimateMs\": 7999")), "community.schema", "R interval floor");
        foreach (var (key, value, min, max) in new[] { ("faceRetryMs", 120, 60, 120),
            ("turnBudgetMs", 950, 250, 1200), ("chestScorePct", 60, 45, 95) })
            foreach (int invalid in new[] { min - 1, max + 1 })
                Reject(() => Read(direct.Replace($"{key}\": {value}", $"{key}\": {invalid}")),
                    "community.schema", "turn or vision bounds " + key);
        var alternate = Read(direct.Replace("flying+probed+!other:descend@start", "probed:deepen")
            .Replace("probeDepthCm\": 150", "probeDepthCm\": 500")).Routine!;
        Check(RouteRoutine.Steps(alternate, "scan", "probed", "flying").First().Action == "deepen" &&
            alternate.Get("probeDepthCm", 0) == 500 && rules.Get("probeDepthCm", 0) == 150, "package isolation");
        foreach (var bad in new[] { "search@missing", "search", "execute@scan", "unknown:search@scan" })
            Reject(() => Read(direct.Replace("search@scan", bad)), "community.schema", "invalid local flow");
        foreach (var bad in new[] { "button:start:go", "button:stop:halt", "html:script", "text:{unknown}" })
            Reject(() => Read(direct.Replace("title:{title}", bad)), "community.schema", "invalid screen");
        Reject(() => Read(direct.Replace("probeDepthCm\": 150", "probeDepthCm\": 501")), "community.schema", "depth cap");
        Check(rules.Get("landingExtraMoves", 0) == 3 && rules.Get("landingMarginCm", 75) == 50, "landing tuning");
        Reject(() => Read(direct.Replace("canopyGapCm\": 50", "canopyGapCm\": 61")), "community.schema", "canopy gap cap");
        Reject(() => Read(direct.Replace("brakeLeadCm\": 85", "brakeLeadCm\": 101")), "community.schema", "brake lead cap");
        Reject(() => Read(direct.Replace("landingExtraMoves\": 3", "landingExtraMoves\": 4")), "community.schema", "landing hard limit");
        Reject(() => Read(direct.Replace("landingMarginCm\": 50", "landingMarginCm\": 49")), "community.schema", "minimum footprint");
        var legacy = JsonNode.Parse(direct)!.AsObject();
        foreach (var name in new[] { "canopyGapCm", "brakeLeadCm" }) legacy["routine"]!["tuning"]!.AsObject().Remove(name);
        var previous = Read(legacy.ToJsonString()).Routine!;
        Check(previous.Get("canopyGapCm", 0) == 0 && previous.Get("brakeLeadCm", 0) == 0, "opt-in landing policies");
        foreach (var name in new[] { "landingExtraMoves", "landingMarginCm" }) legacy["routine"]!["tuning"]!.AsObject().Remove(name);
        var oldLanding = Read(legacy.ToJsonString()).Routine!;
        Check(oldLanding.Get("landingExtraMoves", 0) == 0 && oldLanding.Get("landingMarginCm", 75) == 75,
            "older explicit rules keep their movement limit and full footprint");
        foreach (var name in new[] { "screen", "flow", "tuning" }) legacy["routine"]!.AsObject().Remove(name);
        var prior = Read(legacy.ToJsonString()).Routine!;
        Check(prior.Screen == null && prior.Get("reachCm", 215) == 215 &&
            RouteRoutine.Steps(prior, "start").Last() == ("search", "scan"), "0.4.1 compatibility");
        Check(rules.Ui?.GetProperty("mapOrder")[0].GetString() == "sprout-valley", "chest UI from package");
        Reject(() => Read(direct.Replace("\"coordinates\"", "\"script\"")), "community.schema", "invalid UI component");
        legacy["routine"]!.AsObject().Remove("ui");
        Check(Read(legacy.ToJsonString()).Routine!.Ui == null, "pre-UI route compatibility");
        legacy.Remove("routine");
        Check(Read(legacy.ToJsonString()).Routine == null, "legacy route compatibility");
        foreach (var row in new[] { "near:attack", "invalid:link", "near+!near:link", "near:script" })
            Reject(() => Read(direct.Replace("near:link", row)), "community.schema", "invalid routine row");
        Reject(() => Read(direct.Replace("chestRoute", "unknown")), "community.schema", "unknown workspace");
        var foreign = JsonNode.Parse(patrolRequest)!;
        foreign["workspace"] = "chestRoute";
        Reject(() => Read(foreign.ToJsonString()), "community.schema", "patrol in chest board");
        (double, int, int)[] rows = [(.91, 1178, 515), (.78, 1170, 569), (.94, 1178, 623)];
        Check(EggPrompt.ForRow(rows, 571).Selected && EggPrompt.ForRow(rows, 571).Rows == 3, "highlighted chest");
        Check(EggPrompt.ForRow(rows, 515).Wheel == 120 && EggPrompt.ForRow(rows, 623).Wheel == -120, "chest wheel");
        Check(EggPrompt.ForRow(rows, 677).Rows == 0, "unrelated pickup");
        Check(chests.Capabilities.SequenceEqual(["task.chests"]) && chests.Actions.Count == 2, "direct chest scope");
        var landingRequest = new ChestRequest("felis", 3, 135, 40);
        var fixes = new Queue<(WorldPoint At, long Time, double? Heading)>();
        WorldPoint? AddFix(double x, long t) => ApproachWindow.Add(fixes, new(x, 0), t, null, 1, .35);
        Check(AddFix(1.45, 0) == null && AddFix(9.52, 70) == null && AddFix(1.42, 140) == null &&
            AddFix(1.46, 210) == null && AddFix(1.45, 280)?.X == 1.45, "one outlier cannot steer a chest approach");
        Check(!ChestRequest.AcceptFix(.42, 6, 9.52) && ChestRequest.AcceptFix(.6, 6, 9.52) &&
            !ChestRequest.AcceptFix(.8, 16, 18), "recheck large displacement at higher confidence");
        Check(ChestRequest.TurnPulse(1.65, 12, 178, 0, false, false) == 40 &&
            ChestRequest.TurnPulse(1.35, 12, 178, 0, false, false) is >= 30 and < 40 &&
            ChestRequest.TurnPulse(1.65, 12, 4, 0, false, false) == 0 &&
            ChestRequest.TurnPulse(1.1, 12, 178, 0, false, false) == 0 &&
            ChestRequest.TurnPulse(1.1, 12, 178, 0, false, true) < 0 &&
            ChestRequest.TurnPulse(1.65, 12, null, 0, false, false) == 40, "unconfigured packages keep short turns");
        string[] directions = ["forward", "forward+right", "right", "backward+right",
            "backward", "backward+left", "left", "forward+left"];
        for (int i = 0; i < 8; i++)
        {
            int axis = ApproachWindow.Eighth(350, (350 + i * 45) % 360);
            Check(string.Join('+', ApproachWindow.Keys(axis)) == directions[i], "camera-relative eighth " + i);
        }
        Check(ApproachWindow.Eighth(145.6, 185.6) == 1 && ApproachWindow.Eighth(225.6, 185.6) == -1 &&
            ApproachWindow.Eighth(78, 79.4) == 0, "counter-steer on both sides of the scan");
        Check(ChestRequest.TurnAxis(154, 305.7, null) == 3 &&
            ChestRequest.TurnAxis(202, 290.2, null) == 2 &&
            ChestRequest.TurnAxis(192, 308.2, null) == 3 &&
            ChestRequest.TurnAxis(350, 12, 6) == 1 && ChestRequest.TurnAxis(350, 9, 35) == 0 &&
            ChestRequest.BoxOffset(358, 2, .5, 75) == -4 && ChestRequest.BoxOffset(154, 306, .8, 75) == null &&
            ChestRequest.BoxOffset(0, 0, double.NaN, 75) == null, "map bearing controls eight axes; vision breaks ties");
        Check(ChestRequest.TurnAxis(154, 305.7, null, 159) == 2 &&
            ChestRequest.TurnAxis(154, 305.7, null, 196) == 3 &&
            ChestRequest.TurnAxis(154, 305.7, null, 250) == 3 &&
            ChestRequest.TurnAxis(0, 205, null, 350) == -2 &&
            ChestRequest.TurnAxis(0, 205, null, 317) == -3 &&
            ChestRequest.TurnAxis(0, 26, null, 340) == 1, "clockwise and counterclockwise rolling keys");
        string SingleKey(double camera, double arrow, int sign) =>
            ApproachWindow.Keys(ChestRequest.RollingAxis(camera, arrow, sign)).Single();
        Check(SingleKey(0, 0, -1) == "left" && SingleKey(0, 286, -1) == "left" &&
            SingleKey(0, 285, -1) == "backward" && SingleKey(0, 196, -1) == "backward" &&
            SingleKey(0, 195, -1) == "right" && SingleKey(0, 105, -1) == "forward" &&
            SingleKey(350, 65, 1) == "backward" && SingleKey(350, 155, 1) == "left" &&
            SingleKey(270, 64, -1) == "right" && SingleKey(270, 15, -1) == "forward",
            "single cardinal swaps 15 degrees before each quarter including 102102");
        Check(ChestRequest.RollingAxis(0, 286, -1, -4) == -4 &&
            ChestRequest.RollingAxis(0, 74, 1, 4) == 4 &&
            ChestRequest.RollingAxis(0, 196, 1, 4) == -2 &&
            ChestRequest.RollingAxis(270, 15, -1, 2) == 0,
            "arrow jitter cannot reverse a switch and the next key wraps across north");
        for (int camera = 0; camera < 360; camera += 5)
        for (int arrow = 0; arrow < 360; arrow++)
        foreach (int sign in new[] { -1, 1 })
        {
            int direction = ChestRequest.RollingAxis(camera, arrow, sign);
            double lead = sign * Geometry.Turn(arrow, camera + direction * 45);
            if (lead is <= 15 or > 105 || ApproachWindow.Keys(direction).Length != 1)
                throw new Exception("rolling input left the selected arc");
        }
        Check(ChestRequest.InboundAgrees(70, 70.1, 70) && ChestRequest.InboundAgrees(359, 2, 1) &&
            !ChestRequest.InboundAgrees(278, 70.1, 70) && !ChestRequest.InboundAgrees(70, 70.1, 278) &&
            !ChestRequest.InboundAgrees(70, double.NaN, 70) && ChestRequest.TurnAxis(70, 239.1, null, 70) == 2,
            "a verified incoming course keeps the right-hand axis for a rear target");
        int rearAxis = ChestRequest.TurnAxis(278, 239.1, null, 70);
        Check(rearAxis == -3 && ChestRequest.CrossedRear(70, 51, 239.1, 238.7) &&
            ChestRequest.TurnAxis(278, 238.7, null, 51) == 1 &&
            ChestRequest.TurnAxis(278, 238.7, null, 51, (rearAxis, 278)) == rearAxis &&
            ChestRequest.TurnAxis(70, 238.7, null, 51, (rearAxis, 278)) == -2 &&
            ChestRequest.TurnAxis(278, 91, null, 51, (rearAxis, 278)) == ChestRequest.TurnAxis(278, 91, null, 51),
            "102110: a measured rear crossing cannot immediately reverse the effective diagonal");
        Check(ChestRequest.CrossedRear(51, 66, 238.7, 239.7) && ChestRequest.CrossedRear(352, 8, 180, 180) &&
            !ChestRequest.CrossedRear(58, 61, 239, 239) && !ChestRequest.CrossedRear(51, 66, 60, 60) &&
            !ChestRequest.CrossedRear(70, 51, 239.1, 211) && !ChestRequest.CrossedRear(86, 14, 230, 230),
            "both rear crossings, wraparound, jitter, front overshoot and inconsistent headings");
        for (int yaw = 0; yaw < 360; yaw += 5)
        for (int delta = -180; delta <= 180; delta++)
        {
            if (Math.Abs(delta) <= 25) continue;
            int axis = ChestRequest.TurnAxis(yaw, delta, null, 0);
            double change = Geometry.Turn(0, yaw + 45 * axis);
            if (Math.Sign(change) != Math.Sign(delta) || Math.Abs(change) > 112.5 ||
                Math.Abs(Geometry.Turn(yaw + 45 * axis, delta)) >= Math.Abs(delta))
                throw new Exception("direction key points away from the short turn");
        }
        Check(ChestRequest.AxisPulse(.96, 6.87, 162, null, 120, 950, true, false, axisError: -90).Ms == 80 &&
            ChestRequest.AxisPulse(.98, 6.87, 174, .55, 120, 950, true, true, axisError: 98).Ms == 120 &&
            ChestRequest.AxisPulse(.98, 6.87, 174, .55, 120, 950, true, true, axisError: 0).Ms <= 44 &&
            ChestRequest.AxisPulse(.98, 6.87, 174, .55, 120, 950, true, true, axisError: double.NaN) == default,
            "short radial clearance does not restrict a safe lateral turn");
        Check(ChestRequest.AxisPulse(1.06, 9.71, 147, null, 120, 950, true, false).Ms is >= 70 and <= 80 &&
            ChestRequest.AxisPulse(1.03, 6.87, 109, null, 120, 950, true, false).Ms >= 60 &&
            ChestRequest.AxisPulse(1.44, 9.71, 117, .36, 120, 895, true, true).Ms == 120 &&
            ChestRequest.AxisPulse(1.44, 9.71, 117, 4, 120, 895, true, true).Ms < 85 &&
            ChestRequest.AxisPulse(1.44, 9.71, 117, .36, 120, 31, true, true).Ms == 31 &&
            ChestRequest.AxisPulse(1.11, 9.71, 169, null, 120, 24, true, false).Ms == 0 &&
            ChestRequest.AxisPulse(1.11, 9.71, null, null, 120, 950, true, true).Ms == 0 &&
            ChestRequest.AxisPulse(1.11, 9.71, 25, null, 120, 950, true, true).Ms == 0 &&
            ChestRequest.AxisPulse(.83, 9.71, 163, null, 120, 950, true, true).Ms == 0 &&
            ChestRequest.TurnProgress(137.7, 122.9) && !ChestRequest.TurnProgress(91.2, 108.8) &&
            !ChestRequest.TurnProgress(109, 108) && !ChestRequest.TurnProgress(109, null),
            "short turns use observed travel and stop on signal loss or exhausted budget");
        Check(ChestRequest.PromptReturn(340, 357, 6, 359, 100) == -35 &&
            ChestRequest.PromptReturn(13, 358, 348, 355, 100) == 40 &&
            ChestRequest.PromptReturn(25, 31, 50, 42, 120) == -55 &&
            ChestRequest.PromptReturn(25, 45, 50, 42, 120) == 0 &&
            ChestRequest.PromptReturn(25, 55, 50, 42, 120) == 0 &&
            ChestRequest.PromptReturn(25, 31, 50, 112, 120) == 0 &&
            ChestRequest.AxisPulse(1.42, 9.71, 12, .9, 120, 950, false, true, 35).Ms == 35 &&
            ChestRequest.AxisPulse(.90, 9.71, 12, .9, 120, 950, true, true, 35).Ms == 0,
            "one measured return only for a crossed, close chest prompt");
        Check(ChestRequest.WithinTurnHeight(137.79, 135.788, 136.29998779296875) &&
            !ChestRequest.WithinTurnHeight(137.79, 135.788, null) &&
            !ChestRequest.WithinTurnHeight(138.31, 135.788, 136.30) &&
            !ChestRequest.WithinTurnHeight(133.5, 135.788, 135.1),
            "100905 turn clearance follows the verified floor on the approach side");
        Check(ChestRequest.FacingError(79.4, 174, 167) is > 87 and < 88 &&
            ChestRequest.FacingError(332.9, 8, 9) is > 36 and < 37 &&
            ChestRequest.FacingError(4, 359, 1) == 3 && ChestRequest.FacingError(4, null, 1) == null &&
            ChestRequest.FacingError(4, 150, 1) == null, "require a stable arrow across north and after taps");
        Check(ChestRequest.TurnPulse(1.37, 6.26, 90, 85, false, true) == 55 &&
            ChestRequest.TurnPulse(1.37, 6.26, 90, 85, true, true) == 67 &&
            ChestRequest.TurnPulse(1.20, 6.26, 94, 85, true, true) < 0 &&
            ChestRequest.TurnPulse(1.6, 6.26, 94, 85, true, false) == 85 &&
            ChestRequest.TurnPulse(1.2, 6.26, 8, 85, false, true) == 0 &&
            ChestRequest.TurnPulse(.94, 6.26, 94, 85, true, false) == 0 &&
            ChestRequest.TurnPulse(1.5, 6.26, null, 85, true, true) == 0,
            "safe retry only with room and fresh evidence");
        foreach (double speed in new[] { 2, 6.26, 8.86, 12, 17.6, 20 })
        for (int cm = 85; cm <= 240; cm++)
        {
            double distance = cm / 100d;
            foreach (double headingError in new[] { 27d, 61, 92, 158 })
            {
                var tap = ChestRequest.AxisPulse(distance, speed, headingError, .92, 120, 950, true, true);
                double end = distance - Math.Sign(tap.Ms) * tap.Travel;
                if (tap.Ms != 0 && (Math.Abs(tap.Ms) is < 25 or > 120 || end < .85 || end > 2.4 ||
                    tap.Travel > .55001)) throw new Exception("invalid turn travel budget");
            }
            int pulse = ChestRequest.TurnPulse(distance, speed, 45, 120, true, true);
            double after = distance - speed * pulse / 1000;
            if (pulse != 0 && (Math.Abs(pulse) is < 30 or > 120 || after < Math.Min(distance, .95) - 1e-8 ||
                after > 2.4 || Math.Abs(after - distance) > .60001)) throw new Exception("unsafe turn pulse");
        }
        Check(landingRequest.FinePulse(1.45, true, 10, 0) == 0 &&
            landingRequest.FinePulse(9.52, true, 10, 0) == 240 &&
            landingRequest.FinePulse(.3, true, 10, 0) < 0, "stop over supported offset and bound corrections");
        Check(ChestRequest.MountedDescent(1.32, 1.85, 150, 200) == (1.85, 1.5) &&
            ChestRequest.MountedDescent(.87, -.05, 150, 200) == (0, 1.5) &&
            ChestRequest.MountedDescent(1.32, 0, 500, 100) == (0, 1) &&
            ChestRequest.MountedDescent(1.32, 0, 500, 200) == (0, 2), "separate hover plan from extra descent");
        Check(ChestRequest.MountedDescent(.79, 2, 150, 200) == default &&
            ChestRequest.MountedDescent(3.24, 0, 150, 200) == default &&
            ChestRequest.MountedDescent(1.32, double.NaN, 150, 200) == default &&
            ChestRequest.MountedDescent(1.32, 7.5, 150, 200) == (7.5, .5), "protect lid, slope drift and vertical limit");
        Check(ChestRequest.MountedDescent(1.01, 2.55, 350, 250) == (2.55, 2.5) &&
            ChestRequest.MountedDescent(1.85, 0, 350, 200) == (0, 2) &&
            ChestRequest.MountedDescent(1.85, 0, 350, 100) == (0, 1) &&
            ChestRequest.MountedDescent(1.75, 0, 350, 350) == (0, 3.5) &&
            ChestRequest.MountedDescent(1.85, 0, 350, 0) == default, "terrain caps at the measured pickup distances");
        Check(ApproachWindow.Keys(ApproachWindow.Eighth(202, 201.3)).SequenceEqual(["forward"]) &&
            ApproachWindow.Keys(ApproachWindow.Eighth(68, 270.7)).SequenceEqual(["backward", "left"]) &&
            ApproachWindow.Keys(ApproachWindow.Eighth(152, 101)).SequenceEqual(["forward", "left"]),
            "102309, 102102 and 102101: target axis regardless of the initial arrow");
        Check(!ChestRequest.ClearOfLid(.59, true) && !ChestRequest.ClearOfLid(1.01, true) &&
            ChestRequest.ClearOfLid(1.45, true) && ChestRequest.ClearOfLid(1.01, false) &&
            !ChestRequest.ClearOfLid(.85, false), "avoid the lid before and after a vertical hold");
        Check(ApproachWindow.Keys(ChestRequest.OffsetAxis(new(0, 0), new(1.45, 0), new(0, 0), 0, 0, 1.45))
            .SequenceEqual(["right"]) &&
            ApproachWindow.Keys(ChestRequest.OffsetAxis(new(0, 0), new(1.45, 0), new(-.59, 0), .59, 90, 1.45))
            .SequenceEqual(["backward"]) &&
            ApproachWindow.Keys(ChestRequest.OffsetAxis(new(0, 0), new(1.45, 0), new(-3, 0), 3, 90, 1.45))
            .SequenceEqual(["forward"]), "move outward on the current side, use the planned side at the centre");
        Check(ApproachWindow.Keys(ChestRequest.AlternateAxis(0, 0, 172)).Single() == "left" &&
            ApproachWindow.Keys(ChestRequest.AlternateAxis(0, 0, 188)).Single() == "right",
            "a stalled turn tries the other side");
        Check(ChestRequest.DepartureHeight(219.99, 219.84, null, true, true, true) == (219.84, "chest", false) &&
            ChestRequest.DepartureHeight(219.99, 219.84, 219.8, false, true, false) == (219.8, "floor", false) &&
            ChestRequest.DepartureHeight(219.99, 219.84, null, false, false, false) == (219.99, "estimate", false) &&
            ChestRequest.DepartureHeight(219.99, 219.84, null, false, true, false).Verify &&
            ChestRequest.DepartureHeight(219.99, 219.84, 219.8, false, false, true).Verify,
            "verify unsupported descent and interrupted lift only, independent of pickup failures");
        var opposite = landingRequest.LandingStep(new(0, 0), new(0, -2), 1, p => p.Y > 1.34);
        Check(opposite is { } far && far.Y > 1.34 &&
            ChestRequest.LandingHop(new(0, 0), new(0, -2), far, 1).Y < 0, "orbit instead of crossing lid");
        var side = landingRequest.LandingStep(new(0, 0), new(0, -2), .84, p => p.X > .8);
        Check(side is { X: > .8, Y: < 0 } && Math.Abs(side.Value.DistanceTo(new(0, 0)) - 1.35 * .84) < .001,
            "choose nearby safe side in map units");
        Check(landingRequest.LandingStep(new(0, 0), new(0, -2), 1, _ => false) == null, "no safe landing");
        Check(landingRequest.NearbyLanding(new(0, 0), new(0, -1.4), 1, p => p.Y > 1, localOnly: true) == null &&
            landingRequest.NearbyLanding(new(0, 0), new(0, -1.4), 1, p => p.Y > 1) != null,
            "a local descent correction cannot fall back to the opposite side");
        Layer roof = new(1252, 3, 0);
        Check(NavMeshPack.RoofOnly([roof], 102.6, 103, .5) &&
            !NavMeshPack.RoofOnly([roof], 102.6, 103, 0) &&
            !NavMeshPack.RoofOnly([roof], 98, 103, .5) &&
            !NavMeshPack.RoofOnly([roof], 125.2, 103, .5), "adjacent ground below a high canopy must agree");
        Check(!NavMeshPack.RoofOnly([], 102.6, 103, .5) &&
            !NavMeshPack.RoofOnly([new(1026, 1, 0), roof], 102.6, 103, .5) &&
            !NavMeshPack.RoofOnly([new(990, 3, 0), roof], 102.6, 103, .5) &&
            !NavMeshPack.RoofOnly([new(1060, 3, 0)], 102.6, 103, .5),
            "no canopy fallback for missing, water, a lower level or a low obstacle");
        var drift = new ChestRequest.LandingDrift();
        drift.Observe(.11, 123, 33);
        drift.Observe(.20, 128, 61);
        Check(drift.Trim == 0, "ignore jitter and a single sideways movement");
        drift.Observe(.30, 137, 84);
        Check(drift.Trim is > 35 and <= 45, "compensate repeat drift within a short angle");
        drift.Observe(.20, 180, 205);
        Check(drift.Trim == 0, "reversal clears drift");
        drift.Observe(.20, 350, 15);
        Check(drift.Trim == -20, "negative trim across north");
        drift.Observe(.01, 350, 15);
        Check(drift.Trim == 0, "insufficient travel clears trim");
        var startLeg = new Waypoint(0, 25, WaypointKind.Takeoff);
        var level = new Waypoint(55, 0, Travel: Travel.Air) { HoldTarget = new(.2, Z: 267) };
        var drop = level with { AltitudeSeconds = -2.58778, HoldTarget = new(.2, Z: 243.71) };
        Check(ChestRequest.InboundIndex([startLeg, level, drop]) == 1 &&
            ChestRequest.InboundIndex([startLeg, level, drop, level with { X = 57 }]) == 3 &&
            ChestRequest.InboundIndex([startLeg, level]) == 1 && ChestRequest.InboundIndex([level, drop]) == 0,
            "the last horizontal leg supplies the braking corridor even with a vertical tail");
        foreach (var units in new[] { 1.0, .84 })
        {
            var from = new WorldPoint(0, -2 * units);
            var plan = new WorldPoint(0, 1.45 * units);
            Check(ChestRequest.OffPad(new(0, 0), plan, new(.3 * units, -.70 * units), units) &&
                !ChestRequest.OffPad(new(0, 0), plan, new(0, 1.05 * units), units) &&
                !ChestRequest.OffPad(new(0, 0), plan, new(0, -5 * units), units), "overshoot at handoff only");
            var entry = new WorldPoint(0, 10 * units);
            Check(ChestRequest.InboundBrake(entry, new(0,0), new(0, 2 * units), 1.6 * units, units, 85) &&
                !ChestRequest.InboundBrake(entry, new(0,0), from, 1.6 * units, units, 85) &&
                !ChestRequest.InboundBrake(entry, new(0,0), new(2 * units, 0), 1.6 * units, units, 85) &&
                !ChestRequest.InboundBrake(entry, new(0,0), new(0, 2 * units), 1.6 * units, units, 0),
                "early braking only on the inbound corridor");
            var close = landingRequest.NearbyLanding(new(0, 0), from, units, p => p.X >= .13 * units);
            Check(close is { } dest && dest.DistanceTo(from) <= .33 * units && dest.X >= .13 * units,
                "near support before a detour to the nominal ring");
            var edge = landingRequest.NearbyLanding(new(0, 0), from, units, p => p.Y > 1.32 * units);
            Check(edge is { } ledge && ledge.Y > 1.32 * units && ChestRequest.LandingHop(new(0, 0), from, ledge, units).Y < 0,
                "opposite shelf still requires a flight around the box");
            var narrow = new WorldPoint(0, 1.05 * units);
            Check(landingRequest.NearbyLanding(new(0, 0), from, units, p => p.DistanceTo(narrow) < .02 * units)
                is { } shelf && shelf.DistanceTo(narrow) < .02 * units, "narrow support between nominal rings");
            Check(landingRequest.NearbyLanding(new(0, 0), from, units, _ => false) == null, "no unverified landing");
        }
        Check(ChestRequest.LandingPulse(.47, 6.87, .11, 85) == 137 &&
            ChestRequest.LandingPulse(.97, 6.87, .12, 140) == 190 &&
            ChestRequest.LandingPulse(.47, 6.87, .03, 85) == 70 &&
            ChestRequest.LandingPulse(.47, 6.87, double.PositiveInfinity, 140) == 70 &&
            ChestRequest.LandingPulse(.47, 6.87, .12, 0) == 70,
            "102104: extend only advancing short corrections on the same recovery pad");
        Check(ChestRequest.CanReposition(3, 4, 0, double.PositiveInfinity, 1.8) &&
            ChestRequest.CanReposition(4, 4, 3, .32, .26) && ChestRequest.CanReposition(6, 4, 3, .41, .25),
            "progress to one nearby destination earns bounded extra moves");
        Check(!ChestRequest.CanReposition(4, 4, 3, .30, .29) && !ChestRequest.CanReposition(4, 4, 3, .30, .36) &&
            !ChestRequest.CanReposition(4, 4, 3, 1.6, 1.3) && !ChestRequest.CanReposition(7, 4, 3, .28, .16) &&
            !ChestRequest.CanReposition(4, 4, 0, .35, .15) && !ChestRequest.CanReposition(4, 4, 3, double.PositiveInfinity, .1),
            "no extra moves for noise, drift, distant or changed target, or exhausted limit");
        foreach (var (key, chestAction) in chests.Actions)
        {
            var offer = chests.Run(key, JsonElement.Parse("{}"), null, CancellationToken.None).GetAwaiter().GetResult();
            Check(offer.GetProperty("status").GetString() == "confirmation" &&
                offer.GetProperty("op").GetString() == "task.chests", "chests only return an offer");
            var chestRequest = ChestRequest.Read(chestAction.GetProperty("nodes").GetProperty("offer"));
            Check(chestRequest.Limit == 50 &&
                chestRequest.MapId == (key.StartsWith("valley") ? "sprout-valley" : "felis"), "chest selection");
            Check(chestRequest.ApproachMs(.2, true, 9) < 0 && chestRequest.ApproachMs(1.4, true, 9) == 0 &&
                chestRequest.ApproachMs(10, true, 9) == 650 && chestRequest.ApproachMs(5, false, 5) == 210,
                "chests back away, settle or move in bounded pulses");
            Check(Enumerable.Range(0, 4).Select(chestRequest.FanOffset).SequenceEqual([0d, -40, 40, 0]), "bounded chest fan");
        }
        foreach (var (field, value) in new[] { ("limit", 0), ("limit", 51), ("distanceCm", 99),
            ("distanceCm", 181), ("fanDeg", 19), ("fanDeg", 66), ("extra", 1) })
        {
            var invalid = JsonNode.Parse(direct)!;
            invalid["actions"]!["valley50"]!["nodes"]!["offer"]![field] = value;
            Reject(() => Read(invalid.ToJsonString()), "community.schema", field);
        }
        Reject(() => Read(direct.Replace("task.chests", "task.patrol")), "community.schema", "patrol shape");
        var locations = Read(nav);
        Check(locations.Capabilities.SequenceEqual(["nav.read"]) && locations.Actions.Count == 2, "navigation permission");
        Reject(() => locations.Run("near", JsonElement.Parse("""{"radius":25}"""), null, CancellationToken.None)
            .GetAwaiter().GetResult(), "community.permission", "location needs an observer");
        var request = Read(patrolRequest);
        string movement = Sample("goto-check");
        var go = Read(movement);
        var follow = Read(Sample("patrol-followup"));
        var destinationArgs = JsonElement.Parse("""{"radius":5,"x":961,"y":558}""");
        var proposal = go.Run("go", destinationArgs, null, CancellationToken.None).GetAwaiter().GetResult();
        Check(proposal.GetProperty("status").GetString() == "confirmation" &&
            proposal.GetProperty("node").GetString() == "move" && !proposal.TryGetProperty("jobs", out _),
            "navigation only proposes a target");
        foreach (var atlas in new[] { new AtlasInfo(), new AtlasInfo("felis") })
        {
            var route = Read(movement.Replace("sprout-valley", atlas.Id))
                .Destination("go", "move", destinationArgs, atlas, "target").Checked(atlas);
            Check(route.Points is [{ X: 961, Y: 558, Kind: WaypointKind.Stop, Travel: Travel.Ground,
                Teleport: null, Actions: null, Interaction: "" }] && !route.Loop && !route.Flight &&
                route.PreviewReason() == null && RoutePurpose.Accepts(route, "patrol"), "one ground stop " + atlas.Id);
            Check(Math.Abs(route.Points[0].Radius / atlas.UnitsPerMeter - 5) < 1e-8, "goal radius " + atlas.Id);
        }
        Reject(() => go.Destination("go", "move", destinationArgs, new(Version: "2"), "target"), "route.version", "stale atlas");
        Reject(() => go.Destination("go", "move", destinationArgs, new(Width: 100), "target"), "community.range", "outside map");
        Reject(() => go.Run("review", destinationArgs, null, CancellationToken.None).GetAwaiter().GetResult(),
            "community.permission", "no task reader");
        // Pure protocol mapping. No engine, frame source or input device is created.
        foreach (string state in new[] { "done", "partial", "failed", "stopped", "unavailable", "missing" })
        {
            int count = state is "done" or "partial" ? 5 : 4;
            var history = new HistoryRow(17, default, "patrol", "route", "task." + state, count, 5, 1500, "id");
            var log = ModuleLog.FromRun(history, new("patrol", "id"), new(1, 0, 1, 2), null, true,
                default, new() { ["skipped"] = state == "partial" ? 1 : 0 }, "", []);
            var receipt = CommunityProgram.TaskResult.From(log);
            var read = go.Run("review", destinationArgs, null, CancellationToken.None, q =>
            {
                Check(q == new CommunityProgram.TaskQuery("go", "move", 900), "result selector");
                return receipt;
            }).GetAwaiter().GetResult();
            var values = read.GetProperty("values");
            Check(values.GetProperty("known").GetBoolean() == (state != "missing") &&
                values.GetProperty("arrived").GetBoolean() == (state == "done"), "result branch " + state);
            var task = read.GetProperty("observations")[0].GetProperty("task");
            Check(state == "missing" ? task.ValueKind == JsonValueKind.Null :
                task.GetProperty("status").GetString() == state && task.GetProperty("attemptId").GetInt64() == 17 &&
                task.GetProperty("retry").GetInt32() == 2 && task.GetProperty("durationMs").GetInt64() == 1500 &&
                task.GetProperty("count").GetInt32() == count && task.GetProperty("total").GetInt32() == 5 &&
                (task.GetProperty("skipped").ValueKind == JsonValueKind.Number) == (state is "done" or "partial"),
                "task projection " + state);
            JsonElement Continue() => follow.Run("follow", JsonElement.Parse("{}"), null, CancellationToken.None,
                _ => receipt).GetAwaiter().GetResult();
            if (state == "done") Reject(() => Continue(), "community.permission", "fresh position still required");
            else Check(Continue().GetProperty("status").GetString() == "partial", "no follow-up " + state);
        }
        // Cover nullable counts independently of terminal status and elapsed time.
        var metrics = JsonNode.Parse(movement)!;
        var review = metrics["actions"]!["review"]!.AsObject();
        review.Remove("outputLabels");
        review["outputs"] = JsonNode.Parse("""{"known":"boolean","progress":"integer","size":"integer","misses":"integer","retries":"integer"}""");
        foreach (string key in new[] { "yes", "no", "unknown" })
            review["nodes"]![key]!["values"] = JsonNode.Parse("""
                {"known":{"ref":"last","field":"available"},"progress":{"ref":"last","field":"count","fallback":-1},
                 "size":{"ref":"last","field":"total","fallback":-1},"misses":{"ref":"last","field":"skipped","fallback":-1},
                 "retries":{"ref":"last","field":"retry","fallback":-1}}
                """);
        var metricsProgram = Read(metrics.ToJsonString());
        foreach (var record in new CommunityProgram.TaskResult?[] { null, new("done", 1, 0, 0, 0, 10, 0),
            new("failed", 2, 0, 5, 0, null, null), new("partial", 3, 0, 2, 10, 10, 3) })
        {
            var result = metricsProgram.Run("review", destinationArgs, null, CancellationToken.None, _ => record).GetAwaiter().GetResult();
            var expected = new { known = record != null, progress = record?.Count ?? -1, size = record?.Total ?? -1,
                misses = record?.Skipped ?? -1, retries = record?.Retry ?? -1 };
            Check(JsonElement.DeepEquals(result.GetProperty("values"), JsonSerializer.SerializeToElement(expected)), "count fallbacks");
        }
        var rewards = Sample("reward-check");
        var reward = Read(rewards);
        foreach (var category in new[] { "daily", "mail" })
        {
            var offered = reward.Run(category, JsonElement.Parse("{}"), null, CancellationToken.None).GetAwaiter().GetResult();
            Check(offered.GetProperty("status").GetString() == "confirmation" &&
                offered.GetProperty("op").GetString() == "task." + category, "confirm one " + category);
            foreach (var (state, output, ms, claimed, empty, slow) in new[]
            {
                ("done", "reward.received", 29001, true, false, true),
                ("done", "reward.none", 29000, false, true, false),
                ("done", "other", 30001, false, false, true),
                ("partial", "reward.received", 30000, true, false, false),
                ("failed", "reward.received", 30000, false, false, false),
                ("missing", "", 0, false, false, false)
            })
            {
                var history = new HistoryRow(31, default, "rewards", "", "task." + state, 1, 1, ms, "");
                var log = ModuleLog.FromRun(history, new("rewards", Category: category), new(1, 0, 1, 0), null,
                    true, default, new() { ["result"] = output }, "", []);
                var check = reward.Run(category + "Result", JsonElement.Parse("""{"limit":30}"""), null, CancellationToken.None,
                    q => q == new CommunityProgram.TaskQuery(category, "claim", 900) ? CommunityProgram.TaskResult.From(log)
                        : throw new InvalidDataException()).GetAwaiter().GetResult();
                var expected = new { claimed, empty, seconds = state == "missing" ? -1 : (ms + 999) / 1000, slow };
                Check(check.GetProperty("status").GetString() == (state == "done" ? "success" : "partial") &&
                    JsonElement.DeepEquals(check.GetProperty("values"), JsonSerializer.SerializeToElement(expected)),
                    $"reward evidence and duration {category} {state} {ms}");
            }
        }
        var pending = request.Run("request", JsonElement.Parse("{}"), null, CancellationToken.None).GetAwaiter().GetResult();
        Check(pending.GetProperty("status").GetString() == "confirmation" &&
            pending.GetProperty("node").GetString() == "offer" && !pending.TryGetProperty("jobs", out _) &&
            pending.GetProperty("observations").GetArrayLength() == 0, "terminal patrol only proposes a route");
        Check(Read(nav.Replace("sprout-valley", "felis")).Actions.Count == 2, "alternate atlas");
        var signalPlugin = Read(signals);
        Check(signalPlugin.Actions.Count == 2 && signalPlugin.Capabilities.SequenceEqual(["scene.read"]), "world predicates");
        Reject(() => signalPlugin.Run("onFoot", JsonElement.Parse("{}"), null, CancellationToken.None)
            .GetAwaiter().GetResult(), "community.permission", "conditions need an observer");
        var condition = JsonNode.Parse(signals)!;
        foreach (var signal in CommunityProgram.WorldSignals)
        {
            condition["actions"]!["battle"]!["nodes"]!["check"]!["where"] = new JsonObject { [signal] = true };
            Check(Read(condition.ToJsonString()).Actions.ContainsKey("battle"), "signal " + signal);
        }
        Check(Read(guide).Actions.Count == 2, "scene routes at 30 second path limit");
        foreach (string page in new[] { "ap.menu", "ap.map", "ap.region" })
            Check(Read(world.Replace("ap.world", page)).Capabilities.SequenceEqual(["scene.read"]), "wait " + page);
        foreach (var (sample, tests) in new[] { (world, "cases"), (material, "action-cases"), (guide, "scene-cases"),
            (signals, "signal-cases"), (nav, "nav-cases"), (patrolRequest, "patrol-cases"), (movement, "task-cases"),
            (rewards, "reference-cases") })
        foreach (var test in JsonElement.Parse(Sample(tests)).EnumerateArray())
        {
            string field = test[0].GetString()!;
            var path = field.Split('.');
            var p = JsonNode.Parse(sample)!;
            var parent = path[..^1].Aggregate(p, (node, part) => node[part]!);
            parent[path[^1]] = JsonNode.Parse(test[1].GetRawText());
            Reject(() => Read(p.ToJsonString()), test[2].GetString()!, field);
        }

        var planner = Read(material);
        foreach (var test in JsonElement.Parse(Sample("calculations")).EnumerateArray())
        {
            string key = test[0].GetString()!;
            var args = planner.Actions[key].GetProperty("parameters").EnumerateObject()
                .ToDictionary(f => f.Name, f => f.Value.GetProperty("default"));
            foreach (var change in test[1].EnumerateObject()) args[change.Name] = change.Value;
            var data = JsonSerializer.SerializeToElement(args);
            var result = planner.Run(key, data, null, CancellationToken.None).GetAwaiter().GetResult();
            Check(JsonElement.DeepEquals(result.GetProperty("values"), test[2]), $"community calculation {test}");
            planner.ValidatePresets(JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement[]> { [key] = [data] }));
        }
        Reject(() => planner.ValidatePresets(JsonElement.Parse("""{"plan":[]}""")), "community.schema", "no presets");
        Reject(() => planner.ValidatePresets(JsonElement.Parse("""{"budget":[{"goal":0,"owned":2,"rate":4,"rounds":6}]}""")),
            "community.range", "preset bounds");
        Reject(() => Read(world).ValidatePresets(JsonElement.Parse("{}")), "community.permission", "saving without permission");
        Reject(() => Read(world).Run("main", JsonElement.Parse("""{"waitMs":1500}"""), null, CancellationToken.None)
            .GetAwaiter().GetResult(), "community.permission", "no observer");
        var mixed = JsonNode.Parse(material)!.AsObject();
        mixed["view"] = JsonNode.Parse(Sample("home-drafts"))!["view"]!.DeepClone();
        Check(Read(mixed.ToJsonString()).Actions.Count == 2, "panel with independent actions");
        mixed.Remove("view");
        mixed.Remove("presets");
        mixed["capabilities"] = new JsonArray();
        Check(Read(mixed.ToJsonString()).Capabilities.Length == 0, "pure calculations without access");

        var optional = JsonNode.Parse(world)!.AsObject();
        optional["entry"] = "check";
        optional["nodes"]!["check"] = JsonNode.Parse(
            """{"op":"branch","condition":{"param":"observeNow"},"onTrue":"observe","onFalse":"unknown"}""");
        optional["parameters"]!["observeNow"] = JsonNode.Parse("""{"type":"boolean","label":"Observe","default":false}""");
        var conditional = Read(optional.ToJsonString());
        var skipped = conditional.Run("main", JsonElement.Parse("""{"waitMs":2000,"observeNow":false}"""), null,
            CancellationToken.None).GetAwaiter().GetResult();
        Check(skipped.GetProperty("status").GetString() == "partial", "skipped observation needs no device");
        optional["capabilities"] = new JsonArray();
        Reject(() => Read(optional.ToJsonString()), "community.permission", "branch hides observation");
        Reject(() => planner.ValidatePresets(JsonElement.Parse("""{"plan":[{},{},{},{},{},{},{},{},{}]}""")),
            "community.schema", "preset limit");

        var action = JsonNode.Parse(world)!.AsObject();
        action.Remove("capabilities");
        action.Remove("schemaVersion");
        action["sources"] = new JsonArray("manual");
        action["label"] = "Check";
        var multi = new { schemaVersion = 1, capabilities = new[] { "scene.read" }, actions = new { first = action, second = action } };
        Check(Read(JsonSerializer.Serialize(multi)).Actions.Count == 2, "two manual commands");
        action["sources"] = new JsonArray("workflow");
        Reject(() => Read(JsonSerializer.Serialize(multi)), "community.schema", "workflow");
    }
}
