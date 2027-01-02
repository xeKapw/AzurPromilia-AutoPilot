using Apap.Core;

namespace Apap.Plugins.KiboDuel;

public sealed class DuelProgress(Job job, RunJournal journal)
{
    private const string Subject = "duel/match";
    private DateOnly? _period;

    public int GoalIndex { get; private set; }
    public int Played { get; private set; }
    public int Wins { get; private set; }
    public bool Finished => GoalIndex >= job.Quantity || Played >= job.Quantity || job.Category == "win" && Wins > 0;
    public bool WonRequiredButLost => job.Category == "win" && Finished && Wins == 0;

    public static bool UsesHistory(Job job) => job.Category is "daily" or "weekly";

    // Device preparation and pauses can carry a pending goal past the next reset.
    public void RefreshPeriod() => RefreshPeriod(GameDay.Today);

    private void RefreshPeriod(DateOnly day)
    {
        if (!UsesHistory(job)) return;
        var period = PeriodStart(day, job.Category);
        if (_period == period) return;
        GoalIndex = Math.Min(job.Quantity, journal.CountCompletions(Subject, period, day));
        _period = period;
    }

    // DateOnly day zero is a Monday. Use the game day so Monday starts at 04:00 Beijing time.
    private static DateOnly PeriodStart(DateOnly day, string category) =>
        category == "weekly" ? day.AddDays(-(day.DayNumber % 7)) : day;

    public void Record(RunContext run, bool won)
    {
        var now = DateTimeOffset.UtcNow;
        // A match belongs to the period of its settlement, including after a pause across reset.
        RefreshPeriod(GameDay.Of(now));
        run.CompleteAction(Played, Subject, now);
        Played++;
        GoalIndex++;
        if (won) Wins++;
    }
}
