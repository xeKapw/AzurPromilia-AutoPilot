using Apap.Core;

namespace Apap.Games.AzurPromilia;

public sealed record NestPlan(int Number, int[] Seconds, int Scroll, DateTimeOffset Checked,
    DateTimeOffset? Ends, DateTimeOffset Visit);

public sealed record BuildingPosition(string Kind, int Number, int Scroll, DateTimeOffset? LastSeen = null);

public sealed record HomeVisit(string Module, int Number, DateTimeOffset At, Job Job, bool Estimated);

public sealed record HomeIndex(int Mill = 0, DateTimeOffset Scanned = default, NestPlan[]? Nests = null,
    int MillScroll = 0, DateTimeOffset MillChecked = default,
    BuildingPosition[]? Buildings = null, DateTimeOffset BuildingsChecked = default,
    string? SmeltCandidates = null, DateTimeOffset SmeltVerified = default, HomeVisit[]? Visits = null,
    DateOnly? SeedDay = null, DateTimeOffset? SeedAdded = null, DateOnly? SeedPurchaseDay = null);

// Accessed under the workbench control lock. A stopped worker must not re-arm a visit.
public sealed class HomeAlarm
{
    private long _generation;
    public HomeVisit[] Visits { get; private set; } = [];
    public DateTimeOffset? Due => Visits.Length == 0 ? null : Group().Last().At;
    private IEnumerable<HomeVisit> Group() => Visits.TakeWhile(v => v.At - Visits[0].At <= TimeSpan.FromMinutes(5));
    public void Restore(IEnumerable<HomeVisit> visits) => Visits = visits.OrderBy(v => v.At).ToArray();
    public void ApplyOptions(long generation, HomeOptions options)
    {
        if (generation != _generation || Visits.Length == 0) return;
        Visits = Visits.Where(v => !options.Modules.Contains(v.Module) || options.Repeats(v.Module)).ToArray();
    }
    public void Schedule(long generation, HomeVisit visit)
    {
        if (generation != _generation || visit.Number <= 0 || visit.Job.Home?.Repeats(visit.Module) != true) return;
        var others = Visits.Where(v => v.Module != visit.Module || v.Number != visit.Number);
        Restore(visit.At == default ? others : others.Append(visit));
    }

    // Keep the group durable until each building reports its replacement or an empty queue.
    public Job[] DueGroup(DateTimeOffset now, long generation)
    {
        if (generation != _generation || Visits.Length == 0 || Due > now) return [];
        return Group().Select(v => v.Job with { Building = v.Number, Rounds = 1, Rescan = false,
            Home = v.Job.Home! with { Modules = [v.Module], Harvest = false } }).ToArray();
    }
    public long Generation => _generation;
    public long NewRun() => ++_generation;
    public void Cancel()
    {
        _generation++;
        Visits = [];
    }

}

public sealed class HomeSchedule
{
    public volatile HomeIndex Index = new();

    public static bool WaitForNest(string page, string? overlay, bool transition, bool resultVisible) =>
        !resultVisible && (overlay is "ap.unknown" or "ap.blocker" or "ap.settlement" ||
            overlay == null && (transition || page == "ap.unknown"));

    public static int RowStart(IEnumerable<(int Number, int Column)> labels)
    {
        var rows = labels.Where(p => p.Number is > 0 and <= 400 && (p.Number - 1) % 4 == p.Column)
            .Select(p => p.Number - p.Column).Distinct().ToArray();
        return rows.Length == 1 ? rows[0] : 0;
    }

    // Label centres relative to the building list at 1080p. The second row can confirm a covered first row.
    public static bool AtListTop(int first, double labelOffset) => first switch
    {
        1 => Math.Abs(labelOffset - 52) <= 14,
        5 => Math.Abs(labelOffset - 360) <= 14,
        _ => false
    };

    public static int Duration(string text, string[] units)
    {
        if (units.Length != 5) return 0;
        text = text.Replace(units[3], units[2]).Replace(units[4], units[0]);
        if (text.StartsWith("00", StringComparison.Ordinal) && text.Length >= 4 && char.IsAsciiDigit(text[2])) text = text[1..];
        int total = 0, digits = 0, value = 0, previous = 3601;
        foreach (char c in text)
        {
            if (c is >= '0' and <= '9')
            {
                if (++digits > 2) return 0;
                value = value * 10 + c - '0';
                continue;
            }
            int factor = Array.IndexOf(units, c.ToString()) switch { 0 => 60, 1 => 1, 2 => 3600, _ => 0 };
            if (digits == 0 || factor == 0 || factor >= previous || factor < 3600 && value >= 60) return 0;
            total += value * factor;
            previous = factor;
            digits = value = 0;
        }
        return digits == 0 && total <= 86400 ? total : 0;
    }

    public static int[] MeasurementOrder(int occupied, int[] active, int[] waiting)
    {
        var order = Enumerable.Repeat(-1, occupied).ToArray();
        if (occupied == 0) return order;
        if (active.Length == 1) order[0] = active[0];
        // Only attach times to known queue positions. A missing badge must not shift later eggs.
        if (waiting.Length == occupied - 1) waiting.CopyTo(order, 1);
        else if (order[0] == 0 && waiting.All(i => i > 0 && i < occupied))
            foreach (int i in waiting) order[i] = i;
        return order;
    }

    public static bool Matches(NestPlan plan, int occupied, int completed, int remaining, DateTimeOffset now)
    {
        if (occupied != plan.Seconds.Length || completed > occupied) return false;
        if (plan.Ends == null) return true;
        double elapsed = (now - plan.Checked).TotalSeconds;
        int expected = plan.Seconds.Take(completed + 1).Sum();
        if (completed == occupied) return elapsed >= expected - 120;
        // The active clock can be unreadable. Check the completion window before measuring via egg details.
        if (remaining == 0) return elapsed >= expected - plan.Seconds[completed] - 120 && elapsed <= expected + 120;
        return Math.Abs(expected - elapsed - remaining) <= 120;
    }

    public static int[] Due(NestPlan[] plans, DateTimeOffset now) => plans
        .Where(p => p.Visit <= now.AddMinutes(10) && p.Checked <= now.AddMinutes(-5))
        .OrderBy(p => p.Scroll).Select(p => p.Number).ToArray();

    public static NestPlan? NextCompletion(NestPlan[] plans) =>
        plans.Where(p => p.Ends != null).MinBy(p => p.Ends) ?? plans.MinBy(p => p.Visit);

    public static NestPlan Plan(int number, int[] seconds, int scroll, DateTimeOffset now, int lead = 30)
    {
        int first = seconds.FirstOrDefault();
        DateTimeOffset? end = first > 0 && seconds.All(s => s > 0) ? now.AddSeconds(seconds.Sum()) : null;
        if (lead == 0 && end.HasValue) return new(number, seconds, scroll, now, end, end.Value);
        var visit = end?.AddMinutes(-lead) ?? now.AddMinutes(10);
        if (visit <= now) visit = now.AddSeconds(first + 5);
        if (visit < now.AddMinutes(5)) visit = now.AddMinutes(5);
        return new(number, seconds, scroll, now, end, visit);
    }
}
