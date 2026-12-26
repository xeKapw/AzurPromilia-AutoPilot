using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.Home;

public sealed class SeedAdd(GameSession game, bool high, Action added) : IActivity
{
    public string Label => "seed.adding";
    public int Count => 1;
    private bool _inside, _submitted, _toggled;
    private int _escapes;
    private long _deadline, _sentFrame = -1;

    public void Reset(long releasedAt)
    {
        game.Reset();
        _deadline = 0;
        _sentFrame = -1;
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (_deadline == 0) _deadline = run.NowMs + 60000;
        if (run.NowMs > _deadline) return Fail(run, "seed.unavailable");
        // The hut and warehouse are not nodes in the shared page graph.
        var scene = await game.ObserveAsync(frame, run, cancel, homeTarget: "ap.home", returningFromHarvest: _inside)
            .ConfigureAwait(false);
        if (game.BlockedReason is { } reason) return Fail(run, reason);
        if (frame == null || scene == null || scene.FrameId == _sentFrame) return StepResult.Continue;
        cancel.ThrowIfCancellationRequested();
        if (_submitted || scene.Overlay != null)
        {
            var step = HomeHarvest.ReturnStep(scene.Page, scene.Overlay, _escapes, toWorld: true);
            if (step == HomeHarvest.ReturnAction.Arrived) return StepResult.Done;
            if (step == HomeHarvest.ReturnAction.Stop) return Fail(run, "seed.unavailable");
            game.Key(run, scene, "menu", 1000);
            _escapes++;
            _sentFrame = scene.FrameId;
            run.Status("harvest.toWorld");
            return StepResult.Continue;
        }

        if (scene.Page is "ap.world" or "ap.menu") _inside = false;
        if (!_inside)
        {
            if (scene.Page == "ap.menu" && !scene.Hits.ContainsKey("homeEntry")) return StepResult.Continue;
            var state = game.Navigation.Go(game, scene, "ap.home", run);
            if (state == NavigationState.Unavailable) return Fail(run, "nav.unavailable");
            if (state != NavigationState.Ready) return StepResult.Continue;
        }

        run.Status(Label);
        var hits = await game.SeedStoreAsync(frame, cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        if (!game.IsCurrent(frame)) return StepResult.Continue;
        void Click(PixelRect box)
        {
            game.Act(run, scene, new(InputKind.Click, From: box.Center), 1000);
            _sentFrame = scene.FrameId;
        }

        if (scene.Page == "ap.home" && hits.TryGetValue("hut", out var hut))
        {
            Click(hut);
            _inside = true;
        }
        else if (_inside && hits.TryGetValue("manage", out var manage)) Click(manage);
        else if (_inside && hits.TryGetValue("add", out var add))
        {
            if (hits.TryGetValue(high ? "low" : "high", out var toggle))
            {
                if (!_toggled) Click(toggle);
                _toggled = true;
            }
            else if (hits.ContainsKey(high ? "high" : "low"))
            {
                // A full store can look identical afterwards. Resume only the return trip.
                Click(add);
                _submitted = true;
                _deadline = run.NowMs + 30000;
                added();
                run.Stage(Label);
            }
        }
        return StepResult.Continue;
    }

    private StepResult Fail(RunContext run, string key)
    {
        run.Fail(key);
        return _submitted ? StepResult.Partial : StepResult.Unavailable;
    }

    public void Dispose() => game.Dispose();
}
