using System.Text.Json;

namespace Apap.Core;

public sealed record JobPlan(string Name, string MapId, Func<string> Snapshot, bool ResumeByRoute = false,
    string? TimingKey = null, bool RestartOnNewDay = false)
{
    public Func<long, CancellationToken, Task>? ReviewBatch { get; init; }

    // The original selection includes lines skipped by yesterday's resume filter.
    public static int? RestartIndex(Job[] jobs, int first, int index, DateOnly started, DateTimeOffset now)
    {
        if (jobs[index].Plan?.RestartOnNewDay != true || GameDay.Of(now) <= started) return null;
        int start = index;
        while (start > first && jobs[start - 1].Plugin == jobs[index].Plugin &&
            jobs[start - 1].Plan?.RestartOnNewDay == true) start--;
        return start;
    }
}
public readonly record struct RunSlot(long Batch, int Index, int Round, int Retry)
{
    public Job[] Upcoming(Job[] selection) => selection[(Index + 1)..];

    public string? SampleKey(Job job, bool completed, bool paused, int reached, int total) =>
        completed && !paused && Retry == 0 && reached == total && total > 0 ? job.Plan?.TimingKey : null;
}
public sealed record PlannedJob(int Index, string RouteId, string Name, string MapId, int Rounds);
public sealed record Attempt(int Index, int Round, int Retry, HistoryRow Run);
public sealed record RunBatch(long Id, DateTimeOffset Time, int Closed, bool Legacy, PlannedJob[] Jobs, List<Attempt> Attempts);

public sealed partial class RunJournal
{
    private sealed class BatchScope(Func<ValueTask> close) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => close();
    }

    internal async ValueTask<IAsyncDisposable> BeginBatchAsync(long id, Job[] selection, CancellationToken cancel)
    {
        long started = DateTimeOffset.Now.ToUnixTimeMilliseconds();
        await EnqueueAsync(db =>
        {
            var entries = selection.Select((job, index) => new PlannedJob(index, job.Lines?.FirstOrDefault() ?? job.RouteId,
                job.Plan?.Name ?? job.RouteId, job.Plan?.MapId ?? "", job.Rounds)).ToArray();
            foreach (var group in entries.GroupBy(entry => selection[entry.Index].Plugin))
                Execute(db, "INSERT INTO batches(id,plugin,started,selection) VALUES ($0,$1,$2,$3)",
                    id, group.Key, started, JsonSerializer.Serialize(group.ToArray()));
        }, cancel).ConfigureAwait(false);
        foreach (var (job, index) in selection.Select((job, i) => (job, i)))
        {
            if (job.Plan is not { } plan) continue;
            await EnqueueAsync(db => Execute(db, "INSERT INTO batch_plans VALUES ($0,$1,$2)",
                id, index, plan.Snapshot())).ConfigureAwait(false);
        }
        return new BatchScope(() => EnqueueAsync(db => Execute(db, "UPDATE batches SET closed=1 WHERE id=$0", id)));
    }

    // Include all queued writes from the previous attempt before a map fetches its track.
    public async Task FlushAsync(CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var ready = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await EnqueueAsync(_ =>
            {
                if (token.IsCancellationRequested) return;
                ready.SetResult(Interlocked.Exchange(ref _writeFailure, null));
            }, token).ConfigureAwait(false);
            if (await ready.Task.WaitAsync(token).ConfigureAwait(false) is { } error)
                throw new DataError("storage.writeFailed", error);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(); }
    }

    public string? PlanSnapshot(long batch, int index)
    {
        using var db = Open();
        using var query = Query(db, "SELECT snapshot FROM batch_plans WHERE batch=$0 AND slot=$1", batch, index);
        return query.ExecuteScalar() as string;
    }

    // Page the queue starts first. Runs without a persisted selection have no reliable shared identity.
    public ResultPage<RunBatch> Batches(int page, int size, string plugin, string? related = null)
    {
        size = Math.Clamp(size, 1, 50);
        using var db = Open();
        const string source = """
            SELECT id,min(started),json_group_array(selection),min(closed) FROM batches
            WHERE plugin IN ($0,$1) GROUP BY id
            UNION ALL
            SELECT id,started,NULL,1 FROM runs WHERE plugin IN ($0,$1) AND batch=0
            """;
        using var count = Query(db, $"SELECT count(*) FROM ({source})", plugin, related);
        long total = (long)count.ExecuteScalar()!;
        using var list = Query(db, $"SELECT * FROM ({source}) ORDER BY id DESC LIMIT $2 OFFSET $3",
            plugin, related, size, (Math.Max(1, page) - 1L) * size);
        using var rows = list.ExecuteReader();
        List<RunBatch> result = [];
        while (rows.Read())
        {
            long id = rows.GetInt64(0);
            bool legacy = rows.IsDBNull(2);
            string filter = legacy ? "id=$2" : "batch=$2";
            using var query = Query(db, $"SELECT * FROM {RunsWithCounts} WHERE plugin IN ($0,$1) AND {filter} ORDER BY id", plugin, related, id);
            using var reader = query.ExecuteReader();
            List<Attempt> attempts = [];
            while (reader.Read())
                attempts.Add(new((int)(long)reader["slot"], Math.Max(1, (int)(long)reader["iteration"]),
                    (int)(long)reader["retry"], HistoryItem(reader)));
            PlannedJob[] jobs;
            if (legacy)
            {
                var run = attempts[0].Run;
                jobs = [new(0, run.RouteId, run.RouteName, run.MapId, 1)];
            }
            else
            {
                var selections = JsonSerializer.Deserialize<string[]>(rows.GetString(2)) ?? [];
                jobs = selections.SelectMany(json => JsonSerializer.Deserialize<PlannedJob[]>(json) ?? [])
                    .OrderBy(job => job.Index).Select(job =>
                    {
                        // Older multi-line queues only recorded the name and map on the attempt.
                        if (job.MapId.Length > 0 && job.Name.Length > 0) return job;
                        var run = attempts.LastOrDefault(a => a.Index == job.Index && a.Run.MapId.Length > 0)?.Run;
                        return run == null ? job : job with
                        {
                            MapId = job.MapId.Length > 0 ? job.MapId : run.MapId,
                            Name = job.Name.Length > 0 ? job.Name : run.RouteName
                        };
                    }).ToArray();
            }
            result.Add(new(id, Local(rows.GetInt64(1)), rows.GetInt32(3), legacy, jobs, attempts));
        }
        return new(total, result);
    }
}
