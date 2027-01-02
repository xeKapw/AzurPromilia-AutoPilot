namespace Apap.Core;

public sealed record FlowStep(string Id, int Count, int Repeats, int Gap, bool Skip, int Seconds, bool Confirm, FlowRule? When = null, FlowRule? Binding = null, string Target = "",
    Dictionary<string, FlowRule>? Bindings = null, FlowRule[]? Rules = null, FlowBranch[]? Path = null)
{
    public void FinalizeOutputs(Dictionary<string, Dictionary<string, object>> env, bool unresolvedLines)
    {
        // A deferred line fault can fail the batch after a successful map. Keep its attempt log intact.
        if (unresolvedLines && env.TryGetValue(Id, out var last) && last.GetValueOrDefault("completed") is true)
            env[Id] = new(last) { ["completed"] = false, ["status"] = "task.partial", ["error"] = "farmShiny.lineFault" };
    }

    public IEnumerable<KeyValuePair<string, FlowRule>> Inputs()
    {
        if (Binding != null) yield return new(Target, Binding);
        if (Bindings != null)
            foreach (var pair in Bindings) yield return pair;
    }

    public (Job[] Jobs, int Seconds) Resolve(Job[] jobs, int first, Dictionary<string, Dictionary<string, object>> env)
    {
        var queue = jobs;
        int seconds = Seconds;
        foreach (var (target, binding) in Inputs())
        {
            var value = binding.Read(env);
            if (Count == 0)
                seconds = value is int and >= 0 and <= 86400 ? (int)value : throw new DataError("wf.invalidVariable");
            else
            {
                if (ReferenceEquals(queue, jobs)) queue = (Job[])jobs.Clone();
                for (int i = first; i < first + Count; i++)
                    queue[i] = (target, value) switch
                    {
                        ("rounds", int n) when n is >= 1 and <= 999 => queue[i] with { Rounds = n },
                        ("quantity", int n) when n is >= 1 and <= 99 => queue[i] with { Quantity = n },
                        ("high", bool b) => queue[i] with { PreferHighQuality = b },
                        ("rescan", false) when queue[i].Home is { Harvest: false, Modules.Length: 0 } => throw new DataError("wf.invalidVariable"),
                        ("rescan", bool b) => queue[i] with { Rescan = b },
                        ("resume", bool b) => queue[i] with { Resume = b },
                        _ => throw new DataError("wf.invalidVariable")
                    };
            }
        }
        return (queue, seconds);
    }
}
public sealed record FlowGroup(int Rounds, int Gap, FlowStep[] Steps)
{
    public bool AllLinesHeld(Job[] jobs, int first, string plugin, IReadOnlySet<string> held)
    {
        foreach (var step in Steps)
        {
            if (step.Count == 0) return false; // A wait is real work, even though it has no goals.
            for (int i = 0; i < step.Count; i++)
            {
                var job = jobs[first++];
                if (job.Plugin != plugin || !job.AllLinesHeld(held)) return false;
            }
        }
        return true;
    }
}
public sealed record FlowProgress(Guid Id, string Plan, string Name, DateTimeOffset Started, int Total,
    string Step = "", int Round = 0, int Repeat = 0, int Done = 0, int Skipped = 0, int Left = 0, string Phase = "", FlowReport? Report = null, DateTimeOffset? Finished = null);

