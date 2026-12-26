using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Home;

public sealed partial class HomeBuildings
{
    internal bool Scan(GameSession game, Scene scene, RunContext run, HomeSchedule schedule)
    {
        var hits = scene.Hits;
        var center = hits["buildingList"].Center;
        run.Status("home.scanning");
        if (_scrolls == 0 && !hits.ContainsKey("buildingTop"))
        {
            game.Act(run, scene, new(InputKind.Scroll, From: center, Value: 2400), 1100);
            return false;
        }
        foreach (var key in hits.Keys) Add(key, _scrolls);
        string rows = string.Join(',', hits.Where(h => h.Key.StartsWith("row.", StringComparison.Ordinal))
            .OrderBy(h => h.Key).Select(h => h.Key + "@" + h.Value.Center.Y / 12));
        if (ObserveRows(rows))
        {
            if (!Complete) return true;
            schedule.Index = Save(schedule.Index, DateTimeOffset.UtcNow);
            run.Stage("home.inventory", string.Join(", ", _positions.OrderBy(p => p.Key.Number)
                .Select(p => $"{p.Key.Kind} NO.{p.Key.Number}@{p.Value}" + (_covered.ContainsKey(p.Key.Number) ? " (history)" : ""))));
            return true;
        }
        _scrolls++;
        game.Act(run, scene, new(InputKind.Scroll, From: center, Value: -240), 850);
        return false;
    }
}
