using Apap.Core;
using OpenCvSharp;

namespace Apap.Games.AzurPromilia.Vision;

public sealed partial record Scene
{
    public DuelLineup? Lineup { get; init; }
    public DuelBattle? Battle { get; init; }
    public DuelRegion? DuelMap { get; init; }
    public string? DuelOpponentName { get; init; }
    public string? DuelFirstRule { get; init; }
    public int DuelFirstSlot { get; init; }
    public DuelCards DuelFirstVisible { get; init; }
}

internal sealed partial class ScreenAnalysis
{
    private bool DuelMatches(string key, string text) => rules.Duel.TryGetValue(key, out var word) &&
        TextMatch.Rank(MatchText(TextMatch.Compact(text)), word.Positive, word.Negative, word.Exact) > 0;

    private TextHit? DuelWord(string key, IReadOnlyList<TextHit> words)
    {
        if (!rules.Duel.TryGetValue(key, out var word)) return null;
        var area = Area(word.Area);
        return words.FirstOrDefault(text => area.Contains(text.Bounds.Center) && DuelMatches(key, text.Text));
    }

    private async ValueTask<Scene?> ReadDuel(IReadOnlyList<TextHit> words, bool battleCovered, CancellationToken token)
    {
        TextHit? Find(string key) => DuelWord(key, words);
        bool Has(string key) => Find(key) != null;
        void Hit(string key, TextHit? word)
        {
            if (word != null) hits[key] = word.Bounds;
        }

        // The shared observer owns cost prompts and reconnect screens.
        bool dialog = Shape("dialogClose") != null;
        bool checkTravel = !battleCovered && rules.Duel.ContainsKey("duelTravelConfirm") &&
            (Has("duelTravelConfirm") || Has("duelTravelCancel") || dialog || HasPanel(allowCard: true, centered: true));
        if (DuelProtected(words, checkTravel)) return null;

        if (Has("duelForfeit") && Find("duelCancel") is { } cancel)
        {
            Hit("duelCancel", cancel);
            return Scene("ap.duelForfeit");
        }
        if (!dialog && DuelBattle.ReadReplacement(frame, words, DuelMatches) is { } replacement)
            return Scene("ap.duelBattle") with { Battle = replacement };
        if (checkTravel)
        {
            var prompt = ReadDuelTravel(words);
            if (prompt == null)
            {
                // Windows can miss a short button label even when it reads the message.
                var crop = Area("dialog");
                var panel = model?.Invoke()?.Read(pixels, crop, token);
                if (panel is not { Count: > 0 })
                    panel = await readText(frame, crop, rules.Locale, token).ConfigureAwait(false);
                if (DuelProtected(panel, travelPrompt: true)) return null;
                prompt = ReadDuelTravel(panel);
            }
            if (prompt != null)
                return Scene("ap.duelMap") with
                {
                    DuelMap = new() { Area = prompt.DestinationArea ?? "", TeleportPrompt = prompt }
                };
        }
        if (battleCovered || dialog) return null;

        var first = Find("duelFirst");
        if (first != null)
        {
            var pick = DuelBattle.FirstPick(frame, first.Bounds.Center, words, DuelMatches, model?.Invoke(), token);
            if (pick.Selected) Hit("duelFirst", first);
            if (pick.Card is { } card)
                hits["duelFirstCard"] = new(card.X, card.Y, 1, 1);
            return Scene("ap.duelFirst") with
            {
                DuelFirstRule = pick.Rule, DuelFirstSlot = pick.Slot, DuelFirstVisible = pick.Visible
            };
        }

        var defeat = Find("duelRematchLoss");
        var victory = Find("duelRematchWin");
        if (defeat != null && Find("duelExitLoss") is { } exitLoss)
        {
            Hit("duelRematch", defeat);
            Hit("duelExit", exitLoss);
            return Scene("ap.duelDefeat");
        }
        if (victory != null && Find("duelExitWin") is { } exitWin)
        {
            Hit("duelRematch", victory);
            Hit("duelExit", exitWin);
            return Scene("ap.duelVictory");
        }

        if (Has("duelRewardTitle") && Find("duelRewardDismiss") is { } dismiss)
        {
            Hit("duelRewardDismiss", dismiss);
            return Scene("ap.duelReward");
        }

        var lineup = DuelLineup.Read(frame, words, DuelMatches, model?.Invoke(), token);
        if (lineup != null)
        {
            if (lineup.Editing) return Scene("ap.duelEditor") with { Lineup = lineup };
            var name = await ReadDuelName(Area("duelLobbyName"), token).ConfigureAwait(false);
            return Scene("ap.duelLobby") with { Lineup = lineup, DuelOpponentName = name?.Text };
        }
        var region = await DuelRegion.ReadAsync(frame, words, DuelMatches,
            (box, ct) => ReadArea(frame, pixels, box, true, ct), token,
            box => model?.Invoke()?.Read(pixels, box, token)).ConfigureAwait(false);
        if (region != null)
            return Scene(region.Enter != null ? "ap.duelCenter" : "ap.duelMap") with { DuelMap = region };

        return null;
    }

