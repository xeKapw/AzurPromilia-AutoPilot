using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static KiboSite Site(string id, double x, double y = 100, string kind = "special") =>
        new(id, kind, "", id, x, y, 1, false, null, []);

    private static void DiscoveryGroups()
    {
        Check(Apap.Games.AzurPromilia.Vision.PartyEvidence.LowSlots(0, .39, .4) == 2 &&
            !Apap.Games.AzurPromilia.Vision.PartyEvidence.Restored(2, .8, .35, .9) &&
            Apap.Games.AzurPromilia.Vision.PartyEvidence.Restored(2, .8, .9, .9), "rest checks only injured slots");
        var resetDay = new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.FromHours(8));
        Check(GameDay.Of(resetDay.AddMilliseconds(-1)) == new DateOnly(2026, 12, 14) &&
            GameDay.Of(resetDay) == new DateOnly(2026, 12, 15), "boss reset at 04:00");
        DateTimeOffset noon = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        DiscoveryMeasurement Sample(long id, double x, int rank = 205, DiscoveryProof? proof = null) =>
            new(new(id, noon, "discovery.special", new(x, 100), "felis", "patrol:7", ""), rank, proof);
        static DiscoveryProof Track(string id, params string[] peers) => new(id, peers, 0, 900, null, null);
        var service = new KiboResources();
        long[] Ids(params DiscoveryMeasurement[] rows) => service.Group(rows).Rows.Select(d => d.Id).ToArray();

        var a = Sample(1, 100, 208);
        var b = Sample(2, 103);
        var reset = new DateTimeOffset(2026, 12, 16, 4, 0, 0, TimeSpan.FromHours(8));
        var beforeReset = reset.AddTicks(-1);
        Check(Ids(a, b with { Item = b.Item with { Time = beforeReset } }).Length == 1, "midnight keeps the same scan day");
        var refreshed = service.Group([a with { Item = a.Item with { Time = beforeReset, Review = "caught" } },
            b with { Item = b.Item with { Time = reset } }]);
        Check(refreshed.Rows is [{ Id: 2 }, { Id: 1 }] && refreshed.OverlayPins(new("felis"), true, true,
            DiscoverySnapshot.ScanDay(reset)).Single().Id == 2, "04:00 rescan survives previous collection");
        var farm = b with { Item = b.Item with { Plugin = "farm" } };
        var alert = farm with { Item = farm.Item with { Id = 15, Detail = "encounter|3|unknown" } };
        var snapshot = service.Group([a, farm, alert]);
        Check(snapshot.Rows.Count == 3 && !snapshot.Measurements.ContainsKey(15),
            "patrol, farm and battle stay separate and the alert is not a habitat fix");
        var note = a.Item with { Detail = "discovery.near|12|7|review" };
        Check(DiscoveryCounts.Read(note) is { Key: "discovery.near", Mini: 12, World: 7, Reviewed: true },
            "localized evidence keeps independent counts");
        Check(DiscoveryCounts.Read(note with { Source = "manual" }) == null &&
            DiscoveryCounts.Read(note with { Detail = "previous note" }) == null, "preserve existing personal text");
        Check(Ids(a, b, Sample(3, 106)).SequenceEqual([3L, 1]), "strongest anchor prevents chained merging");
        Check(Ids(a, b with { Item = b.Item with { Kind = "discovery.egg" } }).Length == 2, "egg and special");
        Check(Ids(a, b with { Item = b.Item with { MapId = "sprout-valley" } }).Length == 2, "map scope");
        Check(Ids(a, b with { Item = b.Item with { Source = "manual" } }).Length == 2, "manual entry");
        Check(Ids(a, b with { Item = b.Item with { Source = "patrol:8" } }).SequenceEqual([1L]), "same day across runs");
        var scanned = note with { Source = KiboResources.Origin(19, exploring: true) };
        Check(KiboResources.RunId(scanned) == 19 && DiscoveryCounts.Read(scanned)?.World == 7, "exploration evidence");
        Check(Ids(a, b with { Item = b.Item with { Source = scanned.Source } }).SequenceEqual([1L]), "patrol and exploration deduplicate");
        Check(KiboResources.RunId(note with { Source = "explore:0" }) == null, "reject invalid exploration origin");
        Check(Ids(a, Sample(3, 106), Sample(4, 103, 102)).Length == 2, "ambiguous bearing between sites");
        var left = Sample(1, 100, 208, Track("l", "r"));
        var right = Sample(2, 101, 207, Track("r"));
        Check(Ids(left, right).Length == 2, "co-visible tracks stay independent");
        var hint = b with { Item = b.Item with { Kind = KiboResources.SuspectSpecial, Detail = "discovery.reviewCandidate|1|0" },
            Quality = 0, Proof = Track("hint") with { Estimate = new(b.Item.Position, b.Item.Position) } };
        var eggHint = hint with { Item = hint.Item with { Id = 3, Kind = KiboResources.SuspectEgg } };
        var hints = service.Group([hint, eggHint, hint with { Item = hint.Item with { Id = 4 } }]);
        Check(hints.Rows.Count == 2 && !hints.IsFirstSighting(2) && DiscoveryCounts.Read(hint.Item) is { World: 0 } &&
            hints.OverlayPins(new("felis"), true, true, DiscoverySnapshot.ScanDay(noon)).Length == 0,
            "replay candidates deduplicate within type without confirmation or alerts");
        var liveHints = service.Group(new[] { hint, eggHint }.Select(h => h with
            { Item = h.Item with { Detail = "discovery.patrolPreview|2|1" } }).ToArray());
        var day = DiscoverySnapshot.ScanDay(noon);
        var livePage = service.MapPage(liveHints, 1, 10, id => new(id, "v1", []));
        Check(livePage.Items is [{ Kind: KiboResources.SuspectEgg, PreviewKind: "discovery.egg" },
            { Kind: KiboResources.SuspectSpecial, PreviewKind: "discovery.special" }] &&
            !liveHints.IsFirstSighting(2) && !liveHints.IsFirstSighting(3) &&
            liveHints.OverlayPins(new("felis"), true, true, day).Length == 0, "preview leaves stored kinds and alerts unchanged");
        Check(liveHints.PatrolPreviews(new("felis"), day, 7).ToArray() is
            [{ Layer: "discovery.egg", Capturable: false }, { Layer: "discovery.special", Capturable: false }] &&
            !liveHints.PatrolPreviews(new("felis"), day, 8).Any() && !hints.PatrolPreviews(new("felis"), day, 7).Any(),
            "preview icons are display only and expire on review or route change");
        Check(Ids(a, hint, eggHint).SequenceEqual([3L, 1]) && Ids(hint, a).SequenceEqual([1L]) &&
            Ids(left, hint with { Proof = hint.Proof! with { Peers = ["l"] } }).Length == 2,
            "confirmed match suppresses a hint in either order, never a co-visible peer");
        Check(Ids(a, hint with { Item = hint.Item with { Time = noon.AddDays(1) } }).Length == 2 &&
            Ids(a, hint with { Item = hint.Item with { MapId = "sprout-valley" } }).Length == 2,
            "review hints stay within the original map and game day");
        var knownEgg = a with { Item = a.Item with { Kind = "discovery.egg" },
            Proof = Track("live") with { FirstMs = 100, LastMs = 22200, Aliases = ["part"] } };
        var during = eggHint with { Item = eggHint.Item with { Position = new(158, 100) },
            Proof = Track("replay") with { FirstMs = 13100, LastMs = 13100, Estimate = new(new(90, 100), new(226, 100)) } };
        Check(Ids(knownEgg, during).SequenceEqual([1L]) &&
            Ids(knownEgg, during with { Proof = during.Proof! with { EggRemainder = true } }).Length == 2 &&
            Ids(knownEgg, during with { Proof = during.Proof! with { Peers = ["part"] } }).Length == 2,
            "a replay midway through a long observation can explain the same egg but not a co-visible fragment");
        var secondEgg = knownEgg with { Item = knownEgg.Item with { Id = 5, Position = new(124, 100) },
            Proof = Track("another") with { LastMs = 22200 } };
        Check(Ids(knownEgg, secondEgg, during).Length == 3 &&
            Ids(knownEgg, during with { Proof = during.Proof! with { FirstMs = 32000, LastMs = 32000 } }).Length == 2,
            "a direction that fits two eggs or a stale interval remains unresolved");
        var span = PatrolEstimate.Bearing(new("felis"), new(40, 100), 1, 0, .5845, 73);
        Check(span.Start.X < 100 && span.End.X is > 113 and < 120, "3D distance bounds a bearing without becoming planar distance");
        var pending = Sample(31, 85, 1, Track("rim") with { Estimate = span });
        pending = pending with { Item = pending.Item with { Detail = "discovery.estimate|7|6" } };
        var sites = new KiboMap("felis", "v1", [Site("target", 100), Site("far", 140)]);
        var preview = service.MapPage(service.Group([pending], _ => sites), 1, 10, _ => sites);
        Check(preview.Items is [{ Position.X: 100, Habitat: null, Counts.Key: "discovery.estimate" }],
            "one feasible habitat yields a labelled preview without a measured association");
        var ambiguous = sites with { Sites = [Site("target", 100), Site("other", 110)] };
        Check(service.Group([pending], _ => ambiguous).Rows.Single().Position.X == 85, "preserve ambiguity on one ray");
        var crossing = Sample(32, 100, 1, Track("cross") with { FirstMs = 13000, LastMs = 16000,
            Estimate = new(new(100, 60), new(100, 130)) });
        Check(service.Group([pending, crossing], _ => ambiguous).Rows is [{ Position.X: 100 }] &&
            service.Group([pending, crossing with { Proof = crossing.Proof! with { Peers = ["rim"] } }], _ => ambiguous).Rows.Count == 2,
            "a second bearing resolves one shared site without merging co-visible tracks");
        Check(Ids(pending, pending with { Item = pending.Item with { Id = 35, Source = "patrol:8" } }).Length == 2,
            "coincident display midpoints alone cannot merge unrelated sightings");
        var precise = Sample(33, 101, 205, Track("measured") with { FirstMs = 3200, LastMs = 4200 });
        Check(Ids(precise, pending).SequenceEqual([33L]) && Ids(precise, precise with {
            Item = precise.Item with { Id = 34, Position = new(110, 100) } }, pending).Length == 3,
            "only an unambiguous short handoff can replace a distant preview");
        var outside = pending with { Proof = pending.Proof! with { Unlocated = true } };
        var outsideBatch = service.Group([outside]);
        Check(service.MapPage(outsideBatch, 1, 10, _ => sites).Items is [{ Unlocated: true }] &&
            outsideBatch.OverlayPins(new("felis"), true, true, DiscoverySnapshot.ScanDay(noon)).Length == 0,
            "out-of-map confirmation stays in the list without a player-position pin");
        var image = Track("img") with { Image = "identical", Origin = new(92, 96) };
        Check(Ids(a with { Proof = image }, Sample(3, 350, 201, image with { Origin = new(342, 96) }))
            .SequenceEqual([1L]), "one view cannot substantiate remote coordinates");
        var early = Track("before") with { LastPoint = new(102, 100) };
        var later = Track("after") with { FirstPoint = new(103, 100), FirstMs = 950, LastMs = 1400 };
        var revisit = later with { FirstPoint = new(107.9, 100), FirstMs = 3506, LastMs = 5100 };
        Check(Ids(a with { Proof = early }, Sample(2, 104.7, 202, revisit)).Length == 1, "nearby repeat after braking");
        Check(Ids(a with { Proof = early }, Sample(2, 104.7, 202, revisit with { Peers = ["before"] })).Length == 2,
            "same-frame neighbors stay independent across reacquisition");
        Check(Ids(a with { Proof = early }, Sample(2, 107, 202, revisit)).Length == 2, "no broad merge beyond six metres");
        Check(Ids(a with { Proof = early }, Sample(2, 106, 204, later)).Length == 1, "moving near-field handoff");
        Check(Ids(a with { Proof = early }, Sample(2, 106, 204, later with { FirstMs = 5000, LastMs = 5100 }))
            .Length == 2, "no handoff across long gap");
        var first = Sample(49, 105.59, 202, early);
        var second = Sample(50, 100, 206, revisit);
        var best = Sample(55, 100.39, 208, Track("next"));
        best = best with { Item = best.Item with { Source = "patrol:8" } };
        var merged = service.Group([best, second, first]);
        Check(merged.Rows.Single().Id == 55 && merged.IsFirstSighting(49) && !merged.IsFirstSighting(55),
            "001 stronger second lap must not split the original handoff or replay the alert");
        KiboMap one = new("felis", "test", [Site("a", 100)]);
        KiboMap two = one with { Sites = [Site("a", 100), Site("b", 106)] };
        Check(Ids(best, first).Length == 2 &&
            service.Group([best, first], _ => one).Rows.Count == 1 &&
            service.Group([best, first], _ => two).Rows.Count == 2,
            "cross-lap extension needs a unique common habitat");
        Check(service.Group([best, first with { Item = first.Item with { Review = "caught" } }],
            _ => one).Rows.Single() is { Id: 49, Review: "caught" }, "preserve reviewed evidence");
        Check(service.Group([best, second, first with { Proof = early with { Peers = ["after"] } }],
            _ => one).Rows.Count == 2, "shared habitat never overrides simultaneous sightings");

        // A lone marker, first at the habitat, shifts outward as the player flies up to it.
        var far = new DiscoveryProof("far", [], 100, 1900, new(100, 100), new(100.2, 100), Origin: new(64, 100));
        var close = new DiscoveryProof("close", [], 3900, 10000, new(112.5, 100), new(109, 100), Origin: new(89, 100));
        var initial = Sample(60, 100.2, 202, far);
        var shifted = Sample(61, 111.8, 207, close);
        DiscoverySnapshot Approach(DiscoveryMeasurement later, KiboMap? map = null) =>
            service.Group([later, initial], _ => map ?? one);
        var result = Approach(shifted);
        Check(result.Rows is [{ Id: 60 }] && result.IsFirstSighting(60) && !result.IsFirstSighting(61) &&
            service.Association(one, result, result.Rows[0]).Habitat?.Id == "a",
            "a short isolated approach keeps the original habitat and suppresses a second count");
        Check(service.Group([initial, shifted with { Quality = 201 }], _ => one).Rows is [{ Id: 60 }],
            "a new low-rank observation and its higher-rank update count identically");
        Check(Approach(shifted with { Item = shifted.Item with { Review = "caught" } }).Rows.Single().Review == "caught",
            "keep review on the shifted observation");
        var competing = one with { Sites = [Site("a", 100), Site("b", 127)] };
        Check(Approach(shifted, two).Rows.Count == 2 && Approach(shifted, competing).Rows.Count == 2 &&
            Ids(shifted, initial).Length == 2 && Approach(shifted with { Quality = 108 }).Rows.Count == 2,
            "never join distant fixes without one unambiguous habitat");
        var neighbor = Sample(62, 123.6, 206, close with { Track = "neighbor" });
        Check(service.Group([shifted, neighbor, initial], _ => one).Rows.Select(d => d.Id).SequenceEqual([62L, 60L]),
            "a shifted marker cannot bridge the habitat and a further target");
        Check(Approach(shifted with { Proof = close with { Peers = ["other"] } }).Rows.Count == 2 &&
            Approach(shifted with { Proof = close with { FirstMs = 1900 } }).Rows.Count == 2 &&
            Approach(shifted with { Proof = close with { FirstMs = 5900 } }).Rows.Count == 2 &&
            Approach(shifted with { Proof = close with { Origin = new(66, 100) } }).Rows.Count == 2 &&
            Approach(shifted with { Item = shifted.Item with { Source = "patrol:8" } }).Rows.Count == 2,
            "do not join peers, overlapping tracks, long gaps, stationary views or separate runs");
    }

    private static void CoverageChecks()
    {
        foreach (var atlas in new[] { new AtlasInfo(), new AtlasInfo("felis", MetersPerPixel: .305) })
        {
            double u = atlas.UnitsPerMeter;
            var map = new KiboMap(atlas.Id, "", [
                Site("band", 112, 100 + 78 * u - .01), Site("egg", 124, 100 + 85 * u - .01, "egg"),
                Site("edge", 124, 100 + 85 * u + .01), Site("boss", 124, 100, "boss"),
                Site("no-bridge", 300, 100), Site("no-wide-band", 100, 100 + 84 * u)
            ]);
            var sweep = new SiteCoverage(map, atlas);
            sweep.Add(1, "patrol", new(100, 100), 0);
            sweep.Add(1, "patrol", new(124, 100), 0);
            Check(sweep.Visited.SetEquals(["band"]), "coverage.measuredCorridor");
            sweep.Add(1, "patrol", new(124, 100, true), 0);
            sweep.Add(1, "patrol", new(500, 100), 0);
            Check(sweep.Visited.SetEquals(["band", "egg"]), "coverage.switchCircleAndTeleport");
            foreach (string plugin in new[] { "farm_shiny", "farm" })
            {
                var farm = new SiteCoverage(map, atlas);
                farm.Add(2, plugin, new(124, 100, true), 0);
                Check(farm.Visited.Contains("egg") && !farm.Visited.Contains("edge"), "coverage.farmSwitch");
            }
            var manual = new SiteCoverage(map, atlas);
            manual.Add(3, "explore", new(124, 100, true), 0);
            manual.Add(4, "egg", new(124, 100), 0);
            manual.Add(5, "explore", new(124, 100), 60);
            Check(manual.Visited.Count == 0, "coverage.locationAloneIsNotAScan");
            manual.Add(5, "explore", new(124, 100), 90);
            Check(manual.Visited.Contains("edge") && !manual.Visited.Contains("boss"), "coverage.exploreRange");
            var split = new SiteCoverage(map, atlas);
            split.Add(6, "patrol", new(100, 100), 0);
            split.Add(7, "patrol", new(124, 100), 0);
            Check(!split.Visited.Contains("band"), "coverage.neverJoinRuns");
        }
    }

    private static void KiboAssociations(KiboResources service)
    {
        CoverageChecks();
        const string mapId = "felis";
        DateTimeOffset time = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        DiscoveryMeasurement Observed(long id, double x, int quality = 206, DiscoveryProof? proof = null) =>
            new(new(id, time, "discovery.special", new(x, 100), mapId, $"patrol:{id}", "measured"), quality, proof);
        static DiscoverySnapshot Batch(params DiscoveryMeasurement[] all) =>
            new(all.Select(s => s.Item).ToArray(), all.ToDictionary(s => s.Item.Id));
        KiboMap atlas = new(mapId, "test", [
            Site("a", 100), Site("b", 200), Site("c", 205),
            Site("d", 300), Site("boss", 305, kind: "boss"), Site("e", 400), Site("reward", 400, 120, "boss"),
            Site("f", 500), Site("g", 600), Site("h", 611), Site("i", 700),
            Site("j", 800), Site("k", 812), Site("l", 900), Site("middle", 900, 110, "boss")
        ]);
        var stable = new DiscoveryProof("near", [], 100, 2500, new(506.9, 100), new(507.2, 100));
        var batch = Batch(Observed(1, 104.1), Observed(2, 200.5), Observed(3, 305), Observed(4, 401),
            Observed(5, 507, 204, stable), Observed(6, 604.9), Observed(7, 706.1),
            Observed(8, 801), Observed(9, 811), Observed(10, 901));
        var list = service.MapPage(batch, 1, 100, _ => atlas);
        var markers = list.Items.ToDictionary(d => d.Id);
        Check(list.Total == 10 && markers[1] is { Position.X: 104.1, Habitat: { X: 100 }, Association: "matched" },
            "legacy measured position and independently anchored display point");
        Close(markers[1].Habitat!.Distance, 4.1, "offset from habitat");
        Check(markers[2].Association == "ambiguous" && markers[6].Association == "ambiguous",
            "ambiguous competing sites include the runner-up outside the accepted radius");
        Check(markers[3].Association == "boss" && markers[4].Association == "boss" &&
            markers[10].Association == "matched", "boss and its reward compete without blocking an entire strip");
        Check(markers[5].Habitat?.Id == "f" && markers[7].Association == "far",
            "only a stable direct track may extend the match");
        Check(markers[8].Habitat?.Id == "j" && markers[9].Habitat?.Id == "k",
            "two distinct neighboring markers retain individual sites");
        var l = Observed(11, 98, 206, stable with { Track = "L", Peers = ["R"] });
        var r = Observed(12, 102, 206, stable with { Track = "R", Peers = ["L"] });
        var peerBatch = Batch(l, r);
        Check(service.MapPage(peerBatch, 1, 1, _ => atlas).Items is [{ Habitat: null, Association: "occupied" }] &&
            service.MapPage(peerBatch, 2, 1, _ => atlas).Items is [{ Habitat: null, Association: "occupied" }],
            "a station claimed by two distinct same-day sightings is never assigned twice across pages");
        DiscoveryMeasurement At(DiscoveryMeasurement reading, DateTimeOffset instant) =>
            reading with { Item = reading.Item with { Time = instant } };
        var refresh = new DateTimeOffset(2026, 12, 16, 4, 0, 0, TimeSpan.FromHours(8));
        var separate = Batch(At(l, refresh.AddSeconds(-1)), At(r, refresh));
        Check(service.MapPage(separate, 1, 10, _ => atlas).Items.All(item => item.Habitat?.Id == "a"),
            "a habitat may be claimed again at 04:00");
        var midnight = refresh.AddHours(-4);
        var shared = Batch(At(l, midnight.AddSeconds(-1)), At(r, midnight));
        Check(service.MapPage(shared, 1, 10, _ => atlas).Items.All(item => item.Association == "occupied"),
            "midnight does not clear competing claims in one scan day");
        var differentDay = r with { Item = r.Item with { Time = time.AddDays(-1) } };
        var otherMap = r with { Item = r.Item with { MapId = "sprout-valley", Id = 13 } };
        var split = service.MapPage(Batch(l, differentDay, otherMap), 1, 10, key => atlas with { MapId = key });
        Check(split.Items.All(d => d.Habitat?.Id == "a"), "map and date have independent claims");
        KiboAssociation Single(DiscoveryMeasurement measure) => service.Association(atlas, Batch(measure), measure.Item);
        Check(Single(Observed(14, 102, 0)).Association == "unverified", "missing quality is not a position fix");
        Check(Single(Observed(15, 104.1, 103)).Habitat == null && Single(Observed(16, 103.9, 103)).Habitat != null,
            "bearing intersections require tighter proximity");
        Check(Single(Observed(17, 507, 204, stable with { LastPoint = new(510, 100) })).Habitat == null,
            "drifting evidence cannot expand the match");
        Check(Single(Observed(18, 720, 208)).Association == "far", "no forced match for a distant site");
        Check(service.Association(new(mapId, "", []), Batch(l), l.Item).Association == "unavailable",
            "missing catalog still returns the measurement");
    }
}
