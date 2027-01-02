using Apap.Games.AzurPromilia.Vision;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void DuelChecks()
    {
        Check(DuelField.Count(5, -1, 2) == -1, "two visible bars alone cannot prove a vacancy");
        Check(DuelField.Count(5, 3, 1) == 3, "full reserve row overrides occluded bars");
        Check(DuelField.Count(5, 0, -1) == 0, "five cards can remain after the entire field is lost");
        Check(DuelField.Count(5, 2, 2) == 2, "reserve row confirms a real vacancy");
        Check(DuelField.Count(5, 2, 3) == -1, "contradictory occupied slot needs another observation");
        Check(DuelField.Count(7, 2, 2) == -1, "hand and field cannot exceed eight");
        Check(!DuelField.Vulnerable(1, 1, 52), "preserve the lead");
        Check(DuelField.Vulnerable(-1, 20, 50) && !DuelField.Vulnerable(-1, 21, 50), "behind threshold is inclusive");
        Check(DuelField.Vulnerable(0, 9, 36) && !DuelField.Vulnerable(0, 10, 36), "neutral portrait threshold");
        Check(!DuelField.Vulnerable(-1, 0, 36), "missing health cannot qualify for replacement");
    }
}
