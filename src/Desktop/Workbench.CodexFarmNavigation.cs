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
    private async Task<int> EnsureCommissionOrBeyondAsync(
        long runId, DeviceOptions dev, Mat? starTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 10; attempt++)
        {
            cancel.ThrowIfCancellationRequested();
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;

            // Already on Stage Prep screen (开始挑战 / 预设编队)?
            if (await IsStagePrepScreenAsync(frame, ocr, locale, cancel).ConfigureAwait(false))
            {
                CodexLog(Program.Text("codex.message91"));
                return 12;
            }

            // Check top-left title first (fast-forward if already inside 委托 / 日渡尘影 / 塑流圆影)
            var tlHits = await ocr(frame, new PixelRect(0, 0, (int)(w * 0.28), (int)(h * 0.24)), locale, cancel).ConfigureAwait(false);
            string tlText = string.Concat(tlHits.Select(t => CompactText(t.Text)));
            if (tlText.Contains(Program.Text("codex.term92"), StringComparison.Ordinal))
                return 10;
            if (tlText.Contains(Program.Text("codex.term93"), StringComparison.Ordinal) || tlText.Contains(Program.Text("codex.term94"), StringComparison.Ordinal))
                return 4;
            if (tlText.Contains(Program.Text("codex.term95"), StringComparison.Ordinal))
            {
                CodexLog(Program.Text("codex.message96"));
                return 2;
            }

            // Check if currently on ESC 时停画面 (bottom-right has 委托 / 商城 / 星临图志)
            var brRect = new PixelRect((int)(w * 0.52), (int)(h * 0.65), (int)(w * 0.48), (int)(h * 0.35));
            var brHits = await ocr(frame, brRect, locale, cancel).ConfigureAwait(false);
            var commHit = brHits.FirstOrDefault(t => CompactText(t.Text).Contains(Program.Text("codex.term95"), StringComparison.Ordinal));
            bool onPause = commHit != null
                || brHits.Any(t =>
                {
                    string s = CompactText(t.Text);
                    return s.Contains(Program.Text("codex.term97"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term98"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term5"), StringComparison.Ordinal);
                });

            if (!onPause && starTpl != null)
            {
                using var bgr = FrameToBgr(frame);
                onPause = MatchTemplateMultiScale(bgr, starTpl, 0.65).HasValue;
            }

            if (onPause)
            {
                await WaitForScreenStableAsync(dev, cancel, 0.55, 0.70, 0.44, 0.28, minDelayMs: 350, maxWaitMs: 2000).ConfigureAwait(false);
                Pixel clickPos = commHit != null
                    ? new Pixel(commHit.Bounds.Center.X, commHit.Bounds.Center.Y)
                    : new Pixel((int)(w * 0.85), (int)(h * 0.89));
                CodexLog(string.Format(Program.Text("codex.message99"), clickPos.X, clickPos.Y));
                SendCodexClick(runId, clickPos);

                bool entered = await PollScreenAsync<bool>(
                    dev,
                    async (f, ct) =>
                    {
                        var h1 = await ocr(f, new PixelRect(0, 0, (int)(f.Width * 0.22), (int)(f.Height * 0.14)), locale, ct).ConfigureAwait(false);
                        if (h1.Any(x => CompactText(x.Text).Contains(Program.Text("codex.term95"), StringComparison.Ordinal))) return true;
                        var h2 = await ocr(f, new PixelRect((int)(f.Width * 0.30), (int)(f.Height * 0.88), (int)(f.Width * 0.42), (int)(f.Height * 0.12)), locale, ct).ConfigureAwait(false);
                        if (h2.Any(x => { string s = CompactText(x.Text); return s.Contains(Program.Text("codex.term100"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term101"), StringComparison.Ordinal); }))
                            return true;
                        return null;
                    },
                    timeoutMs: 8000,
                    intervalMs: 350,
                    cancel).ConfigureAwait(false) == true;

                if (entered)
                {
                    await WaitForScreenStableAsync(dev, cancel, minDelayMs: 650, maxWaitMs: 3000).ConfigureAwait(false);
                    CodexLog(Program.Text("codex.message102"));
                    return 2;
                }
                continue;
            }

            CodexLog(string.Format(Program.Text("codex.message103"), attempt));
            SendCodexTap(runId, "Escape");
            await Task.Delay(1200, cancel).ConfigureAwait(false);
        }
        return -1;
    }

    private static bool IsGuildTabSelected(Frame frame)
    {
        using var bgr = FrameToBgr(frame);
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        int h = gray.Rows, w = gray.Cols;
        int y1 = Math.Clamp((int)(h * 0.94), 0, h - 1);
        int y2 = Math.Clamp((int)(h * 0.985), y1 + 1, h);

        int lx1 = Math.Clamp((int)(w * 0.355), 0, w - 1);
        int lx2 = Math.Clamp((int)(w * 0.460), lx1 + 1, w);
        int rx1 = Math.Clamp((int)(w * 0.525), 0, w - 1);
        int rx2 = Math.Clamp((int)(w * 0.630), rx1 + 1, w);

        using var leftPatch = new Mat(gray, new Rect(lx1, y1, lx2 - lx1, y2 - y1));
        using var rightPatch = new Mat(gray, new Rect(rx1, y1, rx2 - rx1, y2 - y1));
        using var leftDarkMask = new Mat();
        using var leftBrightMask = new Mat();
        using var rightDarkMask = new Mat();
        Cv2.InRange(leftPatch, new Scalar(0), new Scalar(85), leftDarkMask);
        Cv2.InRange(leftPatch, new Scalar(200), new Scalar(255), leftBrightMask);
        Cv2.InRange(rightPatch, new Scalar(0), new Scalar(85), rightDarkMask);

        double leftArea = leftPatch.Rows * leftPatch.Cols;
        double rightArea = rightPatch.Rows * rightPatch.Cols;
        double leftDark = Cv2.CountNonZero(leftDarkMask) / leftArea;
        double leftBright = Cv2.CountNonZero(leftBrightMask) / leftArea;
        double rightDark = Cv2.CountNonZero(rightDarkMask) / rightArea;
        // Bottom cream bar must be fully visible (leftBright >= 0.55) AND 星协集会 dark pill active (rightDark >= 0.40)
        return leftBright >= 0.55 && leftDark <= 0.15 && rightDark >= 0.40;
    }

    private async Task<bool> EnsureGuildTabAsync(
        long runId, DeviceOptions dev, Mat? guildTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;

            if (IsGuildTabSelected(frame))
            {
                CodexLog(Program.Text("codex.message104"));
                return true;
            }

            // Locate 星协集会 in bottom bar
            Pixel? target = null;
            var botRect = new PixelRect((int)(w * 0.42), (int)(h * 0.88), (int)(w * 0.30), (int)(h * 0.12));
            var botHits = await ocr(frame, botRect, locale, cancel).ConfigureAwait(false);
            var hit = botHits.FirstOrDefault(t =>
            {
                string s = CompactText(t.Text);
                return s.Contains(Program.Text("codex.term105"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term106"), StringComparison.Ordinal);
            });
            if (hit != null)
                target = new Pixel(hit.Bounds.Center.X, hit.Bounds.Center.Y);
            else if (guildTpl != null)
            {
                using var bgr = FrameToBgr(frame);
                int rx = (int)(w * 0.42), ry = (int)(h * 0.88);
                using var roi = new Mat(bgr, new Rect(rx, ry, Math.Min(w - rx, (int)(w * 0.30)), h - ry));
                var m = MatchTemplateMultiScale(roi, guildTpl, 0.60);
                if (m.HasValue) target = new Pixel(rx + m.Value.X, ry + m.Value.Y);
            }
            target ??= new Pixel((int)(w * 0.572), (int)(h * 0.960));

            CodexLog(string.Format(Program.Text("codex.message107"), target.Value.X, target.Value.Y));
            SendCodexClick(runId, target.Value);

            bool ok = await PollScreenAsync<bool>(
                dev,
                (f, _) => Task.FromResult<bool?>(IsGuildTabSelected(f) ? true : null),
                timeoutMs: 6000,
                intervalMs: 250,
                cancel).ConfigureAwait(false) == true;

            if (ok)
            {
                await WaitForScreenStableAsync(dev, cancel, 0.55, 0.18, 0.42, 0.68, minDelayMs: 500, maxWaitMs: 2500).ConfigureAwait(false);
                CodexLog(Program.Text("codex.message108"));
                return true;
            }
        }
        return false;
    }

    /// <summary>Returns 10 if directly on 塑流圆影, 4 if on 汐变圆影/日渡尘影, -1 on failure.</summary>
    private async Task<int> EnterRiduDustAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;

            var cardRect = new PixelRect((int)(w * 0.68), (int)(h * 0.38), (int)(w * 0.30), (int)(h * 0.45));
            var hits = await ocr(frame, cardRect, locale, cancel).ConfigureAwait(false);
            var hit = hits.FirstOrDefault(t =>
            {
                string s = CompactText(t.Text);
                return s.Contains(Program.Text("codex.term94"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term109"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term93"), StringComparison.Ordinal);
            });
            Pixel target = hit != null
                ? new Pixel(hit.Bounds.Center.X, Math.Min((int)(h * 0.72), hit.Bounds.Center.Y + (int)(h * 0.06)))
                : new Pixel((int)(w * 0.83), (int)(h * 0.60));

            CodexLog(string.Format(Program.Text("codex.message110"), target.X, target.Y));
            SendCodexClick(runId, target);

            int? entered = await PollScreenAsync<int>(
                dev,
                async (f, ct) =>
                {
                    var tl = await ocr(f, new PixelRect(0, 0, (int)(f.Width * 0.28), (int)(f.Height * 0.24)), locale, ct).ConfigureAwait(false);
                    string s = string.Concat(tl.Select(x => CompactText(x.Text)));
                    if (s.Contains(Program.Text("codex.term92"), StringComparison.Ordinal)) return 10;
                    if (s.Contains(Program.Text("codex.term93"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term94"), StringComparison.Ordinal)) return 4;
                    return null;
                },
                timeoutMs: 10000,
                intervalMs: 350,
                cancel).ConfigureAwait(false);

            if (entered.HasValue)
            {
                await WaitForScreenStableAsync(dev, cancel, minDelayMs: 650, maxWaitMs: 3500).ConfigureAwait(false);
                CodexLog(entered.Value == 10 ? Program.Text("codex.message111") : Program.Text("codex.message112"));
                return entered.Value;
            }
        }
        return -1;
    }

    private async Task<Pixel?> ReturnToModeSelectAsync(
        long runId, DeviceOptions dev, Mat? backTpl, Mat? suliuTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;

            // Find top-right return arrow (图七)
            Pixel backPos = new((int)(w * 0.972), (int)(h * 0.042));
            if (backTpl != null)
            {
                using var bgr = FrameToBgr(frame);
                int rx = (int)(w * 0.90), ry = 0;
                using var roi = new Mat(bgr, new Rect(rx, ry, w - rx, (int)(h * 0.14)));
                var m = MatchTemplateMultiScale(roi, backTpl, 0.58);
                if (m.HasValue)
                    backPos = new Pixel(rx + m.Value.X, ry + m.Value.Y);
            }

            CodexLog(string.Format(Program.Text("codex.message113"), backPos.X, backPos.Y));
            SendCodexClick(runId, backPos);

            var found = await PollScreenAsync<Pixel>(
                dev,
                async (f, ct) => await FindSuliuEntryAsync(f, suliuTpl, ocr, locale, ct).ConfigureAwait(false),
                timeoutMs: 9000,
                intervalMs: 350,
                cancel).ConfigureAwait(false);

            if (found.HasValue)
            {
                // Wait for the floating chapter tablets to finish their slide-in animation before clicking
                await WaitForScreenStableAsync(dev, cancel, 0.02, 0.35, 0.42, 0.50, minDelayMs: 900, maxWaitMs: 3500, diffThreshold: 2.2).ConfigureAwait(false);
                CodexLog(string.Format(Program.Text("codex.message114"), found.Value.X, found.Value.Y));
                return found.Value;
            }
        }
        return null;
    }

    private static async Task<Pixel?> FindSuliuEntryAsync(
        Frame frame, Mat? suliuTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        // Stage-list screens (汐变圆影 / 塑流圆影) always have "奖励馈赠" at bottom-right; mode-select screen does NOT.
        var br = await ocr(frame, new PixelRect((int)(w * 0.60), (int)(h * 0.80), (int)(w * 0.38), (int)(h * 0.20)), locale, cancel).ConfigureAwait(false);
        string brText = string.Concat(br.Select(t => CompactText(t.Text)));
        if (brText.Contains(Program.Text("codex.term115"), StringComparison.Ordinal))
            return null;

        // 1. Check left region (x: 0..42%, y: 40..85%) where 塑流圆影 lives (works for both hovered & unhovered states)
        var leftHits = await ocr(frame, new PixelRect(0, (int)(h * 0.40), (int)(w * 0.42), (int)(h * 0.45)), locale, cancel).ConfigureAwait(false);
        if (leftHits.Any(t =>
        {
            string s = CompactText(t.Text);
            return s.Contains(Program.Text("codex.term92"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term116"), StringComparison.Ordinal);
        }))
            return new Pixel((int)(w * 0.19), (int)(h * 0.57));

        // 2. Confirm mode-selection screen via top-left "日渡尘影" (without 汐变/塑流) + bottom-right "兑换商店"
        if (brText.Contains(Program.Text("codex.term117"), StringComparison.Ordinal))
        {
            var tl = await ocr(frame, new PixelRect(0, 0, (int)(w * 0.28), (int)(h * 0.24)), locale, cancel).ConfigureAwait(false);
            string tlText = string.Concat(tl.Select(t => CompactText(t.Text)));
            if (tlText.Contains(Program.Text("codex.term94"), StringComparison.Ordinal)
                && !tlText.Contains(Program.Text("codex.term93"), StringComparison.Ordinal)
                && !tlText.Contains(Program.Text("codex.term92"), StringComparison.Ordinal))
                return new Pixel((int)(w * 0.19), (int)(h * 0.57));
        }

        // 3. Template fallback restricted strictly to the left half (never matches 恒渊圆影 / 汐变圆影)
        if (suliuTpl != null)
        {
            using var bgr = FrameToBgr(frame);
            int ry = (int)(h * 0.40);
            using var roi = new Mat(bgr, new Rect(0, ry, (int)(w * 0.42), (int)(h * 0.45)));
            if (MatchTemplateMultiScale(roi, suliuTpl, 0.58).HasValue)
                return new Pixel((int)(w * 0.19), (int)(h * 0.57));
        }

        return null;
    }

    private async Task<bool> EnterSuliuStageAsync(
        long runId, DeviceOptions dev, Pixel initialPos, Mat? suliuTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        Pixel pos = initialPos;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            CodexLog(string.Format(Program.Text("codex.message118"), pos.X, pos.Y));
            SendCodexClick(runId, pos);

            bool entered = await PollScreenAsync<bool>(
                dev,
                async (f, ct) =>
                {
                    int fw = f.Width, fh = f.Height;
                    var tl = await ocr(f, new PixelRect(0, 0, (int)(fw * 0.28), (int)(fh * 0.24)), locale, ct).ConfigureAwait(false);
                    string tlText = string.Concat(tl.Select(x => CompactText(x.Text)));
                    if (tlText.Contains(Program.Text("codex.term92"), StringComparison.Ordinal))
                    {
                        var br = await ocr(f, new PixelRect((int)(fw * 0.60), (int)(fh * 0.82), (int)(fw * 0.38), (int)(fh * 0.18)), locale, ct).ConfigureAwait(false);
                        if (br.Any(t => { string s = CompactText(t.Text); return s.Contains(Program.Text("codex.term115"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term117"), StringComparison.Ordinal); }))
                            return true;
                    }
                    return null;
                },
                timeoutMs: 18000,
                intervalMs: 450,
                cancel).ConfigureAwait(false) == true;

            if (entered)
            {
                await WaitForScreenStableAsync(dev, cancel, minDelayMs: 700, maxWaitMs: 3500).ConfigureAwait(false);
                return true;
            }

            // Re-locate in case the card position shifted slightly
            using var frame = GrabCodexFrame(dev, cancel);
            var retry = await FindSuliuEntryAsync(frame, suliuTpl, ocr, locale, cancel).ConfigureAwait(false);
            if (retry.HasValue) pos = retry.Value;
        }
        return false;
    }

    private static async Task<bool> IsStagePrepScreenAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var br = await ocr(frame, new PixelRect((int)(w * 0.52), (int)(h * 0.78), (int)(w * 0.40), (int)(h * 0.14)), locale, cancel).ConfigureAwait(false);
        string txt = string.Concat(br.Select(t => CompactText(t.Text)));
        return txt.Contains(Program.Text("codex.term119"), StringComparison.Ordinal) || txt.Contains(Program.Text("codex.term120"), StringComparison.Ordinal);
    }

    private static async Task<bool> IsSuliuStage1VisibleAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        // Leftmost card label ("塑流圆影I") sits at x: 12%..32%, y: 68%..78%;
        // Second card label ("塑流圆影II") sits at x: 32%..47%, y: 76%..86%.
        var leftLabel = await ocr(frame, new PixelRect((int)(w * 0.12), (int)(h * 0.68), (int)(w * 0.22), (int)(h * 0.12)), locale, cancel).ConfigureAwait(false);
        foreach (var hit in leftLabel)
        {
            string s = CompactText(hit.Text);
            if (System.Text.RegularExpressions.Regex.IsMatch(s, Program.Text("codex.message121")))
                return true;
        }
        var secondLabel = await ocr(frame, new PixelRect((int)(w * 0.31), (int)(h * 0.75), (int)(w * 0.18), (int)(h * 0.12)), locale, cancel).ConfigureAwait(false);
        foreach (var hit in secondLabel)
        {
            string s = CompactText(hit.Text);
            if (System.Text.RegularExpressions.Regex.IsMatch(s, Program.Text("codex.message122")))
                return true;
        }
        return false;
    }

    private async Task<bool> ScrollAndEnterSuliu1Async(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        bool foundStage1 = false;
        for (int swipe = 0; swipe < 5; swipe++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            if (await IsSuliuStage1VisibleAsync(frame, ocr, locale, cancel).ConfigureAwait(false))
            {
                foundStage1 = true;
                break;
            }
            int w = frame.Width, h = frame.Height;
            var from = new Pixel((int)(w * 0.16), (int)(h * 0.50));
            var to = new Pixel((int)(w * 0.86), (int)(h * 0.50));
            CodexLog(string.Format(Program.Text("codex.message123"), swipe + 1));
            SendCodexAction(runId, new InputAction(InputKind.Drag, DurationMs: 460, From: from, To: to));
            await WaitForScreenStableAsync(dev, cancel, 0.08, 0.25, 0.84, 0.58, minDelayMs: 650, maxWaitMs: 2500).ConfigureAwait(false);
        }

        if (!foundStage1)
        {
            using var finalCheck = GrabCodexFrame(dev, cancel);
            foundStage1 = await IsSuliuStage1VisibleAsync(finalCheck, ocr, locale, cancel).ConfigureAwait(false);
        }
        if (!foundStage1)
        {
            CodexLog(Program.Text("codex.message124"));
            return false;
        }

        // Click 【塑流圆影I】 card center (leftmost card: x ≈ 22%, y ≈ 50%)
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            var cardPos = new Pixel((int)(frame.Width * 0.22), (int)(frame.Height * 0.50));
            CodexLog(string.Format(Program.Text("codex.message125"), cardPos.X, cardPos.Y));
            SendCodexClick(runId, cardPos);

            bool inPrep = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => await IsStagePrepScreenAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 8000,
                intervalMs: 350,
                cancel).ConfigureAwait(false) == true;

            if (inPrep)
            {
                await WaitForScreenStableAsync(dev, cancel, minDelayMs: 650, maxWaitMs: 3000).ConfigureAwait(false);
                CodexLog(Program.Text("codex.message126"));
                return true;
            }
        }
        return false;
    }

    private static Pixel? FindClearTeamButton(Frame frame, Mat? clearTeamTpl)
    {
        using var bgr = FrameToBgr(frame);
        int h = bgr.Rows, w = bgr.Cols;
        int rx = Math.Clamp((int)(w * 0.50), 0, w - 1);
        int ry = Math.Clamp((int)(h * 0.79), 0, h - 1);
        int rw = Math.Clamp((int)(w * 0.07), 1, w - rx);
        int rh = Math.Clamp((int)(h * 0.10), 1, h - ry);
        using var roi = new Mat(bgr, new Rect(rx, ry, rw, rh));

        if (clearTeamTpl != null && !clearTeamTpl.Empty())
        {
            double bestScore = 0;
            Pixel? bestPos = null;
            foreach (double s in new[] { 0.35, 0.45, 0.55, 0.65, 0.75, 0.85, 0.95, 1.05, 1.15 })
            {
                int tw = Math.Max(10, (int)(clearTeamTpl.Cols * s));
                int th = Math.Max(10, (int)(clearTeamTpl.Rows * s));
                if (tw >= roi.Cols || th >= roi.Rows) continue;
                using var scaled = new Mat();
                Cv2.Resize(clearTeamTpl, scaled, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
                using var res = new Mat();
                Cv2.MatchTemplate(roi, scaled, res, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(res, out _, out double mv, out _, out OpenCvSharp.Point ml);
                if (mv > bestScore)
                {
                    bestScore = mv;
                    bestPos = new Pixel(rx + ml.X + tw / 2, ry + ml.Y + th / 2);
                }
            }
            if (bestScore >= 0.62 && bestPos.HasValue)
                return bestPos;
        }
        return null;
    }

    private async Task<bool> ClearTeamIfNeededAsync(
        long runId, DeviceOptions dev, Mat? clearTeamTpl, ReadText ocr, string locale, CancellationToken cancel)
    {
        using var checkFrame = GrabCodexFrame(dev, cancel);
        var btnPos = FindClearTeamButton(checkFrame, clearTeamTpl);
        if (!btnPos.HasValue)
        {
            CodexLog(Program.Text("codex.message127"));
            return true;
        }

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            CodexLog(string.Format(Program.Text("codex.message128"), btnPos.Value.X, btnPos.Value.Y));
            SendCodexClick(runId, btnPos.Value);

            var confirmPos = await PollScreenAsync<Pixel>(
                dev,
                async (f, ct) =>
                {
                    int fw = f.Width, fh = f.Height;
                    var dlgRect = new PixelRect((int)(fw * 0.34), (int)(fh * 0.45), (int)(fw * 0.42), (int)(fh * 0.25));
                    var hits = await ocr(f, dlgRect, locale, ct).ConfigureAwait(false);
                    var clearHit = hits.FirstOrDefault(t => CompactText(t.Text).Contains(Program.Text("codex.term129"), StringComparison.Ordinal));
                    if (clearHit != null)
                        return new Pixel(clearHit.Bounds.Center.X, clearHit.Bounds.Center.Y);
                    if (hits.Any(t => CompactText(t.Text).Contains(Program.Text("codex.term130"), StringComparison.Ordinal)))
                        return new Pixel((int)(fw * 0.648), (int)(fh * 0.625));
                    return null;
                },
                timeoutMs: 6000,
                intervalMs: 300,
                cancel).ConfigureAwait(false);

            if (!confirmPos.HasValue)
                continue;

            await WaitForScreenStableAsync(dev, cancel, 0.25, 0.38, 0.50, 0.30, minDelayMs: 400, maxWaitMs: 2000).ConfigureAwait(false);
            CodexLog(string.Format(Program.Text("codex.message131"), confirmPos.Value.X, confirmPos.Value.Y));
            SendCodexClick(runId, confirmPos.Value);

            bool cleared = await PollScreenAsync<bool>(
                dev,
                (f, _) => Task.FromResult<bool?>(!FindClearTeamButton(f, clearTeamTpl).HasValue ? true : null),
                timeoutMs: 6000,
                intervalMs: 300,
                cancel).ConfigureAwait(false) == true;

            if (cleared)
            {
                await WaitForScreenStableAsync(dev, cancel, minDelayMs: 450, maxWaitMs: 2000).ConfigureAwait(false);
                CodexLog(Program.Text("codex.term132"));
                return true;
            }
        }
        return false;
    }

    private static Mat ComputeGradientMagnitude(Mat bgr)
    {
        using var gray = new Mat();
        Cv2.CvtColor(bgr, gray, ColorConversionCodes.BGR2GRAY);
        using var gx = new Mat();
        using var gy = new Mat();
        Cv2.Sobel(gray, gx, MatType.CV_32F, 1, 0, ksize: 3);
        Cv2.Sobel(gray, gy, MatType.CV_32F, 0, 1, ksize: 3);
        using var mag = new Mat();
        Cv2.Magnitude(gx, gy, mag);
        var out8 = new Mat();
        mag.ConvertTo(out8, MatType.CV_8U);
        return out8;
    }

    private static (Pixel Pos, double Score)? FindCharacterInGrid(Frame frame, Mat? tpl, bool useContour, double threshold)
    {
        if (tpl == null || tpl.Empty()) return null;
        using var bgr = FrameToBgr(frame);
        int h = bgr.Rows, w = bgr.Cols;
        int rx = Math.Clamp((int)(w * 0.03), 0, w - 1);
        int ry = Math.Clamp((int)(h * 0.19), 0, h - 1);
        int rw = Math.Clamp((int)(w * 0.40), 1, w - rx);
        int rh = Math.Clamp((int)(h * 0.66), 1, h - ry);
        using var roiBgr = new Mat(bgr, new Rect(rx, ry, rw, rh));

        using var hay = useContour ? ComputeGradientMagnitude(roiBgr) : roiBgr.Clone();
        using var tBase = useContour ? ComputeGradientMagnitude(tpl) : tpl.Clone();

        double bestScore = 0;
        Pixel? bestPos = null;
        foreach (double s in new[] { 0.55, 0.65, 0.72, 0.78, 0.85, 0.92, 1.0, 1.1, 1.22 })
        {
            int tw = Math.Max(16, (int)(tBase.Cols * s));
            int th = Math.Max(16, (int)(tBase.Rows * s));
            if (tw >= hay.Cols || th >= hay.Rows) continue;
            using var scaled = new Mat();
            Cv2.Resize(tBase, scaled, new OpenCvSharp.Size(tw, th), 0, 0, InterpolationFlags.Area);
            using var res = new Mat();
            Cv2.MatchTemplate(hay, scaled, res, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(res, out _, out double mv, out _, out OpenCvSharp.Point ml);
            if (mv > bestScore)
            {
                bestScore = mv;
                bestPos = new Pixel(rx + ml.X + tw / 2, ry + ml.Y + th / 2);
            }
        }
        return bestScore >= threshold && bestPos.HasValue ? (bestPos.Value, bestScore) : null;
    }

    private static async Task<bool> IsLeftPickerOpenAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var hdr = await ocr(frame, new PixelRect((int)(w * 0.02), (int)(h * 0.13), (int)(w * 0.40), (int)(h * 0.11)), locale, cancel).ConfigureAwait(false);
        string txt = string.Concat(hdr.Select(t => CompactText(t.Text)));
        return txt.Contains(Program.Text("codex.term133"), StringComparison.Ordinal) || txt.Contains(Program.Text("codex.term134"), StringComparison.Ordinal);
    }

    private static async Task<bool> IsKiboPickerOpenAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var hdr = await ocr(frame, new PixelRect((int)(w * 0.14), (int)(h * 0.15), (int)(w * 0.20), (int)(h * 0.11)), locale, cancel).ConfigureAwait(false);
        string txt = string.Concat(hdr.Select(t => CompactText(t.Text)));
        return txt.Contains(Program.Text("codex.term135"), StringComparison.Ordinal) || txt.Contains(Program.Text("codex.term136"), StringComparison.Ordinal);
    }
}
