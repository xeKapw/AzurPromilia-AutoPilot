using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.WorldLevel;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void OverlayPins()
    {
        SusuRoutes();
        Check(OverlayRegion.ReceiptBlank(new(0, 0, 1280, 720)) == new Pixel(640, 597) &&
            OverlayRegion.ReceiptBlank(new(0, 0, 1920, 1080)) == new Pixel(960, 896) &&
            OverlayRegion.ReceiptBlank(new(0, 0, 2560, 1440)) == new Pixel(1280, 1195),
            "receipt clicks stay below the instruction across common resolutions");
        Check(OverlayRegion.ReceiptBlank(new(240, 90, 1920, 1080)) == new Pixel(1200, 986) &&
            OverlayRegion.ReceiptBlank(new(0, 0, 3440, 1440)) == new Pixel(1720, 1195) &&
            OverlayRegion.ReceiptBlank(new(7, 13, 2021, 1137)) == new Pixel(1017, 956),
            "receipt clicks follow the active game area with bars, ultrawide and odd window sizes");
        Check(OverlayRegion.UidBounds(new(0, 0, 1920, 1080)) == new PixelRect(104, 1042, 232, 38) &&
            OverlayRegion.UidBounds(new(0, 0, 960, 540)) == new PixelRect(52, 521, 116, 19) &&
            OverlayRegion.UidBounds(new(-1280, 36, 1280, 720)) is { X: -1211, Right: -1056, Bottom: 756 } &&
            OverlayRegion.UidBounds(new(0, 0, 2560, 1080)) is { X: 104, Right: 448, Bottom: 1080 },
            "UID masking follows the content origin and covers both HUD scaling conventions");
        Check(OverlayEdge.Project(20, 40, 320, 16, 24) == null && OverlayEdge.Project(0, 0, 320, 16, 24) == null, "visible pins stay in place");
        Check(OverlayEdge.Project(0, -288, 320, 16, 24) == (0, -144), "north edge relative to player");
        Check(OverlayEdge.Project(-288, 144, 320, 16, 24) == (-144, 72), "preserve bearing at west edge");
        var diagonal = OverlayEdge.Project(500, 500, 320, 16, 24)!.Value;
        Close(diagonal.X, 136 + 8 / Math.Sqrt(2), "icon inside rounded corner");
        Close(diagonal.X, diagonal.Y, "corner preserves diagonal bearing");
        string? Region(params string[] keys) => OverlayRegion.Read(keys, false);
        var expanded = new MapCatalog(["I", "II", "III", "IV", "V", "VI"],
            [new("a", "aCard", "levelA"), new("b", "bCard", "levelB", 3), new("c", "cCard")]);
        Check(expanded.SupportsLevel("a", 6) && !expanded.SupportsLevel("a", 7) &&
            expanded.SupportsLevel("b", 3) && !expanded.SupportsLevel("b", 4) &&
            !expanded.SupportsLevel("c", 1), "difficulty availability follows each region's resources");
        Check(LevelReading.Confirm(["level5", "levelCurrent"], 0) == 5 &&
            LevelReading.Confirm(["level2", "levelEnable"], 0) == null, "only active difficulty proves the initial and verified levels");
        Check(LevelReading.Confirm(["level4", "levelEnable"], 4) == 4 &&
            LevelReading.Confirm(["level5", "levelCurrent"], 4) == null, "ignore stale carousel frame");
        Check(LevelReading.Confirm(["level1", "level2", "levelEnable"], 1) == null &&
            LevelReading.Confirm(["level1", "levelCurrent", "levelEnable"], 1) == null &&
            LevelReading.Confirm(["level1"], 1) == null, "ignore ambiguous difficulty and animation");
        Check(Region("mapSwitch", "mapName.sprout-valley") == "sprout-valley", "browse valley over selected city");
        Check(Region("mapSwitch", "mapName.felis") == "felis", "browse city over selected valley");
        Check(Region("worldTitle", "felisCard", "mapName.felis") == null, "world card is not a region title");
        Check(Region("mapSwitch", "mapName.felis", "mapName.sprout-valley") == null, "conflicting regions suppress pins");
        Check(Region("mapSwitch", "mapTools") == "", "missing title requires terrain verification");
        Check(OverlayRegion.Card(["worldTitle", "felisCard"], "felis") == "felisCard" &&
            OverlayRegion.Card(["worldTitle", "sproutCard"], "sprout-valley") == "sproutCard",
            "a single recognized destination card suffices on the world map");
        Check(OverlayRegion.Card(["mapSwitch", "worldTitle", "felisCard"], "felis") == null &&
            OverlayRegion.Card(["worldTitle", "sproutCard"], "felis") == null &&
            OverlayRegion.Card(["worldTitle", "danger", "felisCard"], "felis") == null &&
            OverlayRegion.Card(["worldTitle", "mapName.felis"], "felis") == null,
            "a regional title, unrelated card or danger prompt cannot trigger selection");
        PixelRect label = new(30, 10, 200, 60), box = new(76, 21, 73, 27);
        string[] names = ["abcd"];
        var pieces = InteractionRows.Lines([new("ab", new(76, 21, 32, 27)), new("cd", new(112, 21, 37, 27))], label);
        Check(OverlayRegion.RetryLabel(pieces, label, names) == box &&
            OverlayRegion.RetryLabel([new("abxd", box)], label, names) == box,
            "a split or one-character OCR error retains the actual bounds");
        Check(OverlayRegion.RetryLabel([new("axyd", box)], label, names) == null &&
            OverlayRegion.RetryLabel([new("abc", box)], label, names) == null &&
            OverlayRegion.RetryLabel([new("abcd", box), new("abxd", box)], label, names) == null &&
            OverlayRegion.RetryLabel([new("abcd", box with { Y = 300 })], label, names) == null &&
            OverlayRegion.RetryLabel([new("abxd", box, .3)], label, names) == null,
            "never guess from short, ambiguous, outside or weak region text");
        Check(OverlayRegion.WrongRegion(["mapSwitch", "mapName.felis"], "sprout-valley") &&
            !OverlayRegion.WrongRegion(["mapSwitch", "mapName.felis", "mapName.sprout-valley"], "felis") &&
            !OverlayRegion.WrongRegion(["mapSwitch"], "felis"), "only an unambiguous wrong region forces the selector");
        Check(Geometry.AwaitTeleport(100, 1768) && Geometry.AwaitTeleport(100, 3099) &&
            !Geometry.AwaitTeleport(100, 3100), "allow three seconds of captured frames after a teleport click");
        var trip = new TeleportWindow(100);
        Check(trip.NextCrestAt == null && !trip.ShouldReportUnknown(600, false), "observe full scenes until a crest appears");
        trip.ObserveCrest(900, true);
        Check(trip.NextCrestAt == 1900, "first crest starts one-second polling");
        trip.ObserveCrest(1900, true);
        Check(trip.NextCrestAt == 2900, "continued loading renews only the crest poll");
        trip.ObserveCrest(2900, false);
        Check(trip.NextCrestAt == null && !trip.ShouldReportUnknown(2900, false) && !trip.ShouldReportUnknown(5899, false),
            "a missed crest resumes full observation immediately with fresh fade tolerance");
        trip = new TeleportWindow(100);
        Check(!trip.ShouldReportUnknown(600, false) && !trip.ShouldReportUnknown(1100, true) &&
            !trip.ShouldReportUnknown(201000, true) && !trip.Expired(201000), "confirmed loading has no time limit");
        Check(!trip.ShouldReportUnknown(202000, false) && !trip.ShouldReportUnknown(204999, false) &&
            trip.ShouldReportUnknown(205000, false) && !trip.ShouldReportUnknown(205245, false) &&
            !trip.ShouldReportUnknown(405000, false) && !trip.Expired(405000), "unknown transit reports once without expiring");
        Check(!trip.ShouldReportUnknown(406000, true) && !trip.ShouldReportUnknown(407000, false) &&
            trip.ShouldReportUnknown(410000, false), "recognized loading resets the diagnostic for a new unknown interval");
        trip.World(411000);
        trip.World(445000);
        Check(trip.Locating && !trip.Expired(470999) && trip.Expired(471000), "reopening the map cannot renew the landing minute");
        var direct = new TeleportWindow(100);
        direct.ExcludeInputWait(10000);
        direct.World(900);
        Check(!direct.Expired(60899) && direct.Expired(60900), "direct world return starts a fresh minute without loading evidence");
        direct.ExcludeInputWait(7200);
        direct.World(62000);
        Check(!direct.Expired(68099) && direct.Expired(68100), "input outage excludes only the suspended landing time");
        Check(!OverlayRegion.LoadingView("ap.unknown", "ap.subscription", false, false, true) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.monthlyReceipt", false, false, true) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.receipt", false, false, true),
            "an identified subscription or receipt takes priority over a pending teleport");
        Check(OverlayRegion.LoadingView("ap.unknown", "ap.unknown", false, false) &&
            OverlayRegion.LoadingView("ap.map", null, false, false, true) &&
            !OverlayRegion.LoadingView("ap.map", null, false, false) &&
            !OverlayRegion.LoadingView("ap.world", null, true, false, true) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.cost", false, false, true) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.reconnect", false, false, true) &&
            OverlayRegion.LoadingView("ap.world", null, false, false) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.unknown", false, true) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.reconnect", false, false) &&
            !OverlayRegion.LoadingView("ap.unknown", "ap.cost", false, false) &&
            !OverlayRegion.LoadingView("ap.world", null, true, false), "loading art never overrides explicit prompts or a world HUD");
        var trail = new PatrolTrail();
        var first = trail.Read(1, 1, 2, [new(1, 1), new(2, 2)]);
        Check(first == trail.Read(1, 1, 2, []), "unchanged trail reuses snapshot");
        Check(first == trail.Read(1, 1, 3, [new(2, 2, true)]), "stationary pulse keeps the same rendered path");
        Check(trail.Read(1, 1, 4, [new(2, 2), new(2, 2, true), new(3, 3)]).Length == 3 && first.Length == 2,
            "rolling samples append without duplicating pulse or mutating published trail");
        Check(trail.Read(1, 1, 9, [new(4, 4)]).Length == 1, "missing history breaks trail");
        Check(trail.Read(1, 2, 1, [new(5, 5)]).Single().X == 5, "next patrol round clears trail");
        Check(trail.Read(2, 2, 1, [new(6, 6)]).Single().X == 6, "next run clears trail");
        var segmentTrail = new PatrolTrail();
        Check(segmentTrail.Read(2, 2, 2, [new(6, 6), new(80, 90), new(81, 90)])
            .SequenceEqual([new WorldPoint(80, 90), new WorldPoint(81, 90)]),
            "new chest segment excludes the previous departure from the rolling track");
        Discovery Pin(long id, string kind, string? review = null) => new(id, DateTimeOffset.UnixEpoch,
            kind, new(250, 400), "felis", "mini", "", review);
        var found = new DiscoverySnapshot([
            Pin(1, "discovery.egg"), Pin(2, "discovery.special"), Pin(3, "discovery.egg", "caught"),
            Pin(4, "discovery.special", "falsePositive"), Pin(5, "discovery.special") with { Detail = "encounter|unknown" },
            Pin(6, "discovery.egg") with { MapId = "sprout-valley" }, Pin(7, "discovery.egg") with { Position = new(-1, 25) }
        ], new Dictionary<long, DiscoveryMeasurement>());
        var atlas = new AtlasInfo("felis");
        var day = DiscoverySnapshot.ScanDay(DateTimeOffset.UnixEpoch);
        Check(found.OverlayPins(atlas, true, true, day).Select(d => d.Id).SequenceEqual([1L, 2L]), "overlay filters reviews and locations");
        Check(found.OverlayPins(atlas, true, false, day).Single().Id == 1, "only eggs");
        Check(found.OverlayPins(atlas, false, true, day).Single().Id == 2, "only specials");
        Check(found.OverlayPins(atlas, true, true, day, includeCaught: true).Select(d => d.Id).SequenceEqual([1L, 2L, 3L]),
            "capture toggle includes caught points and excludes false positives and other maps");
        Check(found.OverlayPins(new(), true, true, day).Single().Id == 6, "overlay switches atlas");
        Check(found.OverlayPins(atlas, true, true, day.AddDays(1)).Length == 0, "both scan layers expire");
        var scanPins = found with { Rows = [.. found.Rows, Pin(8, "discovery.special") with { Source = "farm_shiny:A:8" }] };
        Check(scanPins.OverlayPins(atlas, false, true, day).Length == 2 &&
            scanPins.OverlayPins(atlas, false, true, day, OverlaySource.Shiny).Single().Id == 8 &&
            scanPins.OverlayPins(atlas, false, true, day, OverlaySource.Patrol).Single().Id == 2, "special pins follow active task");
        var reset = new DateTimeOffset(2026, 12, 20, 4, 0, 0, TimeSpan.FromHours(8));
        Check(DiscoverySnapshot.ScanDay(reset.ToUniversalTime()) == reset.Date &&
            DiscoverySnapshot.ScanStartMs(reset.ToOffset(TimeSpan.FromHours(-5))) == reset.ToUnixTimeMilliseconds(),
            "discovery reset follows Beijing even for foreign timestamps");
        Check(DiscoverySnapshot.ScanStartMs(reset) == reset.ToUnixTimeMilliseconds() &&
            DiscoverySnapshot.ScanStartMs(reset.AddMilliseconds(-1)) == reset.AddDays(-1).ToUnixTimeMilliseconds(), "line holds reset at 04:00");
        var pose = new OverlayPose();
        Check(pose.Read(1499, 1000, new(1, 2)) == (new WorldPoint(1, 2), false) &&
            pose.Read(1500, 0, null) == (new WorldPoint(1, 2), true) && pose.Read(2000, 1000, new(1, 2)).Point == null,
            "overlay fades from measurement time and stale samples never extend it");
        pose.Read(2100, 2100, new(1, 2));
        pose.Reset();
        Check(pose.Read(2150, 0, null).Point == null, "overlay clears on transition");
        var node = new WikiPoint("test", "felis", "kibo", "ABC", 3541.572, 6129.9524);
        var nest = node with { Id = "felis/world_reborn_pos.json:150201", Layer = "refresh_egg" };
        Check(nest.PickupId() == "promilia:101:egg:150201" &&
            (node with { Id = "felis/worldmap_101.json:300031", Layer = "fixed_egg" }).PickupId() == "fixed:300031" &&
            (node with { Map = "sprout-valley", Id = "sprout-valley/world_reborn_pos.json:100701", Layer = "daily_chest" }).PickupId() == "chest-100-100701",
            "wiki pickups use scene and source ids");
        Check((nest with { Map = "sprout-valley" }).PickupId() == null && (nest with { Layer = "fixed_egg" }).PickupId() == null &&
            (nest with { Layer = "chest" }).PickupId() == null, "reject mismatched pickup map, table and permanent chest");
        var pos = node.Position(atlas);
        Check(Math.Abs(pos.X / atlas.MetersPerPixel - 3541.57) < .01 && Math.Abs(pos.Y / atlas.MetersPerPixel - 2062.05) < .01, "wiki to atlas orientation");
        var wiki = new WikiMap("1", default, [node, node with { Id = "2", Layer = "chest" }, node with { Map = "sprout-valley" }]);
        Check(wiki.Select(atlas, ["kibo"], null, [], true).Single() == node, "all species on active atlas");
        Check(!wiki.Select(atlas, ["kibo"], null, ["test"], true).Any(), "hide completed wiki point");
        Check(wiki.Select(atlas, ["kibo", "chest"], [], ["2"], false).Single().Id == "2", "empty slots keep non-species layers");
        Check(wiki.Targets(atlas, ["kibo:abc", "chest", "discovery.egg"], []).Select(p => p.Id).SequenceEqual(["test", "2"]),
            "custom targets mix species and resources on this atlas without display filters");
        Check(!wiki.Targets(atlas, ["kibo:AB", "chest"], ["2"]).Any(), "custom targets exclude partial names and collected points");
        Check(wiki.Targets(atlas, ["kibo:other", "kibo"], []).Single() == node, "whole layer includes every species once");
        var mixed = wiki with { Points = [node, node with { Id = "group", Name = "小浮蝶、幻蝶", Pets = ["1", "2"] }, node with { Id = "single", Name = "浮蝶" }] };
        var slots = WikiMap.Slots([" ABC ", "", "abc", "浮蝶"]);
        Check(slots.Length == 8 && slots[2] == "" && slots[3] == "浮蝶", "dedup keeps slot numbers");
        Check(mixed.Select(atlas, ["kibo"], slots, [], true).Select(p => p.Id).SequenceEqual(["test", "single"]), "union without partial matches");
        Check(mixed.Select(atlas, ["kibo"], ["幻蝶", "小浮蝶"], [], true).Single().Id == "group", "shared spawn once");
        Check(mixed.Select(atlas, ["kibo"], ["幻蝶"], [], true).Single().Pets is ["2"], "only selected portrait on shared spawn");
        var sites = mixed with { Points = [.. mixed.Points, node with { Id = "daily", Layer = "daily_chest" },
            node with { Id = "other", Map = "sprout-valley", Layer = "chest" }] };
        Check(sites.Select(atlas, ["kibo"], ["小浮蝶"], [], true, ["kibo:幻蝶", "daily_chest"]).ToArray() is
            [{ Id: "group", Pets: ["1", "2"] }, { Id: "daily" }], "extra targets merge shared portraits without duplicate pins");
        Check(sites.Select(atlas, [], null, ["daily"], true, ["kibo:幻蝶", "daily_chest"]).Single().Pets is ["2"] &&
            sites.Select(atlas, ["daily_chest"], null, ["daily"], false, ["daily_chest"]).Single().Id == "daily",
            "custom visibility respects species, collected visibility and existing layers");
        long resetMs = reset.ToUnixTimeMilliseconds();
        var marks = new Dictionary<string, long>
        {
            ["test"] = resetMs - 900_001, ["group"] = resetMs - 2, ["daily"] = resetMs - 2, ["other"] = 0, ["unknown"] = 0
        };
        var before = sites.ActiveMarks(marks, resetMs - 2);
        Check(before.Active.SetEquals(marks.Keys) && before.NextMs == resetMs - 1, "first kibo expires one millisecond before reset");
        var last = sites.ActiveMarks(marks, resetMs - 1);
        Check(last.Active.SetEquals(["group", "daily", "other", "unknown"]) && last.NextMs == resetMs,
            "each kibo expires at exactly fifteen minutes; daily chest lasts until Beijing 04:00");
        var after = sites.ActiveMarks(marks, resetMs);
        Check(after.Active.SetEquals(["group", "other", "unknown"]) && after.NextMs == resetMs + 899_998,
            "daily reset leaves the newer kibo on its own timer");
        var permanent = sites.ActiveMarks(marks, resetMs + 899_998);
        Check(permanent.Active.SetEquals(["other", "unknown"]) && permanent.NextMs == long.MaxValue && marks.Count == 5,
            "keep ordinary and unknown marks without mutating the input or scheduling a refresh");
        Check(sites.ActiveMarks(new() { ["daily"] = resetMs }, resetMs).NextMs == reset.AddDays(1).ToUnixTimeMilliseconds(),
            "a chest marked at reset belongs to the new day");
        Check(sites.Marked(last.Active, "", null).Select(p => p.Id).SequenceEqual(["group", "daily", "other"]) &&
            sites.Marked(last.Active, "felis", null).Length == 2, "all marked Wiki points or just the selected map");
        Check(sites.Marked(last.Active, "", []).Length == 0 && sites.Marked(last.Active, "", ["discovery.egg", "kibo:浮蝶"]).Length == 0,
            "empty targets, scans, partial names and unmarked sites select nothing");
        var marked = sites.Marked(last.Active, "felis", ["kibo:幻蝶", "daily_chest", "chest", "discovery.special"]);
        Check(marked is [{ Id: "group", Pets: ["2"] }, { Id: "daily" }] &&
            sites.Marked(last.Active, "", ["kibo:幻蝶", "kibo"]).Single().Pets is ["1", "2"],
            "marked targets share species, portrait and whole-layer rules");
        Check(mixed.SpeciesNames().Length == 4 && WikiMap.Suggestions(["小浮蝶", "浮云", "浮", "浮蝶"], "浮", ["浮云"]).SequenceEqual(["浮", "浮蝶", "小浮蝶"]), "exact prefix substring and exclude taken");
        var rows = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>("""
            [{"id":"a","category":"capturable_kibo","displayName":"A","map":{"lng":5,"lat":1}},
             {"id":"a:path:0","category":"kibo_spawn","displayName":"A","map":{"lng":4,"lat":1},
              "capture":{"entries":[{"petId":"500313"},{"petId":500313},{"petId":"../bad"},{"petId":"500123"}]}},
             {"id":"b","category":"egg","displayName":"story","map":{"lng":4,"lat":1}},
             {"id":"c","category":"chest","displayName":"invalid","map":{"lng":-1,"lat":1}}]
            """);
        var spawn = WikiDownload.Parse("felis", rows, default, default, default).Single();
        Check(spawn.Id == "felis/a:path:0", "exclude parent, story eggs and invalid coordinates");
        Check(spawn.Pets!.SequenceEqual(["500313", "500123"]), "unique valid portrait IDs in source order");
        Check(WikiMap.Icon("daily_chest") == "chest" && WikiMap.Icon("fixed_egg") == WikiMap.Icon("refresh_egg") &&
            WikiMap.Icon("kibo_puzzle") == "kibo-puzzle", "shared and hyphenated wiki markers");
        var here = new WorldPoint(100, 100);
        var eggScan = Pin(1, "discovery.egg") with { Position = new(145, 160) };
        var specialScan = Pin(2, "discovery.special") with { Position = new(180, 100) };
        var egg = new OverlayPin(eggScan.Position, eggScan.Kind, eggScan);
        var special = new OverlayPin(specialScan.Position, specialScan.Kind, specialScan);
        var caught = egg with { Position = new(130, 100), Done = true };
        var ordinary = new OverlayPin(new(110, 100), "kibo", Wiki: node);
        OverlayPin[] targets = [new(new(101, 100), "chest"), caught, ordinary, special, egg];
        Check(OverlayPin.Nearest(targets, here, maxMeters: 75) == caught, "capture chooses nearest discovery record");
        Check(OverlayPin.Nearest([special, egg], here, maxMeters: 75) == egg, "capture includes exactly 75 meters");
        Check(OverlayPin.Nearest([special, egg], here, maxMeters: 74.99) == null, "capture excludes beyond range");
        Check(OverlayPin.Nearest([caught], here, maxMeters: 75) == caught, "caught target remains available for undo");
        Check(OverlayPin.Nearest(targets, here, "special") == special, "special mode excludes ordinary kibo");
        Check(OverlayPin.Nearest(targets, here, "egg") == egg, "egg mode excludes caught targets");
        Check(OverlayPin.Nearest(targets, here, "both") == egg, "combined mode chooses nearest across both kinds");
        foreach (string layer in new[] { "kibo", "refresh_egg", "fixed_egg" })
        {
            var resource = new OverlayPin(new(101, 100), layer, Wiki: node with { Layer = layer });
            Check(OverlayPin.Nearest([resource, egg], here, maxMeters: 75) == egg, "capture selects discoveries over closer wiki points");
            Check(OverlayPin.Nearest([resource, egg], here, "egg") == egg &&
                OverlayPin.Nearest([resource, egg], here, "both") == egg, "egg tracking selects discoveries over closer wiki points");
            Check(OverlayPin.Nearest([resource], here, maxMeters: 75) == null &&
                OverlayPin.Nearest([resource], here, "both") == null, "wiki points alone give no capture or tracking candidate");
        }
        Check(OverlayPin.Nearest([egg with { Scan = null }], here, maxMeters: 75) == null &&
            OverlayPin.Nearest([special with { Scan = null }], here, "special") == null,
            "capture and tracking require a discovery record");
        Check(OverlayPin.Nearest(targets, here, "none") == null && OverlayPin.Nearest([], here, "both") == null,
            "disabled tracking and missing targets produce no target");
        Check(OverlayPin.NextMode("special") == "egg" && OverlayPin.NextMode("egg") == "both" &&
            OverlayPin.NextMode("both") == "none" && OverlayPin.NextMode("none") == "special", "four tracking modes cycle in order");
        Check(OverlayPin.NextMode("both", true) == "custom" && OverlayPin.NextMode("custom", true) == "none" &&
            OverlayPin.NextMode("none", true) == "special", "configured targets insert custom tracking after both");
        Check(OverlayPin.NormalizeTargets(null).SequenceEqual(Enumerable.Repeat("", 10)), "missing targets give ten empty slots");
        var custom = OverlayPin.NormalizeTargets([" discovery.special ", "chest", "chest", "kibo: ABC ", "kibo:abc",
            "kibo:  ", "unknown", "discovery.egg", "kibo:浮蝶", "fixed_egg", "challenge"]);
        Check(custom.SequenceEqual(["discovery.special", "chest", "", "kibo:ABC", "", "", "", "discovery.egg", "kibo:浮蝶", "fixed_egg"]),
            "custom targets preserve slot numbers, clear duplicates and invalid entries, and truncate at ten");
        var chest = new OverlayPin(new(190, 100), "chest", Wiki: node with { Layer = "chest" });
        Check(OverlayPin.Nearest([special, ordinary, egg], here, "custom") == ordinary &&
            OverlayPin.Nearest([chest, caught, egg], here, "custom") == egg, "custom tracking ranks scans and wiki points by distance");
        Check(OverlayPin.Nearest([caught, ordinary with { Done = true }, chest], here, "custom") == chest &&
            OverlayPin.Nearest([caught, chest], here, "custom", 75) == null, "custom tracking skips completed points and respects range");
        var distant = special with { Position = new(300, 100) };
        var selected = OverlayPin.CustomPins([special, caught, egg], wiki, atlas, ["discovery.egg", "chest"], []);
        Check(selected.Length == 2 && selected[0] == egg && selected[1].Wiki?.Id == "2", "combine selected unfinished scan and Wiki pins");
        Check(OverlayPin.CustomMark(ordinary, egg, 3000, here, here) == (egg with { Done = true }), "undo at three seconds and 75 meters");
        Check(OverlayPin.CustomMark(ordinary, egg, 3001, here, here) == ordinary, "expired undo marks next point");
        Check(OverlayPin.CustomMark(ordinary, egg, 100, here, distant.Position) == null &&
            OverlayPin.CustomMark(egg, null, 0, distant.Position, here) == null, "check distance at key press and processing");
        KiboSite teleport = new("tp", "tp", "", "", 1100, 400, 0, true, null, []);
        Check(distant.PreferTeleport(here, [teleport], .25), "teleport comparison converts atlas pixels to meters");
        Check(!distant.PreferTeleport(here, [teleport], .5), "teleport comparison uses the current map scale");
        Check(!distant.PreferTeleport(here, [teleport with { X = 800 }], .25), "saving exactly 100 meters gives no teleport hint");
        Check(!distant.PreferTeleport(here, [teleport with { X = 799.96 }], .25) &&
            distant.PreferTeleport(here, [teleport with { X = 800.04 }], .25), "teleport must save more than 100 meters");
        Check(!special.PreferTeleport(here, [teleport with { X = 720 }], .25), "nearby targets stay direct even beside a teleport");
        Check(!distant.PreferTeleport(here, [], .25) &&
            !distant.PreferTeleport(here, [teleport with { Teleportable = false }], .25), "missing or nonteleportable sites give no hint");
    }
}
