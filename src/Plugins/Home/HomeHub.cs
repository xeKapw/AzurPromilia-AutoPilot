using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Home;

public sealed class HomeHub : IActivity
{
    public static readonly PluginSpec Spec = new("home", "task.home", "1.0.0", ["home", "rounds", "rescan", "recipes", "quantity", "preferHighQuality"],
        OutputField.Actions, OutputField.Visit, OutputField.Completion, OutputField.Remaining);
    private static readonly string[] Modules = ["seed", "craft", "cook", "smelt", "mill", "hatch", "textile"];
    private readonly Queue<IActivity> _steps = new();
    private readonly GameSession _game;
    private bool _partial;
    private int _actions;
    public string Label => "task.home";
    public int Count { get; }

    public static bool Accepts(Job job)
    {
        static bool Valid(ProductionOrder[]? orders, int basic, int shop) => orders is { Length: 12 } &&
            orders.Select((o, i) => o is { Recipe: >= -1, Quantity: >= 0 and <= 500 } && o.Recipe < (i < 8 ? basic : shop)).All(x => x);
        return job is { Plugin: "home", Loop: false, Resume: false, RouteId: "", Home: { Modules: not null } h } &&
            (h.Modules.Length > 0 || job.Rescan || h.Harvest) && h.Modules.Intersect(Modules).Count() == h.Modules.Length &&
            (!h.Modules.Contains("seed") || h.Seed is { IntervalMinutes: >= 1 and <= 1440 } seed && (seed.Buy || seed.Add)) &&
            (h.RepeatModules == null || h.RepeatModules.Intersect(Modules).Count() == h.RepeatModules.Length) &&
            Valid(h.Craft, 12, 24) && Valid(h.Cook, 40, 48) && Valid(h.Textile, 1, 2) && SmeltPlan.Valid(h.Smelt) &&
            job.Recipes != null && HomeTask.Accepts(job with { Plugin = "mill" });
    }

    public HomeHub(GameSession game, Job job, HomeBuildings buildings, HomeSchedule schedule, Action<HomeVisit> scheduleVisit)
    {
        _game = game;
        var h = job.Home!;
        if (job.Rescan) buildings.Clear();
        var seed = h.Modules.Contains("seed") ? h.Seed : null;
        if (seed?.Buy == true) _steps.Enqueue(new SeedBuy(game, schedule));
        if (h.Harvest) _steps.Enqueue(new Harvest(game, buildings, schedule, true, false));
        if (seed?.Add == true)
            _steps.Enqueue(new SeedAdd(game, seed.High, () =>
            {
                var now = DateTimeOffset.UtcNow;
                schedule.Index = schedule.Index with { SeedAdded = now };
                if (h.Repeats("seed")) scheduleVisit(new("seed", 1, now.AddMinutes(seed.IntervalMinutes), job, false));
            }));
        if (job.Rescan) _steps.Enqueue(new Harvest(game, buildings, schedule, false, true));
        foreach (string module in Modules.Skip(1).Intersect(h.Modules))
        {
            bool repeat = h.Repeats(module);
            void Plan(int number, DateTimeOffset at, bool estimated) => scheduleVisit(new(module, number, at, job, estimated));
            if (module is "mill" or "hatch")
            {
                var task = job with { Plugin = module, Rescan = false, AutoVisit = module == "hatch" && repeat,
                    MillUntilEmpty = module == "mill" && repeat };
                _steps.Enqueue(new HomeTask(game, task, schedule, buildings, Plan));
                continue;
            }
            var orders = module switch { "craft" => h.Craft, "cook" => h.Cook, "textile" => h.Textile, _ => h.Smelt };
            _steps.Enqueue(new Smelt(game, orders, buildings, schedule, module, job.Building, repeat ? Plan : null));
        }
        Count = _steps.Count;
    }

    public void Reset(long releasedAt) => _steps.Peek().Reset(releasedAt);
    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        var result = await _steps.Peek().AdvanceAsync(frame, run, cancel).ConfigureAwait(false);
        if (result is not (StepResult.Done or StepResult.Partial)) return result;
        _partial |= result == StepResult.Partial;
        _actions += _steps.Dequeue() switch { Smelt production => production.Actions, HomeTask task => task.Actions,
            SeedBuy buy => buy.Actions, SeedAdd when result == StepResult.Done => 1, _ => 0 };
        run.Update(run.Live with { GoalIndex = Count - _steps.Count, CompletedActions = _actions, MillProgress = null });
        if (_steps.Count == 0)
        {
            run.Submit(Spec, OutputField.Actions, _actions);
            return _partial ? StepResult.Partial : StepResult.Done;
        }
        _game.Reset();
        return StepResult.Continue;
    }
    public void Dispose() => _game.Dispose();
}

// Waiting slots have no countdown. Add the displayed batch duration once per submission.
internal sealed class QueueTime
{
    private bool _observed;
    public DateTimeOffset End { get; private set; }
    public bool Estimated { get; private set; }
    private static int Seconds(Scene scene, string prefix) => scene.Hits.Keys
        .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
        .Select(k => int.TryParse(k.AsSpan(prefix.Length), out int n) ? n : 0).FirstOrDefault();

    public void Observe(Scene scene, int free)
    {
        if (_observed) return;
        _observed = true;
        if (free == 4) return;
        int seconds = Seconds(scene, "clock0.");
        Estimated = free < 3 || seconds == 0;
        End = DateTimeOffset.UtcNow.AddSeconds(seconds == 0 ? 300 : seconds * (4 - free));
    }

    public void Add(Scene scene)
    {
        int seconds = Seconds(scene, "eggTime.");
        Estimated |= seconds == 0;
        var now = DateTimeOffset.UtcNow;
        End = (End > now ? End : now).AddSeconds(seconds == 0 ? 300 : seconds);
    }
}