public sealed record Workflow(string Plan, string Name, string Clock, FlowGroup[] Groups, int Shutdown)
{
    public int Validate(int jobs)
    {
        if (string.IsNullOrWhiteSpace(Plan) || string.IsNullOrWhiteSpace(Name) ||
            Groups is not { Length: > 0 and <= 256 } || Shutdown != 0 && Shutdown is < 15 or > 300 ||
            Clock != "" && !TimeOnly.TryParseExact(Clock, "HH:mm", out _)) throw new DataError("error.queue");
        int count = 0, total = 0, steps = 0;
        foreach (var group in Groups)
        {
            if (group is not { Rounds: >= 1 and <= 999, Gap: >= 0 and <= 3600, Steps.Length: > 0 })
                throw new DataError("error.queue");
            foreach (var step in group.Steps)
            {
                if (++steps > 256 || step is not { Count: >= 0 and <= 256, Repeats: >= 1 and <= 99, Gap: >= 0 and <= 3600 }
                    || string.IsNullOrWhiteSpace(step.Id) || (step.Count == 0
                        ? step.Seconds is < 1 or > 86400 || step.Confirm : step.Seconds != 0))
                    throw new DataError("error.queue");
                count += step.Count;
                total += group.Rounds * step.Repeats;
            }
        }
        if (count != jobs || jobs > 256) throw new DataError("error.queue");
        return total + (Shutdown > 0 ? 1 : 0);
    }

    // Validate after the step counts and job types. One step can span multiple maps.
    public void ValidateRounds(Job[] jobs)
    {
        int first = Array.FindIndex(jobs, j => j.Rounds == 0);
        if (first < 0) return;
        var group = Groups[^1];
        var step = group.Steps[^1];
        var leader = jobs[first];
        if (Shutdown != 0 || group.Rounds != 1 || group.Steps.Length != 1 || step.Repeats != 1 ||
            step.Path is { Length: > 0 } || step.Inputs().Any(input => input.Key == "rounds") ||
            first != jobs.Length - step.Count || jobs.Skip(first).Any(j => j.Rounds != 0 || j.Lines == null ||
                j.Plugin != leader.Plugin || j.IntervalSec != leader.IntervalSec))
            throw new DataError("wf.farmShinyUnbounded");
    }

    public void ValidateRules(Job[] jobs, PluginSpec[] specs)
    {
        var prior = new Dictionary<string, OutputField[]>();
        var branches = new Dictionary<string, FlowRule[]>();
        void Check(FlowRule[] rules)
        {
            if (rules is not { Length: >= 1 and <= 32 } || rules[0].Or) throw new DataError("wf.invalidVariable");
            foreach (var rule in rules) rule.Validate(prior);
        }
        int index = 0;
        foreach (var step in Groups.SelectMany(g => g.Steps))
        {
            var batch = jobs.Skip(index).Take(step.Count);
            var spec = step.Count == 0 ? null : specs.Single(s => s.Id == jobs[index].Plugin);
            if (batch.Any(j => j.Community != null) &&
                (step.Count != 1 || step.Repeats != 1 || step.Inputs().Any())) throw new DataError("community.permission");
            // Resolve applies the same binding to every job in the step, including multi-map batches.
            if (step.Inputs().Any() && batch.Any(job => !specs.Single(s => s.Id == job.Plugin).AllowsBindings))
                throw new DataError("wf.invalidVariable");
            step.When?.Validate(prior);
            if (step.When != null && step.Rules != null || step.Binding != null && step.Bindings != null ||
                step.Path?.Length > 8) throw new DataError("wf.invalidVariable");
            if (step.Rules != null) Check(step.Rules);
            foreach (var branch in step.Path ?? [])
            {
                if (branches.TryGetValue(branch.Id, out var declared))
                {
                    if (!declared.SequenceEqual(branch.Rules)) throw new DataError("wf.invalidVariable");
                }
                else
                {
                    Check(branch.Rules);
                    branches.Add(branch.Id, branch.Rules);
                }
            }
            foreach (var (target, binding) in step.Inputs())
            {
                string type = target switch
                {
                    "seconds" when spec == null => "seconds",
                    "rounds" when spec != null && !batch.Any(j => j.MillUntilEmpty) => "int",
                    "quantity" when spec?.Fields.Contains("quantity") == true => "int",
                    "rescan" when spec?.Fields.Contains("rescan") == true => "bool",
                    "high" when spec?.Fields.Contains("preferHighQuality") == true => "bool",
                    "resume" when spec?.Fields.Contains("resume") == true => "bool",
                    _ => throw new DataError("wf.invalidVariable")
                };
                binding.Validate(prior, type);
            }
            if (!prior.TryAdd(step.Id, spec?.Outputs ?? [])) throw new DataError("wf.invalidVariable");
            index += step.Count;
        }
    }

