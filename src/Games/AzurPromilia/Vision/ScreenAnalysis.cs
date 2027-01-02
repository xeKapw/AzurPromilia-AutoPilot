using Apap.Core;
using Apap.Games.AzurPromilia.Farm;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

/// <summary>All scratch images and rule matches belong to this observation, not to a timer cache.</summary>
internal sealed partial class ScreenAnalysis(Frame frame, ScreenRules rules, ReadText readText, Func<LineReader?>? model,
    string ocrEngine, PageGraph? graph, MillLabels? millLabels = null, ArrowTemplates? arrowTemplates = null,
    BuildingGrid? buildingGrid = null) : IDisposable
{
    private static readonly string[] HeaderExtras = ["activeRegion"];
    private static readonly string[] RegionEntryExtras = ["teleportButton", "changeWorld", "details"];
    private static readonly string[] DetailsExtras = ["teleportButton", "changeWorld", "panelHeader", "regionEntry"];
    private static readonly string[] PanelHeaderExtras = ["details"];

    private readonly Mat pixels = frame.View();
    private readonly PixelRect content = frame.Content;
    private readonly double scale = frame.Content.Height / 1080.0;
    private readonly Dictionary<string, PixelRect> hits = [];
    private readonly Dictionary<string, PixelRect?> shapes = [];
    private double? heading, camera;
    private bool enemyBarVisible;
    private readonly HashSet<string> panelLabels = [];
    private bool readChallenges;
    private BossChallenges? challenges;
    private bool isHomeTarget;
    private string[] screenCardLines = [];
    private string? cardReview;
    private InteractionRow[] interactions = [];

    public async ValueTask<Scene> RecognizeAsync(string? previous, string? target, CancellationToken token, TeleportRead detail,
        bool probeRevive, bool pendingCard = false, RevivalProbe? revival = null, bool stationaryProbe = false,
        bool farm = false, bool readEgg = true)
    {
        if (content.Width < 2 || content.Height < 2) return Scene("ap.unknown");
        IReadOnlyList<TextHit>? fullText = null;
        if (target == "ap.duel" && rules.Duel.Count > 0)
        {
            var layout = DuelBattle.Locate(frame);
            IReadOnlyList<TextHit>? hand = null;
            if (layout is { } battle && Shape("dialogClose") == null && !HasPanel(allowCard: true, centered: true))
            {
                hand = await ReadArea(frame, pixels, Area("duelHand"), false, token).ConfigureAwait(false);
                if (!DuelProtected(hand) && DuelWord("duelForfeit", hand) == null)
                {
                    var state = DuelBattle.Read(frame, battle, hand, DuelMatches, model?.Invoke(), token);
                    return Scene("ap.duelBattle") with { Battle = state };
                }
            }
            fullText = await ReadArea(frame, pixels, content, true, token).ConfigureAwait(false);
            if (fullText.Count == 0 && ocrEngine == "windows")
                fullText = model?.Invoke()?.Read(pixels, content, token) ?? fullText;
            // Full-frame OCR can miss a small warning that was legible in the hand crop.
            if (hand != null) fullText = [.. fullText, .. hand];
            if (await ReadDuel(fullText, layout != null, token).ConfigureAwait(false) is { } duel) return duel;
            if (layout != null) hits["modal"] = Area("centerPanel");
            target = null;
        }
        bool worldLevel = target == "ap.worldLevel";
        if (worldLevel) target = "ap.map";
        scanSmelt = target is "ap.smelt" or "ap.buildings";
        isHomeTarget = scanSmelt || target is "ap.home" or "ap.buildings" or "ap.mill" or "ap.hatch";
        readChallenges = detail == TeleportRead.Challenges;
        bool bossDetail = readChallenges || detail == TeleportRead.Boss;

        var mini = DetectCompass(token);
        if (mini is { } area)
        {
            hits["minimap"] = hits["map"] = area;
            hits["menu"] = Area("menu");
            camera = Compass.Camera(frame, area, rules.Hud);
            if (FlightKeys() is { } keycaps) hits["flying"] = keycaps;
        }

        if (Shape("startJourney") is { } startJourney) hits["startJourney"] = startJourney;
        if (Shape("gift") is { } gift) hits["daily"] = gift;
        if (Shape("close") is { } close) hits["close"] = close;
        if (mini is null && Shape("envelope") is { } mail)
        {
            hits["mail"] = mail;
            if (hits.ContainsKey("close") && hits.ContainsKey("daily")) hits["menuBadge"] = mail;
        }
        if (EnemyBar() is { } bar)
        {
            hits["combat"] = bar;
            enemyBarVisible = true;
        }

        if (Shape("dialogClose") is { } dialogClose) hits["dialogClose"] = dialogClose;
        bool popup = hits.ContainsKey("dialogClose") || (mini is not null
                     && (!hits.ContainsKey("daily") || hits.ContainsKey("close")) && HasPanel());
        if (popup) hits["modal"] = Area("centerPanel");

        // A full OCR pass is reserved for pages requiring text. On the HUD, only read relevant controls.
        bool mapFastPath = false;
        bool scannedDetails = false;
        bool scannedTeleportArea = false;
        if (fullText != null || mini is null && !hits.ContainsKey("menuBadge") || popup)
        {
            // At startup a snowy map can lose both labels in the full-frame OCR pass.
            // Require the same positive map evidence as a subsequent frame.
            bool mapProbe = fullText == null && (worldLevel || previous is "ap.map" or "ap.region" || previous is null && target is null);
            if (mini is null && !hits.ContainsKey("menuBadge") && !popup && !isHomeTarget &&
                mapProbe && !HasPanel(allowCard: true))
            {
                await RecognizeText("header", token, HeaderExtras).ConfigureAwait(false);
                // The details crop already covers the teleport button and the region switch.
                if (detail != TeleportRead.None)
                {
                    await RecognizeText("details", token, DetailsExtras, marker: detail == TeleportRead.Marker).ConfigureAwait(false);
                    scannedDetails = true;
                    scannedTeleportArea = true;
                }
                else
                {
                    await RecognizeText("regionEntry", token, RegionEntryExtras).ConfigureAwait(false);
                    scannedTeleportArea = true;
                }
                bool mapHit = hits.ContainsKey("atlasTitle") || hits.ContainsKey("localTitle") ||
                    hits.ContainsKey("mapSwitch") || hits.ContainsKey("teleport");
                bool otherPage = hits.ContainsKey("mailTitle") || hits.ContainsKey("dailyTitle") ||
                    hits.ContainsKey("danger");
                mapFastPath = mapHit && !otherPage;
            }
            if (millLabels != null && !popup && mini == null)
            {
                await RecognizeText("startAction", token).ConfigureAwait(false);
                if (Shape("millInside") is { } stone) hits["millTitle"] = stone;
                else await RecognizeText("facility", token).ConfigureAwait(false);
                if (hits.ContainsKey("millTitle") && hits.ContainsKey("produce"))
                {
                    // Keep the warning/confirmation area live even on the local path.
                    await RecognizeText("dialog", token, ["dialogButton", "all", "subscriptionArea", "receiptHeader", "receiptFooter", "details"]).ConfigureAwait(false);
                    localMill = !rules.Overlays.Any(rule => rule.Matches(hits));
                }
            }
            if (!mapFastPath && !localMill)
            {
                millLabels?.Clear();
                await RecognizeText("all", token, existing: fullText).ConfigureAwait(false);
                if (target == "ap.title" && mini == null && !popup && !hits.ContainsKey("startJourney"))
                    await RecognizeText("startJourney", token).ConfigureAwait(false);
                // An empty full-frame read must not prevent a targeted retry of both mill anchors.
                if (target == "ap.mill" && !popup && !hits.ContainsKey("millTitle") && !hits.ContainsKey("produce"))
                    await RecognizeText("facility", token).ConfigureAwait(false);
            }
        }
        if (mini is not null && !popup)
        {
            // Stationary probes start only after grounding. The skill HUD is a
            // direct cue; do not run mount OCR between the click and lock star.
            if (!hits.ContainsKey("flying") && !(stationaryProbe && BossBar.SkillHudVisible(frame)))
                await RecognizeText("rideArea", token).ConfigureAwait(false);
            if (target == "ap.interact")
                await RecognizeText("interactArea", token).ConfigureAwait(false);
        }

        // A fast wipe can go straight to the panel with no intervening zero-HP frame.
        if (revival != null)
        {
            bool world = target is null or "ap.world" && !mapFastPath && !hits.ContainsKey("menuBadge");
            bool panel = probeRevive || popup || world && mini == null && previous == "ap.world";
            bool missingHud = !panel && world && !hits.ContainsKey("flying") && revival.CheckHud(frame.CapturedMs) &&
                (mini == null || !BossBar.SkillHudVisible(frame));
            bool titleSeen = hits.ContainsKey("defeatTitle"), buttonSeen = hits.ContainsKey("revive");
            if ((panel || missingHud || titleSeen || buttonSeen) &&
                Array.Find(rules.Overlays, rule => rule.Id == "ap.revive") is { } revive &&
                revival.TryRead(frame.CapturedMs, panel, missingHud, titleSeen, buttonSeen,
                    revive.Exclude?.Any(hits.ContainsKey) == true))
                await RecognizeText("revivePanel", token, ["reviveAction", "dialog", "dialogButton"],
                    singlePass: !panel && !titleSeen && !buttonSeen).ConfigureAwait(false);
        }
        if (mini is null)
        {
            if (hits.ContainsKey("subscriptionDays") != hits.ContainsKey("subscriptionDelivery"))
                await RecognizeText("subscriptionArea", token).ConfigureAwait(false);
            if (hits.ContainsKey("receiptTitle") != hits.ContainsKey("receiptBlank"))
                await RecognizeText(hits.ContainsKey("receiptTitle") ? "receiptFooter" : "receiptHeader", token)
                    .ConfigureAwait(false);
        }
        if (!scannedTeleportArea && hits.ContainsKey("atlasTitle") && !hits.ContainsKey("mapSwitch") && !hits.ContainsKey("teleport"))
            await RecognizeText("changeWorld", token).ConfigureAwait(false);
        bool regionProbe = rules.Words.TryGetValue("mapSwitch", out var entry) && entry.Fragment != null;
        if (regionProbe && mini == null && !popup && !isHomeTarget && !hits.ContainsKey("teleport") && !hits.ContainsKey("danger") &&
            !hits.ContainsKey("menuBadge"))
        {
            if ((hits.ContainsKey("adventureMap") || hits.ContainsKey("mapTools")) && !hits.ContainsKey("mapSwitch") &&
                (scannedTeleportArea || !hits.ContainsKey("atlasTitle")))
                await RecognizeText("changeWorld", token).ConfigureAwait(false);
            if (!hits.ContainsKey("worldTitle") && !hits.ContainsKey("mapSwitch") && !hits.ContainsKey("adventureMap") &&
                (hits.ContainsKey("atlasTitle") || hits.ContainsKey("mapTools") ||
                    (previous == "ap.map" || target == "ap.map") && hits.ContainsKey("close") ||
                    hits.ContainsKey("sproutCard") && hits.ContainsKey("felisCard")))
            {
                await RecognizeText("header", token).ConfigureAwait(false);
                if (!hits.ContainsKey("worldTitle") && !hits.ContainsKey("adventureMap"))
                {
                    await RecognizeText("sproutLabel", token).ConfigureAwait(false);
                    await RecognizeText("felisLabel", token).ConfigureAwait(false);
                    if (hits.ContainsKey("sproutCard") && hits.ContainsKey("felisCard")) hits["worldTitle"] = Area("header");
                }
            }
            if (hits.TryGetValue("worldTitle", out var title)) hits.TryAdd("atlasTitle", title);
        }
        // Side arrows name the neighbouring region. Only the centred title identifies the current map.
        if ((hits.ContainsKey("mapSwitch") || regionProbe && hits.ContainsKey("adventureMap")) && !hits.ContainsKey("mapName.felis") &&
            !hits.ContainsKey("mapName.sprout-valley") && !hits.ContainsKey("teleport"))
            await RecognizeText("activeRegion", token).ConfigureAwait(false);
        if (hits.ContainsKey("worldTitle") && !hits.ContainsKey("mapSwitch") && !hits.ContainsKey("teleport"))
        {
            if (!hits.ContainsKey("sproutCard")) await RecognizeText("sproutLabel", token).ConfigureAwait(false);
            if (!hits.ContainsKey("felisCard")) await RecognizeText("felisLabel", token).ConfigureAwait(false);
            if (OverlayRegion.Overview(hits.Keys) && hits.ContainsKey("sproutCard") != hits.ContainsKey("felisCard"))
                await RetryRegionLabel(hits.ContainsKey("sproutCard") ? "felisCard" : "sproutCard", token).ConfigureAwait(false);
            if (hits.TryGetValue("sproutCard", out var first)) hits["mapName.sprout-valley"] = first;
            if (hits.TryGetValue("felisCard", out var second)) hits["mapName.felis"] = second;
        }
        if (detail == TeleportRead.Marker && mini == null && !scannedDetails)
        {
            await RecognizeText("details", token, DetailsExtras, marker: true).ConfigureAwait(false);
            scannedDetails = true;
        }
        if (bossDetail && mini == null)
        {
            // A boss detail has the boss name instead of the ordinary teleport node title.
            // Re-read the right pane at its original scale, including costs and locked states.
            if (!scannedDetails)
                await RecognizeText("details", token, DetailsExtras, marker: detail == TeleportRead.Marker).ConfigureAwait(false);
            if (!hits.ContainsKey("teleport"))
                await RecognizeText("teleportButton", token).ConfigureAwait(false);
            if (mapFastPath && panelLabels.Count == 0)
                await RecognizeText("panelHeader", token, PanelHeaderExtras).ConfigureAwait(false);
        }
        else if (mini == null && (hits.ContainsKey("teleportTitle") || hits.ContainsKey("teleport") ||
            target == "ap.map" || hits.ContainsKey("atlasTitle") || hits.ContainsKey("mapSwitch") ||
            hits.ContainsKey("mapTools")))
        {
            if (mapFastPath && !scannedDetails && !hits.ContainsKey("teleport") &&
                target == "ap.map" && !hits.ContainsKey("mapSwitch"))
            {
                await RecognizeText("details", token, DetailsExtras, marker: detail == TeleportRead.Marker).ConfigureAwait(false);
                scannedDetails = true;
            }
            if (!hits.ContainsKey("teleport") && (hits.ContainsKey("teleportTitle") ||
                !scannedDetails && (!scannedTeleportArea || !hits.ContainsKey("mapSwitch"))))
                await RecognizeText("teleportButton", token).ConfigureAwait(false);
            if (hits.ContainsKey("teleport"))
            {
                if (mapFastPath && !scannedDetails)
                    await RecognizeText("details", token, DetailsExtras, marker: detail == TeleportRead.Marker).ConfigureAwait(false);
                if (!hits.ContainsKey("teleportTitle"))
                    await RecognizeText("panelHeader", token, PanelHeaderExtras).ConfigureAwait(false);
            }
            if (fullText == null && detail != TeleportRead.Options && !hits.ContainsKey("teleportTitle") && !hits.ContainsKey("teleport"))
                hits.Remove("transportCost");
        }
        else if (fullText == null && !hits.ContainsKey("teleportTitle") && !hits.ContainsKey("teleport"))
            hits.Remove("transportCost");

        // A node option and the actual detail header may have identical text.
        if (mini is null && (detail == TeleportRead.Options || readChallenges && challenges == null) &&
            !hits.ContainsKey("teleport") && !hits.ContainsKey("transportCost") &&
            !hits.ContainsKey("teleportTitle") && !hits.ContainsKey("customMarker") && !hits.ContainsKey("danger"))
            await RecognizeText("mapOptions", token).ConfigureAwait(false);

        if (mini is null && isHomeTarget)
            await HomeControls(token).ConfigureAwait(false);
        if (target == "ap.hatch" && readEgg && hits.ContainsKey("incubate")) await EggDetails(token).ConfigureAwait(false);
        if (target == "ap.hatch" && (pendingCard || hits.ContainsKey("danger")))
            await CheckHatchCard(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        string page = ScreenSignature.Select(rules.Pages, hits, graph, previous, target) ?? "ap.unknown";
        if (page == "ap.loading")
        {
            hits.Clear();
            return Scene(page);
        }
        // The three narrow, centred search areas enforce order. Never combine hits from different frames.
        if (page == "ap.unknown" && mini == null && Shape("monthDrop") is { } drop &&
            Shape("monthGem") is { } gem && Shape("monthCoins") is { } coins &&
            Math.Abs(gem.Center.Y - drop.Center.Y) <= 6 * scale &&
            Math.Abs(coins.Center.Y - drop.Center.Y) <= 6 * scale &&
            Math.Abs(gem.Center.X + coins.Center.X - 2 * drop.Center.X) <= 8 * scale)
            hits["monthlyReward"] = drop;
        string[] layers = rules.Overlays.Where(rule => rule.Matches(hits)).Select(rule => rule.Id).ToArray();
        string? overlay = layers.FirstOrDefault();
        if (overlay == "ap.cost")
        {
            if (target == "ap.hatch" && hits.ContainsKey("cardPrompt") && hits.TryGetValue("confirmCard", out var confirm))
            {
                hits.Clear();
                hits["confirmCard"] = confirm;
                return Scene(page, layers);
            }
            // Never expose the underlying page's controls while a protected prompt is on top.
            PixelRect warning = hits.GetValueOrDefault("danger", hits.GetValueOrDefault("transportCost", Area("centerPanel")));
            hits.Clear();
            hits["danger"] = warning;
            if (Shape("dialogClose") is { } cancel) hits["close"] = cancel;
            return Scene(page, layers);
        }

        if (worldLevel && mini == null && overlay is null && !hits.ContainsKey("danger"))
        {
            if (OverlayRegion.Overview(hits.Keys))
            {
                foreach (var region in MapCatalog.Game.Maps)
                    if (region.LevelShape != null && Shape(region.LevelShape + "Card") is { } card) hits[region.Card] = card;
            }
            else if (page is "ap.map" or "ap.region" && Shape("levelEntry") is { } entryButton)
            {
                hits["levelEntry"] = entryButton;
                foreach (var region in MapCatalog.Game.Maps)
                    if (region.LevelShape != null && Shape(region.LevelShape) is { } title) hits["mapName." + region.Id] = title;
            }
            else if (ReadWorldLevel()) return Scene("ap.worldLevel");
        }
        if (overlay is not null)
        {
            hits.Remove("combat");
            if (Shape("dialogClose") is { } cross) hits["close"] = cross;
            else if (hits.ContainsKey("modal")) hits.Remove("close");
        }

        if (page is "ap.map" or "ap.region" || page == "ap.unknown" && overlay is null)
            hits["mapView"] = Area(overlay is "ap.teleport" or "ap.marker" ? "detailView" : "viewport");
        if (page is not ("ap.map" or "ap.region") || overlay != "ap.teleport") hits.Remove("teleport");
        if (page is not ("ap.mail" or "ap.daily") || overlay is not null) hits.Remove("claim");
        if (overlay != "ap.reconnect") hits.Remove("reconnect");
        if (overlay is not ("ap.settlement" or "ap.blocker")) hits.Remove("dismiss");
        // Height hints can persist after dismount (#117). Reconcile both keycap
        // and OCR hits before the session publishes movement or checks combat.
        if (farm && page == "ap.world" && overlay == null && mini != null && !hits.ContainsKey("mounted") &&
            hits.TryGetValue("flying", out var hint) && OnFootControls())
        {
            hits.Remove("flying");
            hits["staleFlightHint"] = hint;
        }
        if (fullText != null && overlay == null && page is "ap.world" or "ap.unknown" && !hits.ContainsKey("combat"))
        {
            var name = await DuelNpc(fullText, token).ConfigureAwait(false);
            if (hits.ContainsKey("duelNpc") || hits.ContainsKey("duelGuide"))
            {
                hits.Remove("mapView");
                return Scene("ap.world", layers) with { DuelOpponentName = name };
            }
        }
        if (fullText != null && overlay == null && page is "ap.map" or "ap.region")
        {
            var duelEntry = DuelWord("duelMapEntry", fullText);
            if (duelEntry == null && rules.Duel.TryGetValue("duelMapEntry", out var rule))
            {
                var crop = Area(rule.Area);
                var words = await ReadArea(frame, pixels, crop, false, token).ConfigureAwait(false);
                duelEntry = DuelWord("duelMapEntry", words);
                if (duelEntry == null && ocrEngine != "onnx" && model?.Invoke()?.Read(pixels, crop, token) is { } retry)
                    duelEntry = DuelWord("duelMapEntry", retry);
            }
            if (duelEntry != null) hits["duelMapEntry"] = duelEntry.Bounds;
        }
        return Scene(page, layers);
    }

    private bool ReadWorldLevel()
    {
        bool found = false;
        for (int level = 1; level <= MapCatalog.Game.Levels.Length; level++)
        {
            string key = "level" + level;
            if (Shape(key) is not { } title) continue;
            hits[key] = title;
            found = true;
        }
        if (!found) return false;
        if (Shape("levelCurrent") is { } current) hits["levelCurrent"] = current;
        if (Shape("levelEnable") is { } enable) hits["levelEnable"] = enable;
        hits["levelLower"] = Area("levelLower");
        hits["levelHigher"] = Area("levelHigher");
        return true;
    }

    private Scene Scene(string page, params string[] layers) =>
        new(frame.Sequence, page, layers.FirstOrDefault(), hits, heading, camera) {
            Layers = layers, PanelLabels = [.. panelLabels], CardReview = cardReview, Challenges = challenges,
            EnemyBarVisible = enemyBarVisible && layers.Length == 0 && page == "ap.world",
            Interactions = layers.Length == 0 ? interactions : []
        };

    private PixelRect Area(string name) =>
        rules.Areas.TryGetValue(name, out var area) ? area.Bounds(content) : default;

    private PixelRect? Shape(string id)
    {
        if (shapes.TryGetValue(id, out var found)) return found;
        if (rules.Templates.TryGetValue(id, out var item) && !item.Rule.Alpha)
            found = Raster.Template(pixels, Area(item.Rule.Area), item.Pattern, item.Rule, scale);
        return shapes[id] = found;
    }

    private string MatchText(string text) => rules.Locale == "zh-TW" ? ChineseText.Simplify(text) : text;

    private InteractionRow[] MapRows(IReadOnlyList<TextHit> words)
    {
        int Rank(string key, string text) => rules.Words.TryGetValue(key, out var rule)
            ? TextMatch.Rank(text, rule.Positive, rule.Negative, rule.Exact) : 0;
        // Keep the full text for OCR, but only menu-row centres can become click or scroll targets.
        var centers = Area("mapOptionCenters");
        return words.Where(line => centers.Contains(line.Bounds.Center)).Select(line =>
        {
            string text = MatchText(line.Text);
            int node = Rank("nodeOption", text);
            return new InteractionRow(line.Text, line.Bounds, node > 0, Rank("otherOption", text) > 0, node == 2);
        }).ToArray();
    }

    private async ValueTask<IReadOnlyList<TextHit>> ReadArea(Frame source, Mat image, PixelRect area,
        bool allowFallback, CancellationToken token, bool singlePass = false)
    {
        if (ocrEngine == "onnx")
        {
            var result = model?.Invoke()?.Read(image, area, token);
            if (result != null && (singlePass || result.Count > 0)) return result;
        }
        var words = await readText(source, area, rules.Locale, token).ConfigureAwait(false);
        if (!singlePass && ocrEngine == "hybrid" && allowFallback && words.Count == 0)
            return model?.Invoke()?.Read(image, area, token) ?? words;
        return words;
    }

    private async ValueTask RetryRegionLabel(string card, CancellationToken token)
    {
        if (!rules.Words.TryGetValue(card, out var rule) || rule.Exact || rule.Negative is { Length: > 0 }) return;
        var area = Area(rule.Area);
        if (area.Width < 2 || area.Height < 2) return;
        // Only the other card and the world header together authorize this retry.
        // Change the crop to recover a clipped or incorrectly segmented label.
        int pad = area.Height / 4;
        var crop = new PixelRect(area.X - pad, area.Y - pad, area.Width + 2 * pad, area.Height + 2 * pad).Intersect(content);
        PixelRect? Match(IReadOnlyList<TextHit> words)
        {
            var lines = InteractionRows.Lines(words, crop).Select(line => line with { Text = MatchText(line.Text) });
            return OverlayRegion.RetryLabel(lines, area, rule.Positive);
        }
        // A nonempty but unrelated line is also a miss. Try each reader at
        // most once on this crop, in the order selected for this profile.
        PixelRect? Local() => model?.Invoke()?.Read(pixels, crop, token) is { } words ? Match(words) : null;
        async ValueTask<PixelRect?> SystemLabel() =>
            Match(await readText(frame, crop, rules.Locale, token).ConfigureAwait(false));
        var bounds = ocrEngine == "onnx"
            ? Local() ?? await SystemLabel().ConfigureAwait(false)
            : await SystemLabel().ConfigureAwait(false) ?? Local();
        if (bounds.HasValue) hits[card] = bounds.Value;
    }

    private async ValueTask RecognizeText(string scope, CancellationToken token, string[]? extraAreas = null,
        bool marker = false, bool singlePass = false, IReadOnlyList<TextHit>? existing = null)
    {
        var area = Area(scope);
        if (area.Width < 2 || area.Height < 2) return;
        // Avoid model retries on blank optional controls; missing recipe cards are retried individually.
        bool allowFallback = isHomeTarget
            ? scope is "all" or "homeEntry"
            : scope is not ("rideArea" or "interactArea");
        var words = existing ?? await ReadArea(frame, pixels, area, allowFallback, token, singlePass).ConfigureAwait(false);
        if (readChallenges && scope == "details" && rules.Products.TryGetValue("bossDailyChallenges", out var daily))
        {
            challenges = BossChallenges.Read(words, area, daily);
            // Windows OCR can omit the isolated fraction even with an intact title.
            if (challenges == null && ocrEngine != "onnx" && words.Count > 0 &&
                model?.Invoke()?.Read(pixels, area, token) is { } local)
                challenges = BossChallenges.Read(local, area, daily);
        }

        if (scope is "sproutLabel" or "felisLabel" && words.Count > 1)
            words = [.. words, .. InteractionRows.Lines(words, area)];
        if (scope is "interactArea" or "mapOptions")
        {
            words = InteractionRows.Lines(words, area);
            if (scope == "mapOptions")
            {
                interactions = MapRows(words);
                return;
            }
            interactions = words.Select(line => new InteractionRow(line.Text, line.Bounds)).ToArray();
        }
        // Keep the original hits (including cost warnings). Only join fragments for the flag controls.
        if (marker)
        {
            var lines = InteractionRows.Lines(words, area);
            foreach (string key in new[] { "pinCreate", "pinTracked", "pinDelete" })
            {
                if (!rules.Words.TryGetValue(key, out var rule)) continue;
                var button = Area(rule.Area);
                bool Matches(TextHit line) => button.Contains(line.Bounds.Center) &&
                    TextMatch.Accepts(line.Text, rule.Positive, rule.Negative, exact: true);
                var matches = lines.Where(Matches).ToArray();
                // Windows OCR can omit the two-character caption in the full-height panel.
                // Only re-read its button when this is the active marker's edit panel.
                if (key == "pinDelete" && matches.Length == 0 && hits.ContainsKey("pinTracked") &&
                    !hits.ContainsKey("pinCreate") && button.Width > 0 && button.Height > 0)
                {
                    var crop = await readText(frame, button, rules.Locale, token).ConfigureAwait(false);
                    matches = InteractionRows.Lines(crop, button).Where(Matches).ToArray();
                }
                if (matches.Length == 1) hits[key] = matches[0].Bounds;
                else hits.Remove(key);
            }
        }
        Dictionary<string, double> quality = [];
        if (scope is "duration" or "firstClock")
        {
            var joined = string.Concat(words.OrderBy(w => w.Bounds.Center.X).Select(w => w.Text));
            HomeLine(MatchText(TextMatch.Compact(joined)), area, scope);
            if (scope == "firstClock") return;
        }
        if (scope == "all" && isHomeTarget && rules.Areas.ContainsKey("cardPrompt"))
            screenCardLines = CardLines(words, Area("cardPrompt"));
        foreach (var line in words)
        {
            string original = TextMatch.Compact(line.Text);
            string text = MatchText(original);
            if (scope is "cookAmount" or "batchTime" or "all" or "amount" or "queue" or "recipes" or "smeltRecipes" or "product") HomeLine(text, line.Bounds, scope);
            if (text.Length == 0) continue;
            if (Area("panelHeader").Contains(line.Bounds.Center) && Area("details").Contains(line.Bounds.Center))
                panelLabels.Add(original);
            foreach (var (name, condition) in rules.Words)
            {
                if (name is "cardPrompt" or "confirmCard") continue; // Evaluate the whole dialog together.
                if (name is "pinCreate" or "pinTracked" or "pinDelete") continue;
                if (condition.Area == "mapOptions" || condition.Area == "interactArea" && scope != "interactArea") continue;
                if (scope != "all" && condition.Area != scope && name != "danger" &&
                    !(scope == "revivePanel" && name == "purchaseOffer") &&
                    (extraAreas is null || !extraAreas.Contains(condition.Area))) continue;
                if (!Area(condition.Area).Contains(line.Bounds.Center)) continue;
                if (name == "teleportTitle" && Area("mapOptions").Contains(line.Bounds.Center)) continue;
                int rank = TextMatch.Rank(text, condition.Positive, condition.Negative, condition.Exact);
                if (rank == 0 && condition.Fragment is { Length: > 0 } fragment && line.Score >= .65 &&
                    text.Contains(fragment, StringComparison.Ordinal) &&
                    (name == "mapSwitch" && scope == "changeWorld" && hits.ContainsKey("adventureMap") ||
                     name == "worldTitle" && scope == "header" && !hits.ContainsKey("adventureMap") && !hits.ContainsKey("mapSwitch")))
                    rank = 1;
                if (rank == 0) continue;
                // The craft item description references its resale value, outside the confirmation dialog.
                if (name == "danger" && scanSmelt && Module == "craft" &&
                    line.Bounds.X > content.Center.X + Px(300) && line.Bounds.Center.Y > content.Y + Px(590) &&
                    line.Bounds.Center.Y < content.Y + Px(700) && rules.Products.TryGetValue("craftDescription", out var descriptions) &&
                    descriptions.Contains(text)) continue;
                if (name is "idleSlot" or "readySlot") Slot(name, line.Bounds);
                double score = line.Score + rank;
                if (quality.TryGetValue(name, out double current))
                {
                    if (current > score) continue;
                    if (current == score && !(name == "teleport" && line.Bounds.Center.Y > hits[name].Center.Y)) continue;
                }
                quality[name] = score;
                hits[name] = line.Bounds;
            }
        }
    }

    internal PixelRect? DetectCompass(CancellationToken token = default)
    {
        var settings = rules.Hud;
        int cx = content.X + (int)Math.Round(settings.CenterX * scale);
        int cy = content.Y + (int)Math.Round(settings.CenterY * scale);
        int radius = (int)Math.Round(settings.Radius * scale);

        PixelRect? Verify(int x, int y, int r, bool fixedHud = false)
        {
            if (r <= 2) return null;
            double ring = Compass.Ring(frame, x, y, r);
            var candidate = Compass.Arrow(frame, x, y, r / settings.Radius);
            // Against bright scenery the translucent rim peaks inside its actual radius.
            // Verify the rim near a clear player arrow without rescaling the terrain crop.
            if (ring < 2.7 && fixedHud && candidate.Score > Compass.HeadingThreshold)
            {
                for (int inset = 1; inset <= Math.Ceiling(4 * scale); inset++)
                {
                    ring = Compass.Ring(frame, x, y, r - inset);
                    if (ring >= 2.7) break;
                }
            }
            if (ring < 2.7) return null;
            if (candidate.Score < .38 && ring < 8.2) return null;
            var mini = new PixelRect(x - r, y - r, 2 * r, 2 * r);
            heading = arrowTemplates?.Match(frame, mini, r / settings.Radius, token, fixedHud)?.Angle
                ?? (candidate.Score > Compass.HeadingThreshold ? candidate.Angle : (double?)null);
            return mini;
        }

        if (Verify(cx, cy, radius, fixedHud: true) is { } normal) return normal;

        // Some clients pin the HUD to a centred safe area on wide displays.
        int extra = Math.Max(0, (content.Width - (int)Math.Round(1920 * scale)) / 2);
        if (extra > 0 && Verify(cx + extra, cy, radius, fixedHud: true) is { } centered) return centered;

        var search = new PixelRect(cx - radius, cy - radius, 2 * radius + extra, 2 * radius).Intersect(content);
        foreach (var box in Compass.Candidates(pixels, search, scale).OrderBy(b => Math.Abs(b.X - cx) + Math.Abs(b.Y - cy)).Take(8))
        {
            int x = box.X + box.Width / 2, y = box.Y + box.Height / 2;
            double best = 0;
            int size = radius;
            for (int trial = Math.Max(3, (int)(radius * .7)); trial <= radius * 1.35; trial++)
            {
                double score = Compass.Ring(frame, x, y, trial);
                if (score > best) (best, size) = (score, trial);
            }
            if (best > 4.5 && Verify(x, y, size) is { } adjusted) return adjusted;
        }
        return null;
    }

    internal bool OnFootControls()
    {
        using var game = pixels.Crop(content);
        return SkillIcons.OnFootControls(game);
    }

    internal PixelRect? FlightKeys()
    {
        PixelRect zone = Area("keys");
        if (zone.Width < 2 || zone.Height < 2) return null;
        using var sample = pixels.Crop(zone);
        using var white = new Mat();
        Cv2.InRange(sample, new Scalar(220, 220, 220, 0), Scalar.All(255), white);
        Cv2.FindContours(white, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var caps = contours.Select(c => Cv2.BoundingRect(c)).Where(r =>
            r.Width >= 34 * scale && r.Width < 85 * scale && r.Height >= 13 * scale && r.Height <= 25 * scale).ToArray();
        foreach (var a in caps)
        foreach (var b in caps)
            if (Math.Abs(a.Right - b.Right) < 4 * scale && Math.Abs(b.Y - a.Y - 38 * scale) < 4 * scale &&
                a.Width - b.Width > 9 * scale) return zone;
        return null;
    }

    internal PixelRect? EnemyBar()
    {
        var area = Area("enemy");
        if (area.Width < 1 || area.Height < 1) return null;
        using var sample = pixels.Crop(area);
        using var red = new Mat();
        Cv2.InRange(sample, new Scalar(10, 8, 174, 0), new Scalar(135, 119, 255, 255), red);
        Cv2.FindContours(red, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (var contour in contours)
        {
            Rect r = Cv2.BoundingRect(contour);
            if (r.Width > 110 * scale && r.Height >= 3 * scale && r.Height <= 19 * scale &&
                r.Width > 14 * r.Height && Cv2.ContourArea(contour) > r.Width * r.Height * .6)
                return new(area.X + r.X, area.Y + r.Y, r.Width, r.Height);
        }
        return null;
    }

    private bool HasPanel(bool allowCard = false, bool centered = false)
    {
        var area = Area("centerPanel");
        if (area.Width < 1 || area.Height < 1) return false;
        using var sample = pixels.Crop(area);
        using var gray = sample.Gray();
        using var shapes = new Mat();
        Cv2.Threshold(gray, shapes, 185, 255, ThresholdTypes.Binary);
        Cv2.FindContours(shapes, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        bool? hudVisible = null;
        return contours.Any(line =>
        {
            var rect = Cv2.BoundingRect(line);
            // A battle hint can be bright and wide but sits beside or below the centre.
            if (centered && (rect.Left > area.Width / 3 || rect.Right < area.Width * 2 / 3 ||
                rect.Top > area.Height / 2 || rect.Bottom < area.Height / 2)) return false;
            bool wide = rect.Width > 105 * scale && rect.Height > 34 * scale && rect.Width > 2 * rect.Height;
            bool card = allowCard && rect.Width > 180 * scale && rect.Height > 80 * scale;
            if (!(wide || card) || Cv2.ContourArea(line) <= rect.Width * rect.Height * .63) return false;
            // Small HUDs lose the gift's thin strokes. Only recheck for a right-hand pickup
            // row, never for an actual central panel, a close control or a map card.
            if (!allowCard && scale < 1 && !hits.ContainsKey("close") &&
                (area.X + rect.X - content.Center.X) / scale is >= 174 and <= 206 &&
                rect.Height <= 46 * scale && rules.Templates.TryGetValue("gift", out var gift))
            {
                hudVisible ??= Raster.Template(pixels, Area(gift.Rule.Area), gift.Pattern,
                    gift.Rule with { HighlightFloor = 210 }, scale) != null;
                return !hudVisible.Value;
            }
            return true;
        });
    }

    public void Dispose() => pixels.Dispose();
}
