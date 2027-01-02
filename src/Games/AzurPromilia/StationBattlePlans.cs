using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class GameSession
{
    private BattlePlan? _plan, _ordinaryPlan, _bossPlan;

    public void EnableBattleWatch(Job job, WorldPoint[] sites, Route route)
    {
        _sites = sites;
        _battleFences = route.Fences;
        // A mixed station borrows a one-point route without the departure pin.
        // Its line has already configured both combat styles from the real route.
        if (route.Purpose != RoutePurpose.Mixed)
        {
            _retryAfter = route.HealingPin(null) == null ? -1 : job.DeathRetryCount;
            ConfigureBattlePlans(job, route);
        }
        else if (_ordinaryPlan == null || job.Party != null) ConfigureBattlePlans(job, route);
        else SelectBattlePlan(false);
        _ = FarmView;
        if (FarmScan != null) return;
        _watch = DiscoveryVision.Open(_modelRoot);
        if (_watch == null) BattleError = "discovery.disabled";
    }

    private void ConfigureBattlePlans(Job job, Route route)
    {
        _ordinaryPlan = BattlePlan.ForStation(job, route, false);
        _bossPlan = route.BossAxis == null ? _ordinaryPlan : BattlePlan.ForStation(job, route, true);
        SelectBattlePlan(false);
    }

    private void SelectBattlePlan(bool boss)
    {
        var next = boss ? _bossPlan : _ordinaryPlan;
        if (next == null) return;
        if (_plan != next) _sequence.Restart();
        _plan = next;
        _delay = next.Delay;
        RecoveryRoster(next);
    }
}