    private DuelTeleportPrompt? ReadDuelTravel(IReadOnlyList<TextHit> words)
    {
        var cancel = DuelWord("duelTravelCancel", words);
        var confirm = DuelWord("duelTravelConfirm", words);
        if (cancel == null || confirm == null || cancel.Bounds.Right >= confirm.Bounds.X ||
            cancel.Bounds.Bottom <= confirm.Bounds.Y || confirm.Bounds.Bottom <= cancel.Bounds.Y) return null;

        var lines = InteractionRows.Lines(words, Area("dialog"));
        foreach (var line in lines)
        {
            if (line.Bounds.Bottom >= Math.Min(cancel.Bounds.Y, confirm.Bounds.Y)) continue;
            string prompt = new(line.Text.Where(c => !char.IsPunctuation(c)).ToArray());
            if (DuelMatches("duelTravelTarget", prompt)) return new(confirm.Bounds.Center, null);
            for (int index = 1; index <= 3; index++)
                if (DuelMatches($"duelTravel{index}", prompt)) return new(confirm.Bounds.Center, index.ToString());
        }
        return null;
    }

    private bool DuelProtected(IReadOnlyList<TextHit> words, bool travelPrompt = false)
    {
        bool Has(string key)
        {
            if (!rules.Words.TryGetValue(key, out var rule)) return false;
            var area = Area(rule.Area);
            return words.Any(word => area.Contains(word.Bounds.Center) &&
                TextMatch.Rank(MatchText(TextMatch.Compact(word.Text)), rule.Positive, rule.Negative, rule.Exact) > 0);
        }
        return Has("danger") || Has("disconnected") || Has("transportCost") || travelPrompt && Has("purchaseOffer");
    }

    private async ValueTask<string?> DuelNpc(IReadOnlyList<TextHit> words, CancellationToken token)
    {
        if (!rules.Duel.TryGetValue("duelNpc", out var rule)) return null;
        var crop = Area(rule.Area);
        if (crop.Width < 2 || crop.Height < 2) return null;

        // The key acts on the highlighted row, not every option in the interaction list.
        PixelRect? seen = null;
        TextHit? Selected(IReadOnlyList<TextHit> rows)
        {
            TextHit? result = null;
            foreach (var line in InteractionRows.Lines(rows, crop))
            {
                string text = MatchText(line.Text);
                if (!DuelMatches("duelNpc", text)) continue;
                seen = line.Bounds;
                if (line.Score < .8 || !DuelHighlighted(line.Bounds)) continue;
                // OCR sometimes joins the card icon as a digit and drops the separator.
                string? title = Array.Find(rule.Positive, term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrEmpty(title)) continue;
                int offset = text.IndexOf(title, StringComparison.OrdinalIgnoreCase);
                if (offset > 1 || offset == 1 && char.IsLetter(text[0])) continue;
                string name = text[(offset + title.Length)..].TrimStart('·', '・', '•', ':', '：', '．', '.');
                if (name.Length == 1 || !name.All(char.IsLetter)) continue;
                if (result != null) return null;
                result = line with { Text = name };
            }
            return result;
        }

        var option = Selected(words);
        if (option == null && model?.Invoke()?.Read(pixels, crop, token) is { } local) option = Selected(local);
        if (option == null)
            option = Selected(await readText(frame, crop, rules.Locale, token).ConfigureAwait(false));
        if (option == null && seen is { } row)
        {
            if (hits.ContainsKey("minimap")) hits["duelUnselected"] = row;
            return null;
        }

        TextHit? guide = null;
        if (DuelGuideLabel() is { } label)
        {
            guide = await ReadDuelName(label, token, words).ConfigureAwait(false);
            if (guide != null && (option == null || option.Text.Length == 0 || option.Text == guide.Text))
                hits["duelGuide"] = guide.Bounds;
            // The badge can be visible before its name is legible. It can guide movement,
            // but only the highlighted interaction row below can authorize a key press.
            if (guide == null && option == null && hits.ContainsKey("minimap"))
                hits["duelGuide"] = label;
        }
        if (option == null) return guide?.Text;
        hits["duelNpc"] = option.Bounds;
        return option.Text.Length == 0 ? guide?.Text : option.Text;
    }

