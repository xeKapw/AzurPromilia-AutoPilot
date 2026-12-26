using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Apap.Games.AzurPromilia.Vision;
using Apap.Windows;
using OpenCvSharp;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private static bool HasDetailTopTab(Mat bgr)
    {
        // Detail page (图三) has the dark charcoal「栖息地」tab pill at top-center (~137 brightness),
        // whereas the 3x7 list page (图二) is bright light gray (~239 brightness) in the same region.
        int h = bgr.Rows, w = bgr.Cols;
        int x1 = Math.Clamp((int)(w * 0.51), 0, w - 1);
        int x2 = Math.Clamp((int)(w * 0.61), x1 + 1, w);
        int y1 = Math.Clamp((int)(h * 0.035), 0, h - 1);
        int y2 = Math.Clamp((int)(h * 0.075), y1 + 1, h);
        using var pill = new Mat(bgr, new Rect(x1, y1, x2 - x1, y2 - y1));
        var m = Cv2.Mean(pill);
        double brightness = (m.Val0 + m.Val1 + m.Val2) / 3.0;
        return brightness < 185.0;
    }

    private static async Task<bool> IsCodexGridPageAsync(Frame frame, Mat? headerTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        using (var bgr = FrameToBgr(frame))
        {
            // Never confuse a Kibo detail page (e.g. blue/cyan Kibo NO.8) with the 3x7 list page.
            if (HasDetailTopTab(bgr))
                return false;

            // 1. Primary (fast, OCR-free): top-left「星临图志」header icon + at least 1 owned 3x7 grid card
            if (headerTpl != null && !headerTpl.Empty())
            {
                int roiW = Math.Clamp((int)(bgr.Cols * 0.28), 1, bgr.Cols);
                int roiH = Math.Clamp((int)(bgr.Rows * 0.16), 1, bgr.Rows);
                using var topLeft = new Mat(bgr, new Rect(0, 0, roiW, roiH));
                if (MatchTemplateMultiScale(topLeft, headerTpl, 0.70).HasValue && DetectOwnedCodexSlots(bgr).Count > 0)
                    return true;
            }
        }

        // 2. Fallback: ONNX/Windows OCR on top-right「属性加成总览」
        int x0 = (int)(frame.Width * 0.72);
        int h = (int)(frame.Height * 0.14);
        var hits = await ocr(frame, new PixelRect(x0, 0, frame.Width - x0, h), locale, cancel).ConfigureAwait(false);
        return hits.Any(t =>
        {
            string txt = CompactText(t.Text);
            return txt.Contains(Program.Text("codex.term35"), StringComparison.Ordinal) || txt.Contains(Program.Text("codex.term36"), StringComparison.Ordinal);
        });
    }

    private static List<(int Row, int Col, int X, int Y, bool IsGold)> DetectOwnedCodexSlots(Mat gridBgr)
    {
        int h = gridBgr.Rows, w = gridBgr.Cols;
        using var hsv = new Mat();
        Cv2.CvtColor(gridBgr, hsv, ColorConversionCodes.BGR2HSV);
        var result = new List<(int, int, int, int, bool)>(21);
        for (int r = 0; r < CodexGridRows.Length; r++)
        {
            for (int c = 0; c < CodexGridCols.Length; c++)
            {
                double cx = CodexGridCols[c], ry = CodexGridRows[r];
                int bx1 = Math.Clamp((int)((cx + 0.020) * w), 0, w - 1);
                int bx2 = Math.Clamp((int)((cx + 0.052) * w), bx1 + 1, w);
                int by1 = Math.Clamp((int)((ry - 0.105) * h), 0, h - 1);
                int by2 = Math.Clamp((int)((ry - 0.045) * h), by1 + 1, h);
                using var patch = new Mat(hsv, new Rect(bx1, by1, bx2 - bx1, by2 - by1));
                double area = patch.Rows * patch.Cols;

                // Any owned Kibo card has a vibrant top-right badge (cyan/blue/purple/red-gold);
                // unowned silhouettes and empty trailing slots have pale gray/white paper (ratio ~0.01).
                using var satMask = new Mat();
                Cv2.InRange(patch, new Scalar(0, 80, 110), new Scalar(180, 255, 255), satMask);
                double satRatio = Cv2.CountNonZero(satMask) / area;
                if (satRatio < 0.08)
                    continue;

                // Gold/red-orange max-tier badge (e.g. NO.171): H in [0..28] or [165..180]
                using var goldLow = new Mat();
                using var goldHigh = new Mat();
                using var goldMask = new Mat();
                Cv2.InRange(patch, new Scalar(0, 80, 110), new Scalar(28, 255, 255), goldLow);
                Cv2.InRange(patch, new Scalar(165, 80, 110), new Scalar(180, 255, 255), goldHigh);
                Cv2.BitwiseOr(goldLow, goldHigh, goldMask);
                bool isGold = (Cv2.CountNonZero(goldMask) / area) >= 0.08;

                result.Add((r, c, (int)(cx * w), (int)(ry * h), isGold));
            }
        }
        return result;
    }

    private static int? TryMatchStarBondText(string txt)
    {
        if (string.IsNullOrEmpty(txt)) return null;
        if (txt.Contains(Program.Text("codex.term37"), StringComparison.Ordinal)
            || txt.Contains(Program.Text("codex.term38"), StringComparison.Ordinal)
            || txt.Contains(Program.Text("codex.term39"), StringComparison.Ordinal))
            return 0;

        // Match remaining count (0..5) near "还可获取 / 次 / 次数奖励", never matching "50" from "X50"
        var m = Regex.Match(txt, Program.Text("codex.message40"));
        if (m.Success)
            return Math.Clamp(int.Parse(m.Groups[1].Value), 0, CodexStarBondMax);

        var m2 = Regex.Match(txt, Program.Text("codex.message41"));
        if (m2.Success)
            return Math.Clamp(int.Parse(m2.Groups[1].Value), 0, CodexStarBondMax);

        return null;
    }

    private static async Task<int> ParseStarBondRemainingAsync(
        Frame frame, IReadOnlyList<(int Y, string Text)> misHits, int bannerTopY,
        ReadText ocr, string locale, CancellationToken cancel)
    {
        // 1. Check raw OCR text from the Star Bond banner area
        var rawBannerTexts = misHits.Where(t => t.Y >= bannerTopY).Select(t => t.Text).ToList();
        foreach (var txt in rawBannerTexts)
        {
            if (TryMatchStarBondText(txt) is { } hitVal)
                return hitVal;
        }
        if (rawBannerTexts.Count > 1 && TryMatchStarBondText(string.Concat(rawBannerTexts)) is { } joinedVal)
            return joinedVal;

        // 2. Dedicated high-contrast OCR pass on the Star Bond banner (x: 68%..95%, y: 67%..75%):
        // The banner uses white text on a bright yellow-orange/pale-peach gradient, which low-contrast
        // full-panel OCR often drops. Extracting white pixels (low S, high V) -> black text on pure white
        // and upscaling 2x makes "还可获取3次数奖励" razor-sharp for ONNX OCR.
        using var bgr = FrameToBgr(frame);
        int h = bgr.Rows, w = bgr.Cols;
        int x1 = Math.Clamp((int)(w * 0.68), 0, w - 1);
        int x2 = Math.Clamp((int)(w * 0.95), x1 + 1, w);
        int y1 = Math.Clamp((int)(h * 0.67), 0, h - 1);
        int y2 = Math.Clamp((int)(h * 0.75), y1 + 1, h);
        using var patch = new Mat(bgr, new Rect(x1, y1, x2 - x1, y2 - y1));
        using var hsv = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);

        using (var whiteMask = new Mat())
        using (var inv = new Mat())
        using (var up = new Mat())
        using (var padded = new Mat())
        using (var bgra = new Mat())
        {
            Cv2.InRange(hsv, new Scalar(0, 0, 215), new Scalar(180, 52, 255), whiteMask);
            Cv2.BitwiseNot(whiteMask, inv);
            Cv2.Resize(inv, up, new OpenCvSharp.Size(inv.Cols * 2, inv.Rows * 2), 0, 0, InterpolationFlags.Cubic);
            Cv2.CopyMakeBorder(up, padded, 16, 16, 16, 16, BorderTypes.Constant, Scalar.All(255));
            Cv2.CvtColor(padded, bgra, ColorConversionCodes.GRAY2BGRA);

            int stride = bgra.Cols * 4;
            byte[] buf = new byte[bgra.Rows * stride];
            System.Runtime.InteropServices.Marshal.Copy(bgra.Data, buf, 0, buf.Length);
            using var bannerFrame = new Frame(
                frame.WindowId, frame.Sequence, frame.CapturedMs,
                bgra.Cols, bgra.Rows, stride, buf,
                new PixelRect(0, 0, bgra.Cols, bgra.Rows), frame.Source, pooled: false);

            var bannerHits = await ocr(bannerFrame, new PixelRect(0, 0, bgra.Cols, bgra.Rows), locale, cancel)
                .ConfigureAwait(false);
            var cleanTexts = bannerHits
                .OrderBy(t => t.Bounds.X)
                .Select(t => CompactText(t.Text))
                .ToList();
            foreach (var txt in cleanTexts)
            {
                if (TryMatchStarBondText(txt) is { } v)
                    return v;
            }
            if (cleanTexts.Count > 1 && TryMatchStarBondText(string.Concat(cleanTexts)) is { } v2)
                return v2;
        }

        // 3. Color fallback on the bottom Star Bond banner (only if both OCR passes missed)
        double area = patch.Rows * patch.Cols;
        using var orangeMask = new Mat();
        Cv2.InRange(hsv, new Scalar(12, 80, 130), new Scalar(32, 255, 255), orangeMask);
        double orangeRatio = Cv2.CountNonZero(orangeMask) / area;

        using var greenMask = new Mat();
        Cv2.InRange(hsv, new Scalar(55, 40, 90), new Scalar(90, 255, 255), greenMask);
        double greenRatio = Cv2.CountNonZero(greenMask) / area;

        if (orangeRatio >= 0.08 && orangeRatio > greenRatio)
            return CodexStarBondMax;
        if (greenRatio >= 0.05)
            return 0;
        return CodexStarBondMax;
    }

    private static async Task<string?> ReadSlotIdFromGridAsync(
        Frame gridFrame, int cx, int cy, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = gridFrame.Width, h = gridFrame.Height;
        int x1 = Math.Clamp(cx - (int)(w * 0.056), 0, w - 1);
        int y1 = Math.Clamp(cy - (int)(h * 0.112), 0, h - 1);
        int rw = Math.Clamp((int)(w * 0.095), 1, w - x1);
        int rh = Math.Clamp((int)(h * 0.058), 1, h - y1);
        var hits = await ocr(gridFrame, new PixelRect(x1, y1, rw, rh), locale, cancel).ConfigureAwait(false);
        foreach (var hit in hits)
        {
            string txt = CompactText(hit.Text);
            var m = Regex.Match(txt, @"N[O0]\.?(\d+[A-Za-z]?)", RegexOptions.IgnoreCase);
            if (m.Success)
                return NormalizeCodexId("NO." + m.Groups[1].Value);
        }
        return null;
    }

    private static bool HasSkillGreenCheck(Frame frame, int skillY)
    {
        // Completed mission cards (图一) display a bright neon-green checkmark over the left AXP badge.
        using var bgr = FrameToBgr(frame);
        int h = bgr.Rows, w = bgr.Cols;
        int x1 = Math.Clamp((int)(w * 0.68), 0, w - 1);
        int x2 = Math.Clamp((int)(w * 0.76), x1 + 1, w);
        int y1 = Math.Clamp(skillY - (int)(h * 0.03), 0, h - 1);
        int y2 = Math.Clamp(skillY + (int)(h * 0.07), y1 + 1, h);
        using var patch = new Mat(bgr, new Rect(x1, y1, x2 - x1, y2 - y1));
        using var hsv = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        using var mask = new Mat();
        Cv2.InRange(hsv, new Scalar(45, 140, 150), new Scalar(85, 255, 255), mask);
        double ratio = Cv2.CountNonZero(mask) / (double)(patch.Rows * patch.Cols);
        return ratio >= 0.001;
    }

    private static async Task<(string? Id, string Name, int? Count, int StarBondRemaining, string Note, string RawText)> ParseCodexDetailAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var hdrRect = new PixelRect((int)(w * 0.02), (int)(h * 0.16), (int)(w * 0.30), (int)(h * 0.16));
        var hdrHits = await ocr(frame, hdrRect, locale, cancel).ConfigureAwait(false);
        string? kiboId = null;
        string kiboName = "";
        foreach (var hit in hdrHits)
        {
            string txt = CompactText(hit.Text);
            var m = Regex.Match(txt, @"N[O0]\.?(\d+[A-Za-z]?)(.*)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                kiboId = NormalizeCodexId("NO." + m.Groups[1].Value);
                kiboName = m.Groups[2].Value.Trim();
                break;
            }
        }

        // Cover both the 3 mission cards and the bottom Star Bond banner (36%..78%)
        var misRect = new PixelRect((int)(w * 0.67), (int)(h * 0.36), (int)(w * 0.29), (int)(h * 0.42));
        var misHits = (await ocr(frame, misRect, locale, cancel).ConfigureAwait(false))
            .Select(t => (Y: t.Bounds.Center.Y, Text: CompactText(t.Text)))
            .OrderBy(t => t.Y)
            .ToList();

        string rawText = string.Join(" ", hdrHits.Select(x => CompactText(x.Text)).Concat(misHits.Select(x => x.Text)));

        // Fallback: extract Kibo name directly from mission text ("累计释放小芽狐主动..." or "将小芽狐的等级...")
        if (string.IsNullOrEmpty(kiboName))
        {
            string joinedMis = string.Concat(misHits.Select(x => x.Text));
            var m1 = Regex.Match(joinedMis, Program.Text("codex.message42"));
            if (m1.Success) kiboName = m1.Groups[1].Value.Trim();
            else
            {
                var m2 = Regex.Match(joinedMis, Program.Text("codex.message43"));
                if (m2.Success) kiboName = m2.Groups[1].Value.Trim();
            }
        }

        bool hasEco = misHits.Any(t => t.Text.Contains(Program.Text("codex.term44"), StringComparison.Ordinal)
            || t.Text.Contains("AXP", StringComparison.OrdinalIgnoreCase)
            || t.Text.Contains(Program.Text("codex.term45"), StringComparison.Ordinal)
            || t.Text.Contains(Program.Text("codex.term46"), StringComparison.Ordinal)
            || t.Text.Contains(Program.Text("codex.term47"), StringComparison.Ordinal));
        if (kiboId == null && !hasEco)
        {
            string sample = string.Join(" ", hdrHits.Select(x => CompactText(x.Text)).Concat(misHits.Select(x => x.Text)).Take(4));
            return (null, "", null, CodexStarBondMax, string.IsNullOrEmpty(sample) ? Program.Text("codex.term48") : $"OCR={sample}", rawText);
        }

        int starRem = await ParseStarBondRemainingAsync(frame, misHits, (int)(h * 0.66), ocr, locale, cancel)
            .ConfigureAwait(false);

        int? skillY = null;
        foreach (var hit in misHits)
        {
            if (hit.Text.Contains(Program.Text("codex.term46"), StringComparison.Ordinal)
                || (hit.Text.Contains(Program.Text("codex.term49"), StringComparison.Ordinal) && hit.Text.Contains(Program.Text("codex.term50"), StringComparison.Ordinal)))
            {
                skillY = hit.Y;
                break;
            }
        }

        if (skillY.HasValue)
        {
            // 1. Completed skill card (图一): neon green checkmark over AXP badge, no "X/Y" line
            if (HasSkillGreenCheck(frame, skillY.Value))
                return (kiboId, kiboName, CodexSkillGoalMax, starRem, Program.Text("codex.message51"), rawText);

            // 2. Incomplete skill card (图二): take ONLY the number to the LEFT of "/" within this card
            (int Dist, int Cur, string Raw)? best = null;
            int maxDy = (int)(misRect.Height * 0.16);
            foreach (var hit in misHits)
            {
                var m = Regex.Match(hit.Text, @"(\d+)/\d*");
                int dy = hit.Y - skillY.Value;
                if (m.Success && dy >= -8 && dy <= maxDy)
                {
                    int dist = Math.Abs(dy);
                    int cur = int.Parse(m.Groups[1].Value);
                    if (!best.HasValue || dist < best.Value.Dist) best = (dist, cur, hit.Text);
                }
            }
            if (best.HasValue)
                return (kiboId, kiboName, Math.Min(best.Value.Cur, CodexSkillGoalMax), starRem, string.Format(Program.Text("codex.message52"), best.Value.Cur, best.Value.Raw), rawText);

            // 3. Fallback: if no "X/Y" line exists on the card and "50次" is shown, it's completed 50/50
            if (misHits.Any(t => t.Text.Contains(Program.Text("codex.term53"), StringComparison.Ordinal) && t.Y >= skillY.Value - 10 && t.Y <= skillY.Value + maxDy))
                return (kiboId, kiboName, CodexSkillGoalMax, starRem, Program.Text("codex.term54"), rawText);

            return (kiboId, kiboName, 0, starRem, Program.Text("codex.message55"), rawText);
        }

        return hasEco
            ? (kiboId, kiboName, CodexSkillGoalMax, starRem, Program.Text("codex.message56"), rawText)
            : (kiboId, kiboName, null, starRem, Program.Text("codex.term57"), rawText);
    }

    private static bool IsVariantId(string? id) =>
        !string.IsNullOrEmpty(id) && char.IsLetter(id[^1]);

    private static string NormalizeCodexId(string id)
    {
        string upper = id.Trim().ToUpperInvariant();
        var m = Regex.Match(upper, @"^NO\.0*(\d+[A-Z]?)$");
        return m.Success ? "NO." + m.Groups[1].Value : upper;
    }

    private static string NormalizeKiboName(string name) =>
        Regex.Replace(name, @"[\s·.。•・‧、\-_]+", "");

    private static int EditDistance(string a, string b)
    {
        int n = a.Length, m = b.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;
        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    private string? ResolveCodexId(string? ocrId, string? slotId, string kiboName, string rawText = "")
    {
        string? normOcr = string.IsNullOrWhiteSpace(ocrId) ? null : NormalizeCodexId(ocrId);
        string? normSlot = string.IsNullOrWhiteSpace(slotId) ? null : NormalizeCodexId(slotId);
        lock (_codexLock)
        {
            var catalog = LoadCodexCatalog();
            string? PickFromGroup(List<CodexCatalogItem> matches)
            {
                if (matches.Count == 1) return matches[0].Id;
                var byOcr = matches.FirstOrDefault(e => string.Equals(e.Id, normOcr, StringComparison.OrdinalIgnoreCase));
                if (byOcr != null) return byOcr.Id;
                var bySlot = matches.FirstOrDefault(e => string.Equals(e.Id, normSlot, StringComparison.OrdinalIgnoreCase));
                if (bySlot != null) return bySlot.Id;
                return matches[0].Id;
            }

            if (!string.IsNullOrWhiteSpace(kiboName))
            {
                string normName = NormalizeKiboName(kiboName);
                var matches = catalog.Where(e => string.Equals(NormalizeKiboName(e.Name), normName, StringComparison.Ordinal)).ToList();
                if (matches.Count > 0)
                    return PickFromGroup(matches);

                // Partial / fuzzy match for compound names or 1-2 OCR typos (e.g. "乌尔·狼神降临")
                if (normName.Length >= 3)
                {
                    var partial = catalog.Where(e =>
                    {
                        string cn = NormalizeKiboName(e.Name);
                        return cn.Length >= 3 && (normName.Contains(cn, StringComparison.Ordinal) || cn.Contains(normName, StringComparison.Ordinal));
                    }).ToList();
                    if (partial.Count == 1)
                        return partial[0].Id;

                    int maxDist = normName.Length >= 5 ? 2 : 1;
                    var ranked = catalog
                        .Select(e => (Item: e, Dist: EditDistance(normName, NormalizeKiboName(e.Name))))
                        .Where(x => x.Dist <= maxDist)
                        .OrderBy(x => x.Dist)
                        .ToList();
                    if (ranked.Count == 1 || (ranked.Count > 1 && ranked[0].Dist < ranked[1].Dist))
                        return ranked[0].Item.Id;
                }
            }

            // Full-text catalog scan (longest name first so "乌尔狼神降临" beats "乌尔")
            if (!string.IsNullOrWhiteSpace(rawText))
            {
                string normAll = NormalizeKiboName(rawText);
                var byLen = catalog
                    .GroupBy(e => NormalizeKiboName(e.Name), StringComparer.Ordinal)
                    .Where(g => g.Key.Length >= 2)
                    .OrderByDescending(g => g.Key.Length);
                foreach (var grp in byLen)
                {
                    if (normAll.Contains(grp.Key, StringComparison.Ordinal))
                        return PickFromGroup(grp.ToList());
                }
            }

            return normOcr ?? normSlot;
        }
    }

    private string FindCodexNameById(string id)
    {
        lock (_codexLock)
        {
            return LoadCodexCatalog().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase))?.Name ?? "";
        }
    }

    private static Mat FrameToBgr(Frame frame)
    {
        using var bgra = Mat.FromPixelData(frame.Height, frame.Width, MatType.CV_8UC4, frame.Pixels, frame.Stride);
        var bgr = new Mat();
        Cv2.CvtColor(bgra, bgr, ColorConversionCodes.BGRA2BGR);
        return bgr;
    }

    private static Mat CropCardsThumb(Mat gridBgr)
    {
        int x = (int)(gridBgr.Cols * 0.08), y = (int)(gridBgr.Rows * 0.14);
        int w = Math.Max(1, (int)(gridBgr.Cols * 0.84)), h = Math.Max(1, (int)(gridBgr.Rows * 0.72));
        using var crop = new Mat(gridBgr, new Rect(x, y, w, h));
        var thumb = new Mat();
        Cv2.Resize(crop, thumb, new OpenCvSharp.Size(280, 160));
        return thumb;
    }

    private static Mat? LoadTemplateMat(string path) =>
        File.Exists(path) ? Cv2.ImRead(path, ImreadModes.Color) : null;

    private static (int X, int Y, double Score)? MatchTemplateMultiScale(Mat screenBgr, Mat? tpl, double threshold)
    {
        if (tpl == null || tpl.Empty()) return null;
        (int X, int Y, double Score)? best = null;
        foreach (double s in CodexMatchScales)
        {
            int tw = Math.Max(8, (int)(tpl.Cols * s));
            int th = Math.Max(8, (int)(tpl.Rows * s));
            if (tw > screenBgr.Cols || th > screenBgr.Rows) continue;
            using var scaled = Math.Abs(s - 1.0) < 0.001 ? tpl.Clone() : new Mat();
            if (Math.Abs(s - 1.0) >= 0.001) Cv2.Resize(tpl, scaled, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
            using var res = new Mat();
            Cv2.MatchTemplate(screenBgr, scaled, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out double maxVal, out _, out OpenCvSharp.Point maxLoc);
            if (maxVal >= threshold && (!best.HasValue || maxVal > best.Value.Score))
                best = (maxLoc.X + tw / 2, maxLoc.Y + th / 2, maxVal);
        }
        return best;
    }
}
