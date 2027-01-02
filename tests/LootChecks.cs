using Apap.Core;
using Apap.Games.AzurPromilia.Vision;
using Apap.Plugins.DailyChests;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void LootChecks()
    {
        var content = new PixelRect(0, 0, 1920, 1080);
        Check(LootFeed.Band(content) == new PixelRect(74, 638, 242, 128) &&
            LootFeed.Band(new(30, 10, 3840, 2160)) == new PixelRect(178, 1286, 484, 256),
            "loot feed covers the gaps between left-anchored rows at game scale");
        var first = new LootRow(new(74, 690, 126, 24), 61641804399670272, 0);
        var second = new LootRow(new(74, 731, 126, 24), 62767438010187264, 0);
        Check(!first.Resembles(second) && first.SettledSince(first) &&
            !first.SettledSince(first with { Bounds = first.Bounds with { Y = 701 } }),
            "same-length materials are distinct and scrolling rows must settle");
        LootItem? Parse(string text, double score = 1) => LootFeed.Parse(new(text, default, score), ["尤尼"], ["灵粹"]);
        Check(Parse("火元素微粒x1") == new LootItem("火元素微粒", 1, LootKind.Material) &&
            Parse("光元素微粒 × １") == new LootItem("光元素微粒", 1, LootKind.Material) &&
            Parse("尤尼X215") is { Kind: LootKind.Currency, Count: 215 } &&
            Parse("灵粹×2") is { Kind: LootKind.Essence, Count: 2 }, "name, multiplier and exact amount");
        Check(new[] { "x1", "尤尼", "尤尼×0", "尤尼×", "尤尼×2O0", "尤尼x200W", "火元素微粒×1WW" }
            .All(s => Parse(s) == null) && Parse("尤尼×215", .65) == null, "reject partial, zero and uncertain receipt");
        var normal = new LootWindow();
        var slow = new LootWindow();
        Check(normal.Interval(25, false) == 360 && normal.Interval(4097, false) == 180 &&
            normal.Interval(4097, true) == 60 && normal.Interval(6200, false) == 360, "bounded cadence");
        var fire = Parse("火元素微粒x1");
        slow.Record(first, fire, 1000, 250);
        Check(slow.Limit == 10, "one cold start does not reduce the receipt budget");
        slow.Record(second, Parse("光元素微粒x1"), 2150, 85);
        Check(slow.Limit == 6 && slow.Interval(4000, false) == 220 && slow.Interval(4097, true) == 90 &&
            slow.Cooldown(9) == 240 && slow.Cooldown(85) == 510 && normal.Cooldown(85) == 340,
            "repeated expensive reads back off after completion");
        normal.Record(first, fire, 1000, 9);
        normal.Record(second, Parse("光元素微粒x1"), 1450, 8);
        normal.Record(first, fire, 1720, 10);
        Check(normal.Items.Count == 2 && normal.Items.All(i => i.Count == 1) && normal.TotalReadMs == 27 &&
            normal.MaxReadMs == 10, "combine distinct rows across reads without adding repeated amounts");
        RewardEvidence essence = new(RewardKind.Essence, null, 1, 1000);
        RewardEvidence money = new(RewardKind.Yuni, 215, 0, 1210);
        var both = ChestRewardTracker.Merge(essence, money, 200);
        Check(both is { Kind: RewardKind.Both, YuniAmount: 215, EssenceCount: 1 } &&
            ChestRewardTracker.Merge(money, essence, 200) == money &&
            ChestRewardTracker.Merge(both, money, 200) == both, "currency wins and is not counted twice");
        Check(ChestRewardTracker.Merge(null, money with { YuniAmount = 15 }, 200) == null &&
            ChestRewardTracker.Merge(null, new(RewardKind.Both, 15, 1), 200) is
                { Kind: RewardKind.Essence, YuniAmount: null }, "partial amount cannot be recorded alongside essence");
    }
}
