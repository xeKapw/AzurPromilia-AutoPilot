using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.Home;

public sealed partial class HomeTask
{
    private bool _started, _scanComplete;
    private bool _surveyTargets;
    private DateTimeOffset _wake, _measured;
    private int[]? _targets;
    private int _number, _slot;
    private int[] _times = [], _eggs = [];
    private long _retryUntil, _settleUntil;
    private bool _reading;
    private NestPlan[] Plans => schedule.Index.Nests ?? [];

    private void BeginVisit(RunContext run)
    {
        var now = DateTimeOffset.UtcNow;
        bool initial = !_started;
        bool refresh = initial && job.Rescan;
        _started = true;
        _buildings = _scrolls = _stationary = 0;
        _lastList = null;
        _scanComplete = _partial = false;
        _visited.Clear();
        _targets = null;
        var index = schedule.Index;
        if (!_hatch && index.Mill > 0 && now - index.MillChecked < TimeSpan.FromHours(6))
            _targets = [index.Mill];
        if (_hatch && !refresh && Plans.Length > 0 && now - index.Scanned < TimeSpan.FromHours(6))
        {
            if (!initial && job.Loop && Plans.Min(p => p.Visit) > now) { Sleep(run); return; }
            _targets = initial ? Plans.Select(p => p.Number).ToArray() : HomeSchedule.Due(Plans, now);
            if (_targets.Length == 0) _targets = null;
        }
        _surveyTargets = false;
        if (initial && !refresh && buildings.Complete && index.BuildingsChecked >= (_hatch ? index.Scanned : index.MillChecked))
        {
            var numbers = buildings.Numbers(job.Plugin);
            _surveyTargets = numbers.Length > 0 && numbers.Length <= Count;
            _targets = _surveyTargets ? numbers : null;
        }
        if (job.Building > 0)
        {
            _targets = [job.Building];
            _surveyTargets = true;
        }
        else if (_hatch && _targets == null) schedule.Index = index with { Scanned = default, Nests = [] };
        run.Update(run.Live with { GoalIndex = 0, Status = _targets == null ? "home.scanning" : "home.locating" });
        Next(Phase.Search, run, 90000);
    }

    private StepResult Sleep(RunContext run)
    {
        _wake = Plans.Min(p => p.Visit);
        var expiry = schedule.Index.Scanned.AddHours(6);
        if (_wake > expiry) _wake = expiry;
        _phase = Phase.Sleep;
        run.Status("hatch.sleep");
        return StepResult.Continue;
    }

    private StepResult Rescan(RunContext run, bool inside)
    {
        _surveyTargets = false;
        run.Stage("home.rescan");
        if (_hatch) schedule.Index = schedule.Index with { Scanned = default, Nests = [] };
        else schedule.Index = schedule.Index with { Mill = 0 };
        _targets = null;
        _visited.Clear();
        _buildings = _scrolls = _stationary = 0;
        _lastList = null;
        Next(inside ? Phase.Leave : Phase.Search, run, 90000);
        return StepResult.Continue;
    }

    private static int Seconds(Scene scene, string prefix)
    {
        int result = 0;
        foreach (string key in scene.Hits.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (result != 0 || !int.TryParse(key.AsSpan(prefix.Length), out result)) return 0;
        }
        return result;
    }

    private StepResult SettleQueue(RunContext run)
    {
        _settleUntil = run.NowMs + 1000;
        Next(Phase.SettleQueue, run);
        run.Status("hatch.settling");
        return StepResult.Continue;
    }

    private StepResult RecheckNest(RunContext run)
    {
        _egg = 0;
        Next(Phase.Inspect, run);
        return StepResult.Continue;
    }

    private StepResult StartMeasurement(Scene scene, RunContext run, int free)
    {
        _measured = DateTimeOffset.UtcNow;
        _times = new int[4 - free];
        if (_times.Length == 0) return SavePlan(run);
        _slot = -1;
        _reading = false;
        _retryUntil = run.NowMs + 1800;
        Next(Phase.Measure, run, 22000);
        run.Status("hatch.measuring");
        return Measure(scene, run, free);
    }

    private StepResult Measure(Scene scene, RunContext run, int free)
    {
        bool Has(string key) => scene.Hits.ContainsKey(key);
        if (free != _idle || Has("readySlot")) return RecheckNest(run);
        if (_slot < 0)
        {
            int clock = Seconds(scene, "clock0.");
            var active = Enumerable.Range(0, 25).Where(i => Has("activeEgg" + i)).ToArray();
            var waiting = Enumerable.Range(0, 25).Where(i => Has("waitingEgg" + i)).ToArray();
            if ((clock == 0 || waiting.Length != _times.Length - 1) && run.NowMs < _retryUntil)
                return StepResult.Continue;
            _measured = DateTimeOffset.UtcNow;
            _times[0] = clock;
            _eggs = HomeSchedule.MeasurementOrder(_times.Length, active, waiting);
            _slot = clock > 0 ? 1 : 0;
            _retryUntil = run.NowMs + 3500;
            run.Stage("hatch.readings", $"NO.{_number} / {clock}s / {active.Length} + {waiting.Length} / {_times.Length}");
        }
        while (_slot < _times.Length)
        {
            int egg = _eggs[_slot];
            string badge = (_slot == 0 ? "activeEgg" : "waitingEgg") + egg;
            if (egg >= 0 && run.NowMs < _retryUntil)
            {
                if (!Has(badge)) return StepResult.Continue;
                if (!_reading)
                {
                    _reading = game.Click(run, scene, badge, 1000);
                    return StepResult.Continue;
                }
                if (!Has("selectedEgg" + egg) || Has("incubate")) return StepResult.Continue;
                int time = Seconds(scene, "eggTime.");
                if (time == 0) return StepResult.Continue;
                if (_slot == 0) _measured = DateTimeOffset.UtcNow;
                _times[_slot] = time;
            }
            _slot++;
            _reading = false;
            _retryUntil = run.NowMs + 3500;
        }
        return SavePlan(run);
    }

    private StepResult SavePlan(RunContext run)
    {
        var plan = HomeSchedule.Plan(_number, _times, _scrolls - 1, _measured, lead: job.AutoVisit ? 0 : 30);
        schedule.Index = schedule.Index with { Nests = Plans.Where(p => p.Number != _number).Append(plan).OrderBy(p => p.Number).ToArray() };
        if (job.AutoVisit) armVisit(_number, _times.Length == 0 ? default : plan.Ends ?? plan.Visit, plan.Ends == null);
        run.Stage(plan.Ends == null ? "hatch.unknown" : "hatch.planned",
            $"NO.{_number} / [{string.Join(", ", _times)}] s / {plan.Visit.ToLocalTime():MM-dd HH:mm}");
        return Finish(run, _idle > 0 ? "home.partial" : null);
    }
}
