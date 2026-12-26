using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.WorldLevel;

public sealed class WorldLevel(GameSession game, string map, int target) : IActivity
{
    public static readonly PluginSpec Spec = new("worldLevel", "task.worldLevel", "1.0.0", ["category", "quantity"], OutputField.Result);
    public static bool Accepts(Job job) => string.IsNullOrEmpty(job.RouteId) && MapCatalog.Game.SupportsLevel(job.Category, job.Quantity) &&
        job.Rounds == 1 && !job.Resume;
    public string Label => "task.worldLevel";
    public int Count => 1;

    private enum Phase { Map, Panel, VerifyMap, VerifyPanel, Exit }
    private Phase _phase;
    private long _deadline;
    private int _continuity, _expected, _opens, _picks;
    private bool _submitted;
    private string Detail => $"map={map} target={target} phase={_phase}";

    public void Reset(long releasedAt)
    {
        game.Reset();
        Restart();
    }

    private void Restart()
    {
        _continuity = game.Discontinuity;
        _phase = _submitted ? Phase.VerifyMap : Phase.Map;
        _expected = _opens = _picks = 0;
        _deadline = 0;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        var scene = await game.ObserveAsync(frame, run, cancel, worldLevel: true).ConfigureAwait(false);
        if (game.BlockedReason is { } reason) return run.Unavailable(reason);
        if (_continuity != game.Discontinuity) Restart();
        if (_deadline == 0) _deadline = run.NowMs + 15000;
        if (run.NowMs >= _deadline) return run.Unavailable("level.unconfirmed", Detail);
        if (scene == null || frame == null || !game.IsCurrent(frame) || scene.FrameId != frame.Sequence) return StepResult.Continue;
        if (scene.Overlay != null || scene.Hits.ContainsKey("danger") || scene.Hits.ContainsKey("transportCost"))
            return run.Unavailable("session.protected", Detail);

        if (scene.Page == "ap.worldLevel")
        {
            // A panel already open before the task (or a pause) has no proven region.
            if (_phase is Phase.Map or Phase.VerifyMap)
            {
                game.Key(run, scene, "menu", 950);
                return StepResult.Continue;
            }
            if (_phase == Phase.Exit) return StepResult.Continue;
            return SelectLevel(scene, run);
        }
        if (_phase == Phase.Exit) return Navigate(scene, run, "ap.world");
        if (_phase is Phase.Panel or Phase.VerifyPanel) return StepResult.Continue;
        if (scene.Page is not ("ap.map" or "ap.region")) return Navigate(scene, run, "ap.map");

        var keys = scene.Hits.Keys;
        if (OverlayRegion.Overview(keys))
        {
            if (OverlayRegion.Card(keys, map) is not { } card) return StepResult.Continue;
            if (++_picks > 2) return run.Unavailable("level.unconfirmed", Detail);
            game.Click(run, scene, card, 1800);
            run.Status("nav.pickRegion");
            return StepResult.Continue;
        }
        if (!scene.Hits.ContainsKey("mapSwitch") || OverlayRegion.Read(keys, false) is not { Length: > 0 } region)
            return StepResult.Continue;
        if (region != map)
        {
            if (_submitted || ++_opens > 2) return run.Unavailable("level.unconfirmed", Detail);
            game.Click(run, scene, "mapSwitch", 1250);
            run.Status("nav.openRegions");
        }
        else if (game.Click(run, scene, "levelEntry", 1350))
        {
            game.Navigation.Reset();
            _phase = _submitted ? Phase.VerifyPanel : Phase.Panel;
            _deadline = run.NowMs + 15000;
            run.Stage(run.Live with { Status = _submitted ? "level.verify" : "level.read" }, Detail);
        }
        return StepResult.Continue;
    }

    private StepResult SelectLevel(Scene scene, RunContext run)
    {
        if (LevelReading.Confirm(scene.Hits.Keys, _expected) is not { } selected) return StepResult.Continue;
        if (_phase == Phase.VerifyPanel && selected != target) return run.Unavailable("level.unconfirmed", Detail);
        if (selected != target)
        {
            _expected = selected + Math.Sign(target - selected);
            game.Click(run, scene, selected < target ? "levelHigher" : "levelLower", 900);
            run.Stage(run.Live with { Status = "level.select" }, $"{Detail} from={selected} next={_expected}");
        }
        else if (scene.Hits.ContainsKey("levelCurrent"))
        {
            _phase = Phase.Exit;
            game.Key(run, scene, "menu", 950);
            run.Status("level.verified");
        }
        else
        {
            // The game returns to the map automatically. Reopen the same region to verify, never resubmit.
            game.Click(run, scene, "levelEnable", 4600);
            _submitted = true;
            _phase = Phase.VerifyMap;
            _expected = 0;
            run.Stage(run.Live with { Status = "level.verify" }, Detail);
        }
        _deadline = run.NowMs + 15000;
        return StepResult.Continue;
    }

    private StepResult Navigate(Scene scene, RunContext run, string page)
    {
        var state = game.Navigation.Go(game, scene, page, run);
        if (state == NavigationState.Unavailable) return run.Unavailable("nav.unavailable");
        if (_phase != Phase.Exit || state != NavigationState.Ready) return StepResult.Continue;
        run.Submit(Spec, OutputField.Result, "level.verified");
        run.Stage(run.Live with { Status = "level.verified", GoalIndex = 1, CompletedActions = _submitted ? 1 : 0 }, Detail);
        return StepResult.Done;
    }

    public void Dispose() => game.Dispose();
}
