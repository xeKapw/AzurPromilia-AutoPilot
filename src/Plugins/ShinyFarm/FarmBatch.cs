using Apap.Core;
using Apap.Games.AzurPromilia;
using Apap.Games.AzurPromilia.Farm;

namespace Apap.Plugins.ShinyFarm;

/// <summary>
/// The farm task: the farm lines checked on the farm page for one map, run one after another. A round
/// is over when its last line is. The task loops on its own when the job names more than one round:
/// the first line that had something to do is where the interval before the next round counts from.
/// Zero rounds loops without an end.
/// A line that gives up is named in the log and the batch goes on with the next one: the batch is
/// partial when another line ran, and unavailable when no line left its start.
/// </summary>
public sealed class FarmBatch(IReadOnlyList<Route> lines, Func<GameSession> session, RunJournal journal, FarmShots shots,
    AtlasInfo atlas, Func<GameSession, Route, int, GroundTravel, SweepCircuit?, IActivity> station,
    StationCooldowns cooldowns, Action<WorldPoint, long> onCleared) : IActivity
{
    public const string Id = "farm_shiny";
    public static readonly PluginSpec Spec = new(Id, "task.farm_shiny", "1.0.0", ["lines", "rounds", "intervalSec", "resume", "party", "farmSettings"]);

    /// <summary>A farm task names the lines it runs. They are resolved and checked before the task starts.</summary>
    public static bool Accepts(Job job) => BattlePlan.Valid(job.FarmSettings) && job.Lines is { Length: > 0 and <= 256 } named &&
        named.Distinct(StringComparer.Ordinal).Count() == named.Length && named.All(id => !string.IsNullOrWhiteSpace(id)) &&
        job.Party?.Pull is null or >= 0 and <= 3 && job.Party?.Entry is null or >= 0 and <= 3 &&
        job.Party?.Main is null or >= 1 and <= 3;

    // Lines held for a found special kibo are left out. Their engines are never built.
    private readonly IReadOnlySet<string> _held = journal.OpenLines(Id);
    private bool Held(Route line) => line.FindAction != "off" && _held.Contains(line.Id);
    private long? _finishedFrame;
    public bool RouteBoundary => _line == null && _healing == null && _restarts == 0 && _index >= 0;
    private FarmLine? _line;
    private (WorldPoint Pin, int Slots, bool Restoring)? _healing;
    private int _index = -1, _goals, _finished, _restarts;
    private bool _gaveUp, _worked, _departed;

    public string Label => LineLabel(lines);
    public static string LineLabel(IReadOnlyList<Route> lines) => lines.Count <= 3 ? string.Join(" · ", lines.Select(line => line.Name))
        : string.Join(" · ", lines.Take(2).Select(line => line.Name)) + " · +" + (lines.Count - 2);
    public string MapId => lines[0].MapId;
    // A line handles its own blocked points, so a batch is never started over as a whole.
    public int RetryLimit => 0;
    /// <summary>Goals of the lines that are not held. A round in which every line is held has nothing to do.</summary>
    public int Count => lines.Where(line => !Held(line)).Sum(FarmLine.Goals);

    private string LineDetail(int index) => $"line={lines[index].Id} index={index + 1}/{lines.Count} name={lines[index].Name}";

    public async ValueTask<StepResult> AdvanceAsync(Frame? frame, RunContext run, CancellationToken cancel)
    {
        var line = _line;
        if (line == null)
        {
            int next = _restarts > 0 || _healing != null ? _index : _index + 1;
            while (next < lines.Count && Held(lines[next]))
            {
                run.Stage("farmShiny.avoided", LineDetail(next));
                next++;
            }
            if (next >= lines.Count)
                return _gaveUp ? _worked ? StepResult.Partial : StepResult.Unavailable : StepResult.Done;
            if (_finishedFrame is { } previous && (frame == null || frame.Sequence == previous))
                return StepResult.Continue;
            _index = next;
            // Each line counts its goals from where the lines before it stopped.
            if (_restarts == 0 && _healing == null) _goals += _finished;
            run.Update(new(GoalIndex: _goals, CompletedActions: run.Live.CompletedActions, ActiveLine: lines[next].Id));
            run.Stage("farmShiny.lineStart", $"map={MapId} offset={_goals} {LineDetail(next)}");
            var game = session();
            bool last = run.LastInBatch && !lines.Skip(next + 1).Any(l => !Held(l));
            try { line = _line = new FarmLine(lines[next], game, journal, shots, atlas, station, cooldowns, onCleared, _goals, _healing, last); }
            catch { game.Dispose(); throw; }
            _healing = null;
        }
        var result = await line.AdvanceAsync(frame, run, cancel).ConfigureAwait(false);
        _departed |= line.Departed;
        if (line.RetryFromStart)
        {
            if (line.HealingRetry is { Restoring: true } || ++_restarts <= 3)
            {
                _healing = line.HealingRetry;
                run.Stage(_healing == null ? "farm.retryStart" : "farm.retryHeal", $"retry={_restarts} {LineDetail(_index)}");
                _finishedFrame = frame?.Sequence;
                line.Dispose();
                _line = null;
                return StepResult.Continue;
            }
            result = run.Unavailable("farm.deathLimit");
            run.Warn("farmShiny.lineFailed");
        }
        if (result is StepResult.Continue or StepResult.Review) return result;
        if (result is not (StepResult.Done or StepResult.Partial))
            run.Stage("farmShiny.lineFailed", $"result={result} reached={line.Reached}/{line.Count} {LineDetail(_index)}");
        _restarts = 0;
        _finishedFrame = frame?.Sequence;
        // A line that gave up counts the goals it dealt with, not the ones it never flew to.
        _finished = result == StepResult.Done && !line.FindSaved ? line.Count : line.Reached;
        if (run.Live.GoalIndex != _goals + _finished)
            run.Update(run.Live with { GoalIndex = _goals + _finished });
        // A line that had goals ran. The first of them starts the interval before the next round.
        if (_departed) run.PartEnded();
        // A line that gave up leaves the batch partial when another line ran, and unavailable when none did.
        _gaveUp |= result != StepResult.Done;
        _worked |= line.Count > 0 && (result == StepResult.Done || _departed);
        _departed = false;
        line.Dispose();
        _line = null;
        return StepResult.Continue;
    }

    public void Reset(long releasedAt)
    {
        _line?.Reset(releasedAt);
    }

    public void Resume(long releasedAt) => _line?.Resume(releasedAt);

    public void Dispose()
    {
        _line?.Dispose();
        _line = null;
    }
}
