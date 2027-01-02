using Apap.Core;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Community.ChestHost;

public sealed partial class DirectChests
{
    private readonly bool _useLoot;
    private LootWindow _loot = new();

    private bool WantsAmount(long now) =>
        _earned == null || _earned.YuniAmount == null && now - _rewardAt < 1500;

    private HandoffStepResult FinishReward(Frame frame, Scene scene, RunContext run, CancellationToken cancel,
        RewardEvidence reward)
    {
        long now = run.NowMs;
        if (_fighting && !CombatSettled(frame, scene, run, cancel) && now - _rewardAt < 2600) return Pending;
        if (!_fighting && _descents > 0 && !_stablePosition && now - _rewardAt < 1000 &&
            !Locate(frame, scene, run, cancel)) return Pending;
        if (WantsAmount(now) && (!_useLoot || _loot.Reads < _loot.Limit)) return Pending;
        return Exit(run, ConfirmedReward(now, reward));
    }

    private async ValueTask ReadLoot(Frame frame, RunContext run, CancellationToken cancel)
    {
        if (frame.CapturedMs <= _firstPress ||
            _loot.Next(frame, frame.CapturedMs - Math.Max(_pressedAt, _lastTarget)) is not { } row) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var item = await game.ReadLootAsync(frame, row, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return;
        int elapsed = (int)Math.Ceiling(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        // A truncated amount is not a finished row. Allow another frame to repair it.
        if (item?.Kind == LootKind.Currency && item.Count < options.RewardMinYuni) item = null;
        _loot.Record(row, item, run.NowMs, elapsed);
        if (item == null || item.Kind == LootKind.Material) return;
        bool money = item.Kind == LootKind.Currency;
        ReadReward(new(money ? RewardKind.Yuni : RewardKind.Essence, money ? item.Count : null,
            money ? 0 : item.Count, frame.CapturedMs, "loot_ocr"), run);
    }
}
