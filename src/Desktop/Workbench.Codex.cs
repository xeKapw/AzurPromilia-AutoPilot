using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Apap.Games.AzurPromilia.Vision;
using Apap.Windows;
using OpenCvSharp;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private const int CodexSkillGoalMax = 50;
    private static readonly double[] CodexGridCols = [0.120, 0.245, 0.370, 0.495, 0.620, 0.745, 0.870];
    private static readonly double[] CodexGridRows = [0.235, 0.500, 0.765];
    private static readonly double[] CodexMatchScales = [0.55, 0.65, 0.75, 0.85, 1.0, 1.15];

    private readonly object _codexLock = new();
    private List<CodexCatalogItem>? _codexCatalog;
    private Dictionary<string, CodexProgressItem>? _codexProgress;
    private readonly List<string> _codexLogs = [];
    private CancellationTokenSource? _codexStop;
    private volatile Task _codexTask = Task.CompletedTask;
    private bool _codexFarming;

    private string CodexContentDir => Path.Combine(BundledGameContent, "codex");
    private string CodexProgressFile => Path.Combine(_root, "tools", "builtin", "codex", "state", "progress.json");

    private sealed record CodexCatalogItem(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("image")] string Image,
        [property: JsonPropertyName("is_variant")] bool IsVariant = false,
        [property: JsonPropertyName("element")] string Element = "",
        [property: JsonPropertyName("race")] string Race = "",
        [property: JsonPropertyName("stage")] string Stage = "");

    private const int CodexStarBondMax = 5;

    private sealed record CodexProgressItem(
        bool Owned,
        int SkillCount,
        int SkillGoal = CodexSkillGoalMax,
        int StarBondRemaining = CodexStarBondMax);

    public sealed record CodexEntryDto(
        string Id,
        string Name,
        string Image,
        bool IsVariant,
        string Element,
        string Race,
        string Stage,
        bool Owned,
        int SkillCount,
        int SkillGoal,
        bool Reached,
        int StarBondRemaining,
        bool NeedsStarBond);

    public sealed record CodexStateDto(
        IReadOnlyList<CodexEntryDto> Entries,
        bool Scanning,
        bool Farming,
        IReadOnlyList<string> Logs);

    public byte[]? CodexImage(string name)
    {
        if (!name.EndsWith(".png", StringComparison.Ordinal) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;
        string path = Path.Combine(CodexContentDir, "images", name);
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    private List<CodexCatalogItem> LoadCodexCatalog()
    {
        if (_codexCatalog != null) return _codexCatalog;
        string path = Path.Combine(CodexContentDir, "kibo_codex.json");
        if (!File.Exists(path)) throw new DataError("error.json");
        var raw = File.ReadAllText(path);
        _codexCatalog = JsonSerializer.Deserialize<List<CodexCatalogItem>>(raw, JsonFile.Options) ?? [];
        return _codexCatalog;
    }

    private Dictionary<string, CodexProgressItem> LoadCodexProgress()
    {
        if (_codexProgress != null) return _codexProgress;
        string path = CodexProgressFile;
        if (!File.Exists(path)) return _codexProgress = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var raw = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, CodexProgressItem>>(raw, JsonFile.Options);
            _codexProgress = loaded != null
                ? new Dictionary<string, CodexProgressItem>(loaded, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CodexProgressItem>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _codexProgress = new(StringComparer.OrdinalIgnoreCase);
        }
        return _codexProgress;
    }

    private void SaveCodexProgress(Dictionary<string, CodexProgressItem> map)
    {
        string path = CodexProgressFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(map, JsonFile.Options));
        File.Move(tmp, path, overwrite: true);
    }

    private void CodexLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        lock (_codexLock)
        {
            _codexLogs.Add(line);
            if (_codexLogs.Count > 200) _codexLogs.RemoveRange(0, _codexLogs.Count - 200);
        }
    }

    private CodexStateDto CodexState()
    {
        lock (_codexLock)
        {
            var catalog = LoadCodexCatalog();
            var progress = LoadCodexProgress();
            var list = new List<CodexEntryDto>(catalog.Count);
            foreach (var item in catalog)
            {
                progress.TryGetValue(item.Id, out var p);
                bool owned = p?.Owned ?? false;
                int count = Math.Clamp(p?.SkillCount ?? 0, 0, CodexSkillGoalMax);
                int goal = p?.SkillGoal is > 0 ? p.SkillGoal : CodexSkillGoalMax;
                bool isVariant = item.IsVariant || IsVariantId(item.Id);
                int starRem = isVariant
                    ? (owned ? 0 : Math.Clamp(p?.StarBondRemaining ?? 1, 0, 1))
                    : Math.Clamp(p?.StarBondRemaining ?? CodexStarBondMax, 0, CodexStarBondMax);
                list.Add(new CodexEntryDto(item.Id, item.Name, item.Image, isVariant,
                    item.Element, item.Race, item.Stage, owned, count, goal, count >= goal,
                    starRem, starRem > 0));
            }
            bool scanning = CodexActive && !_codexFarming;
            bool farming = CodexActive && _codexFarming;
            return new CodexStateDto(list, scanning, farming, [.. _codexLogs]);
        }
    }

    private CodexStateDto CodexSetSkill(string id, int skillCount, bool owned, int? starBondRemaining = null)
    {
        if (string.IsNullOrWhiteSpace(id)) throw new DataError("error.json");
        lock (_codexLock)
        {
            if (CodexActive) throw new DataError("settings.running");
            var progress = LoadCodexProgress();
            string key = NormalizeCodexId(id);
            if (!LoadCodexCatalog().Any(item => item.Id == key)) throw new DataError("error.json");
            progress.TryGetValue(key, out var existing);
            int clamped = Math.Clamp(skillCount, 0, CodexSkillGoalMax);
            bool isVariant = IsVariantId(key);
            bool isOwned = owned || clamped > 0 || (starBondRemaining.HasValue && starBondRemaining.Value < CodexStarBondMax);
            int starRem = isVariant && isOwned
                ? 0
                : Math.Clamp(starBondRemaining ?? existing?.StarBondRemaining ?? CodexStarBondMax, 0, CodexStarBondMax);
            progress[key] = new CodexProgressItem(isOwned, clamped, CodexSkillGoalMax, starRem);
            SaveCodexProgress(progress);
        }
        return CodexState();
    }

    private DeviceOptions ResolveCodexDevice(DeviceOptions current)
    {
        var wins = GameDevice.Windows();
        if (current.WindowId != 0 && wins.Any(w => w.WindowId == current.WindowId))
            return current;
        if (!string.IsNullOrWhiteSpace(current.ProcessName))
        {
            var byProc = wins.FirstOrDefault(w => string.Equals(w.ProcessName, current.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (byProc != null) return current with { WindowId = byProc.WindowId, ProcessName = byProc.ProcessName };
        }
        var found = wins.FirstOrDefault(w =>
            w.ProcessName.Contains("AzurPromilia", StringComparison.OrdinalIgnoreCase)
            || w.Title.Contains("AzurPromilia", StringComparison.OrdinalIgnoreCase));
        if (found != null)
            return current with { WindowId = found.WindowId, ProcessName = found.ProcessName };
        return current;
    }

    private bool CodexActive => !_codexTask.IsCompleted;

    private CodexStateDto StartCodex(bool farm, int intent)
    {
        lock (_control)
        {
            if (_closed || intent != _intent) throw new DataError("error.cancelled");
            if (_interactive) throw new DataError("session.hideFirst");
            if (CodexActive || _installingOcr || _engine.Active || !_engine.WhenStopped().IsCompleted)
                throw new DataError("settings.running");
            var dev = _settings.Device;
            if (_cloud is null)
            {
                dev = ResolveCodexDevice(dev);
                if (dev.WindowId == 0 && string.IsNullOrWhiteSpace(dev.ProcessName)) throw new DataError("shot.missing");
                _device.Configure(dev);
            }
            _deviceBound = true;
            _device.FocusWindow();
            lock (_codexLock)
            {
                _codexLogs.Clear();
                _codexStop?.Dispose();
                _codexStop = new();
                var token = _codexStop.Token;
                _codexFarming = farm;
                _codexTask = Task.Run(() => farm ? RunCodexFarmAsync(dev, token) : RunCodexScanAsync(dev, token));
            }
        }
        return CodexState();
    }

    private CodexStateDto StopCodex(bool farm)
    {
        lock (_control) if (_codexFarming == farm) _codexStop?.Cancel();
        return CodexState();
    }

    private async Task<bool> WaitForCaptureAndForegroundAsync(DeviceOptions dev, CancellationToken cancel)
    {
        long deadline = Environment.TickCount64 + 6000;
        while (Environment.TickCount64 < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            var st = _device.Status;
            bool fg = st.Foreground || _device.FocusWindow();
            if (fg && st.CaptureId > 0)
            {
                await Task.Delay(200, cancel).ConfigureAwait(false);
                return true;
            }
            await Task.Delay(200, cancel).ConfigureAwait(false);
        }
        return false;
    }

    private Frame GrabCodexFrame(DeviceOptions dev, CancellationToken cancel) =>
        _device.Acquire() ?? _device.CaptureOnce(dev, cancel);

    private bool SendCodexAction(long runId, InputAction action)
    {
        long cid = _device.Status.CaptureId;
        if (cid == 0)
        {
            CodexLog(Program.Text("codex.message3"));
            return false;
        }
        long beforeErrors = _device.Status.InputErrors;
        _device.Send(runId, action with { CaptureId = cid });
        if (_device.Status.InputErrors > beforeErrors)
            CodexLog(Program.Text("codex.message4"));
        return true;
    }

    private bool SendCodexTap(long runId, string key, int durationMs = 60) =>
        SendCodexAction(runId, new InputAction(InputKind.Tap, key, durationMs));

    private bool SendCodexClick(long runId, Pixel at) =>
        SendCodexAction(runId, new InputAction(InputKind.Click, From: at));

    private async Task<T?> PollScreenAsync<T>(
        DeviceOptions dev,
        Func<Frame, CancellationToken, Task<T?>> checkAsync,
        int timeoutMs,
        int intervalMs,
        CancellationToken cancel) where T : struct
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            cancel.ThrowIfCancellationRequested();
            using var frame = GrabCodexFrame(dev, cancel);
            var hit = await checkAsync(frame, cancel).ConfigureAwait(false);
            if (hit.HasValue) return hit;
            await Task.Delay(intervalMs, cancel).ConfigureAwait(false);
        }
        return null;
    }

    private static ReadText CodexReader(GameVision vision, string locale)
    {
        if (locale != "zh-TW") return vision.ReadHudText;
        return async (frame, area, language, token) =>
        {
            var hits = await vision.ReadHudText(frame, area, language, token).ConfigureAwait(false);
            return hits.Select(hit => hit with { Text = ChineseText.Simplify(hit.Text) }).ToArray();
        };
    }

    private static string CompactText(string s) => Regex.Replace(s, @"\s+", "");

    private async Task WaitForGridStillAsync(DeviceOptions dev, CancellationToken cancel, int timeoutMs = 2500)
    {
        // Wait until card slide-in / fade-in animation finishes (two consecutive frames with card-area diff < 1.2).
        await Task.Delay(250, cancel).ConfigureAwait(false);
        Mat? prev = null;
        try
        {
            int stableCount = 0;
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                cancel.ThrowIfCancellationRequested();
                using var frame = GrabCodexFrame(dev, cancel);
                using var bgr = FrameToBgr(frame);
                var cur = CropCardsThumb(bgr);
                if (prev != null)
                {
                    using var diff = new Mat();
                    Cv2.Absdiff(cur, prev, diff);
                    var m = Cv2.Mean(diff);
                    double avg = (m.Val0 + m.Val1 + m.Val2) / 3.0;
                    if (avg < 1.2)
                    {
                        stableCount++;
                        if (stableCount >= 2)
                        {
                            cur.Dispose();
                            return;
                        }
                    }
                    else
                    {
                        stableCount = 0;
                    }
                    prev.Dispose();
                }
                prev = cur;
                await Task.Delay(200, cancel).ConfigureAwait(false);
            }
        }
        finally
        {
            prev?.Dispose();
        }
    }

    private async Task<bool> WaitForCodexGridAsync(DeviceOptions dev, Mat? headerTpl, ReadText ocr, string locale, int timeoutMs, CancellationToken cancel)
    {
        var ok = await PollScreenAsync<bool>(
            dev,
            async (f, ct) => await IsCodexGridPageAsync(f, headerTpl, ocr, locale, ct).ConfigureAwait(false) ? true : null,
            timeoutMs,
            250,
            cancel).ConfigureAwait(false);
        return ok == true;
    }

    private static async Task<Pixel?> FindStarCodexButtonAsync(Frame frame, Mat? starTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        // 1. Primary: match uploaded 星临图志 icon template (fast & independent of OCR font quirks)
        if (starTpl != null && !starTpl.Empty())
        {
            using var bgr = FrameToBgr(frame);
            var hit = MatchTemplateMultiScale(bgr, starTpl, 0.72);
            if (hit.HasValue)
                return new Pixel(hit.Value.X, hit.Value.Y);
        }

        // 2. Fallback: ONNX/Windows OCR on the bottom menu bar (strip CJK spaces)
        int y0 = (int)(frame.Height * 0.80);
        var hits = await ocr(frame, new PixelRect(0, y0, frame.Width, frame.Height - y0), locale, cancel).ConfigureAwait(false);
        foreach (var hit in hits)
        {
            string txt = CompactText(hit.Text);
            if (txt.Contains(Program.Text("codex.term5"), StringComparison.Ordinal) || txt.Contains(Program.Text("codex.term6"), StringComparison.Ordinal))
                return hit.Bounds.Center;
        }
        return null;
    }

    private async Task RunCodexScanAsync(DeviceOptions dev, CancellationToken cancel)
    {
        long runId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool claimed = false;
        try
        {
            string locale = string.IsNullOrWhiteSpace(_settings.GameLocale) ? "zh-CN" : _settings.GameLocale;
            string engine = string.IsNullOrWhiteSpace(_settings.OcrEngine) ? "onnx" : _settings.OcrEngine;
            cancel.ThrowIfCancellationRequested();
            _device.Claim(runId);
            claimed = true;
            using var release = cancel.Register(() => _device.Revoke(runId));
            cancel.ThrowIfCancellationRequested();

            CodexLog(string.Format(Program.Text("codex.message7"), engine));
            if (!await WaitForCaptureAndForegroundAsync(dev, cancel).ConfigureAwait(false))
            {
                var st = _device.Status;
                CodexLog(string.Format(Program.Text("codex.message8"), st.Foreground, st.CaptureId));
                return;
            }
            var readySt = _device.Status;
            CodexLog(string.Format(Program.Text("codex.message9"), readySt.Width, readySt.Height, readySt.CaptureId));

            using var vision = new GameVision(Path.Combine(BundledGameContent, "visual"), locale,
                GameDevice.ReadTextAsync, _library.ModelsPath, ocrEngine: engine);
            var ocr = CodexReader(vision, locale);

            using var starTpl = LoadTemplateMat(Path.Combine(CodexContentDir, "templates", "star_codex_btn.png"));
            using var headerTpl = LoadTemplateMat(Path.Combine(CodexContentDir, "templates", "codex_header.png"));
            using var backTpl = LoadTemplateMat(Path.Combine(CodexContentDir, "templates", "back_btn.png"));
            using var nextTpl = LoadTemplateMat(Path.Combine(CodexContentDir, "templates", "next_page_btn.png"));

            if (!await EnterCodexGridAsync(runId, dev, starTpl, headerTpl, ocr, locale, cancel).ConfigureAwait(false))
                return;

            int scanned = 0;
            var scannedIdsThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Mat? prevPageCardsThumb = null;
            try
            {
            for (int page = 1; page <= 15 && !cancel.IsCancellationRequested; page++)
            {
                if (!await WaitForCodexGridAsync(dev, headerTpl, ocr, locale, 3000, cancel).ConfigureAwait(false))
                {
                    CodexLog(Program.Text("codex.message10"));
                    break;
                }

                // Wait until card fade-in / page-turn slide animation completely stops before reading slots!
                await WaitForGridStillAsync(dev, cancel).ConfigureAwait(false);

                using var gridFrame = GrabCodexFrame(dev, cancel);
                using var gridBgr = FrameToBgr(gridFrame);
                using var pageCardsThumb = CropCardsThumb(gridBgr);

                if (prevPageCardsThumb != null)
                {
                    using var sameDiff = new Mat();
                    Cv2.Absdiff(pageCardsThumb, prevPageCardsThumb, sameDiff);
                    var sm = Cv2.Mean(sameDiff);
                    double sameAvg = (sm.Val0 + sm.Val1 + sm.Val2) / 3.0;
                    if (sameAvg < 4.0)
                    {
                        CodexLog(Program.Text("codex.message11"));
                        break;
                    }
                }
                prevPageCardsThumb?.Dispose();
                prevPageCardsThumb = pageCardsThumb.Clone();

                var slots = DetectOwnedCodexSlots(gridBgr);
                if (slots.Count == 0)
                {
                    await Task.Delay(600, cancel).ConfigureAwait(false);
                    using var retryFrame = GrabCodexFrame(dev, cancel);
                    using var retryBgr = FrameToBgr(retryFrame);
                    slots = DetectOwnedCodexSlots(retryBgr);
                }

                CodexLog(string.Format(Program.Text("codex.message12"), page, slots.Count));
                int pageNewScanned = 0;

                foreach (var (_, _, cx, cy, isGold) in slots)
                {
                    cancel.ThrowIfCancellationRequested();

                    // Read "NO.x" label from the card's top-left on 图二 as a fallback ID only (never skip based on it!)
                    string? slotId = await ReadSlotIdFromGridAsync(gridFrame, cx, cy, ocr, locale, cancel).ConfigureAwait(false);

                    // Step A: Click Kibo card and WAIT until detail page (图三) is confirmed.
                    (string? Id, string Name, int? Count, int StarBondRemaining, string Note, string RawText)? detail = null;
                    string lastDiag = "";
                    for (int attempt = 1; attempt <= 2 && !detail.HasValue; attempt++)
                    {
                        SendCodexClick(runId, new Pixel(cx, cy));
                        detail = await PollScreenAsync<(string? Id, string Name, int? Count, int StarBondRemaining, string Note, string RawText)>(
                            dev,
                            async (f, ct) =>
                            {
                                var parsed = await ParseCodexDetailAsync(f, ocr, locale, ct).ConfigureAwait(false);
                                lastDiag = parsed.Note;
                                return parsed.Count.HasValue ? parsed : null;
                            },
                            timeoutMs: 3500,
                            intervalMs: 280,
                            cancel).ConfigureAwait(false);
                    }

                    if (!detail.HasValue)
                    {
                        CodexLog(string.Format(Program.Text("codex.message13"), cx, cy, lastDiag));
                        if (!await WaitForCodexGridAsync(dev, headerTpl, ocr, locale, 1200, cancel).ConfigureAwait(false))
                            await ReturnToGridConfirmedAsync(runId, dev, headerTpl, ocr, locale, backTpl, cancel).ConfigureAwait(false);
                        continue;
                    }

                    var (rawKid, kname, count, starRem, note, rawText) = detail.Value;
                    string? kid = ResolveCodexId(rawKid, slotId, kname, rawText);
                    if (string.IsNullOrEmpty(kname) && kid != null)
                        kname = FindCodexNameById(kid);

                    if (kid != null && count.HasValue)
                    {
                        if (scannedIdsThisRun.Add(kid))
                        {
                            // Gold card badge guarantees all ecology/skill missions are 50/50 complete;
                            // Star Bond is still taken from the detail page's Star Bond banner.
                            int val = isGold ? CodexSkillGoalMax : Math.Clamp(count.Value, 0, CodexSkillGoalMax);
                            bool isVariant = IsVariantId(kid);
                            int rem = isVariant ? 0 : Math.Clamp(starRem, 0, CodexStarBondMax);
                            lock (_codexLock)
                            {
                                var prog = LoadCodexProgress();
                                prog[kid] = new CodexProgressItem(true, val, CodexSkillGoalMax, rem);
                                SaveCodexProgress(prog);
                            }
                            scanned++;
                            pageNewScanned++;
                            string tag = val >= CodexSkillGoalMax ? Program.Text("codex.term14") : Program.Text("codex.term15");
                            string starTag = rem == 0 ? Program.Text("codex.term16") : string.Format(Program.Text("codex.message17"), rem);
                            string detailNote = isGold ? Program.Text("codex.term18") : note;
                            CodexLog(string.Format(Program.Text("codex.message19"), tag, kid, kname, val, CodexSkillGoalMax, detailNote, starTag));
                        }
                    }
                    else
                    {
                        string snippet = rawText.Length > 48 ? rawText[..48] : rawText;
                        CodexLog(string.Format(Program.Text("codex.message20"), note, rawKid ?? "-", slotId ?? "-", kname, snippet));
                    }

                    // Step B: Return to 图二 and WAIT until 图二 is visually confirmed before clicking next Kibo!
                    if (!await ReturnToGridConfirmedAsync(runId, dev, headerTpl, ocr, locale, backTpl, cancel).ConfigureAwait(false))
                    {
                        CodexLog(Program.Text("codex.message21"));
                        return;
                    }
                }

                if (pageNewScanned == 0)
                {
                    CodexLog(string.Format(Program.Text("codex.message22"), page));
                    break;
                }

                // Step C: Turn to next page (图六 — strictly in right-middle strip x: 91%..100%, y: 38%..62%)
                using var afterFrame = GrabCodexFrame(dev, cancel);
                using var afterBgr = FrameToBgr(afterFrame);
                int rw = afterBgr.Cols, rh = afterBgr.Rows;
                int rx = (int)(rw * 0.91), ry = (int)(rh * 0.38);
                using var rightStrip = new Mat(afterBgr, new Rect(rx, ry, rw - rx, (int)(rh * 0.24)));
                var nextHit = MatchTemplateMultiScale(rightStrip, nextTpl, 0.65);
                Pixel nextPos = nextHit.HasValue
                    ? new Pixel(rx + nextHit.Value.X, ry + nextHit.Value.Y)
                    : new Pixel((int)(rw * 0.964), (int)(rh * 0.505));

                CodexLog(string.Format(Program.Text("codex.message23"), page, pageNewScanned, nextPos.X, nextPos.Y));
                bool turned = false;
                for (int attempt = 1; attempt <= 2 && !turned; attempt++)
                {
                    SendCodexClick(runId, nextPos);
                    await Task.Delay(550, cancel).ConfigureAwait(false);
                    var changed = await PollScreenAsync<bool>(
                        dev,
                        async (f, ct) =>
                        {
                            if (!await IsCodexGridPageAsync(f, headerTpl, ocr, locale, ct).ConfigureAwait(false))
                                return null;
                            using var bgr = FrameToBgr(f);
                            using var curThumb = CropCardsThumb(bgr);
                            using var diffMat = new Mat();
                            Cv2.Absdiff(curThumb, pageCardsThumb, diffMat);
                            var mean = Cv2.Mean(diffMat);
                            double avgDiff = (mean.Val0 + mean.Val1 + mean.Val2) / 3.0;
                            return avgDiff >= 10.0 ? true : null;
                        },
                        timeoutMs: 3200,
                        intervalMs: 300,
                        cancel).ConfigureAwait(false);
                    turned = changed == true;
                }
                if (!turned)
                {
                    CodexLog(Program.Text("codex.message24"));
                    break;
                }
            }
            }
            finally
            {
                prevPageCardsThumb?.Dispose();
            }

            var finalState = CodexState();
            int reached = finalState.Entries.Count(e => e.Reached);
            int unreached = finalState.Entries.Count - reached;
            int needStar = finalState.Entries.Count(e => e.NeedsStarBond);
            CodexLog(string.Format(Program.Text("codex.message25"), scanned, reached, unreached, needStar));
        }
        catch (OperationCanceledException)
        {
            CodexLog(Program.Text("codex.message26"));
        }
        catch (Exception ex)
        {
            CodexLog(string.Format(Program.Text("codex.message27"), ex.Message));
        }
        finally
        {
            if (claimed) _device.Revoke(runId);
        }
    }

    private async Task<bool> ReturnToGridConfirmedAsync(
        long runId, DeviceOptions dev, Mat? headerTpl, ReadText ocr, string locale, Mat? backTpl, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using (var frame = GrabCodexFrame(dev, cancel))
            {
                if (await IsCodexGridPageAsync(frame, headerTpl, ocr, locale, cancel).ConfigureAwait(false))
                    return true;
                if (attempt == 1)
                {
                    using var bgr = FrameToBgr(frame);
                    int bx = (int)(bgr.Cols * 0.90), bh = (int)(bgr.Rows * 0.15);
                    using var topRight = new Mat(bgr, new Rect(bx, 0, bgr.Cols - bx, bh));
                    var backHit = MatchTemplateMultiScale(topRight, backTpl, 0.72);
                    if (backHit.HasValue)
                        SendCodexClick(runId, new Pixel(bx + backHit.Value.X, backHit.Value.Y));
                    else
                        SendCodexTap(runId, "Escape", 60);
                }
                else
                {
                    SendCodexTap(runId, "Escape", 60);
                }
            }
            await Task.Delay(220, cancel).ConfigureAwait(false);
            if (await WaitForCodexGridAsync(dev, headerTpl, ocr, locale, 3000, cancel).ConfigureAwait(false))
                return true;
        }
        return false;
    }

    private async Task<bool> EnterCodexGridAsync(
        long runId, DeviceOptions dev, Mat? starTpl, Mat? headerTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        Pixel? starBtn = null;
        using (var initial = GrabCodexFrame(dev, cancel))
        {
            if (await IsCodexGridPageAsync(initial, headerTpl, ocr, locale, cancel).ConfigureAwait(false))
            {
                CodexLog(Program.Text("codex.message28"));
                return true;
            }
            starBtn = await FindStarCodexButtonAsync(initial, starTpl, ocr, locale, cancel).ConfigureAwait(false);
        }

        for (int attempt = 1; attempt <= 3 && !starBtn.HasValue; attempt++)
        {
            CodexLog(string.Format(Program.Text("codex.message29"), attempt));
            SendCodexTap(runId, "Escape", 70);
            starBtn = await PollScreenAsync<Pixel>(
                dev,
                async (f, ct) =>
                {
                    if (await IsCodexGridPageAsync(f, headerTpl, ocr, locale, ct).ConfigureAwait(false))
                        return new Pixel(-1, -1);
                    return await FindStarCodexButtonAsync(f, starTpl, ocr, locale, ct).ConfigureAwait(false);
                },
                timeoutMs: 3500,
                intervalMs: 250,
                cancel).ConfigureAwait(false);
        }

        if (!starBtn.HasValue)
        {
            CodexLog(Program.Text("codex.message30"));
            return false;
        }
        if (starBtn.Value.X < 0)
        {
            CodexLog(Program.Text("codex.message31"));
            return true;
        }

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            CodexLog(string.Format(Program.Text("codex.message32"), starBtn.Value.X, starBtn.Value.Y));
            SendCodexClick(runId, starBtn.Value);
            if (await WaitForCodexGridAsync(dev, headerTpl, ocr, locale, 4500, cancel).ConfigureAwait(false))
            {
                CodexLog(Program.Text("codex.message33"));
                return true;
            }
        }

        CodexLog(Program.Text("codex.message34"));
        return false;
    }
}