    private bool DuelHighlighted(PixelRect row)
    {
        // Selected text has dark blue strokes on the white left end of the button.
        int paper = 0, ink = 0, width = Math.Min(row.Width, 3 * row.Height);
        for (int y = row.Y; y < row.Bottom; y++)
        for (int x = row.X; x < row.X + width; x++)
        {
            int i = y * frame.Stride + x * 4;
            int b = frame.Pixels[i], g = frame.Pixels[i + 1], r = frame.Pixels[i + 2];
            if (Math.Min(r, Math.Min(g, b)) > 190) paper++;
            if (b > r + 16 && r < 145 && r < g && g < b) ink++;
        }
        return paper > width * row.Height * .3 && ink > width * row.Height * .1;
    }

    private PixelRect? DuelGuideLabel()
    {
        var area = Area("duelGuide");
        if (area.Width < 2 || area.Height < 2) return null;
        using var view = pixels.Crop(area);
        using var cream = new Mat();
        Cv2.InRange(view, new Scalar(165, 191, 201, 0), Scalar.All(255), cream);
        Cv2.FindContours(cream, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        PixelRect? label = null;
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            int w = box.Width;
            if (w < 32 * scale || w > 135 * scale || box.Height < w * .96 || box.Height > w * 1.2 ||
                Cv2.ContourArea(contour) < w * w * .63) continue;
            // The circular badge encloses a brown card in front of a blue card.
            int cx = area.X + box.X + w / 2, cy = area.Y + box.Y + w / 2;
            int brown = 0, blue = 0;
            for (int y = cy - w / 4; y < cy + w / 4; y++)
            for (int x = cx - w / 4; x < cx + w / 4; x++)
            {
                int i = y * frame.Stride + x * 4;
                int b = frame.Pixels[i], g = frame.Pixels[i + 1], r = frame.Pixels[i + 2];
                if (x < cx && r - b > 22 && g < 137) brown++;
                if (x > cx && b - r > 20 && g < 150) blue++;
            }
            if (brown < w * w * .03 || blue < w * w * .012) continue;
            if (label != null) return null;
            label = new PixelRect(cx - w, area.Y + box.Bottom, 2 * w, w / 2).Intersect(content);
        }
        return label;
    }

    private async ValueTask<TextHit?> ReadDuelName(PixelRect crop, CancellationToken token, IReadOnlyList<TextHit>? full = null)
    {
        if (crop.Width < 2 || crop.Height < 2) return null;

        TextHit? FindName(IReadOnlyList<TextHit> words)
        {
            TextHit? result = null;
            foreach (var line in InteractionRows.Lines(words, crop))
            {
                if (line.Score < .8) continue;
                string name = MatchText(line.Text);
                if (name.Length < 2 || !name.All(char.IsLetter)) continue;
                if (result != null) return null;
                result = line with { Text = name };
            }
            return result;
        }

        if (full != null && FindName(full) is { } name) return name;
        var local = model?.Invoke()?.Read(pixels, crop, token, singleLine: full == null);
        if (local != null && FindName(local) is { } found) return found;
        return FindName(await readText(frame, crop, rules.Locale, token).ConfigureAwait(false));
    }
}
