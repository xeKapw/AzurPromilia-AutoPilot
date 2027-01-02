namespace Apap.Games.AzurPromilia.Vision;

internal static class DuelField
{
    // The last visible bar proves occupancy, but a missing bar cannot prove a vacancy.
    public static int Count(int hand, int reserve, int lastSlot)
    {
        int active = reserve >= 0 ? reserve : lastSlot;
        if (active + hand > 8 || reserve >= 0 && lastSlot > reserve) return -1;
        if (hand <= 5 && reserve < 0 && lastSlot < 3) return -1;
        return active;
    }

    // Strip and portrait use different sample counts. Compare before rounding a display percentage.
    public static bool Vulnerable(int lead, int filled, int total) =>
        lead <= 0 && filled > 0 && filled * 100 <= total * (lead < 0 ? 40 : 25);
}
