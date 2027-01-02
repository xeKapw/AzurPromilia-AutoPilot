using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void BossChallengeRules()
    {
        var day = new DateOnly(2027, 1, 2);
        ChallengeResult Compare(int? before, int? after) => BossChallenges.Compare(before, after, day, day);
        for (int i = 5; i > 0; i--)
        {
            Check(Compare(i, i - 1) == ChallengeResult.Kill, "one fewer daily attempt confirms one kill");
            Check(Compare(i - 1, i - 1) == ChallengeResult.Unchanged, "another read cannot duplicate a kill");
        }
        Check(Compare(null, 3) == ChallengeResult.Unreadable && Compare(3, null) == ChallengeResult.Unreadable,
            "neither an earlier kill nor a missed reading supplies a delta");
        Check(Compare(4, 2) == ChallengeResult.Conflict && Compare(1, 5) == ChallengeResult.Conflict &&
            Compare(6, 5) == ChallengeResult.Conflict && Compare(0, -1) == ChallengeResult.Conflict,
            "reject missed counts, resets and implausible OCR");
        Check(BossChallenges.Compare(5, 4, day, day.AddDays(1)) == ChallengeResult.Conflict,
            "a delta cannot cross the game day boundary");

        // OCR layout rules only. No screenshot, capture stream or game input.
        PixelRect panel = new(1400, 0, 520, 1080);
        TextHit title = new("幻域兽·柯瑞夏", new(1519, 60, 180, 30));
        TextHit daily = new("本日剩余挑战次数", new(1477, 535, 167, 22));
        TextHit weekly = new("本周可星结次数", new(1477, 471, 146, 22));
        TextHit reward = new("0/1", new(1795, 472, 34, 21));
        TextHit count = new("４／５", new(1795, 535, 34, 21));
        BossChallenges? Read(params TextHit[] words) => BossChallenges.Read(words, panel, [daily.Text]);
        var blue = Read(title, weekly, reward, daily, count);
        Check(blue is { Remaining: 4 } && blue.Matches("幻域兽·柯瑞夏") && !blue.Matches("幻域兽·阿玛尔蒂亚"),
            "read the daily row below a different weekly fraction");
        Check(Read(title, weekly, reward, daily) == null &&
            Read(title, weekly, reward with { Text = "2/5" }, daily) == null,
            "never borrow a nearby weekly value");
        Check(Read(title, daily, count with { Text = "3/1" }) == null &&
            Read(title, daily, count with { Text = "8/5" }) == null &&
            Read(title, daily, count, count with { Text = "1/5" }) == null,
            "reject malformed or conflicting daily values");
        Check(Read(title, daily with { Text = daily.Text + " 3 / 5", Bounds = new(1477, 535, 350, 22) })
            is { Remaining: 3 }, "OCR may join the daily caption and value");
        var red = Read(title with { Text = "炎鬃霸主" }, weekly with { Text = daily.Text }, reward with { Text = "0/5" });
        Check(red is { Remaining: 0 } && red.Matches("炎鬃霸主") && !red.Matches("铁鬃霸主"),
            "the catalogue title must match even for near-identical bosses");
        Check(Read(title with { Text = "羊面悍狼" }, weekly with { Text = daily.Text },
            reward with { Text = "5/5" }) is { Remaining: 5 }, "tracking-only bosses use the same counter");
        InteractionRow target = new("羊面悍狼", panel), other = new("采集", panel, Other: true);
        Check(BossChallenges.Option([target, other], target.Text) == target &&
            BossChallenges.Option([target, target], target.Text) == null &&
            BossChallenges.Option([target], target.Text) == null &&
            BossChallenges.Option([target with { Node = true }, other], target.Text) == null,
            "an overlapping marker menu requires one unambiguous named entry");
    }
}
