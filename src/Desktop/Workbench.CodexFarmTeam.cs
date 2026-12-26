using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Apap.Core;
using Apap.Games.AzurPromilia.Vision;
using Apap.Windows;
using OpenCvSharp;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private async Task<bool> SelectFarmCharactersAsync(
        long runId, DeviceOptions dev, Mat? char1Tpl, Mat? char2McTpl, Mat? char3Tpl,
        ReadText ocr, string locale, CancellationToken cancel)
    {
        // Step 8: Click 1st character slot to open character picker (if not already open)
        bool pickerOpen = false;
        for (int attempt = 1; attempt <= 3 && !pickerOpen; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            if (await IsLeftPickerOpenAsync(frame, ocr, locale, cancel).ConfigureAwait(false)
                && !await IsKiboPickerOpenAsync(frame, ocr, locale, cancel).ConfigureAwait(false))
            {
                pickerOpen = true;
                break;
            }
            var slot1 = new Pixel((int)(frame.Width * 0.633), (int)(frame.Height * 0.500));
            CodexLog(string.Format(Program.Text("codex.message137"), slot1.X, slot1.Y));
            SendCodexClick(runId, slot1);
            pickerOpen = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => await IsLeftPickerOpenAsync(f, ocr, locale, ct).ConfigureAwait(false)
                    && !await IsKiboPickerOpenAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 6000,
                intervalMs: 300,
                cancel).ConfigureAwait(false) == true;
        }
        if (!pickerOpen)
        {
            CodexLog(Program.Text("codex.message138"));
            return false;
        }

        await WaitForScreenStableAsync(dev, cancel, 0.03, 0.18, 0.40, 0.68, minDelayMs: 600, maxWaitMs: 2500).ConfigureAwait(false);

        // Step 9: Locate and click each of the 3 characters regardless of sort order
        var targets = new (string Label, Mat? Tpl, bool UseContour, double Threshold)[]
        {
            (Program.Text("codex.term139"), char1Tpl, false, 0.65),
            (Program.Text("codex.term140"), char2McTpl, true, 0.42),
            (Program.Text("codex.term141"), char3Tpl, false, 0.65),
        };

        foreach (var (label, tpl, useContour, thresh) in targets)
        {
            (Pixel Pos, double Score)? found = null;
            for (int scroll = 0; scroll < 2 && !found.HasValue; scroll++)
            {
                using var frame = GrabCodexFrame(dev, cancel);
                found = FindCharacterInGrid(frame, tpl, useContour, thresh);
                if (!found.HasValue && scroll == 0)
                {
                    int w = frame.Width, h = frame.Height;
                    SendCodexAction(runId, new InputAction(InputKind.Drag, DurationMs: 420,
                        From: new Pixel((int)(w * 0.22), (int)(h * 0.72)),
                        To: new Pixel((int)(w * 0.22), (int)(h * 0.28))));
                    await WaitForScreenStableAsync(dev, cancel, 0.03, 0.18, 0.40, 0.68, minDelayMs: 550, maxWaitMs: 2200).ConfigureAwait(false);
                }
            }

            if (!found.HasValue)
            {
                CodexLog(string.Format(Program.Text("codex.message142"), label));
                return false;
            }

            CodexLog(string.Format(Program.Text("codex.message143"), label, found.Value.Pos.X, found.Value.Pos.Y, found.Value.Score));
            SendCodexClick(runId, found.Value.Pos);
            await Task.Delay(700, cancel).ConfigureAwait(false);
        }

        await WaitForScreenStableAsync(dev, cancel, 0.56, 0.42, 0.34, 0.18, minDelayMs: 300, maxWaitMs: 2000).ConfigureAwait(false);
        CodexLog(Program.Text("codex.message144"));
        return true;
    }

    private async Task<bool> OpenFirstKiboPickerAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            if (await IsKiboPickerOpenAsync(frame, ocr, locale, cancel).ConfigureAwait(false))
            {
                CodexLog(Program.Text("codex.message145"));
                return true;
            }
            // Bottom-right Kibo slot on the 1st deployed character (x ≈ 66.5%, y ≈ 52.1%)
            var kiboBtn = new Pixel((int)(frame.Width * 0.665), (int)(frame.Height * 0.521));
            CodexLog(string.Format(Program.Text("codex.message146"), kiboBtn.X, kiboBtn.Y));
            SendCodexClick(runId, kiboBtn);

            bool opened = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => await IsKiboPickerOpenAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 6000,
                intervalMs: 300,
                cancel).ConfigureAwait(false) == true;

            if (opened)
            {
                await WaitForScreenStableAsync(dev, cancel, 0.03, 0.18, 0.40, 0.68, minDelayMs: 550, maxWaitMs: 2500).ConfigureAwait(false);
                CodexLog(Program.Text("codex.message145"));
                return true;
            }
        }
        return false;
    }

    private static bool IsShowNamesToggleOn(Frame frame)
    {
        using var bgr = FrameToBgr(frame);
        int h = bgr.Rows, w = bgr.Cols;
        int x1 = Math.Clamp((int)(w * 0.370), 0, w - 1);
        int x2 = Math.Clamp((int)(w * 0.415), x1 + 1, w);
        int y1 = Math.Clamp((int)(h * 0.155), 0, h - 1);
        int y2 = Math.Clamp((int)(h * 0.195), y1 + 1, h);
        using var patch = new Mat(bgr, new Rect(x1, y1, x2 - x1, y2 - y1));
        using var hsv = new Mat();
        Cv2.CvtColor(patch, hsv, ColorConversionCodes.BGR2HSV);
        using var yellow = new Mat();
        Cv2.InRange(hsv, new Scalar(15, 110, 170), new Scalar(35, 255, 255), yellow);
        double ratio = Cv2.CountNonZero(yellow) / (double)(patch.Rows * patch.Cols);
        return ratio >= 0.03;
    }

    private async Task<bool> EnsureShowNamesEnabledAsync(long runId, DeviceOptions dev, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            if (IsShowNamesToggleOn(frame))
            {
                CodexLog(Program.Text("codex.message147"));
                return true;
            }
            var togPos = new Pixel((int)(frame.Width * 0.392), (int)(frame.Height * 0.175));
            CodexLog(string.Format(Program.Text("codex.message148"), togPos.X, togPos.Y));
            SendCodexClick(runId, togPos);

            bool turnedOn = await PollScreenAsync<bool>(
                dev,
                (f, _) => Task.FromResult<bool?>(IsShowNamesToggleOn(f) ? true : null),
                timeoutMs: 4000,
                intervalMs: 250,
                cancel).ConfigureAwait(false) == true;

            if (turnedOn)
            {
                await Task.Delay(450, cancel).ConfigureAwait(false);
                CodexLog(Program.Text("codex.message149"));
                return true;
            }
        }
        return false;
    }

    private static string StripKiboTraitPrefixes(string raw)
    {
        string s = NormalizeKiboName(raw);
        s = System.Text.RegularExpressions.Regex.Replace(s, Program.Text("codex.message150"), "");
        s = s.Replace(Program.Text("codex.term151"), "", StringComparison.Ordinal)
             .Replace(Program.Text("codex.term152"), "", StringComparison.Ordinal)
             .Replace(Program.Text("codex.term153"), "", StringComparison.Ordinal);
        return s;
    }

    private (Dictionary<string, (string Id, string Name, int Skill)> Unreached, HashSet<string> AllCatalogNames) BuildUnreachedKiboLookup()
    {
        var map = new Dictionary<string, (string Id, string Name, int Skill)>(StringComparer.Ordinal);
        var allNames = new HashSet<string>(StringComparer.Ordinal);
        lock (_codexLock)
        {
            var catalog = LoadCodexCatalog();
            var progress = LoadCodexProgress();
            foreach (var item in catalog)
            {
                string key = NormalizeKiboName(item.Name);
                if (string.IsNullOrEmpty(key)) continue;
                allNames.Add(key);

                progress.TryGetValue(item.Id, out var p);
                int count = Math.Clamp(p?.SkillCount ?? 0, 0, CodexSkillGoalMax);
                if (count >= CodexSkillGoalMax) continue;
                if (!map.ContainsKey(key))
                    map[key] = (item.Id, item.Name, count);
            }
        }
        return (map, allNames);
    }

    private static (string Key, string Id, string Name, int Skill)? MatchUnreachedByName(
        string ocrRaw,
        Dictionary<string, (string Id, string Name, int Skill)> unreached,
        HashSet<string> allCatalogNames)
    {
        string clean = StripKiboTraitPrefixes(ocrRaw);
        if (clean.Length < 2) return null;

        if (unreached.TryGetValue(clean, out var exact))
            return (clean, exact.Id, exact.Name, exact.Skill);

        // If clean is an exact match for a known catalog Kibo that is ALREADY reached (e.g. 库库尔克 / 夜蝠 50/50),
        // NEVER fuzzy-match it to a similar unreached sibling/pre-evolution (e.g. 库库尔 / 小夜蝠)!
        if (allCatalogNames.Contains(clean))
            return null;

        // Strict fuzzy fallback: same length (>= 4) and edit distance == 1 (1 single OCR typo, never cross-length)
        if (clean.Length >= 4)
        {
            string? bestKey = null;
            int bestDist = int.MaxValue;
            int secondDist = int.MaxValue;
            foreach (var kv in unreached)
            {
                if (kv.Key.Length != clean.Length) continue;
                int d = EditDistance(clean, kv.Key);
                if (d < bestDist)
                {
                    secondDist = bestDist;
                    bestDist = d;
                    bestKey = kv.Key;
                }
                else if (d < secondDist)
                {
                    secondDist = d;
                }
            }
            if (bestKey != null && bestDist <= 1 && bestDist < secondDist)
            {
                var hit = unreached[bestKey];
                return (bestKey, hit.Id, hit.Name, hit.Skill);
            }
        }

        return null;
    }

    private static Mat CropKiboHouseThumb(Frame frame)
    {
        using var bgr = FrameToBgr(frame);
        int h = bgr.Rows, w = bgr.Cols;
        int x = Math.Clamp((int)(w * 0.035), 0, w - 1);
        int y = Math.Clamp((int)(h * 0.24), 0, h - 1);
        int rw = Math.Clamp((int)(w * 0.385), 1, w - x);
        int rh = Math.Clamp((int)(h * 0.56), 1, h - y);
        using var crop = new Mat(bgr, new Rect(x, y, rw, rh));
        var thumb = new Mat();
        Cv2.Resize(crop, thumb, new OpenCvSharp.Size(200, 200), 0, 0, InterpolationFlags.Area);
        return thumb;
    }

    private static bool IsKiboHouseEmpty(Frame frame)
    {
        using var bgr = FrameToBgr(frame);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        int h = gray.Rows, w = gray.Cols;
        int x = Math.Clamp((int)(w * 0.03), 0, w - 1);
        int y = Math.Clamp((int)(h * 0.24), 0, h - 1);
        int rw = Math.Clamp((int)(w * 0.39), 1, w - x);
        int rh = Math.Clamp((int)(h * 0.16), 1, h - y);
        using var row1 = new Mat(gray, new Rect(x, y, rw, rh));
        using var dark = new Mat();
        Cv2.InRange(row1, new Scalar(0), new Scalar(95), dark);
        double ratio = Cv2.CountNonZero(dark) / (double)(row1.Rows * row1.Cols);
        return ratio < 0.010;
    }

    private static async Task<List<(Pixel ClickPos, string RawText)>> ReadVisibleKiboLabelsAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        int rx = Math.Clamp((int)(w * 0.025), 0, w - 1);
        int rw = Math.Clamp((int)(w * 0.40), 1, w - rx);

        // OCR 4 native-resolution horizontal row strips instead of one huge upscaled grid:
        // PaddleOCR's det model downscales large images (>960px), which crushed short 2-char labels like 菜鸡/燃喵.
        (double Y1, double Y2)[] strips =
        [
            (0.22, 0.39),
            (0.37, 0.54),
            (0.52, 0.69),
            (0.67, 0.85),
        ];

        var rawList = new List<(int X, int Y, Pixel ClickPos, string RawText)>();
        foreach (var (y1f, y2f) in strips)
        {
            int sy = Math.Clamp((int)(h * y1f), 0, h - 1);
            int sh = Math.Clamp((int)(h * (y2f - y1f)), 1, h - sy);
            var hits = await ocr(frame, new PixelRect(rx, sy, rw, sh), locale, cancel).ConfigureAwait(false);
            foreach (var hit in hits)
            {
                string txt = CompactText(hit.Text);
                if (txt.Length < 2) continue;
                int gx = hit.Bounds.Center.X;
                int gy = hit.Bounds.Center.Y;
                // Deduplicate hits caught on strip overlap
                if (rawList.Any(p => Math.Abs(p.X - gx) < 30 && Math.Abs(p.Y - gy) < 25))
                    continue;
                int clickY = Math.Max((int)(h * 0.24), gy - (int)(h * 0.038));
                rawList.Add((gx, gy, new Pixel(gx, clickY), txt));
            }
        }

        return rawList
            .OrderBy(p => p.Y / 40)
            .ThenBy(p => p.X)
            .Select(p => (p.ClickPos, p.RawText))
            .ToList();
    }

    private static Pixel FindNextHouseButton(Frame frame, Mat? nextHouseTpl)
    {
        int w = frame.Width, h = frame.Height;
        if (nextHouseTpl != null && !nextHouseTpl.Empty())
        {
            using var bgr = FrameToBgr(frame);
            int rx = Math.Clamp((int)(w * 0.24), 0, w - 1);
            int ry = Math.Clamp((int)(h * 0.16), 0, h - 1);
            int rw = Math.Clamp((int)(w * 0.09), 1, w - rx);
            int rh = Math.Clamp((int)(h * 0.08), 1, h - ry);
            using var roi = new Mat(bgr, new Rect(rx, ry, rw, rh));

            double bestScore = 0;
            Pixel? bestPos = null;
            foreach (double s in new[] { 0.35, 0.45, 0.55, 0.65, 0.75, 0.85, 0.95, 1.05 })
            {
                int tw = Math.Max(10, (int)(nextHouseTpl.Cols * s));
                int th = Math.Max(10, (int)(nextHouseTpl.Rows * s));
                if (tw >= roi.Cols || th >= roi.Rows) continue;
                using var scaled = new Mat();
                Cv2.Resize(nextHouseTpl, scaled, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
                using var res = new Mat();
                Cv2.MatchTemplate(roi, scaled, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double mv, out _, out OpenCvSharp.Point ml);
                if (mv > bestScore)
                {
                    bestScore = mv;
                    bestPos = new Pixel(rx + ml.X + tw / 2, ry + ml.Y + th / 2);
                }
            }
            if (bestScore >= 0.60 && bestPos.HasValue)
                return bestPos.Value;
        }
        return new Pixel((int)(w * 0.290), (int)(h * 0.199));
    }

    private static async Task<string> ReadHouseTitleAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var hits = await ocr(frame, new PixelRect((int)(w * 0.18), (int)(h * 0.17), (int)(w * 0.10), (int)(h * 0.08)), locale, cancel).ConfigureAwait(false);
        return string.Concat(hits.Select(t => CompactText(t.Text)));
    }

    private static readonly double[] KiboSlotXs = [0.665, 0.760, 0.854];
    private const double KiboSlotY = 0.521;

    private int GetCodexSkillCount(string id)
    {
        lock (_codexLock)
        {
            var prog = LoadCodexProgress();
            return prog.TryGetValue(NormalizeCodexId(id), out var p)
                ? Math.Clamp(p.SkillCount, 0, CodexSkillGoalMax)
                : 0;
        }
    }

    private async Task<bool> OpenKiboPickerForSlotAsync(
        long runId, DeviceOptions dev, int slotIndex, ReadText ocr, string locale, CancellationToken cancel)
    {
        double sx = KiboSlotXs[Math.Clamp(slotIndex, 0, 2)];
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            var kiboBtn = new Pixel((int)(frame.Width * sx), (int)(frame.Height * KiboSlotY));
            CodexLog(string.Format(Program.Text("codex.message154"), slotIndex + 1, kiboBtn.X, kiboBtn.Y));
            SendCodexClick(runId, kiboBtn);

            bool opened = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => await IsKiboPickerOpenAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 6000,
                intervalMs: 300,
                cancel).ConfigureAwait(false) == true;

            if (opened)
            {
                await WaitForScreenStableAsync(dev, cancel, 0.03, 0.18, 0.40, 0.68, minDelayMs: 550, maxWaitMs: 2500).ConfigureAwait(false);
                return true;
            }
        }
        return false;
    }

    private (string Summary, List<int> NewlyReachedSlots) IncrementFarmedSkillCounts((string Id, string Name)?[] slotKibos)
    {
        var summary = new List<string>(3);
        var newlyReached = new List<int>();
        lock (_codexLock)
        {
            var prog = LoadCodexProgress();
            for (int i = 0; i < slotKibos.Length; i++)
            {
                if (!slotKibos[i].HasValue) continue;
                var (id, name) = slotKibos[i]!.Value;
                string key = NormalizeCodexId(id);
                prog.TryGetValue(key, out var existing);
                int cur = Math.Clamp(existing?.SkillCount ?? 0, 0, CodexSkillGoalMax);
                int next = Math.Min(CodexSkillGoalMax, cur + 1);
                if (cur < CodexSkillGoalMax && next >= CodexSkillGoalMax)
                    newlyReached.Add(i);
                bool isVariant = IsVariantId(key);
                int starRem = existing != null
                    ? existing.StarBondRemaining
                    : (isVariant ? 0 : CodexStarBondMax);
                prog[key] = new CodexProgressItem(true, next, CodexSkillGoalMax, starRem);
                summary.Add(string.Format(Program.Text("codex.message155"), i + 1, key, name, next, CodexSkillGoalMax));
            }
            SaveCodexProgress(prog);
        }
        return (string.Join("、", summary), newlyReached);
    }

    private async Task<int> FillKiboSlotsAsync(
        long runId, DeviceOptions dev, (string Id, string Name)?[] slotKibos, IReadOnlyList<int> slotsToFill,
        Mat? nextHouseTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        var (unreached, allCatalogNames) = BuildUnreachedKiboLookup();
        if (unreached.Count == 0)
        {
            CodexLog(Program.Text("codex.message156"));
            return 0;
        }
        CodexLog(string.Format(Program.Text("codex.message157"), string.Join("、", slotsToFill.Select(s => s + 1)), unreached.Count));

        // Exclude Kibos that are already staying in untouched slots so we never pick duplicates
        var pickedNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < slotKibos.Length; i++)
        {
            if (slotKibos[i].HasValue && !slotsToFill.Contains(i))
                pickedNames.Add(NormalizeKiboName(slotKibos[i]!.Value.Name));
        }

        int filledCount = 0;
        for (int idx = 0; idx < slotsToFill.Count; idx++)
        {
            int slot = slotsToFill[idx];
            cancel.ThrowIfCancellationRequested();

            // First slot in slotsToFill was already opened by OpenKiboPickerForSlotAsync
            if (idx > 0)
            {
                using var sf = GrabCodexFrame(dev, cancel);
                var nextSlot = new Pixel((int)(sf.Width * KiboSlotXs[slot]), (int)(sf.Height * KiboSlotY));
                CodexLog(string.Format(Program.Text("codex.message158"), slot + 1, nextSlot.X, nextSlot.Y));
                SendCodexClick(runId, nextSlot);
                await WaitForScreenStableAsync(dev, cancel, 0.03, 0.18, 0.40, 0.68, minDelayMs: 650, maxWaitMs: 2500).ConfigureAwait(false);
            }

            bool slotFilled = false;
            string firstHouseTitle = "";
            int consecutiveEmpty = 0;

            for (int houseIdx = 0; houseIdx < 20 && !slotFilled; houseIdx++)
            {
                cancel.ThrowIfCancellationRequested();
                string houseTitle;
                using (var hf = GrabCodexFrame(dev, cancel))
                    houseTitle = await ReadHouseTitleAsync(hf, ocr, locale, cancel).ConfigureAwait(false);
                if (houseIdx == 0) firstHouseTitle = houseTitle;
                else if (!string.IsNullOrEmpty(firstHouseTitle) && string.Equals(houseTitle, firstHouseTitle, StringComparison.Ordinal))
                {
                    CodexLog(string.Format(Program.Text("codex.message159"), houseTitle));
                    break;
                }

                CodexLog(string.Format(Program.Text("codex.message160"), slot + 1, (string.IsNullOrEmpty(houseTitle) ? Program.Text("codex.house") + (houseIdx + 1) : houseTitle)));

                // Each Kibo House only needs 2 scans: top view (scroll=0) + bottom view after 1 scroll (scroll=1)
                for (int scroll = 0; scroll < 2 && !slotFilled; scroll++)
                {
                    cancel.ThrowIfCancellationRequested();
                    using var frame = GrabCodexFrame(dev, cancel);
                    int w = frame.Width, h = frame.Height;
                    if (scroll == 0)
                    {
                        if (IsKiboHouseEmpty(frame))
                        {
                            consecutiveEmpty++;
                            if (consecutiveEmpty >= 2)
                            {
                                CodexLog(Program.Text("codex.message161"));
                                break;
                            }
                            CodexLog(Program.Text("codex.message162"));
                            break;
                        }
                        consecutiveEmpty = 0;
                    }

                    var labels = await ReadVisibleKiboLabelsAsync(frame, ocr, locale, cancel).ConfigureAwait(false);

                    foreach (var (clickPos, rawText) in labels)
                    {
                        var matched = MatchUnreachedByName(rawText, unreached, allCatalogNames);
                        if (!matched.HasValue) continue;
                        if (!pickedNames.Add(matched.Value.Key)) continue;

                        CodexLog(string.Format(Program.Text("codex.message163"), slot + 1, matched.Value.Id, matched.Value.Name, matched.Value.Skill, rawText));
                        SendCodexClick(runId, clickPos);
                        await Task.Delay(750, cancel).ConfigureAwait(false);
                        slotKibos[slot] = (matched.Value.Id, matched.Value.Name);
                        filledCount++;
                        slotFilled = true;
                        break;
                    }

                    if (scroll == 1 && !slotFilled)
                        CodexLog(string.Format(Program.Text("codex.message164"), labels.Count));

                    if (slotFilled || scroll == 1) break;

                    // Only skip bottom scroll if <= 5 Kibos (1 row) are visible; a full 4-row house may OCR 12..20 labels
                    if (labels.Count <= 5)
                        break;

                    // Scroll down via mouse wheel (avoids triggering "长按奇波或角色可拖动")
                    using var beforeThumb = CropKiboHouseThumb(frame);
                    var wheelCenter = new Pixel((int)(w * 0.22), (int)(h * 0.52));
                    CodexLog(string.Format(Program.Text("codex.message165"), labels.Count));
                    SendCodexAction(runId, new InputAction(InputKind.Scroll, From: wheelCenter, Value: -840));
                    await WaitForScreenStableAsync(dev, cancel, 0.03, 0.24, 0.40, 0.58, minDelayMs: 650, maxWaitMs: 2500).ConfigureAwait(false);

                    // Fallback: if mouse wheel didn't move the grid, drag along the right edge of the grid
                    using var checkMoved = GrabCodexFrame(dev, cancel);
                    using var afterThumb = CropKiboHouseThumb(checkMoved);
                    using var diff = new Mat();
                    Cv2.Absdiff(beforeThumb, afterThumb, diff);
                    if (Cv2.Mean(diff).Val0 < 2.0)
                    {
                        var from = new Pixel((int)(w * 0.415), (int)(h * 0.76));
                        var to = new Pixel((int)(w * 0.415), (int)(h * 0.24));
                        SendCodexAction(runId, new InputAction(InputKind.Drag, DurationMs: 320, From: from, To: to));
                        await WaitForScreenStableAsync(dev, cancel, 0.03, 0.24, 0.40, 0.58, minDelayMs: 650, maxWaitMs: 2500).ConfigureAwait(false);
                    }
                }

                if (slotFilled || consecutiveEmpty >= 2) break;

                // Flip to next Kibo House page using the next-house arrow (图二)
                using var flipFrame = GrabCodexFrame(dev, cancel);
                var nextBtn = FindNextHouseButton(flipFrame, nextHouseTpl);
                CodexLog(string.Format(Program.Text("codex.message166"), nextBtn.X, nextBtn.Y));
                SendCodexClick(runId, nextBtn);
                await WaitForScreenStableAsync(dev, cancel, 0.03, 0.18, 0.40, 0.68, minDelayMs: 700, maxWaitMs: 2500).ConfigureAwait(false);

                using var postFlip = GrabCodexFrame(dev, cancel);
                string nextTitle = await ReadHouseTitleAsync(postFlip, ocr, locale, cancel).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(houseTitle) && string.Equals(nextTitle, houseTitle, StringComparison.Ordinal))
                {
                    CodexLog(Program.Text("codex.message167"));
                    break;
                }
            }

            if (!slotFilled)
            {
                CodexLog(string.Format(Program.Text("codex.message168"), slot + 1));
                break;
            }
        }

        return filledCount;
    }
}