    public DateTime NextStart(DateTime now)
    {
        if (Clock == "") return now;
        var target = now.Date + TimeOnly.ParseExact(Clock, "HH:mm").ToTimeSpan();
        return target <= now ? target.AddDays(1) : target;
    }

    // Revisit the same range of prepared jobs on each pass, without expanding large loops.
    public IEnumerable<(int Index, FlowStep Step, int Round, int Repeat, int Gap, bool First, FlowGroup Group, int Start, int Remaining)> Passes()
    {
        int index = 0;
        foreach (var group in Groups)
        {
            int first = index;
            int remaining = group.Rounds * group.Steps.Sum(s => s.Repeats);
            for (int round = 1; round <= group.Rounds; round++)
            {
                index = first;
                foreach (var step in group.Steps)
                {
                    for (int repeat = 1; repeat <= step.Repeats; repeat++)
                    {
                        bool end = ReferenceEquals(step, group.Steps[^1]) && repeat == step.Repeats && round < group.Rounds;
                        yield return (index, step, round, repeat, step.Gap + (end ? group.Gap : 0),
                            repeat == 1 && ReferenceEquals(step, group.Steps[0]), group, first, --remaining);
                    }
                    index += step.Count;
                }
            }
        }
    }
}

public sealed partial class Engine
{
    private FlowProgress? _flow;
    // The next start may replace the live view before the cancelled worker finishes recording.
    private FlowProgress? _stoppedFlow;

