using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Apap.Core;

public sealed record HistoryRow(long Id, DateTimeOffset Time, string Plugin, string RouteName, string Status,
    int GoalIndex, int GoalCount, long DurationMs, string RouteId = "", string MapId = "", string Reason = "",
    int CompletedActions = 0)
{
    public HistoryRow Finish(string status, ProgressView live, long durationMs, string reason) => this with
    {
        Status = status, DurationMs = durationMs, GoalIndex = live.GoalIndex, CompletedActions = live.CompletedActions,
        Reason = status is "task.failed" or "task.unavailable" or "task.partial" ? reason : ""
    };
}
public sealed record Discovery(long Id, DateTimeOffset Time, string Kind, WorldPoint Position,
    string MapId, string Source, string Detail, string? Review = null, string Plugin = "")
{
    public string? SceneImage { get; init; }
    public bool Unlocated { get; init; }
}
public sealed record ResultPage<T>(long Total, IReadOnlyList<T> Items);
public sealed record DiscoverySpan(WorldPoint Start, WorldPoint End);
public sealed record DiscoveryProof(string Track, string[] Peers, long FirstMs, long LastMs,
    WorldPoint? FirstPoint, WorldPoint? LastPoint, string? Image = null, WorldPoint? Origin = null, bool Unlocated = false,
    DiscoverySpan? Estimate = null)
{
    public string[]? Aliases { get; init; }
    // Carry the other original circle centres into the later map-wide review.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorldPoint[]? OverlapPoints { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SceneImage { get; init; }
    // A second proximity-only pass must not erase an unmatched icon from a counted frame.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EggRemainder { get; init; }
    internal static DiscoveryProof? Decode(string json)
    {
        if (json.Length == 0) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<DiscoveryProof>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
public readonly record struct TrackPoint(double X, double Y, bool Pulse = false, int ScanMeters = 0);
public sealed record TrackPage(IReadOnlyList<TrackPoint> Points, long? Before);
/// <summary>One writer. The control loop hands off only changes in progress and sparse measured samples.</summary>
public sealed partial class RunJournal : IAsyncDisposable
{
    private readonly string _connection;
    private readonly RecentLog _log;
    private readonly Channel<Action<SqliteConnection>> _pending = Channel.CreateBounded<Action<SqliteConnection>>(
        new BoundedChannelOptions(2048) { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task _writer;
    private Exception? _writeFailure;
    // Only the execution worker changes these totals. A following round sees queued writes immediately.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateOnly Day, int Count, long LastMs)> _completed = new();

    public string DirectoryPath { get; }
    public Func<long, bool>? IsNewDiscovery { get; init; }

    public RunJournal(string directory, RecentLog log)
    {
        _log = log;
        DirectoryPath = Directory.CreateDirectory(directory).FullName;
        _connection = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory, "runs.sqlite3"), DefaultTimeout = 3
        }.ToString();
        using var db = Open();
        Execute(db, """
            PRAGMA journal_mode=WAL;
            PRAGMA journal_size_limit=8388608;
            CREATE TABLE IF NOT EXISTS module_log (attempt INTEGER PRIMARY KEY, flow TEXT, payload TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS module_flow ON module_log(flow, attempt);
            CREATE TABLE IF NOT EXISTS runs (
                id INTEGER PRIMARY KEY, started INTEGER NOT NULL, plugin TEXT NOT NULL,
                label TEXT NOT NULL, status TEXT NOT NULL, goal INTEGER NOT NULL DEFAULT 0,
                total INTEGER NOT NULL, duration INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS samples (
                id INTEGER PRIMARY KEY, run INTEGER NOT NULL, x REAL NOT NULL, y REAL NOT NULL);
            CREATE INDEX IF NOT EXISTS runs_plugin_id ON runs(plugin,id);
            CREATE INDEX IF NOT EXISTS sample_run ON samples(run,id);
            CREATE TABLE IF NOT EXISTS discoveries (
                id INTEGER PRIMARY KEY, time INTEGER NOT NULL, kind TEXT NOT NULL,
                x REAL NOT NULL, y REAL NOT NULL, map TEXT NOT NULL, origin TEXT NOT NULL, note TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS discovery_map_kind_time ON discoveries(map,kind,time);
            CREATE INDEX IF NOT EXISTS discovery_origin ON discoveries(origin);
            CREATE TABLE IF NOT EXISTS discovery_review (
                id INTEGER PRIMARY KEY REFERENCES discoveries(id) ON DELETE CASCADE, state TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS discovery_quality (id INTEGER PRIMARY KEY REFERENCES discoveries(id) ON DELETE CASCADE,
                rank INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS discovery_proof (
                id INTEGER PRIMARY KEY REFERENCES discoveries(id) ON DELETE CASCADE, track TEXT NOT NULL, proof TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS proof_track ON discovery_proof(track);
            CREATE TABLE IF NOT EXISTS discovery_matches (
                hint INTEGER PRIMARY KEY REFERENCES discoveries(id) ON DELETE CASCADE,
                anchor INTEGER NOT NULL REFERENCES discoveries(id) ON DELETE CASCADE);
            CREATE TABLE IF NOT EXISTS cycles (
                name TEXT NOT NULL, day TEXT NOT NULL, result TEXT NOT NULL, PRIMARY KEY(name,day));
            CREATE TABLE IF NOT EXISTS line_events (
                id INTEGER PRIMARY KEY, time INTEGER NOT NULL, scope TEXT NOT NULL, line TEXT NOT NULL,
                kind TEXT NOT NULL, note TEXT NOT NULL, x REAL, y REAL, image TEXT NOT NULL, state TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS line_events_scope ON line_events(scope,kind,state,time);
            DROP TABLE IF EXISTS held_lines;
            CREATE TABLE IF NOT EXISTS completions (
                run INTEGER NOT NULL, goal INTEGER NOT NULL, subject TEXT NOT NULL, day TEXT NOT NULL, at_ms INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS completions_run ON completions(run);
            CREATE INDEX IF NOT EXISTS completions_day ON completions(day);
            CREATE TABLE IF NOT EXISTS batches (
                id INTEGER NOT NULL, plugin TEXT NOT NULL, started INTEGER NOT NULL, selection TEXT NOT NULL,
                closed INTEGER NOT NULL DEFAULT 0, PRIMARY KEY(id,plugin));
            CREATE TABLE IF NOT EXISTS batch_plans (
                batch INTEGER NOT NULL, slot INTEGER NOT NULL, snapshot TEXT NOT NULL, PRIMARY KEY(batch,slot));
            UPDATE batches SET closed=2 WHERE closed=0;
            -- The farm batch used to be called farm, before the farm task arrived.
            UPDATE line_events SET scope='farm_shiny' WHERE scope='farm';
            UPDATE discoveries SET origin='farm_shiny:' || substr(origin, 6) WHERE origin LIKE 'farm:%';
            UPDATE line_events SET note='farmShiny.hit.' || substr(note, 10) WHERE note LIKE 'farm.hit.%';
            UPDATE discoveries SET note='farmShiny.hit.' || substr(note, 10) WHERE note LIKE 'farm.hit.%';
            """);
        // Existing installations keep their runs and samples. New rows carry stable route and map identities.
        foreach (var column in new[] { "route_id", "map_id", "reason", "timing_key", "profile", "archive_name", "archive_version" })
        {
            using var check = Query(db, "SELECT count(*) FROM pragma_table_info('runs') WHERE name=$0", column);
            if ((long)check.ExecuteScalar()! == 0)
                Execute(db, $"ALTER TABLE runs ADD COLUMN {column} TEXT NOT NULL DEFAULT ''");
        }
        foreach (var column in new[] { "pulse", "seq", "sample_day", "scan_m" })
        {
            using var check = Query(db, "SELECT count(*) FROM pragma_table_info('samples') WHERE name=$0", column);
            if ((long)check.ExecuteScalar()! == 0)
                Execute(db, $"ALTER TABLE samples ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0");
        }
        foreach (var column in new[] { "batch", "slot", "iteration", "retry", "interrupted_at" })
        {
            using var check = Query(db, "SELECT count(*) FROM pragma_table_info('runs') WHERE name=$0", column);
            if ((long)check.ExecuteScalar()! == 0)
                Execute(db, $"ALTER TABLE runs ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0");
        }
        // NULL means no terminal snapshot (older versions or a still-running attempt). Zero is a real count.
        using (var check = Query(db, "SELECT count(*) FROM pragma_table_info('runs') WHERE name='completed_actions'"))
            if ((long)check.ExecuteScalar()! == 0) Execute(db, "ALTER TABLE runs ADD COLUMN completed_actions INTEGER");
        // Recovery time is a conservative retention boundary, not measured task duration.
        Execute(db, "UPDATE runs SET status='task.interrupted', interrupted_at=$0 WHERE status='task.running'",
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Execute(db, "CREATE INDEX IF NOT EXISTS runs_batch ON runs(plugin,batch,id)");
        InitializeArchive(db);
        var today = GameDay.Today;
        using (var counts = Query(db, """
            SELECT subject, sum(at_ms >= $0), max(at_ms) FROM completions WHERE day >= $1 GROUP BY subject
            """, GameDay.Start(today).ToUnixTimeMilliseconds(), today.AddDays(-1).ToString("O")))
        using (var rows = counts.ExecuteReader())
            while (rows.Read()) _completed[rows.GetString(0)] = (today, rows.GetInt32(1), rows.GetInt64(2));
        _writer = Task.Run(WriteLoop);
    }

    // Capture committed WAL pages in a single portable database without stopping the writer.
    public async Task BackupAsync(string destination, CancellationToken cancel)
    {
        await FlushAsync(cancel).ConfigureAwait(false);
        cancel.ThrowIfCancellationRequested();
        using var source = Open();
        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = destination, Pooling = false }.ToString());
        copy.Open();
        source.BackupDatabase(copy);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connection);
        db.Open();
        Execute(db, "PRAGMA foreign_keys = ON;");
        return db;
    }

    private static SqliteCommand Query(SqliteConnection db, string sql, params object?[] args)
    {
        var command = db.CreateCommand();
        command.CommandText = sql;
        for (int i = 0; i < args.Length; i++) command.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return command;
    }

    private static void Execute(SqliteConnection db, string sql, params object?[] args)
    {
        using var command = Query(db, sql, args);
        command.ExecuteNonQuery();
    }

    private async Task WriteLoop()
    {
        try
        {
            using var db = Open();
            await foreach (var write in _pending.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { write(db); }
                catch (Exception error) when (error is SqliteException or System.Text.Json.JsonException
                    or NotSupportedException or ArgumentException or DataError)
                {
                    Interlocked.CompareExchange(ref _writeFailure, error, null);
                    _log.Add("storage.writeFailed", error is SqliteException sql ? sql.SqliteErrorCode.ToString() : error.GetType().Name);
                }
            }
        }
        catch (Exception error)
        {
            _pending.Writer.TryComplete(error);
            _log.Add("storage.writeFailed", RecentLog.ExceptionDetail(error));
            throw;
        }
    }

    private void Enqueue(Action<SqliteConnection> write, bool sample = false)
    {
        if (_pending.Writer.TryWrite(write)) return;
        if (!sample) Interlocked.CompareExchange(ref _writeFailure, new DataError("storage.backlog"), null);
        _log.Add("storage.backlog");
    }

    // Only at attempt/batch boundaries and explicit barriers, never on the frame path.
    private async ValueTask EnqueueAsync(Action<SqliteConnection> write, CancellationToken cancel = default)
    {
        try { await _pending.Writer.WriteAsync(write, cancel).ConfigureAwait(false); }
        catch (ChannelClosedException error)
        {
            _log.Add("storage.writeFailed", error.GetType().Name);
            throw new DataError("storage.writeFailed", error);
        }
    }

    public ModuleLog[] FlowLogs(Guid flow, int page)
    {
        using var db = Open();
        using var command = Query(db, """
            SELECT payload FROM module_log WHERE flow=$0 ORDER BY attempt LIMIT 51 OFFSET $1
            """, flow.ToString(), Math.Max(0L, page) * 50);
        using var reader = command.ExecuteReader();
        var items = new List<ModuleLog>();
        while (reader.Read())
            items.Add(System.Text.Json.JsonSerializer.Deserialize<ModuleLog>(reader.GetString(0), JsonFile.Options)!);
        return items.ToArray();
    }

    public Func<string>? CurrentProfile { get; init; }
    private string Profile => CurrentProfile?.Invoke() ?? "";

    internal ValueTask WriteAttemptAsync(HistoryRow run, RunSlot slot, ModuleLog? entry = null,
        string? timingKey = null, CancellationToken cancel = default, string? archiveVersion = null,
        ObservationPeriod? observations = null)
    {
        string profile = Profile;
        return EnqueueAsync(db =>
        {
            // Creation or cancellation may precede the first running row. Both terminal records commit together.
            string? payload = entry == null ? null : System.Text.Json.JsonSerializer.Serialize(entry, JsonFile.Options);
            using var tx = db.BeginTransaction();
            using var save = Query(db, """
                INSERT INTO runs (id,started,plugin,label,status,total,route_id,map_id,batch,slot,iteration,retry,profile,
                    goal,duration,reason,timing_key,completed_actions,archive_name,archive_version)
                VALUES ($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,
                    coalesce((SELECT name FROM archive_active WHERE profile=$12),''),$18)
                ON CONFLICT(id) DO UPDATE SET status=excluded.status,goal=excluded.goal,duration=excluded.duration,
                    reason=excluded.reason,timing_key=excluded.timing_key,completed_actions=excluded.completed_actions
                WHERE runs.status='task.running' AND excluded.status<>'task.running' AND runs.started=excluded.started
                """, run.Id, run.Time.ToUnixTimeMilliseconds(), run.Plugin, run.RouteName, run.Status, run.GoalCount,
                run.RouteId, run.MapId, slot.Batch, slot.Index, slot.Round, slot.Retry, profile, run.GoalIndex,
                run.DurationMs, run.Reason, timingKey ?? "", entry?.CompletedActions, archiveVersion ?? "");
            save.Transaction = tx;
            if (save.ExecuteNonQuery() != 1) throw new DataError("storage.writeFailed");
            if (observations != null) StoreObservations(db, tx, observations);
            if (entry != null)
            {
                using var module = Query(db, "INSERT INTO module_log(attempt,flow,payload) VALUES ($0,$1,$2)",
                    run.Id, entry.FlowId?.ToString(), payload);
                module.Transaction = tx;
                module.ExecuteNonQuery();
            }
            tx.Commit();
        }, cancel);
    }

    public ILookup<string, long> RecentDurations(string plugin)
    {
        using var db = Open();
        using var query = Query(db, """
            SELECT timing_key,duration FROM runs WHERE plugin=$0 AND timing_key<>'' AND duration>0
            ORDER BY id DESC LIMIT 512
            """, plugin);
        using var rows = query.ExecuteReader();
        var samples = new List<(string Key, long Duration)>();
        while (rows.Read()) samples.Add((rows.GetString(0), rows.GetInt64(1)));
        return samples.ToLookup(sample => sample.Key, sample => sample.Duration);
    }

    public void Sample(long run, TrackPoint point, long sequence)
    {
        int day = GameDay.Today.DayNumber;
        Enqueue(db => Execute(db, "INSERT INTO samples(run,x,y,pulse,seq,sample_day,scan_m) VALUES($0,$1,$2,$3,$4,$5,$6)",
            run, point.X, point.Y, point.Pulse ? 1 : 0, sequence, day, point.ScanMeters), sample: true);
    }

    // Older samples have no day stamp. Only attribute those to the day their run started.
    public IEnumerable<(long Id, long Run, string Plugin, TrackPoint Point)> DailySamples(
        string map, string profile, DateOnly day, long after)
    {
        var start = GameDay.Start(day);
        using var db = Open();
        using var cmd = Query(db, """
            SELECT s.id,s.run,r.plugin,s.x,s.y,s.pulse,s.scan_m FROM runs r
            CROSS JOIN samples s ON s.run=r.id
            WHERE r.map_id=$0 AND r.profile=$1 AND r.started<$2
              AND r.archive_name=coalesce((SELECT name FROM archive_active WHERE profile=$1),'')
              AND (r.started+r.duration >= $3 OR r.status='task.running')
              AND s.id>$4 AND (s.sample_day=$5 OR (s.sample_day=0 AND r.started >= $3))
            ORDER BY s.id
            """, map, profile, start.AddDays(1).ToUnixTimeMilliseconds(), start.ToUnixTimeMilliseconds(), after, day.DayNumber);
        using var rows = cmd.ExecuteReader();
        while (rows.Read())
            yield return (rows.GetInt64(0), rows.GetInt64(1), rows.GetString(2),
                new(rows.GetDouble(3), rows.GetDouble(4), rows.GetBoolean(5), rows.GetInt32(6)));
    }

    // The route badges and resume switch share the latest finished attempt in the same game day.
    public Dictionary<string, bool> RouteResults(string plugin)
    {
        var start = GameDay.Start(GameDay.Today);
        using var db = Open();
        using var cmd = Query(db, """
            SELECT route_id, status, goal, total FROM runs
            WHERE plugin=$1 AND profile=$2 AND route_id<>'' AND status<>'task.running' AND started >= $0 AND started < $3
            ORDER BY started DESC, id DESC
            """, start.ToUnixTimeMilliseconds(), plugin, Profile, start.AddDays(1).ToUnixTimeMilliseconds());
        using var rows = cmd.ExecuteReader();
        var results = new Dictionary<string, bool>();
        while (rows.Read())
            results.TryAdd(rows.GetString(0), rows.GetString(1) == "task.done" && rows.GetInt32(2) >= rows.GetInt32(3));
        return results;
    }

    public (int Count, long LastMs) Completions(string subject, DateOnly day)
    {
        var prior = _completed.GetValueOrDefault(ProgressKeys.Store(Profile, subject));
        return (prior.Day == day ? prior.Count : 0, prior.LastMs);
    }

    // Read once after the attempt barrier. The live cache only retains the latest game day.
    public int CountCompletions(string subject, DateOnly first, DateOnly last)
    {
        using var db = Open();
        using var command = Query(db, "SELECT count(*) FROM completions WHERE subject=$0 AND day BETWEEN $1 AND $2",
            ProgressKeys.Store(Profile, subject), first.ToString("O"), last.ToString("O"));
        return (int)(long)command.ExecuteScalar()!;
    }

    public int Complete(long run, int goal, string subject, DateTimeOffset at)
    {
        var day = GameDay.Of(at);
        string key = ProgressKeys.Store(Profile, subject);
        var prior = _completed.GetValueOrDefault(key);
        int count = prior.Day == day ? prior.Count + 1 : 1;
        long ms = at.ToUnixTimeMilliseconds();
        _completed[key] = (day, count, ms);
        Enqueue(db => Execute(db, "INSERT INTO completions VALUES ($0,$1,$2,$3,$4)",
            run, goal, key, day.ToString("O"), ms));
        return count;
    }

    public void RecordCycle(string name, DateOnly day, string result, bool replaceExisting)
    {
        string key = ProgressKeys.Store(Profile, name);
        Enqueue(db => Execute(db, """
            INSERT INTO cycles VALUES($0,$1,$2)
            ON CONFLICT(name,day) DO UPDATE SET result=excluded.result WHERE $3
            """, key, day.ToString("O"), result, replaceExisting));
    }

    public Dictionary<string, string> Cycles(DateOnly day)
    {
        using var db = Open();
        using var command = Query(db, "SELECT name,result FROM cycles WHERE day=$0", day.ToString("O"));
        using var rows = command.ExecuteReader();
        var result = new Dictionary<string, string>();
        string profile = Profile;
        while (rows.Read())
            if (ProgressKeys.Read(profile, rows.GetString(0)) is { } name) result[name] = rows.GetString(1);
        return result;
    }

    // Store one row per independently measured track. Upgrading a track must never consume
    // another track's evidence. Legacy and weaker rows remain available for inspection.
    public void RecordDiscovery(string origin, string kind, WorldPoint point, string mapId, string detail, int quality,
        DiscoveryProof? proof = null, DateTimeOffset? observed = null, string? previewKind = null, Action<long>? inserted = null)
    {
        var now = observed ?? DateTimeOffset.Now;
        var reset = GameDay.Start(GameDay.Of(now));
        long start = reset.ToUnixTimeMilliseconds();
        long end = reset.AddDays(1).ToUnixTimeMilliseconds();
        string token = proof?.Track ?? Guid.NewGuid().ToString("N");
        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) return;
        Enqueue(db =>
        {
            using var tx = db.BeginTransaction();
            using var find = Query(db, """
                SELECT d.id,q.rank,d.x,d.y,p.proof FROM discovery_proof p
                JOIN discoveries d ON p.id=d.id JOIN discovery_quality q ON d.id=q.id
                WHERE p.track=$0 AND d.map=$1 AND d.kind IN ($2,$6) AND d.origin=$3
                  AND d.time >= $4 AND d.time < $5
                """, token, mapId, kind, origin, start, end, previewKind ?? kind);
            find.Transaction = tx;
            long? id = null;
            int prior = -1;
            using (var row = find.ExecuteReader())
                if (row.Read())
                {
                    id = row.GetInt64(0);
                    prior = row.GetInt32(1);
                    // A preview is not a measured anchor. Only its own stronger fix may replace it.
                    if (quality < prior && proof?.Estimate != null) return;
                    if (point.DistanceTo(new(row.GetDouble(2), row.GetDouble(3))) > 10 &&
                        !(quality > prior && (previewKind != null || proof is { Estimate: null, Unlocated: false }) &&
                          DiscoveryProof.Decode(row.GetString(4))?.Estimate != null)) return;
                }
            if (quality > prior)
            {
                using var change = Query(db, """
                    INSERT INTO discoveries(time,kind,x,y,map,origin,note,id) VALUES ($0,$1,$2,$3,$4,$5,$6,$7)
                    ON CONFLICT(id) DO UPDATE SET time=$0, kind=$1, x=$2, y=$3, note=$6 RETURNING id
                    """, now.ToUnixTimeMilliseconds(), kind, point.X, point.Y, mapId, origin, detail, id);
                change.Transaction = tx;
                id = (long)change.ExecuteScalar()!;
                using var rank = Query(db, "INSERT OR REPLACE INTO discovery_quality(id,rank) VALUES($0,$1)", id, quality);
                rank.Transaction = tx;
                rank.ExecuteNonQuery();
            }
            using var evidence = Query(db, """
                INSERT INTO discovery_proof(id,track,proof) VALUES($0,$1,$2)
                ON CONFLICT(id) DO UPDATE SET proof=excluded.proof
                """, id, token, proof == null ? "" : System.Text.Json.JsonSerializer.Serialize(proof));
            evidence.Transaction = tx;
            evidence.ExecuteNonQuery();
            tx.Commit();
            Interlocked.Increment(ref _revision);
            if (prior < 0) inserted?.Invoke(id!.Value);
            if ((prior < 0 || previewKind != null && previewKind != kind && prior <= 2) && proof?.Unlocated != true &&
                (IsNewDiscovery?.Invoke(id!.Value) ?? true))
                _log.Add(kind, proof?.Estimate == null ? $"{point.X:F1}, {point.Y:F1}" : "");
        });
    }

    public Discovery Mark(string kind, WorldPoint point, string mapId, string source, string detail)
    {
        using var db = Open();
        var now = DateTimeOffset.Now;
        using var tx = db.BeginTransaction();
        using var cmd = Query(db, """
            INSERT INTO discoveries(time,kind,x,y,map,origin,note) VALUES($0,$1,$2,$3,$4,$5,$6) RETURNING id
            """, now.ToUnixTimeMilliseconds(), kind, point.X, point.Y, mapId, source, detail);
        cmd.Transaction = tx;
        long id = (long)cmd.ExecuteScalar()!;
        AssignArchive(db, tx, id);
        tx.Commit();
        Interlocked.Increment(ref _revision);
        return new(id, now, kind, point, mapId, source, detail);
    }

    public bool DeleteMark(long id)
    {
        using var db = Open();
        using var cmd = Query(db, "DELETE FROM discoveries WHERE id=$0 AND kind='discovery.manual'", id);
        int removed = cmd.ExecuteNonQuery();
        if (removed > 0) Interlocked.Increment(ref _revision);
        return removed > 0;
    }

    private ResultPage<T> Page<T>(string table, int page, int size, Func<SqliteDataReader, T> convert,
        params object[] filters)
    {
        using var db = Open();
        size = Math.Clamp(size, 1, 100);
        using var count = Query(db, $"SELECT COUNT(*) FROM {table}", filters);
        long total = (long)count.ExecuteScalar()!;
        using var cmd = Query(db, $"SELECT * FROM {table} ORDER BY id DESC LIMIT $limit OFFSET $offset", filters);
        cmd.Parameters.AddWithValue("$limit", size);
        cmd.Parameters.AddWithValue("$offset", (Math.Max(1, page) - 1L) * size);
        using var reader = cmd.ExecuteReader();
        List<T> items = [];
        while (reader.Read()) items.Add(convert(reader));
        return new(total, items);
    }

    private static DateTimeOffset Local(long stamp) => DateTimeOffset.FromUnixTimeMilliseconds(stamp).ToLocalTime();
    private static HistoryRow HistoryItem(SqliteDataReader r) =>
        new(r.GetInt64(0), Local(r.GetInt64(1)), r.GetString(2), r.GetString(3),
            r.GetString(4), r.GetInt32(5), r.GetInt32(6), r.GetInt64(7), r.GetString(r.GetOrdinal("route_id")),
            r.GetString(r.GetOrdinal("map_id")), r.GetString(r.GetOrdinal("reason")),
            r.GetInt32(r.GetOrdinal("completed")));

    private const string RunsWithCounts =
        "(SELECT runs.*, coalesce(completed_actions, (SELECT count(*) FROM completions WHERE run=runs.id)) AS completed FROM runs)";

    public ResultPage<HistoryRow> History(int page, int size, string? plugin = null, string? profile = null) =>
        plugin != null && profile != null
            ? Page(RunsWithCounts + " WHERE plugin=$0 AND profile=$1", page, size, HistoryItem, plugin, profile)
            : plugin == null ? Page(RunsWithCounts, page, size, HistoryItem)
            : Page(RunsWithCounts + " WHERE plugin=$0", page, size, HistoryItem, plugin);

    public ResultPage<HistoryRow> OtherHistory(int page, int size, params string[] excluded) =>
        Page(RunsWithCounts + " WHERE plugin NOT IN (SELECT value FROM json_each($0))",
            page, size, HistoryItem, System.Text.Json.JsonSerializer.Serialize(excluded));

    public HistoryRow? LastFinished(string plugin)
    {
        using var db = Open();
        using var cmd = Query(db, $"""
            SELECT * FROM {RunsWithCounts} WHERE plugin=$0 AND profile=$1 AND status<>'task.running'
            ORDER BY started DESC, id DESC LIMIT 1
            """, plugin, Profile);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? HistoryItem(reader) : null;
    }

    public TrackPage Track(long id, long? before, long? through = null)
    {
        const int size = 2048;
        using var db = Open();
        using var cmd = Query(db, """
            SELECT id,x,y,pulse,scan_m FROM samples WHERE run=$0 AND id<$1 AND seq<=$2 ORDER BY id DESC LIMIT $3
            """, id, before ?? long.MaxValue, through ?? long.MaxValue, size + 1);
        using var reader = cmd.ExecuteReader();
        List<TrackPoint> points = [];
        long oldest = 0;
        while (points.Count < size && reader.Read())
        {
            oldest = reader.GetInt64(0);
            points.Add(new(reader.GetDouble(1), reader.GetDouble(2), reader.GetBoolean(3), reader.GetInt32(4)));
        }
        points.Reverse();
        return new(points, points.Count == size && reader.Read() ? oldest : null);
    }

    public async ValueTask DisposeAsync()
    {
        _pending.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }
}
