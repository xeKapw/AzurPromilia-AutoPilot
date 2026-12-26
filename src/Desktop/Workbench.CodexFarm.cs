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
    private async Task RunCodexFarmAsync(DeviceOptions dev, CancellationToken cancel)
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

            CodexLog(string.Format(Program.Text("codex.message59"), engine));
            if (!await WaitForCaptureAndForegroundAsync(dev, cancel).ConfigureAwait(false))
            {
                var st = _device.Status;
                CodexLog(string.Format(Program.Text("codex.message8"), st.Foreground, st.CaptureId));
                return;
            }
            var readySt = _device.Status;
            CodexLog(string.Format(Program.Text("codex.message9"), readySt.Width, readySt.Height, readySt.CaptureId));

            string tplDir = Path.Combine(CodexContentDir, "templates");
            using var starTpl = LoadTemplateMat(Path.Combine(tplDir, "star_codex_btn.png"));
            using var guildTpl = LoadTemplateMat(Path.Combine(tplDir, "farm_guild_tab.png"));
            using var backTpl = LoadTemplateMat(Path.Combine(tplDir, "farm_back_btn.png"));
            using var suliuTpl = LoadTemplateMat(Path.Combine(tplDir, "farm_suliu_btn.png"));
            using var clearTeamTpl = LoadTemplateMat(Path.Combine(tplDir, "farm_clear_team_btn.png"));
            using var char1Tpl = LoadTemplateMat(Path.Combine(tplDir, "farm_char1.png"));
            using var char2McTpl = LoadTemplateMat(Path.Combine(tplDir, "farm_char2_mc.png"));
            using var char3Tpl = LoadTemplateMat(Path.Combine(tplDir, "farm_char3.png"));
            using var nextHouseTpl = LoadTemplateMat(Path.Combine(tplDir, "farm_kibo_next_house.png"));

            using var vision = new GameVision(Path.Combine(BundledGameContent, "visual"), locale,
                GameDevice.ReadTextAsync, _library.ModelsPath, ocrEngine: engine);
            var ocr = CodexReader(vision, locale);

            // Step 1: Ensure we reach the 委托 page (via ESC 时停画面 if needed),
            // or fast-forward if already inside 日渡尘影 / 塑流圆影 / 塑流圆影I 备战页.
            int step = await EnsureCommissionOrBeyondAsync(runId, dev, starTpl, ocr, locale, cancel).ConfigureAwait(false);
            if (step < 0)
            {
                CodexLog(Program.Text("codex.message60"));
                return;
            }

            // Step 2: On 委托 page -> click 星协集会 -> confirm tab switched
            if (step <= 2)
            {
                bool onGuild = await EnsureGuildTabAsync(runId, dev, guildTpl, ocr, locale, cancel).ConfigureAwait(false);
                if (!onGuild)
                {
                    CodexLog(Program.Text("codex.message61"));
                    return;
                }
            }

            // Step 3: On 星协集会 -> click 日渡尘影 -> confirm stage screen (汐变圆影 / 塑流圆影)
            if (step <= 3)
            {
                int stageKind = await EnterRiduDustAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false);
                if (stageKind < 0)
                {
                    CodexLog(Program.Text("codex.message62"));
                    return;
                }
                step = stageKind;
            }

            // Step 4 & 5: On 汐变圆影 (图六) -> click return -> click 塑流圆影 -> wait animation -> 塑流圆影关卡列表
            if (step < 10)
            {
                var suliuPos = await ReturnToModeSelectAsync(runId, dev, backTpl, suliuTpl, ocr, locale, cancel).ConfigureAwait(false);
                if (!suliuPos.HasValue)
                {
                    CodexLog(Program.Text("codex.message63"));
                    return;
                }

                bool arrived = await EnterSuliuStageAsync(runId, dev, suliuPos.Value, suliuTpl, ocr, locale, cancel).ConfigureAwait(false);
                if (!arrived)
                {
                    CodexLog(Program.Text("codex.message64"));
                    return;
                }
                CodexLog(Program.Text("codex.message65"));
                await Task.Delay(500, cancel).ConfigureAwait(false);
                step = 10;
            }

            // Step 6: Scroll left-to-right to 【塑流圆影I】 and enter stage prep screen
            if (step < 12)
            {
                bool enteredPrep = await ScrollAndEnterSuliu1Async(runId, dev, ocr, locale, cancel).ConfigureAwait(false);
                if (!enteredPrep)
                {
                    CodexLog(Program.Text("codex.message66"));
                    return;
                }
                step = 12;
            }

            // If user already has Kibo Picker open on Stage Prep, skip clearing/re-deploying characters
            bool alreadyInKiboPicker;
            using (var checkF = GrabCodexFrame(dev, cancel))
                alreadyInKiboPicker = await IsKiboPickerOpenAsync(checkF, ocr, locale, cancel).ConfigureAwait(false);

            if (!alreadyInKiboPicker)
            {
                // Step 7: On Stage Prep screen -> if team has characters, click clear-team icon & confirm 清空编队
                bool cleared = await ClearTeamIfNeededAsync(runId, dev, clearTeamTpl, ocr, locale, cancel).ConfigureAwait(false);
                if (!cleared)
                {
                    CodexLog(Program.Text("codex.message67"));
                    return;
                }

                // Step 8 & 9: Open character picker and deploy the 3 target characters (including contour-matched protagonist)
                bool deployed = await SelectFarmCharactersAsync(runId, dev, char1Tpl, char2McTpl, char3Tpl, ocr, locale, cancel).ConfigureAwait(false);
                if (!deployed)
                {
                    CodexLog(Program.Text("codex.message68"));
                    return;
                }

                // Step 10: Click Kibo selector on bottom-right of 1st character -> enter Kibo picker (奇波小屋)
                bool inKiboPicker = await OpenFirstKiboPickerAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false);
                if (!inKiboPicker)
                {
                    CodexLog(Program.Text("codex.message69"));
                    return;
                }
            }
            else
            {
                CodexLog(Program.Text("codex.message70"));
            }

            // Outer loop: fill empty/reached Kibo slots -> enter stage -> loop skill cycles -> replace ONLY slots that hit 50/50
            var slotKibos = new (string Id, string Name)?[3];
            var slotsToFill = new List<int> { 0, 1, 2 };
            int totalRounds = 0;

            while (!cancel.IsCancellationRequested)
            {
                if (slotsToFill.Count > 0)
                {
                    // Open Kibo picker on the first slot that needs a new Kibo
                    if (!await OpenKiboPickerForSlotAsync(runId, dev, slotsToFill[0], ocr, locale, cancel).ConfigureAwait(false))
                    {
                        CodexLog(string.Format(Program.Text("codex.message71"), slotsToFill[0] + 1));
                        return;
                    }

                    // Step 11: Ensure 【显示名字】 toggle is ON
                    bool namesOn = await EnsureShowNamesEnabledAsync(runId, dev, cancel).ConfigureAwait(false);
                    if (!namesOn)
                    {
                        CodexLog(Program.Text("codex.message72"));
                        return;
                    }

                    // Step 12: Fill ONLY the slots in slotsToFill (keeping unfinished Kibos in other slots untouched!)
                    var (unreachedMap, _) = BuildUnreachedKiboLookup();
                    if (unreachedMap.Count == 0)
                    {
                        CodexLog(Program.Text("codex.message73"));
                        return;
                    }

                    bool isInitialFill = slotKibos.All(k => !k.HasValue);
                    int filled = await FillKiboSlotsAsync(runId, dev, slotKibos, slotsToFill, nextHouseTpl, ocr, locale, cancel).ConfigureAwait(false);
                    int activeUnreached = slotKibos.Count(k => k.HasValue && GetCodexSkillCount(k.Value.Id) < CodexSkillGoalMax);

                    if (activeUnreached == 0)
                    {
                        CodexLog(Program.Text("codex.message74"));
                        return;
                    }

                    // On the initial empty team, require filling all min(3, unreached) slots before starting
                    int requiredInitial = Math.Min(3, unreachedMap.Count);
                    if (isInitialFill && filled < requiredInitial)
                    {
                        var names = slotKibos.Where(k => k.HasValue).Select(k => $"{k!.Value.Id} {k.Value.Name}");
                        CodexLog(string.Format(Program.Text("codex.message75"), filled, requiredInitial, string.Join("、", names)));
                        return;
                    }

                    slotsToFill.Clear();
                    var teamDesc = string.Join("、", slotKibos.Select((k, i) => k.HasValue ? string.Format(Program.Text("codex.message76"), i + 1, k.Value.Id, k.Value.Name) : string.Format(Program.Text("codex.message77"), i + 1)));
                    CodexLog(string.Format(Program.Text("codex.message78"), teamDesc));
                }

                // Step 13: Click 开始挑战 -> wait for loading/animation -> dismiss 星沙颂痕 popup
                bool inBattle = await StartChallengeAndDismissIntroAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false);
                if (!inBattle)
                {
                    CodexLog(Program.Text("codex.message79"));
                    return;
                }

                // Step 14: Inner skill-farm loop until at least one active Kibo reaches 50/50
                while (!cancel.IsCancellationRequested)
                {
                    await RunOneSkillFarmCycleAsync(runId, cancel).ConfigureAwait(false);
                    totalRounds++;
                    var (progressNote, newlyReachedSlots) = IncrementFarmedSkillCounts(slotKibos);
                    CodexLog(string.Format(Program.Text("codex.message80"), totalRounds, progressNote));

                    // Pause battle via ESC -> wait for 【时序暂停】
                    if (!await PauseBattleAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false))
                    {
                        CodexLog(Program.Text("codex.message81"));
                        return;
                    }

                    if (newlyReachedSlots.Count > 0)
                    {
                        var (stillLeft, _) = BuildUnreachedKiboLookup();
                        if (stillLeft.Count == 0)
                        {
                            CodexLog(Program.Text("codex.message82"));
                            return;
                        }

                        // Check if there are any unreached Kibos outside our currently kept slots
                        var keptIds = new HashSet<string>(
                            slotKibos.Where((k, i) => k.HasValue && !newlyReachedSlots.Contains(i))
                                     .Select(k => NormalizeCodexId(k!.Value.Id)),
                            StringComparer.OrdinalIgnoreCase);
                        bool hasReplacementCandidates = stillLeft.Values.Any(v => !keptIds.Contains(NormalizeCodexId(v.Id)));
                        bool anyKeptStillUnreached = slotKibos.Where((k, i) => k.HasValue && !newlyReachedSlots.Contains(i))
                            .Any(k => GetCodexSkillCount(k!.Value.Id) < CodexSkillGoalMax);

                        if (hasReplacementCandidates)
                        {
                            string slotNames = string.Join("、", newlyReachedSlots.Select(i => string.Format(Program.Text("codex.message83"), i + 1)));
                            CodexLog(string.Format(Program.Text("codex.message84"), slotNames));
                            if (!await ReturnToPrepViaTeamAdjustAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false))
                            {
                                CodexLog(Program.Text("codex.message85"));
                                return;
                            }

                            slotsToFill = newlyReachedSlots;
                            break; // Break inner loop -> outer loop replaces ONLY newlyReachedSlots
                        }
                        else if (!anyKeptStillUnreached)
                        {
                            CodexLog(Program.Text("codex.message86"));
                            return;
                        }
                        // Else: no more new Kibos to swap in, but 1..2 kept slots still < 50 -> keep restarting until they finish!
                        CodexLog(Program.Text("codex.message87"));
                    }

                    // Click 【重新挑战本间】 -> wait for 【星沙颂痕】 popup -> dismiss -> next round
                    if (!await RestartStageAndDismissIntroAsync(runId, dev, ocr, locale, cancel).ConfigureAwait(false))
                    {
                        CodexLog(Program.Text("codex.message88"));
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            CodexLog(Program.Text("codex.term89"));
        }
        catch (Exception ex)
        {
            CodexLog(string.Format(Program.Text("codex.message90"), ex.Message));
        }
        finally
        {
            if (claimed) _device.Revoke(runId);
        }
    }

    /// <summary>
    /// Waits until two consecutive frames in the given normalized ROI settle (mean absdiff &lt; threshold),
    /// so fast PCs proceed quickly while slower/older PCs never click mid-animation or mid-loading.
    /// </summary>
    private async Task WaitForScreenStableAsync(
        DeviceOptions dev, CancellationToken cancel,
        double rx = 0.05, double ry = 0.12, double rw = 0.90, double rh = 0.78,
        int minDelayMs = 450, int maxWaitMs = 3000, double diffThreshold = 1.6)
    {
        if (minDelayMs > 0)
            await Task.Delay(minDelayMs, cancel).ConfigureAwait(false);

        Mat CropThumb(Frame f)
        {
            using var bgr = FrameToBgr(f);
            int w = bgr.Cols, h = bgr.Rows;
            int x = Math.Clamp((int)(w * rx), 0, w - 1);
            int y = Math.Clamp((int)(h * ry), 0, h - 1);
            int cw = Math.Clamp((int)(w * rw), 1, w - x);
            int ch = Math.Clamp((int)(h * rh), 1, h - y);
            using var roi = new Mat(bgr, new Rect(x, y, cw, ch));
            var thumb = new Mat();
            Cv2.Resize(roi, thumb, new OpenCvSharp.Size(160, 100), 0, 0, InterpolationFlags.Area);
            return thumb;
        }

        Mat? prev = null;
        int stableCount = 0;
        long deadline = Environment.TickCount64 + maxWaitMs;
        try
        {
            while (Environment.TickCount64 < deadline)
            {
                cancel.ThrowIfCancellationRequested();
                using var frame = GrabCodexFrame(dev, cancel);
                var curr = CropThumb(frame);
                if (prev != null)
                {
                    using var diff = new Mat();
                    Cv2.Absdiff(prev, curr, diff);
                    double mean = Cv2.Mean(diff).Val0;
                    prev.Dispose();
                    prev = curr;
                    if (mean < diffThreshold)
                    {
                        if (++stableCount >= 2)
                            return;
                    }
                    else
                    {
                        stableCount = 0;
                    }
                }
                else
                {
                    prev = curr;
                }
                await Task.Delay(220, cancel).ConfigureAwait(false);
            }
        }
        finally
        {
            prev?.Dispose();
        }
    }

}
