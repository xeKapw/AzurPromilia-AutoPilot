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
    private static async Task<bool> IsStageIntroPopupVisibleAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var mid = await ocr(frame, new PixelRect((int)(w * 0.30), (int)(h * 0.34), (int)(w * 0.40), (int)(h * 0.24)), locale, cancel).ConfigureAwait(false);
        string midTxt = string.Concat(mid.Select(t => CompactText(t.Text)));
        if (midTxt.Contains(Program.Text("codex.term169"), StringComparison.Ordinal) || midTxt.Contains(Program.Text("codex.term170"), StringComparison.Ordinal))
            return true;

        var bot = await ocr(frame, new PixelRect((int)(w * 0.36), (int)(h * 0.89), (int)(w * 0.28), (int)(h * 0.11)), locale, cancel).ConfigureAwait(false);
        string botTxt = string.Concat(bot.Select(t => CompactText(t.Text)));
        return botTxt.Contains(Program.Text("codex.term171"), StringComparison.Ordinal) || botTxt.Contains(Program.Text("codex.term172"), StringComparison.Ordinal);
    }

    private async Task<bool> StartChallengeAndDismissIntroAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        await WaitForScreenStableAsync(dev, cancel, 0.60, 0.78, 0.34, 0.14, minDelayMs: 500, maxWaitMs: 2000).ConfigureAwait(false);

        bool popupShown = false;
        for (int attempt = 1; attempt <= 3 && !popupShown; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;
            var btnRect = new PixelRect((int)(w * 0.66), (int)(h * 0.78), (int)(w * 0.26), (int)(h * 0.14));
            var hits = await ocr(frame, btnRect, locale, cancel).ConfigureAwait(false);
            var startHit = hits.FirstOrDefault(t => CompactText(t.Text).Contains(Program.Text("codex.term119"), StringComparison.Ordinal));
            var startPos = startHit != null
                ? new Pixel(startHit.Bounds.Center.X, startHit.Bounds.Center.Y)
                : new Pixel((int)(w * 0.788), (int)(h * 0.843));

            CodexLog(string.Format(Program.Text("codex.message173"), startPos.X, startPos.Y));
            SendCodexClick(runId, startPos);

            // Allow up to 30s for slower PCs to load the dungeon & show the 星沙颂痕 popup
            popupShown = await PollScreenAsync<bool>(
                dev,
                async (f, ct) =>
                {
                    if (await IsStageIntroPopupVisibleAsync(f, ocr, locale, ct).ConfigureAwait(false)) return true;

                    int fw = f.Width, fh = f.Height;
                    var buttons = await ocr(f, new PixelRect((int)(fw * 0.54), (int)(fh * 0.57), (int)(fw * 0.22), (int)(fh * 0.12)), locale, ct).ConfigureAwait(false);
                    var ok = buttons.FirstOrDefault(hit =>
                    {
                        string text = CompactText(hit.Text);
                        return text.Contains(Program.Text("codex.term185"), StringComparison.Ordinal) || text.Contains(Program.Text("codex.term186"), StringComparison.Ordinal);
                    });
                    if (ok == null) return null;

                    var body = await ocr(f, new PixelRect((int)(fw * 0.32), (int)(fh * 0.45), (int)(fw * 0.36), (int)(fh * 0.12)), locale, ct).ConfigureAwait(false);
                    string prompt = string.Concat(body.Select(hit => CompactText(hit.Text)));
                    if (prompt.Contains(Program.Text("codex.team"), StringComparison.Ordinal) ||
                        prompt.Contains(Program.Text("codex.incomplete"), StringComparison.Ordinal) ||
                        prompt.Contains(Program.Text("codex.term119"), StringComparison.Ordinal))
                    {
                        var pos = ok.Bounds.Center;
                        CodexLog(string.Format(Program.Text("codex.confirmTeam"), pos.X, pos.Y));
                        SendCodexClick(runId, pos);
                        await Task.Delay(600, ct).ConfigureAwait(false);
                    }
                    return null;
                },
                timeoutMs: 30000,
                intervalMs: 450,
                cancel).ConfigureAwait(false) == true;
        }

        if (!popupShown)
            return false;

        await WaitForScreenStableAsync(dev, cancel, 0.25, 0.34, 0.50, 0.30, minDelayMs: 600, maxWaitMs: 2500).ConfigureAwait(false);

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            var center = new Pixel(frame.Width / 2, frame.Height / 2);
            CodexLog(string.Format(Program.Text("codex.message174"), center.X, center.Y));
            SendCodexClick(runId, center);

            bool closed = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => !await IsStageIntroPopupVisibleAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 5000,
                intervalMs: 300,
                cancel).ConfigureAwait(false) == true;

            if (closed)
            {
                await Task.Delay(800, cancel).ConfigureAwait(false);
                CodexLog(Program.Text("codex.message175"));
                return true;
            }
        }
        return false;
    }

    private async Task RunOneSkillFarmCycleAsync(long runId, CancellationToken cancel)
    {
        CodexLog(Program.Text("codex.message176"));
        SendCodexAction(runId, new InputAction(InputKind.Hold, "W", 2200));
        await Task.Delay(220, cancel).ConfigureAwait(false);
        SendCodexTap(runId, "Shift", 70);
        await Task.Delay(450, cancel).ConfigureAwait(false);
        SendCodexTap(runId, "Shift", 70);
        await Task.Delay(480, cancel).ConfigureAwait(false);

        SendCodexAction(runId, new InputAction(InputKind.Release, "W"));
        SendCodexAction(runId, new InputAction(InputKind.ReleaseAll));
        await Task.Delay(250, cancel).ConfigureAwait(false);

        CodexLog(Program.Text("codex.message177"));
        await DoubleQAsync().ConfigureAwait(false);
        await Task.Delay(260, cancel).ConfigureAwait(false);

        SendCodexTap(runId, "2", 65);
        await Task.Delay(220, cancel).ConfigureAwait(false);
        await DoubleQAsync().ConfigureAwait(false);
        // Slot 2 to 3: 220 + 80 + 500 = 800 ms.
        await Task.Delay(500, cancel).ConfigureAwait(false);

        SendCodexTap(runId, "3", 65);
        await Task.Delay(220, cancel).ConfigureAwait(false);
        await DoubleQAsync().ConfigureAwait(false);
        await Task.Delay(550, cancel).ConfigureAwait(false);

        async Task DoubleQAsync()
        {
            SendCodexTap(runId, "Q", 65);
            await Task.Delay(80, cancel).ConfigureAwait(false);
            SendCodexTap(runId, "Q", 65);
        }
    }

    private static async Task<bool> IsBattlePauseScreenVisibleAsync(
        Frame frame, ReadText ocr, string locale, CancellationToken cancel)
    {
        int w = frame.Width, h = frame.Height;
        var mid = await ocr(frame, new PixelRect((int)(w * 0.20), (int)(h * 0.44), (int)(w * 0.26), (int)(h * 0.16)), locale, cancel).ConfigureAwait(false);
        if (mid.Any(t => CompactText(t.Text).Contains(Program.Text("codex.term178"), StringComparison.Ordinal)))
            return true;

        var btns = await ocr(frame, new PixelRect((int)(w * 0.28), (int)(h * 0.62), (int)(w * 0.48), (int)(h * 0.14)), locale, cancel).ConfigureAwait(false);
        string txt = string.Concat(btns.Select(t => CompactText(t.Text)));
        return txt.Contains(Program.Text("codex.term179"), StringComparison.Ordinal) || txt.Contains(Program.Text("codex.term180"), StringComparison.Ordinal);
    }

    private async Task<bool> PauseBattleAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            using (var check = GrabCodexFrame(dev, cancel))
            {
                if (await IsBattlePauseScreenVisibleAsync(check, ocr, locale, cancel).ConfigureAwait(false))
                {
                    await WaitForScreenStableAsync(dev, cancel, 0.25, 0.44, 0.52, 0.30, minDelayMs: 350, maxWaitMs: 2000).ConfigureAwait(false);
                    return true;
                }
            }

            CodexLog(string.Format(Program.Text("codex.message181"), attempt));
            SendCodexTap(runId, "Escape", 70);

            bool paused = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => await IsBattlePauseScreenVisibleAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 4000,
                intervalMs: 250,
                cancel).ConfigureAwait(false) == true;

            if (paused)
            {
                await WaitForScreenStableAsync(dev, cancel, 0.25, 0.44, 0.52, 0.30, minDelayMs: 350, maxWaitMs: 2000).ConfigureAwait(false);
                return true;
            }
        }
        return false;
    }

    private async Task<bool> DismissStageIntroPopupAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        await WaitForScreenStableAsync(dev, cancel, 0.25, 0.34, 0.50, 0.30, minDelayMs: 500, maxWaitMs: 2500).ConfigureAwait(false);

        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            var center = new Pixel(frame.Width / 2, frame.Height / 2);
            CodexLog(string.Format(Program.Text("codex.message174"), center.X, center.Y));
            SendCodexClick(runId, center);

            bool closed = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => !await IsStageIntroPopupVisibleAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 5000,
                intervalMs: 250,
                cancel).ConfigureAwait(false) == true;

            if (closed)
            {
                await Task.Delay(850, cancel).ConfigureAwait(false);
                return true;
            }
        }
        return false;
    }

    private async Task<bool> RestartStageAndDismissIntroAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        bool popupShown = false;
        for (int attempt = 1; attempt <= 3 && !popupShown; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;
            var btnRect = new PixelRect((int)(w * 0.44), (int)(h * 0.62), (int)(w * 0.18), (int)(h * 0.14));
            var hits = await ocr(frame, btnRect, locale, cancel).ConfigureAwait(false);
            var hit = hits.FirstOrDefault(t => CompactText(t.Text).Contains(Program.Text("codex.term179"), StringComparison.Ordinal));
            var clickPos = hit != null
                ? new Pixel(hit.Bounds.Center.X, hit.Bounds.Center.Y)
                : new Pixel((int)(w * 0.525), (int)(h * 0.685));

            CodexLog(string.Format(Program.Text("codex.message182"), clickPos.X, clickPos.Y));
            SendCodexClick(runId, clickPos);

            popupShown = await PollScreenAsync<bool>(
                dev,
                async (f, ct) => await IsStageIntroPopupVisibleAsync(f, ocr, locale, ct).ConfigureAwait(false) ? true : null,
                timeoutMs: 25000,
                intervalMs: 400,
                cancel).ConfigureAwait(false) == true;
        }

        if (!popupShown)
            return false;

        return await DismissStageIntroPopupAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false);
    }

    private async Task<bool> ReturnToPrepViaTeamAdjustAsync(
        long runId, DeviceOptions dev, ReadText ocr, string locale, CancellationToken cancel)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            using var frame = GrabCodexFrame(dev, cancel);
            int w = frame.Width, h = frame.Height;
            var btnRect = new PixelRect((int)(w * 0.29), (int)(h * 0.62), (int)(w * 0.17), (int)(h * 0.14));
            var hits = await ocr(frame, btnRect, locale, cancel).ConfigureAwait(false);
            var hit = hits.FirstOrDefault(t => CompactText(t.Text).Contains(Program.Text("codex.term183"), StringComparison.Ordinal));
            var clickPos = hit != null
                ? new Pixel(hit.Bounds.Center.X, hit.Bounds.Center.Y)
                : new Pixel((int)(w * 0.375), (int)(h * 0.685));

            CodexLog(string.Format(Program.Text("codex.message184"), clickPos.X, clickPos.Y));
            SendCodexClick(runId, clickPos);

            // Wait for either confirmation popup ("确认"/"确定") OR direct return to Stage Prep screen
            bool backInPrep = await PollScreenAsync<bool>(
                dev,
                async (f, ct) =>
                {
                    if (await IsStagePrepScreenAsync(f, ocr, locale, ct).ConfigureAwait(false))
                        return true;
                    // If a confirmation dialog appears, click 确认/确定 automatically
                    var dlg = await ocr(f, new PixelRect((int)(f.Width * 0.50), (int)(f.Height * 0.55), (int)(f.Width * 0.24), (int)(f.Height * 0.15)), locale, ct).ConfigureAwait(false);
                    var okHit = dlg.FirstOrDefault(t => { string s = CompactText(t.Text); return s.Contains(Program.Text("codex.term185"), StringComparison.Ordinal) || s.Contains(Program.Text("codex.term186"), StringComparison.Ordinal); });
                    if (okHit != null)
                    {
                        SendCodexClick(runId, new Pixel(okHit.Bounds.Center.X, okHit.Bounds.Center.Y));
                        await Task.Delay(400, ct).ConfigureAwait(false);
                    }
                    return null;
                },
                timeoutMs: 18000,
                intervalMs: 400,
                cancel).ConfigureAwait(false) == true;

            if (backInPrep)
            {
                await WaitForScreenStableAsync(dev, cancel, minDelayMs: 700, maxWaitMs: 3000).ConfigureAwait(false);
                return true;
            }
        }
        return false;
    }
}
