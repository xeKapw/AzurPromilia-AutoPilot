using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.Home;

public sealed class Harvest(GameSession game, HomeBuildings buildings, HomeSchedule schedule, bool harvest, bool scan) : IActivity
{
    public string Label => "ap.harvest";
    public int Count => 2;
    private int _completed = harvest ? 0 : 2, _escapes;
    private bool _returning;
    private bool _homeSettled;
    private bool _starting = true;
    private int _menuAttempts;
    private long _retryMenu;
    private long _deadline, _readyAt, _sentFrame = -1;

    public void Reset(long releasedAt)
    {
        game.Reset();
        _homeSettled = false;
        _deadline = 0;
        _sentFrame = -1;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (_deadline == 0) _deadline = run.NowMs + 60000;
        if (run.NowMs > _deadline) return Fail(run, "harvest.timeout");
        if (run.NowMs < _readyAt) return StepResult.Continue;
        bool scanning = _completed == Count;
        var scene = await game.ObserveAsync(frame, run, cancel, homeTarget: scanning ? "ap.buildings" : "ap.home", returningFromHarvest: _starting || _returning)
            .ConfigureAwait(false);
        if (game.BlockedReason is { } blocked) return Fail(run, blocked);
        if (frame == null || scene == null || scene.FrameId == _sentFrame) return StepResult.Continue;
        cancel.ThrowIfCancellationRequested();
        if (_starting)
        {
            var step = HomeHarvest.ReturnStep(scene.Page, scene.Overlay, _escapes, toWorld: true);
            if (step == HomeHarvest.ReturnAction.Stop) return Fail(run, "harvest.timeout");
            if (step == HomeHarvest.ReturnAction.Escape)
            {
                game.Key(run, scene, "menu", 1000);
                _escapes++;
                _sentFrame = scene.FrameId;
                run.Status("harvest.toWorld");
                return StepResult.Continue;
            }
            _starting = false;
            _escapes = 0;
            _deadline = run.NowMs + 60000;
        }
        if (scanning)
        {
            var navigation = game.Navigation.Go(game, scene, "ap.buildings", run);
            if (navigation == NavigationState.Unavailable) return Fail(run, "nav.unavailable");
            if (navigation != NavigationState.Ready || !buildings.Scan(game, scene, run, schedule)) return StepResult.Continue;
            if (!buildings.Complete) return Fail(run, "home.incompleteScan");
            run.Stage(run.Live with { Status = "home.inventorySaved" });
            return StepResult.Done;
        }
        if (!_returning)
        {
            if (scene.Page == "ap.world" && scene.Overlay == null)
            {
                if (run.NowMs < _retryMenu) return StepResult.Continue;
                if (_menuAttempts++ >= 3) return Fail(run, "nav.unavailable");
                game.Navigation.Reset();
                game.Key(run, scene, "menu", 1200);
                _sentFrame = scene.FrameId;
                _retryMenu = run.NowMs + 4300;
                run.Status("harvest.openMenu");
                return StepResult.Continue;
            }
            if (scene.Page == "ap.menu" && !scene.Hits.ContainsKey("homeEntry")) return StepResult.Continue;
            if (scene.Page == "ap.menu" && _menuAttempts > 0)
            {
                run.Stage("harvest.menu", "1/3");
                _menuAttempts = 0;
            }
            var state = game.Navigation.Go(game, scene, "ap.home", run);
            if (state == NavigationState.Unavailable) return Fail(run, "nav.unavailable");
            if (state != NavigationState.Ready)
            {
                _homeSettled = false;
                return StepResult.Continue;
            }
            if (!_homeSettled)
            {
                _homeSettled = true;
                _readyAt = run.NowMs + 3000;
                _sentFrame = scene.FrameId;
                return StepResult.Continue;
            }
            bool ranch = _completed == 1;
            var point = HomeHarvest.Basket(frame.Content, ranch);
            if (!frame.Content.Contains(point)) return Fail(run, "nav.unavailable");
            int settle = 2000;
            game.Act(run, scene, new(InputKind.Click, From: point), settle);
            _returning = true;
            _homeSettled = false;
            _sentFrame = scene.FrameId;
            _readyAt = run.NowMs + settle;
            _escapes = 0;
            _deadline = run.NowMs + 30000;
            run.Stage(run.Live with { Status = ranch ? "harvest.ranch" : "harvest.building" });
            return StepResult.Continue;
        }

        var action = HomeHarvest.ReturnStep(scene.Page, scene.Overlay, _escapes);
        if (action == HomeHarvest.ReturnAction.Arrived)
        {
            _returning = false;
            _deadline = 0;
            _completed++;
            run.Stage(run.Live with { GoalIndex = _completed, Status = "harvest.menu" }, $"{_completed + 1}/3");
            if (_completed < Count) return StepResult.Continue;
            if (!scan) return StepResult.Done;
            buildings.Clear();
            _deadline = run.NowMs + 90000;
            return StepResult.Continue;
        }
        if (action == HomeHarvest.ReturnAction.Stop) return Fail(run, "harvest.timeout");
        game.Key(run, scene, "menu", 1000);
        _escapes++;
        _sentFrame = scene.FrameId;
        run.Status("harvest.back");
        return StepResult.Continue;
    }

    private StepResult Fail(RunContext run, string key)
    {
        run.Fail(key);
        return _completed > 0 || _returning ? StepResult.Partial : StepResult.Unavailable;
    }

    public void Dispose() => game.Dispose();
}
