using Apap.Games.AzurPromilia;

namespace Apap.Plugins.WorldLevel;

internal static class LevelReading
{
    // On opening the panel only the active level is trustworthy. During scrolling
    // accept exactly the next step, never an intermediate animation or stale title.
    public static int? Confirm(IEnumerable<string> keys, int expected)
    {
        bool current = keys.Contains("levelCurrent");
        if (current == keys.Contains("levelEnable") || expected == 0 && !current) return null;
        int? selected = null;
        for (int level = 1; level <= MapCatalog.Game.Levels.Length; level++)
        {
            if (!keys.Contains("level" + level)) continue;
            if (selected != null || expected != 0 && expected != level) return null;
            selected = level;
        }
        return selected;
    }
}