    private async Task ExecuteWorkflow(Workflow workflow, Job[] jobs, Func<Job, IActivity> create, Action? shutdown,
        FlowProgress progress, Action finished, CancellationToken token)
    {
        void Publish(FlowProgress next)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                _flow = progress = next;
            }
        }

        async Task Wait(string phase, int seconds)
        {
            if (seconds <= 0) return;
            _log.Add(phase, seconds.ToString());
            long remaining = seconds * 1000L;
            while (remaining > 0)
            {
                while (Paused(token)) await Task.Delay(100, token);
                int left = (int)((remaining + 999) / 1000);
                if (left != progress.Left || progress.Phase != phase)
                    Publish(progress with { Phase = phase, Left = left });
                long before = Environment.TickCount64;
                await Task.Delay((int)Math.Min(remaining, 200), token);
                if (!Paused(token)) remaining -= Environment.TickCount64 - before;
            }
            Publish(progress with { Phase = "", Left = 0 });
        }

        var env = new Dictionary<string, Dictionary<string, object>>();
        var report = new FlowReport();
        var decisions = new Dictionary<string, bool?>();
        FlowRule? lastCondition = null;
        bool matched = false;
        void Record(ModuleLog entry, bool retrying)
        {
            env[entry.StepId] = entry.Outputs;
            report = report.Add(entry, retrying);
            lock (_gate)
            {
                progress = progress with { Report = report };
                if (_flow?.Id == progress.Id) _flow = progress with { Finished = _flow.Finished };
                if (_stoppedFlow?.Id == progress.Id) _stoppedFlow = _stoppedFlow with { Report = report with { Recent = null } };
            }
        }

        var now = DateTime.Now;
        await Wait("wf.timer", (int)Math.Ceiling((workflow.NextStart(now) - now).TotalSeconds));
        int idleStart = -1;
        foreach (var pass in workflow.Passes())
        {
            token.ThrowIfCancellationRequested();
            if (pass.Start == idleStart) continue;
            var step = pass.Step;
            env.Remove(step.Id);
            while (Paused(token)) await Task.Delay(100, token);
            if (step.When == null) lastCondition = null;
            bool Allowed(FlowRule rule)
            {
                var key = rule with { Otherwise = false };
                var actual = rule.Read(env);
                if (actual == null && rule.Op != "exists") { lastCondition = null; return false; }
                // Adjacent Else uses the If decision even if the first branch crossed a deadline.
                if (!rule.Otherwise || key != lastCondition)
                    matched = key.Matches(actual, DateTimeOffset.UtcNow);
                lastCondition = rule.Otherwise ? null : key;
                return matched != rule.Otherwise;
            }
            if (pass.First) decisions.Clear();
            var instant = DateTimeOffset.UtcNow;
            if (step.Path?.All(b => b.Selected(decisions, env, instant)) == false ||
                step.Rules != null && FlowBranch.Evaluate(step.Rules, env, instant) != true ||
                step.When is { } rule && !Allowed(rule))
            {
                report = report with { Excluded = report.Excluded + 1 };
                Publish(progress with { Done = progress.Done + 1, Report = report });
                continue;
            }
            var (queue, seconds) = step.Resolve(jobs, pass.Index, env);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                _index = step.Count > 0 ? pass.Index : jobs.Length;
                _run = null;
                _label = "";
                _count = 0;
                _round = 1;
                Publish(progress with { Step = step.Id, Round = pass.Round, Repeat = pass.Repeat,
                    Phase = step.Confirm ? "wf.review" : "" });
                if (step.Confirm) Pause();
            }
            while (Paused(token)) await Task.Delay(100, token);
            if (step.Confirm) Publish(progress with { Phase = "" });
            _log.Add("nav.workflow", $"{progress.Done + 1}/{progress.Total} · {pass.Round}/{pass.Repeat}");
            if (step.Count == 0) await Wait("task.wait", seconds);
            else
            {
                var result = await ExecuteQueue(queue, token, create, pass.Index, step.Count, progress, Record);
                step.FinalizeOutputs(env, result == QueueResult.UnresolvedLines);
                if (result != QueueResult.Done)
                {
                    if (!step.Skip) throw new DataError("task.failed");
                    Publish(progress with { Skipped = progress.Skipped + 1 });
                    _log.Add("wf.skipped");
                }
            }
            Publish(progress with { Done = progress.Done + 1 });
            if (step.Count > 0 && queue[pass.Index] is { Lines: not null } batch &&
                pass.Group.AllLinesHeld(queue, pass.Start, batch.Plugin, _journal.OpenLines(batch.Plugin)))
            {
                // Skip only this exhausted group. Later tasks still run, but leave the game open for review.
                idleStart = pass.Start;
                Publish(progress with { Done = progress.Done + pass.Remaining });
                _log.Add("wf.idle");
                continue;
            }
            if (progress.Done < progress.Total - (progress.Skipped > 0 && workflow.Shutdown > 0 ? 1 : 0))
                await Wait("wf.gap", pass.Gap);
        }

        bool power = workflow.Shutdown > 0 && progress.Skipped == 0 && idleStart < 0;
        if (workflow.Shutdown > 0 && !power)
        {
            _log.Add("wf.cancelledPower");
            Publish(progress with { Done = progress.Done + 1, Skipped = progress.Skipped + 1 });
        }
        if (power)
        {
            if (shutdown == null) throw new DataError("wf.cancelledPower");
            finished();
            await Wait("task.shutdown", workflow.Shutdown);
        }
        while (true)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (_state == RunState.Running)
                {
                    if (power)
                    {
                        shutdown!();
                        Publish(progress with { Done = progress.Total });
                    }
                    Publish(progress with { Finished = DateTimeOffset.Now });
                    _state = RunState.Done;
                    _log.Add(progress.Skipped > 0 ? "task.partial" : "task.done");
                    return;
                }
            }
            await Task.Delay(100, token);
        }
    }
}
