using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Home;

internal sealed class SeedBuy(GameSession game, HomeSchedule schedule) : IActivity
{
    private const int ForwardMs = 700, RightMs = 300;
    private enum Phase { Start, Enter, Arrive, Right, Interact, Open, Select, Maximum, Confirm, Reward, Close, Leave, Return }
    private Phase _phase;
    private long _deadline, _lastFrame = -1;
    private long _moveUntil;
    private bool _partial, _sold;
    private DateOnly _shopDay;
    public int Actions { get; private set; }
    public string Label => "seed.buy";
    public int Count => 1;
    public void Dispose() { }
    public void Reset(long releasedAt)
    {
        game.Reset();
        _deadline = 0;
        _sold = false;
    }

    private void Next(Phase phase, RunContext run)
    {
        _phase = phase;
        _deadline = run.NowMs + 15000;
        run.Status(phase switch
        {
            Phase.Enter => "seed.enter", >= Phase.Arrive and <= Phase.Open => "seed.approach",
            >= Phase.Close => "seed.return", _ => "seed.buy"
        });
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (_phase == Phase.Start && schedule.Index.SeedDay == GameDay.Today)
        {
            run.Stage("seed.soldOut");
            return StepResult.Done;
        }
        if (_deadline == 0) Next(_phase, run);
        if (run.NowMs >= _deadline && _phase is not (Phase.Arrive or Phase.Return))
            return run.Unavailable("seed.unconfirmed", _phase.ToString());
        if (run.NowMs < _moveUntil) return StepResult.Continue;
        if (_phase == Phase.Right)
        {
            run.Send(new(InputKind.Hold, game.Settings.Bindings["right"], RightMs));
            _moveUntil = run.NowMs + RightMs;
            Next(Phase.Interact, run);
            return StepResult.Continue;
        }
        var scene = await game.SeedShopAsync(frame, run, _phase is Phase.Arrive or Phase.Return, cancel).ConfigureAwait(false);
        if (scene == null || scene.FrameId == _lastFrame || frame == null) return StepResult.Continue;
        _lastFrame = scene.FrameId;
        bool Has(string key) => scene.Hits.ContainsKey(key);
        if (_phase == Phase.Start)
        {
            if (Has("shop")) Next(Phase.Select, run);
            else if (Has("homeInside") || Has("shopInteract")) Next(Phase.Arrive, run);
            else
            {
                var world = await game.ObserveAsync(frame, run, cancel).ConfigureAwait(false);
                if (game.BlockedReason is { } blocked) return run.Unavailable(blocked);
                if (world == null) return StepResult.Continue;
                if (game.Navigation.Go(game, world, "ap.world", run) != NavigationState.Ready) return StepResult.Continue;
                game.Key(run, world, "homestead", 500);
                Next(Phase.Enter, run);
            }
            return StepResult.Continue;
        }
        if (_phase is Phase.Select or Phase.Maximum or Phase.Confirm or Phase.Reward && Has("insufficient"))
        {
            run.Warn("seed.insufficient");
            _partial = true;
            Next(Phase.Close, run);
        }
        switch (_phase)
        {
            case Phase.Enter:
                if (Has("homeInside") || game.Click(run, scene, "homeConfirm", 1000)) Next(Phase.Arrive, run);
                break;
            case Phase.Arrive:
            case Phase.Interact:
                if (Has("shopInteract"))
                {
                    game.Key(run, scene, "interact", 850);
                    Next(Phase.Open, run);
                }
                else if (_phase == Phase.Arrive && Has("homeInside"))
                {
                    run.Send(new(InputKind.Hold, game.Settings.Bindings["forward"], ForwardMs));
                    _moveUntil = run.NowMs + ForwardMs + 1000;
                    Next(Phase.Right, run);
                }
                break;
            case Phase.Open:
                if (Has("shop")) Next(Phase.Select, run);
                break;
            case Phase.Select:
                if (!Has("shop")) break;
                if (Has("soldOut") && !Has("offer"))
                {
                    if (!_sold) { _sold = true; break; }
                    schedule.Index = schedule.Index with { SeedDay = GameDay.Today };
                    run.Stage("seed.soldOut");
                    Next(Phase.Close, run);
                    break;
                }
                _sold = false;
                if (Has("max") || Has("buy") || game.Click(run, scene, "offer", 500))
                {
                    _shopDay = GameDay.Today;
                    Next(Phase.Maximum, run);
                }
                break;
            case Phase.Maximum:
                if (Has("shop") && (Has("buy") || game.Click(run, scene, "max", 500))) Next(Phase.Confirm, run);
                break;
            case Phase.Confirm:
                if (GameDay.Today != _shopDay) return run.Unavailable("seed.unconfirmed");
                if (Has("shop") && game.Click(run, scene, "buy", 550)) Next(Phase.Reward, run);
                break;
            case Phase.Reward:
                if (!game.Click(run, scene, "reward", 800)) break;
                schedule.Index = schedule.Index with { SeedPurchaseDay = _shopDay };
                run.Stage("seed.reward", $"actions={++Actions}");
                Next(Phase.Select, run);
                break;
            case Phase.Close:
                if (Has("shop") || Has("insufficient")) game.Key(run, scene, "menu", 950);
                else if (Has("homeInside") || Has("shopInteract"))
                {
                    game.Key(run, scene, "homestead", 600);
                    Next(Phase.Leave, run);
                }
                break;
            case Phase.Leave:
                if (game.Click(run, scene, "homeLeave", 1200) || !Has("homeInside") && !Has("shopInteract")) Next(Phase.Return, run);
                break;
            case Phase.Return:
                if (game.Click(run, scene, "homeLeave", 1200)) break;
                if (!Has("homeInside") && !Has("shopInteract") && await game.ReadWorldAsync(frame, cancel).ConfigureAwait(false) != null)
                    return _partial ? StepResult.Partial : StepResult.Done;
                break;
        }
        return StepResult.Continue;
    }
}
