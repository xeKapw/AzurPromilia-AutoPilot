using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.KiboRelease;

/// <summary>
/// 奇波自动放生插件（按页批量模式）：
/// 进入放生模式后逐格扫描整页 30 格，符合条件的留在放生栏（不立刻确认），
/// 整页扫完再一次性点击「确认放生」批量放生，大幅提升效率。
/// </summary>
public sealed class KiboRelease : IActivity
{
    public static readonly PluginSpec Spec = new(
        "kiboRelease",
        "task.kiboRelease",
        "1.1.0",
        ["quantity", "rounds"],
        OutputField.Result);

    public static bool Accepts(Job job) =>
        string.IsNullOrEmpty(job.RouteId) &&
        !job.Resume &&
        job.Quantity is >= 1 and <= 50 &&
        job.Rounds is 0 or 1;

    private enum Stage
    {
        OpenWarehouse,
        EnterReleaseMode,
        ClickSlot,
        WaitAfterClick,
        InspectHexStats,
        UnselectKeptSlot,
        ClickConfirmReleaseButton,
        WaitReleasePopup,
        ClickFinalConfirm,
        WaitReleaseComplete,
        FlipNextPage,
        WaitPageFlipped
    }

    private const int Columns = 6;
    private const int Rows = 5;
    private const int SlotsPerPage = Columns * Rows;

    // 在原超时基础上增加 2~3 秒（毫秒）
    private const long OpenWarehouseTimeoutMs = 18000;
    private const long EnterReleaseTimeoutMs = 13000;
    private const long WaitAfterClickTimeoutMs = 5000;
    private const long InspectStatsTimeoutMs = 7500;
    private const long UnselectTimeoutMs = 7500;
    private const long FinalPopupTimeoutMs = 9000;
    private const long ReleaseCompleteTimeoutMs = 11000;
    private const long FlipPageTimeoutMs = 7500;

    private readonly IKiboReleaseHost _host;
    private readonly int _maxPages;
    private readonly bool _dryRun;
    private readonly KiboWhitelist _whitelist;

    private bool _whitelistLogged;
    private Stage _stage = Stage.OpenWarehouse;
    private int _pageIndex;
    private int _slotIndex;
    private int _selectedBeforeClick;
    private int _queuedCountOnPage;
    private int _openAttempt;
    private int _releasedCount;
    private int _skippedLockedCount;
    private int _skippedShinyCount;
    private int _skippedWhitelistCount;
    private int _skippedHighStatCount;
    private int _skippedEmptyOrBusyCount;
    private int _popupRetryCount;
    private int _rewardFallbackClickCount;
    private bool _pendingFlipAfterRelease;
    private long _nextActionAtMs;
    private long _stageDeadlineMs;
    private string _pageFingerprintBeforeFlip = "";

    public KiboRelease(GameSession game, int maxPages = 10, bool dryRun = false, IEnumerable<string>? whitelist = null)
        : this(new KiboReleaseHost(game), maxPages, dryRun, whitelist)
    {
    }

    public KiboRelease(IKiboReleaseHost host, int maxPages = 10, bool dryRun = false, IEnumerable<string>? whitelist = null)
    {
        _host = host;
        _maxPages = Math.Clamp(maxPages, 1, 50);
        _dryRun = dryRun;
        _whitelist = KiboWhitelist.FromList(whitelist);
    }

    public string Label => "task.kiboRelease";
    public int Count => _maxPages;

    public void Reset(long releasedAt)
    {
        _whitelistLogged = false;
        _nextActionAtMs = 0;
        _stageDeadlineMs = 0;
        _openAttempt = 0;
        _selectedBeforeClick = 0;
        _queuedCountOnPage = 0;
        _popupRetryCount = 0;
        _rewardFallbackClickCount = 0;
        _pendingFlipAfterRelease = false;
        _stage = Stage.OpenWarehouse;
    }

    private void EnterStage(Stage next, long nowMs, long timeoutMs = 12000)
    {
        _stage = next;
        _stageDeadlineMs = nowMs + timeoutMs;
    }

