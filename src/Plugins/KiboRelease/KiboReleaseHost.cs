using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.KiboRelease;

public sealed class KiboReleaseHost(GameSession game) : IKiboReleaseHost
{
    private const string OcrLocale = "zh-CN";

    public void PressKey(RunContext run, string key)
    {
        run.Send(new(InputKind.Tap, key.ToUpperInvariant(), 80));
    }

    public void ClickNormalized(RunContext run, Frame frame, NormalizedPoint point)
    {
        var pixel = new Pixel(
            (int)Math.Round(point.X * frame.Width),
            (int)Math.Round(point.Y * frame.Height));
        run.Send(new(InputKind.Click, From: pixel));
    }

    public async ValueTask<ScreenSnapshot> InspectScreenAsync(Frame frame, CancellationToken cancel)
    {
        var ocr = KiboReleaseRules.Shared.Ocr;

        var rewardText = await ReadRegionTextAsync(frame, KiboReleaseLayout.RewardPopupTextRegion, cancel).ConfigureAwait(false);
        bool isRewardPopup = KiboReleaseGradeParser.IsRewardPopupText(rewardText);

        var popupText = await ReadRegionTextAsync(frame, KiboReleaseLayout.PopupTextRegion, cancel).ConfigureAwait(false);
        bool isLockedPopup = !isRewardPopup && KiboReleaseGradeParser.IsLockedPopupText(popupText);
        bool isShinyPopup = !isRewardPopup && !isLockedPopup && KiboReleaseGradeParser.IsShinyPopupText(popupText);
        bool isFinalPopup = !isRewardPopup && !isLockedPopup && !isShinyPopup && KiboReleaseGradeParser.IsFinalReleasePopupText(popupText);

        var bottomBarText = await ReadRegionTextAsync(frame, KiboReleaseLayout.BottomBarRegion, cancel).ConfigureAwait(false);
        bool hasAnyPopup = isRewardPopup || isLockedPopup || isShinyPopup || isFinalPopup;
        bool isReleaseMode = !hasAnyPopup &&
                             (bottomBarText.Contains(ocr.ConfirmRelease) || bottomBarText.Contains(ocr.QuickSelect));
        bool isWarehouseNormal = !hasAnyPopup && !isReleaseMode &&
                                 (bottomBarText.Contains(ocr.Feed) ||
                                  (bottomBarText.Contains(ocr.Release) && bottomBarText.Contains(ocr.Sort)));

        int selectedCount = 0;
        bool hasPetDetailPanel = false;
        if (isReleaseMode)
        {
            var selectedText = await ReadRegionTextAsync(frame, KiboReleaseLayout.SelectedCountRegion, cancel).ConfigureAwait(false);
            selectedCount = KiboReleaseGradeParser.ParseSelectedCount(selectedText);

            var detailText = await ReadRegionTextAsync(frame, KiboReleaseLayout.RightPanelStatusRegion, cancel).ConfigureAwait(false);
            hasPetDetailPanel = !detailText.Contains(ocr.EmptyDetail);
        }

        string pageTitle = await ReadRegionTextAsync(frame, KiboReleaseLayout.PageTitleRegion, cancel).ConfigureAwait(false);

        return new ScreenSnapshot(
            IsWarehouseNormal: isWarehouseNormal,
            IsReleaseMode: isReleaseMode,
            HasPetDetailPanel: hasPetDetailPanel,
            IsLockedPopup: isLockedPopup,
            IsFinalReleasePopup: isFinalPopup,
            SelectedCount: selectedCount,
            PageFingerprint: pageTitle.Trim(),
            BottomBarRaw: bottomBarText,
            IsRewardPopup: isRewardPopup,
            IsShinyPopup: isShinyPopup);
    }

    public ValueTask<string> ReadPetNameAsync(Frame frame, CancellationToken cancel) =>
        ReadRegionTextAsync(frame, KiboReleaseLayout.PetNameRegion, cancel);

    public async ValueTask<HexGradeResult> ReadHexGradesAsync(Frame frame, CancellationToken cancel)
    {
        var rawTexts = new string?[KiboReleaseLayout.HexGradeRegions.Length];
        for (int i = 0; i < KiboReleaseLayout.HexGradeRegions.Length; i++)
        {
            rawTexts[i] = await ReadRegionTextAsync(frame, KiboReleaseLayout.HexGradeRegions[i], cancel).ConfigureAwait(false);
        }
        return KiboReleaseGradeParser.ParseAllSix(rawTexts);
    }

    private async ValueTask<string> ReadRegionTextAsync(Frame frame, NormalizedRect rect, CancellationToken cancel)
    {
        var pixelRect = ToPixelRect(frame, rect);
        var hits = await game.ReadHudText(frame, pixelRect, OcrLocale, cancel).ConfigureAwait(false);
        if (hits.Count == 0)
            return "";
        return string.Join(" ", hits.Select(h => h.Text)).Trim();
    }

    private static PixelRect ToPixelRect(Frame frame, NormalizedRect rect)
    {
        int x = Math.Clamp((int)Math.Round(rect.X * frame.Width), 0, Math.Max(0, frame.Width - 1));
        int y = Math.Clamp((int)Math.Round(rect.Y * frame.Height), 0, Math.Max(0, frame.Height - 1));
        int w = Math.Clamp((int)Math.Round(rect.W * frame.Width), 1, Math.Max(1, frame.Width - x));
        int h = Math.Clamp((int)Math.Round(rect.H * frame.Height), 1, Math.Max(1, frame.Height - y));
        return new PixelRect(x, y, w, h);
    }

    public void Dispose()
    {
        game.Dispose();
    }
}