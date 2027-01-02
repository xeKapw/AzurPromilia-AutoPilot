using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class GameSession
{
    public BossMapCheck? StationCheck { get; private set; }
    private bool _probedMap, _sawBossContact;
    private string? _lastReview;
    private long _probeFightStart;

    private void BindChallenges(Waypoint anchor, WorldPoint? boss, KiboSite? site)
    {
        if (!ReferenceEquals(_station, anchor) || _watchedBoss != boss) StationCheck = null;
        if (site != null && boss == new WorldPoint(site.X, site.Y)) StationCheck ??= new(site);
        _probedMap = false;
        _sawBossContact = false;
        _lastReview = null;
        _probeFightStart = 0;
    }

    private void SaveBossReview(RunContext run)
    {
        _lastReview = _boss.Describe();
        run.Log.Add("farm.bossPending", _lastReview);
    }

    private void FinishMissingBoss(RunContext run, bool visible, long gap)
    {
        if (BossUnconfirmed && _sawBossContact && run.Live.Pose is { } fix &&
            _station?.Station is { } area && _watchedBoss is { } site && area.AtBoss(fix, site, _sites))
            ReviewChallenges();
        run.Log.Add(StationCheck is { Reviewing: true } ? "farm.bossPending" :
            BossUnconfirmed ? "farm.bossUnconfirmed" : "farm.bossLost",
            $"gap={gap}ms visible={visible} {(_boss.Watching ? _boss.Describe() : _lastReview ?? _boss.Describe())}");
    }

    internal bool CanCheckChallenges => _party.Alive && !CheckingPartial && FallenParty == 0 &&
        _reviveUntil == 0 && _wipeUntil == 0;

    private void ReviewChallenges()
    {
        if (StationCheck is not { HasBaseline: true } check) return;
        _probeFightStart = _battleStart;
        check.Review();
    }

    private void CheckBattleCandidate(RunContext run)
    {
        if (StationCheck is not { Conflicting: true })
        {
            ReviewChallenges();
            return;
        }
        _defeated = null;
        BossUnconfirmed = true;
        run.Log.Add("farm.bossUnconfirmed", "map=Conflict");
    }

    // Supply a second path for a real fight with a missing star or expired hit.
    // A lingering combat indicator is allowed. A visible bar always resumes combat.
    private bool TryBossMapProbe(Frame frame, Scene scene, RunContext run, CancellationToken cancel)
    {
        if (_probedMap || StationCheck is not { HasBaseline: true, Pending: false } ||
            _battleStart == 0 || !_boss.Reviewing || !_boss.Fought || !_boss.Hit || _boss.Multi ||
            _sequence.WatchingHud || frame.CapturedMs - _boss.LastSeen < 2300 ||
            !CanCheckChallenges ||
            _watchedBoss is not { } site || _station is not { Station: { } area } anchor ||
            MeasureFence(frame, scene, site, run, cancel) == null || run.Live.Pose is not { } here ||
            !area.AtBoss(here, site, _sites) || area.Limit(anchor.Position, here, _battleFences) != StationLimit.Inside)
            return false;
        run.Release();
        run.Log.Add("farm.bossPending", _boss.Describe());
        ReviewChallenges();
        return true;
    }

    public async ValueTask<ChallengeResult> CheckStationAsync(Frame? frame, RunContext run, CancellationToken token)
    {
        var check = StationCheck!;
        bool after = check.Reviewing;
        var result = await check.StepAsync(this, frame, run, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(check, StationCheck)) return ChallengeResult.Interrupted;
        if (!after || result is ChallengeResult.Waiting or ChallengeResult.Interrupted) return result;
        if (!CanCheckChallenges) return ChallengeResult.Interrupted;
        if (result == ChallengeResult.Kill || result == ChallengeResult.Unreadable && _defeated.HasValue)
        {
            if (_battleStart != 0) Defense.Report(run);
            _battleStart = 0;
            ResetApproach();
            ClearBossEvidence();
            _defeated = _watchedBoss;
        }
        else if (_battleStart != 0 || result == ChallengeResult.Unchanged && !_probedMap && _probeFightStart != 0)
        {
            // The map paused the world. Restart the search on fresh HUD frames,
            // keeping the original fight limit and the one-probe budget.
            ClearBossEvidence();
            _probedMap = true;
            _battleStart = _probeFightStart + check.DurationMs;
            _lastTarget = run.NowMs;
            _sequence.Restart();
            run.Status("farm.searchBoss");
        }
        else
        {
            _defeated = null;
            BossUnconfirmed = true;
            run.Log.Add("farm.bossUnconfirmed", $"map={result}");
        }
        return result;
    }
}