    private void Cooldown(long nowMs, long ms)
    {
        _nextActionAtMs = nowMs + ms;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (frame is null)
            return StepResult.Continue;

        if (!_whitelistLogged)
        {
            _whitelistLogged = true;
            run.Stage("kiboRelease.whitelistLoaded", $"count={_whitelist.Count}");
        }

        long now = run.NowMs;
        if (now < _nextActionAtMs)
            return StepResult.Continue;

        var ui = await _host.InspectScreenAsync(frame, cancel).ConfigureAwait(false);

        switch (_stage)
        {
            case Stage.OpenWarehouse:
                if (ui.IsRewardPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.RewardClosePoint);
                    run.Stage("kiboRelease.closeRewardPopup", "stage=open");
                    Cooldown(now, 750);
                    return StepResult.Continue;
                }

                if (ui.IsLockedPopup || ui.IsShinyPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.LockedPopupCancelButton);
                    run.Stage(ui.IsShinyPopup ? "kiboRelease.skipShiny" : "kiboRelease.skipLocked", "stage=open");
                    Cooldown(now, 650);
                    return StepResult.Continue;
                }

                if (ui.IsReleaseMode)
                {
                    _selectedBeforeClick = ui.SelectedCount;
                    _queuedCountOnPage = ui.SelectedCount;
                    EnterStage(Stage.ClickSlot, now);
                    run.Stage("kiboRelease.ready", $"page={_pageIndex + 1} mode=batch");
                    return StepResult.Continue;
                }

                if (ui.IsWarehouseNormal)
                {
                    EnterStage(Stage.EnterReleaseMode, now, EnterReleaseTimeoutMs);
                    run.Stage("kiboRelease.warehouseDetected", $"bar={ui.BottomBarRaw}");
                    return StepResult.Continue;
                }

                if (_stageDeadlineMs == 0)
                    _stageDeadlineMs = now + OpenWarehouseTimeoutMs;

