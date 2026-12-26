using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Home;

public sealed class Smelt(GameSession game, ProductionOrder[] orders, HomeBuildings buildings, HomeSchedule schedule,
    string module, int targetBuilding, Action<int, DateTimeOffset, bool>? plan) : IActivity
{
    public string Label => "ap.smelt";
    public int Actions => _actions;
    public int Count => 3;
    private enum Phase { Scan, Locate, Identify, Inspect, Claim, Select, Maximum, Adjust, Verify, Return }
    private Phase _phase;
    private readonly List<(string Kind, int Number)> _confirmed = [];
    private int[] _probes = [];
    private int _probe;
    private bool Probing => _probe < _probes.Length;
    private long _identifyAt;
    private (string Kind, int Number, int Offset)[] _units = [];
    private int _unit, _item, _free, _expected, _target, _actions, _scrolls, _stationary;
    private string? _lastRows;
    private long _deadline, _frame = -1;
    private bool _partial;
    private QueueTime _queue = new();
    private int _recipeScroll;
    private string? _visible;
    private int _same;

    private void SelectUnits()
    {
        var (basic, shop) = module switch
        {
            "craft" => ("bench", "studio"), "cook" => ("pot", "kitchen"),
            "textile" => ("spinner", "weaver"), _ => ("furnace", "foundry")
        };
        var units = buildings.Numbers(basic).Select((n, i) => (Kind: basic, Number: n, Offset: i * 4))
            .Concat(buildings.Numbers(shop).Select(n => (Kind: shop, Number: n, Offset: 8))).ToArray();
        if (units.Count(u => u.Kind == basic) > 2 || units.Count(u => u.Kind == shop) > 1 ||
            units.DistinctBy(u => u.Number).Count() != units.Length) { _partial = true; return; }
        _units = units.Where(u => (targetBuilding == 0 || targetBuilding == u.Number) &&
            (module == "smelt" || orders.Skip(u.Offset).Take(4).Any(o => o.Recipe >= 0))).ToArray();
        if (_units.Length == 0) _partial = true;
    }
    private int _lastFree = -1, _continuity;

    public void Reset(long releasedAt)
    {
        game.Reset();
        _deadline = 0;
        if (_phase is Phase.Select or Phase.Maximum or Phase.Adjust) _phase = Phase.Inspect;
    }

    private void Next(Phase phase, RunContext run)
    {
        _phase = phase;
        _lastFree = -1;
        _deadline = run.NowMs + (phase is Phase.Scan or Phase.Locate ? 90000 : phase == Phase.Return ? 30000 : 12000);
    }

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        if (_deadline == 0) Next(_phase, run);
        if (run.NowMs > _deadline)
        {
            if (_phase is Phase.Scan or Phase.Return || Probing) return run.Unavailable("home.timeout");
            run.Fail("smelt.unconfirmed", $"NO.{_units[_unit].Number} / {_phase}");
            _partial = true;
            FinishUnit(run);
            return StepResult.Continue;
        }
        var scene = await game.ObserveAsync(frame, run, cancel, homeTarget: Label, identifyingBuilding: _phase == Phase.Identify).ConfigureAwait(false);
        if (game.BlockedReason is { } blocked) return run.Unavailable(blocked);
        if (_continuity != game.Discontinuity)
        {
            _continuity = game.Discontinuity;
            _lastFree = -1;
            if (_phase is Phase.Select or Phase.Maximum or Phase.Adjust) Next(Phase.Inspect, run);
        }
        if (scene == null || scene.FrameId == _frame) return StepResult.Continue;
        _frame = scene.FrameId;
        if (_phase == Phase.Identify)
        {
            if (scene.Overlay != null || scene.Hits.ContainsKey("danger")) return StepResult.Continue;
            int number = _probes[_probe];
            bool furnace = scene.Hits.ContainsKey("furnaceTitle"), foundry = scene.Hits.ContainsKey("foundryTitle");
            if (scene.Page == Label && furnace != foundry)
            {
                string kind = furnace ? "furnace" : "foundry";
                _confirmed.Add((kind, number));
            }
            else if (run.NowMs < _identifyAt) return StepResult.Continue;
            else if (scene.Page == "ap.buildings") return run.Unavailable("smelt.unconfirmed", $"NO.{number}");
            run.Stage("smelt.identify", $"NO.{number} / {scene.Page} / {furnace} / {foundry}");
            game.Key(run, scene, "menu", 1000);
            _probe++;
            if (!Probing)
            {
                if (SmeltPlan.Conflicts(_confirmed).Length > 0) return run.Unavailable("smelt.ambiguous");
                if (!buildings.CanConfirm([.. _confirmed])) return run.Unavailable("smelt.unconfirmed");
                schedule.Index = buildings.ConfirmSmelters(schedule.Index, [.. _confirmed], DateTimeOffset.UtcNow);
                run.Stage("smelt.verified", string.Join(", ", _confirmed.Select(u => $"{u.Kind} NO.{u.Number}")));
                SelectUnits();
            }
            BeginUnit(run);
            return StepResult.Continue;
        }
        if (_phase is Phase.Scan or Phase.Locate or Phase.Return)
        {
            var state = game.Navigation.Go(game, scene, _phase == Phase.Return ? "ap.world" : "ap.buildings", run);
            if (state == NavigationState.Unavailable) return run.Unavailable("nav.unavailable");
            if (state != NavigationState.Ready) return StepResult.Continue;
            if (_phase != Phase.Return) return Search(scene, run);
            run.Update(run.Live with { GoalIndex = Count, Status = "home.checked" });
            return _partial ? StepResult.Partial : StepResult.Done;
        }
        if (_phase == Phase.Claim && scene.Overlay == "ap.settlement")
        {
            game.Click(run, scene, "dismiss", 900);
            return StepResult.Continue;
        }
        if (scene.Page != Label || scene.Overlay != null || scene.Hits.ContainsKey("danger") || !scene.Hits.ContainsKey(_units[_unit].Kind + "Title"))
            return StepResult.Continue;
        Process(scene, run);
        return StepResult.Continue;
    }

    private StepResult Search(Scene scene, RunContext run)
    {
        var hits = scene.Hits;
        if (_phase == Phase.Scan)
        {
            if (!buildings.Complete)
            {
                if (!buildings.Scan(game, scene, run, schedule)) return StepResult.Continue;
                if (!buildings.Complete) return run.Unavailable("home.incompleteScan");
            }
            if (module == "smelt") _probes = SmeltPlan.Conflicts(buildings.Smelters);
            if (!Probing) SelectUnits();
            run.Stage(Probing ? "smelt.identify" : "smelt.found", string.Join(", ", _units.Select(u => $"{u.Kind} NO.{u.Number}")));
            BeginUnit(run);
            return StepResult.Continue;
        }
        if (_scrolls == 0 && !hits.ContainsKey("buildingTop"))
        {
            game.Act(run, scene, new(InputKind.Scroll, From: hits["buildingList"].Center, Value: 2400), 1100);
            return StepResult.Continue;
        }
        int number = Probing ? _probes[_probe] : _units[_unit].Number;
        string kind = Probing ? buildings.Smelters.First(u => u.Number == number).Kind : _units[_unit].Kind;
        // The list can be obscured. Use only a live, row-anchored cell and verify its title inside.
        string key = $"{kind}.{number}";
        if (Probing || !hits.ContainsKey(key)) key = "cell." + number;
        if (game.Click(run, scene, key, 1000))
        {
            run.Stage("smelt.enter", $"NO.{number}");
            _identifyAt = run.NowMs + 3000;
            Next(Probing ? Phase.Identify : Phase.Inspect, run);
            return StepResult.Continue;
        }
        int steps = buildings.Scroll(kind, number);
        if (_scrolls == 0 && steps > 0)
        {
            _scrolls = steps;
            game.Act(run, scene, new(InputKind.Scroll, From: hits["buildingList"].Center, Value: -240 * steps), 1200);
            return StepResult.Continue;
        }
        string rows = string.Join(',', hits.Where(h => h.Key.StartsWith("row.", StringComparison.Ordinal))
            .OrderBy(h => h.Key).Select(h => h.Key + "@" + h.Value.Center.Y / 12));
        _stationary = rows.Length > 0 && rows == _lastRows ? _stationary + 1 : 0;
        _lastRows = rows;
        if (_stationary >= 2 || _scrolls >= 36)
        {
            if (Probing) return run.Unavailable("home.incompleteScan", $"NO.{number}");
            _partial = true;
            run.Fail("home.incompleteScan");
            FinishUnit(run);
            return StepResult.Continue;
        }
        _scrolls++;
        game.Act(run, scene, new(InputKind.Scroll, From: hits["buildingList"].Center, Value: -240), 850);
        return StepResult.Continue;
    }

    private void BeginUnit(RunContext run)
    {
        _lastRows = null;
        _queue = new();
        _item = _scrolls = _stationary = _recipeScroll = _same = 0;
        _visible = null;
        Next(Probing || _unit < _units.Length ? Phase.Locate : Phase.Return, run);
    }

    private void FinishUnit(RunContext run)
    {
        run.Update(run.Live with { GoalIndex = ++_unit, Status = "home.checked" });
        BeginUnit(run);
    }

    private void Process(Scene scene, RunContext run)
    {
        bool Has(string key) => scene.Hits.ContainsKey(key);
        int free = Enumerable.Range(0, 4).Count(i => Has("idleSlot" + i));
        if (Enumerable.Range(4 - free, free).Any(i => !Has("idleSlot" + i))) return;
        if (_phase is Phase.Inspect or Phase.Claim or Phase.Verify && _lastFree != free)
        {
            _lastFree = free;
            return;
        }
        if (_phase == Phase.Claim)
        {
            if (free <= _free) return;
            run.Stage("smelt.collected");
            Next(Phase.Inspect, run);
        }
        if (_phase == Phase.Verify)
        {
            if (free != _free - 1) return;
            run.Stage(run.Live with { CompletedActions = ++_actions, Status = "smelt.scheduled" }, $"actions={_actions}");
            _item++;
            Next(Phase.Inspect, run);
        }
        int offset = _units[_unit].Offset;
        if (_phase == Phase.Inspect)
        {
            _free = free;
            for (int i = 0; i < 4; i++)
                if (game.Click(run, scene, "basket" + i, 850))
                {
                    Next(Phase.Claim, run);
                    return;
                }
            if (Has("readySlot")) return;
            _queue.Observe(scene, free);
            if (free > 0 && module is "craft" or "cook" && !Has("tabReady"))
            {
                game.Click(run, scene, "catalogTab", 700);
                return;
            }
            while (free > 0 && _item < 4)
            {
                int id = orders[offset + _item].Recipe;
                if (id >= 0)
                {
                    if (module is "craft" or "cook" && !Has("recipe" + id) && scene.Hits.TryGetValue("catalog", out var grid))
                    {
                        string visible = string.Join(',', scene.Hits.Keys.Where(k => k.StartsWith("recipe", StringComparison.Ordinal)).Order());
                        _same = visible == _visible ? _same + 1 : 0;
                        _visible = visible;
                        if (_same < 2 && _recipeScroll < 14)
                        {
                            game.Act(run, scene, new(InputKind.Scroll, From: grid.Center, Value: _recipeScroll++ == 0 ? 2400 : -240), 650);
                            Next(Phase.Inspect, run);
                            return;
                        }
                    }
                    _same = _recipeScroll = 0;
                    _visible = null;
                    if (Has("dimmed" + id))
                    {
                        run.Stage("home.dimmed");
                        _item++;
                        continue;
                    }
                    if (game.Click(run, scene, "recipe" + id, 500))
                    {
                        Next(Phase.Select, run);
                        return;
                    }
                    _partial = true;
                    run.Stage("smelt.absent", $"{_item + 1}");
                }
                _item++;
            }
            plan?.Invoke(_units[_unit].Number, _queue.End, _queue.Estimated);
            FinishUnit(run);
            return;
        }
        var order = orders[offset + _item];
        if (Enumerable.Range(0, 7).Any(i => i != order.Recipe && Has("metal" + i))) return;
        if (!Has("metal" + order.Recipe) && !Has("selectedRecipe" + order.Recipe)) return;
        if (module == "cook")
        {
            if (Has("qualityHigh") == Has("qualityLow")) return;
            if (Has("qualityHigh") != order.High)
            {
                if (_phase == Phase.Select) game.Click(run, scene, order.High ? "qualityLow" : "qualityHigh", 700);
                return;
            }
        }
        if (Has("shortage") || Has("dimmed" + order.Recipe))
        {
            run.Stage("smelt.shortage", $"{_item + 1}");
            _item++;
            Next(Phase.Inspect, run);
            return;
        }
        if (_phase == Phase.Select)
        {
            if (game.Click(run, scene, "maximum", 500)) Next(Phase.Maximum, run);
            return;
        }
        int amount = 0;
        foreach (var key in scene.Hits.Keys)
            if (key.StartsWith("amount.", StringComparison.Ordinal) && int.TryParse(key[7..], out int n))
            {
                if (amount != 0) return;
                amount = n;
            }
        if (amount is <= 0 or > 500) return;
        if (_phase == Phase.Maximum) _target = SmeltPlan.Quantity(order.Quantity, amount);
        else if (amount != _expected) return;
        if (amount != _target)
        {
            bool minimum = _phase == Phase.Maximum && amount - _target > _target && Has("minimum");
            string button = minimum ? "minimum" : amount > _target ? "minus" : "plus";
            if (!game.Click(run, scene, button, 500)) return;
            _expected = minimum ? 1 : amount + Math.Sign(_target - amount);
            Next(Phase.Adjust, run);
        }
        else if (free == _free && game.Click(run, scene, "produce", 900))
        {
            _queue.Add(scene);
            Next(Phase.Verify, run);
        }
    }

    public void Dispose() => game.Dispose();
}
