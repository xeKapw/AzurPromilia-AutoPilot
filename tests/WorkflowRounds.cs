using Apap.Core;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void WorkflowRounds()
    {
        var lines = new FlowGroup(1, 0, [new("lines", 2, 1, 0, false, 0, false)]);
        var tail = new Workflow("plan", "test", "", [lines], 0);
        var first = new Job("farm_shiny", Lines: ["A"], Rounds: 0);
        var second = first with { Lines = ["B"] };
        tail.ValidateRounds([first, second]);
        Check(!first.EndsWorkflowStep("task.partial", true) && !second.EndsWorkflowStep("task.partial", true),
            "partial infinite maps stay in rotation after line failures");
        Check((first with { Rounds = 1 }).EndsWorkflowStep("task.partial", true) &&
            new Job("home").EndsWorkflowStep("task.partial", true), "finite partial steps still fail");
        Check(first.EndsWorkflowStep("task.unavailable", true) && first.EndsWorkflowStep("task.failed", true) &&
            !first.EndsWorkflowStep("task.failed", false), "infinite batches still respect retry exhaustion");

        var finite = (first with { Lines = ["A", "B"], Rounds = 4 }).ForRounds();
        var faults = finite.Faults!;
        var otherMap = second.ForRounds();
        Check((first with { Rounds = 1 }).ForRounds().Faults == null &&
            new Job("home", Rounds: 2).ForRounds().Faults == null && otherMap.Faults != null,
            "only repeating line batches track internal faults");
        Check(faults.Skip("A", 10) == 1 && faults.Skip("B", 10) == 1 &&
            !finite.EndsWorkflowStep("task.partial", true, 10) && finite.EndsWorkflowStep("task.partial", true, 11),
            "multiple faults defer this round only, not a later unrelated partial result");
        faults.Succeeded("B");
        Check(faults.Skip("A", 11) == 2 && !faults.Excluded("A") && faults.Skip("B", 11) == 1,
            "success clears only the corresponding line streak");
        faults.Succeeded("B");
        Check(faults.Skip("A", 12) == 3 && faults.Excluded("A") && !faults.Excluded("B") &&
            !otherMap.Faults!.Unresolved && !finite.ForRounds().Faults!.Unresolved,
            "three consecutive faults exclude one line for this map and execution only");
        var last = new Dictionary<string, object> { ["completed"] = true, ["status"] = "task.done", ["count"] = 3 };
        var env = new Dictionary<string, Dictionary<string, object>> { ["lines"] = last };
        var step = lines.Steps[0] with { Skip = true };
        step.FinalizeOutputs(env, faults.Unresolved);
        var completed = new FlowRule("lines", "completed", "eq", "true");
        Check(completed.Read(env) is false && env["lines"]["status"] is "task.partial" &&
            env["lines"]["error"] is "farmShiny.lineFault" && env["lines"]["count"] is 3 &&
            last["completed"] is true && last["status"] is "task.done" && !last.ContainsKey("error"),
            "skipped unresolved lines override the last successful map only for downstream steps");
        env["lines"] = last;
        step.FinalizeOutputs(env, false);
        Check(ReferenceEquals(env["lines"], last), "successful batches and unrelated tasks retain the last attempt");
        var failure = new Dictionary<string, object> { ["completed"] = false, ["error"] = "task.unavailable" };
        env["lines"] = failure;
        step.FinalizeOutputs(env, true);
        Check(ReferenceEquals(env["lines"], failure), "keep the last map's actual failure");

        var held = new HashSet<string> { "B" };
        Check(finite.AllLinesHeld(held) && !finite.AllLinesHeld(new HashSet<string>()) &&
            !(finite with { FarmSettings = new(FindAction: "off") }).AllLinesHeld(held),
            "stop only when all remaining lines are excluded or protected");
        var infinite = first.ForRounds();
        var looping = infinite.Faults!;
        looping.Skip("A", 20);
        looping.Succeeded("A");
        env["lines"] = last;
        step.FinalizeOutputs(env, looping.Unresolved);
        Check(ReferenceEquals(env["lines"], last), "recovered lines retain the successful map output");
        Check(!looping.Unresolved && looping.Skip("A", 21) == 1, "a completed line starts its next streak at one");
        looping.Skip("A", 22);
        looping.Skip("A", 23);
        Check(infinite.AllLinesHeld(new HashSet<string>()) && !otherMap.AllLinesHeld(new HashSet<string>()),
            "an exhausted infinite map leaves another active map runnable");

        var ignore = first with { FarmSettings = new(IgnoreErrors: true) };
        Check((ignore with { Rounds = 1 }).ForRounds().Faults == null, "ignore errors cannot change a single run");
        foreach (int rounds in new[] { 0, 4 })
        {
            var batch = (ignore with { Rounds = rounds }).ForRounds();
            var tracked = batch.Faults!;
            for (int i = 1; i <= 4; i++) Check(tracked.Skip("A", i) == i, "ignored faults still have a diagnostic count");
            step.FinalizeOutputs(env, tracked.Unresolved);
            Check(ReferenceEquals(env["lines"], last), "ignored faults retain the successful map output");
            Check(!tracked.Unresolved && !tracked.Excluded("A") && !batch.AllLinesHeld(new HashSet<string>()) &&
                batch.AllLinesHeld(new HashSet<string> { "A" }), "ignore errors retains lines but respects protected finds");
            Check(!batch.EndsWorkflowStep("task.partial", true, 4) && !batch.EndsWorkflowStep("task.partial", true, 5) &&
                batch.EndsWorkflowStep("task.unavailable", true), "ignore line failures only, not a broken batch");
        }

        void Reject(Workflow flow, params Job[] jobs)
        {
            try { flow.ValidateRounds(jobs); Check(false, "reject unreachable workflow steps"); }
            catch (DataError error) { Check(error.Key == "wf.farmShinyUnbounded", "only one infinite final batch"); }
        }
        Reject(tail with { Shutdown = 30 }, first, second);
        Reject(tail with { Groups = [lines with { Rounds = 2 }] }, first, second);
        Reject(tail with { Groups = [lines, new(1, 0, [new("wait", 0, 1, 0, false, 10, false)])] }, first, second);
        Reject(tail, first, second with { Rounds = 1 });
        Reject(tail, first, second with { IntervalSec = 60 });

        var scout = new Job("patrol");
        var duel = new Job("duel", Category: "matches", Quantity: 3);
        PluginSpec[] specs = [new("patrol", "task.patrol", "1.0.0", ["rounds"]),
            new("duel", "task.duel", "1.0.0", ["category", "quantity", "duel"]) { AllowsBindings = false }];
        var source = new FlowStep("scout", 1, 1, 0, false, 0, false);
        var binding = new FlowRule(source.Id, "count", "bind", "");
        var bound = new FlowStep("bound", 1, 1, 0, false, 0, false, Binding: binding, Target: "rounds");
        Workflow Bind(FlowStep target) => new("plan", "test", "", [new(1, 0, [source, target])], 0);
        Bind(bound).ValidateRules([scout, scout], specs);
        Bind(bound with { Binding = null }).ValidateRules([scout, duel], specs);
        foreach (var (target, jobs) in new (FlowStep, Job[])[] {
            (bound, [scout, duel]),
            (bound with { Count = 2, Binding = null, Bindings = new() { ["rounds"] = binding } }, [scout, scout, duel]) })
        {
            try { Bind(target).ValidateRules(jobs, specs); Check(false, "reject bindings to fixed inputs"); }
            catch (DataError error) { Check(error.Key == "wf.invalidVariable", "fixed inputs reject workflow bindings"); }
        }
    }
}