                if (_openAttempt == 0)
                {
                    _openAttempt = 1;
                    _host.PressKey(run, "P");
                    run.Stage("kiboRelease.openWarehouse", "key=P");
                    Cooldown(now, 1800);
                }
                else if (_openAttempt == 1 && now > _stageDeadlineMs - 12000)
                {
                    _openAttempt = 2;
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.MenuKiboIcon);
                    run.Stage("kiboRelease.openWarehouseRetry", "click=menuKiboIcon");
                    Cooldown(now, 1800);
                }
                else if (now >= _stageDeadlineMs)
                {
                    return run.Unavailable("kiboRelease.openWarehouseTimeout", $"bar={ui.BottomBarRaw}");
                }
                return StepResult.Continue;

            case Stage.EnterReleaseMode:
                if (ui.IsRewardPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.RewardClosePoint);
                    run.Stage("kiboRelease.closeRewardPopup", "stage=enterRelease");
                    _stageDeadlineMs = Math.Max(_stageDeadlineMs, now + 6000);
                    Cooldown(now, 750);
                    return StepResult.Continue;
                }

                if (ui.IsReleaseMode)
                {
                    if (_pendingFlipAfterRelease)
                    {
                        _pendingFlipAfterRelease = false;
                        EnterStage(Stage.FlipNextPage, now, FlipPageTimeoutMs);
                        return StepResult.Continue;
                    }

                    _selectedBeforeClick = ui.SelectedCount;
                    _queuedCountOnPage = ui.SelectedCount;
                    EnterStage(Stage.ClickSlot, now);
                    run.Stage("kiboRelease.enteredReleaseMode", $"page={_pageIndex + 1} mode=batch");
                    return StepResult.Continue;
                }

                if (now >= _stageDeadlineMs)
                    return run.Unavailable("kiboRelease.enterReleaseTimeout", $"bar={ui.BottomBarRaw}");

                _host.ClickNormalized(run, frame, KiboReleaseLayout.WarehouseReleaseButton);
                run.Stage("kiboRelease.clickReleaseBtn", "mode=normal");
                Cooldown(now, 1100);
                return StepResult.Continue;

            case Stage.ClickSlot:
                if (ui.IsRewardPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.RewardClosePoint);
                    run.Stage("kiboRelease.closeRewardPopup", "stage=clickSlot");
                    Cooldown(now, 750);
                    return StepResult.Continue;
                }

                if (ui.IsLockedPopup || ui.IsShinyPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.LockedPopupCancelButton);
                    run.Stage(ui.IsShinyPopup ? "kiboRelease.skipShiny" : "kiboRelease.skipLocked", "stage=clickSlot");
                    Cooldown(now, 650);
                    return StepResult.Continue;
                }

                if (ui.IsWarehouseNormal)
                {
                    EnterStage(Stage.EnterReleaseMode, now, EnterReleaseTimeoutMs);
                    Cooldown(now, 400);
                    return StepResult.Continue;
                }

                // 整页 30 格扫描完成 -> 若有待放生的奇波则一次性放生，否则直接翻页
                if (_slotIndex >= SlotsPerPage)
                {
                    if (!_dryRun && (_queuedCountOnPage > 0 || ui.SelectedCount > 0))
                    {
                        _popupRetryCount = 0;
                        _rewardFallbackClickCount = 0;
                        run.Stage("kiboRelease.batchReleaseStart", $"page={_pageIndex + 1} queued={Math.Max(_queuedCountOnPage, ui.SelectedCount)}");
                        EnterStage(Stage.ClickConfirmReleaseButton, now, FinalPopupTimeoutMs);
                    }
                    else
                    {
                        run.Stage("kiboRelease.pageNoRelease", $"page={_pageIndex + 1}");
                        EnterStage(Stage.FlipNextPage, now, FlipPageTimeoutMs);
                    }
                    return StepResult.Continue;
                }

                _selectedBeforeClick = ui.SelectedCount;
                _host.ClickNormalized(run, frame, KiboReleaseLayout.GetSlotCenter(_slotIndex));
                run.Stage("kiboRelease.clickSlot", $"page={_pageIndex + 1} slot={_slotIndex + 1}/{SlotsPerPage} queued={_queuedCountOnPage}");
                EnterStage(Stage.WaitAfterClick, now, WaitAfterClickTimeoutMs);
                Cooldown(now, 550);
                return StepResult.Continue;

            case Stage.WaitAfterClick:
                if (ui.IsLockedPopup || ui.IsShinyPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.LockedPopupCancelButton);
                    if (ui.IsShinyPopup)
                    {
                        _skippedShinyCount++;
                        _slotIndex++;
                        run.Stage("kiboRelease.skipShiny", $"slot={_slotIndex}");
                    }
                    else
                    {
                        _skippedLockedCount++;
                        _slotIndex++;
                        run.Stage("kiboRelease.skipLocked", $"slot={_slotIndex}");
                    }
                    EnterStage(Stage.ClickSlot, now);
                    Cooldown(now, 600);
                    return StepResult.Continue;
                }

                if (ui.HasPetDetailPanel)
                {
                    EnterStage(Stage.InspectHexStats, now, InspectStatsTimeoutMs);
                    return StepResult.Continue;
                }

                if (now >= _stageDeadlineMs)
                {
                    _skippedEmptyOrBusyCount++;
                    _slotIndex++;
                    EnterStage(Stage.ClickSlot, now);
                }
                return StepResult.Continue;

            case Stage.InspectHexStats:
                bool didSelectThisSlot = ui.SelectedCount > _selectedBeforeClick;

                string petName = await _host.ReadPetNameAsync(frame, cancel).ConfigureAwait(false);
                string? matchedWhitelist = _whitelist.Match(petName);
                if (matchedWhitelist is not null)
                {
                    _skippedWhitelistCount++;
                    run.Stage("kiboRelease.keepWhitelist", $"slot={_slotIndex + 1} name={petName} match={matchedWhitelist}");
                    if (didSelectThisSlot)
                        EnterStage(Stage.UnselectKeptSlot, now, UnselectTimeoutMs);
                    else
                    {
                        _slotIndex++;
                        EnterStage(Stage.ClickSlot, now);
                    }
                    return StepResult.Continue;
                }

                var stats = await _host.ReadHexGradesAsync(frame, cancel).ConfigureAwait(false);
                if (!stats.IsReliable)
                {
                    _skippedHighStatCount++;
                    run.Stage("kiboRelease.unreadableStats", $"slot={_slotIndex + 1} name={petName} raw={stats.Summary}");
                    if (didSelectThisSlot)
                        EnterStage(Stage.UnselectKeptSlot, now, UnselectTimeoutMs);
                    else
                    {
                        _slotIndex++;
                        EnterStage(Stage.ClickSlot, now);
                    }
                    return StepResult.Continue;
                }

                if (stats.HasAnySOrAbove)
                {
                    _skippedHighStatCount++;
                    run.Stage("kiboRelease.keepHighStat", $"slot={_slotIndex + 1} name={petName} grades={stats.Summary}");
                    if (didSelectThisSlot)
                        EnterStage(Stage.UnselectKeptSlot, now, UnselectTimeoutMs);
                    else
                    {
                        _slotIndex++;
                        EnterStage(Stage.ClickSlot, now);
                    }
                    return StepResult.Continue;
                }

                if (_dryRun)
                {
                    run.Stage("kiboRelease.dryRunMatch", $"slot={_slotIndex + 1} name={petName} grades={stats.Summary}");
                    if (didSelectThisSlot)
                        EnterStage(Stage.UnselectKeptSlot, now, UnselectTimeoutMs);
                    else
                    {
                        _slotIndex++;
                        EnterStage(Stage.ClickSlot, now);
                    }
                    return StepResult.Continue;
                }

                if (!didSelectThisSlot)
                {
                    // 家园中 / 出战中 / 骑乘中 / 特殊等不可放生的奇波，点击后「已选」未增加，直接跳过
                    _skippedEmptyOrBusyCount++;
                    run.Stage("kiboRelease.skipUnselectable", $"slot={_slotIndex + 1} name={petName}");
                    _slotIndex++;
                    EnterStage(Stage.ClickSlot, now);
                    return StepResult.Continue;
                }

                // 通过检测！留在放生栏中，等整页扫完一起放生
                _queuedCountOnPage = ui.SelectedCount;
                _selectedBeforeClick = ui.SelectedCount;
                run.Stage("kiboRelease.queued", $"slot={_slotIndex + 1} name={petName} grades={stats.Summary} queued={_queuedCountOnPage}");
                _slotIndex++;
                EnterStage(Stage.ClickSlot, now);
                return StepResult.Continue;

            case Stage.UnselectKeptSlot:
                if (ui.SelectedCount <= _selectedBeforeClick)
                {
                    _selectedBeforeClick = ui.SelectedCount;
                    _slotIndex++;
                    EnterStage(Stage.ClickSlot, now);
                    Cooldown(now, 250);
                    return StepResult.Continue;
                }

                if (now >= _stageDeadlineMs)
                {
                    run.Fail("kiboRelease.unselectFailed", $"slot={_slotIndex + 1} sel={ui.SelectedCount} target={_selectedBeforeClick}");
                    return StepResult.Review;
                }

                _host.ClickNormalized(run, frame, KiboReleaseLayout.GetSlotCenter(_slotIndex));
                Cooldown(now, 600);
                return StepResult.Continue;

            case Stage.ClickConfirmReleaseButton:
                _host.ClickNormalized(run, frame, KiboReleaseLayout.ReleaseConfirmButton);
                EnterStage(Stage.WaitReleasePopup, now, FinalPopupTimeoutMs);
                Cooldown(now, 800);
                return StepResult.Continue;

            case Stage.WaitReleasePopup:
                if (ui.IsFinalReleasePopup)
                {
                    EnterStage(Stage.ClickFinalConfirm, now, FinalPopupTimeoutMs);
                    return StepResult.Continue;
                }

                if (_popupRetryCount < 1 && now > _stageDeadlineMs - (FinalPopupTimeoutMs - 3500))
                {
                    _popupRetryCount++;
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.ReleaseConfirmButton);
                    run.Stage("kiboRelease.retryReleaseConfirm", $"page={_pageIndex + 1} try={_popupRetryCount}");
                    Cooldown(now, 900);
                    return StepResult.Continue;
                }

                if (now >= _stageDeadlineMs)
                {
                    run.Fail("kiboRelease.finalPopupTimeout", $"page={_pageIndex + 1} queued={_queuedCountOnPage} bar={ui.BottomBarRaw}");
                    return StepResult.Review;
                }
                return StepResult.Continue;

            case Stage.ClickFinalConfirm:
                _host.ClickNormalized(run, frame, KiboReleaseLayout.FinalPopupConfirmButton);
                EnterStage(Stage.WaitReleaseComplete, now, ReleaseCompleteTimeoutMs);
                Cooldown(now, 1000);
                return StepResult.Continue;

            case Stage.WaitReleaseComplete:
                if (ui.IsRewardPopup)
                {
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.RewardClosePoint);
                    run.Stage("kiboRelease.closeRewardPopup", $"page={_pageIndex + 1}");
                    _stageDeadlineMs = Math.Max(_stageDeadlineMs, now + 6000);
                    Cooldown(now, 750);
                    return StepResult.Continue;
                }

                if (!ui.IsFinalReleasePopup && !ui.IsRewardPopup &&
                    (ui.IsWarehouseNormal || (ui.IsReleaseMode && ui.SelectedCount == 0)))
                {
                    int batch = Math.Max(1, _queuedCountOnPage);
                    _releasedCount += batch;
                    _queuedCountOnPage = 0;
                    _selectedBeforeClick = 0;
                    run.Stage(
                        run.Live with { Status = "kiboRelease.released", CompletedActions = _releasedCount },
                        $"page={_pageIndex + 1} batch={batch} total={_releasedCount}");

                    if (ui.IsWarehouseNormal)
                    {
                        _pendingFlipAfterRelease = true;
                        EnterStage(Stage.EnterReleaseMode, now, EnterReleaseTimeoutMs);
                        Cooldown(now, 400);
                    }
                    else
                    {
                        EnterStage(Stage.FlipNextPage, now, FlipPageTimeoutMs);
                        Cooldown(now, 400);
                    }
                    return StepResult.Continue;
                }

                if (ui.IsFinalReleasePopup && _rewardFallbackClickCount < 1)
                {
                    _rewardFallbackClickCount++;
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.FinalPopupConfirmButton);
                    run.Stage("kiboRelease.retryFinalConfirm", $"page={_pageIndex + 1} try={_rewardFallbackClickCount}");
                    Cooldown(now, 900);
                    return StepResult.Continue;
                }

                if (_rewardFallbackClickCount < 1 && now > _stageDeadlineMs - (ReleaseCompleteTimeoutMs - 4000))
                {
                    _rewardFallbackClickCount++;
                    _host.ClickNormalized(run, frame, KiboReleaseLayout.RewardClosePoint);
                    run.Stage("kiboRelease.fallbackCloseReward", $"page={_pageIndex + 1} bar={ui.BottomBarRaw}");
                    Cooldown(now, 900);
                    return StepResult.Continue;
                }

                if (now >= _stageDeadlineMs)
                {
                    run.Fail("kiboRelease.releaseCompleteTimeout",
                        $"page={_pageIndex + 1} bar={ui.BottomBarRaw} reward={ui.IsRewardPopup} final={ui.IsFinalReleasePopup} sel={ui.SelectedCount}");
                    return StepResult.Review;
                }
                return StepResult.Continue;

            case Stage.FlipNextPage:
                if (_pageIndex + 1 >= _maxPages)
                {
                    run.Stage("kiboRelease.doneMaxPages", BuildSummary());
                    return StepResult.Done;
                }

                _pageFingerprintBeforeFlip = ui.PageFingerprint;
                _host.PressKey(run, "D");
                EnterStage(Stage.WaitPageFlipped, now, FlipPageTimeoutMs);
                Cooldown(now, 1000);
                return StepResult.Continue;

            case Stage.WaitPageFlipped:
                if (!string.IsNullOrEmpty(ui.PageFingerprint) &&
                    ui.PageFingerprint != _pageFingerprintBeforeFlip)
                {
                    _pageIndex++;
                    _slotIndex = 0;
                    _selectedBeforeClick = 0;
                    _queuedCountOnPage = 0;
                    run.Stage("kiboRelease.nextPage", $"page={_pageIndex + 1}");
                    EnterStage(Stage.ClickSlot, now);
                    return StepResult.Continue;
                }

                if (now >= _stageDeadlineMs)
                {
                    run.Stage("kiboRelease.doneLastPage", BuildSummary());
                    return StepResult.Done;
                }
                return StepResult.Continue;

            default:
                return StepResult.Unavailable;
        }
    }

    private string BuildSummary() =>
        $"pages={_pageIndex + 1} released={_releasedCount} " +
        $"keepWhitelist={_skippedWhitelistCount} skipShiny={_skippedShinyCount} " +
        $"keepHigh={_skippedHighStatCount} skipLocked={_skippedLockedCount} skipOther={_skippedEmptyOrBusyCount}";

    public void Dispose()
    {
        _host.Dispose();
    }
}