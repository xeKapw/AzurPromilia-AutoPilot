namespace Apap.Core;

public sealed record DiscoveryMeasurement(Discovery Item, int Quality, DiscoveryProof? Proof);
public sealed record DiscoveryContext(Discovery Item, long? RunId, string RouteName, string? Track,
    string[]? Aliases = null);

public sealed partial class RunJournal
{
    private long _revision;
    public long DiscoveryRevision => Volatile.Read(ref _revision);

    public Dictionary<long, string> BatchMaps(long batch, string plugin)
    {
        using var db = Open();
        using var cmd = Query(db, "SELECT id,map_id FROM runs WHERE batch=$0 AND plugin=$1 AND status<>'task.running'", batch, plugin);
        using var rows = cmd.ExecuteReader();
        var maps = new Dictionary<long, string>();
        while (rows.Read()) maps.Add(rows.GetInt64(0), rows.GetString(1));
        return maps;
    }

    // Preserve both original observations. Reviewing the hint or rejecting its
    // anchor makes the hint visible again. Removing either run cascades the link.
    public async Task MatchDiscoveriesAsync(IReadOnlyDictionary<long, long> matches,
        IReadOnlyList<DiscoveryMeasurement> refinements, CancellationToken cancel)
    {
        if (matches.Count == 0 && refinements.Count == 0) return;
        await EnqueueAsync(db =>
        {
            using var tx = db.BeginTransaction();
            var unavailable = new HashSet<long>();
            foreach (var fix in refinements)
            {
                if (cancel.IsCancellationRequested) return;
                var d = fix.Item;
                using var update = Query(db, """
                    UPDATE discoveries SET kind=$0,x=$1,y=$2,note=$3 WHERE id=$4 AND map=$5 AND origin=$6
                    AND NOT EXISTS (SELECT 1 FROM discovery_review WHERE id=$4)
                    AND EXISTS (SELECT 1 FROM discovery_proof WHERE id=$4 AND track=$7)
                    AND EXISTS (SELECT 1 FROM discovery_quality WHERE id=$4 AND rank<$8)
                    """, d.Kind, d.Position.X, d.Position.Y, d.Detail, d.Id, d.MapId, d.Source, fix.Proof!.Track, fix.Quality);
                update.Transaction = tx;
                if (update.ExecuteNonQuery() != 1) { unavailable.Add(d.Id); continue; }
                using var proof = Query(db, """
                    UPDATE discovery_quality SET rank=$1 WHERE id=$0;
                    UPDATE discovery_proof SET proof=$2 WHERE id=$0;
                    """, d.Id, fix.Quality, System.Text.Json.JsonSerializer.Serialize(fix.Proof));
                proof.Transaction = tx;
                proof.ExecuteNonQuery();
            }
            foreach (var (hint, anchor) in matches)
            {
                if (cancel.IsCancellationRequested) return;
                if (unavailable.Contains(anchor)) continue;
                using var link = Query(db, """
                    INSERT OR IGNORE INTO discovery_matches(hint,anchor)
                    SELECT a.id,b.id FROM discoveries a JOIN discoveries b ON a.map=b.map
                    WHERE a.id=$0 AND b.id=$1 AND a.id<>b.id
                    """, hint, anchor);
                link.Transaction = tx;
                link.ExecuteNonQuery();
            }
            tx.Commit();
            Interlocked.Increment(ref _revision);
        }, cancel).ConfigureAwait(false);
        await FlushAsync(cancel).ConfigureAwait(false);
    }

    public IEnumerable<DiscoveryMeasurement> ReadDiscoveries(long? batch = null)
    {
        using var db = Open();
        var caught = new HashSet<string>(StringComparer.Ordinal);
        using (var lines = Query(db, "SELECT scope,line,id FROM line_events WHERE kind=$0 AND state=$1", Found, Caught))
        using (var rows = lines.ExecuteReader())
            while (rows.Read()) caught.Add(MarkOrigin(rows.GetString(0), rows.GetString(1), rows.GetInt64(2)));
        using var cmd = Query(db, """
            SELECT d.id,d.time,d.kind,d.x,d.y,d.map,d.origin,d.note,COALESCE(q.rank,0),p.proof,v.state,r.plugin FROM discoveries d
            LEFT JOIN runs r ON r.id=CAST(substr(d.origin,instr(d.origin,':')+1) AS INTEGER)
              AND instr(d.origin,':')>0 AND (r.map_id=d.map OR r.map_id='')
            LEFT JOIN discovery_quality q ON q.id=d.id LEFT JOIN discovery_proof p ON p.id=d.id
            LEFT JOIN discovery_review v ON v.id=d.id
            LEFT JOIN discovery_matches m ON m.hint=d.id
            LEFT JOIN discovery_review a ON a.id=m.anchor
            WHERE ($0 IS NULL OR r.batch=$0) AND (m.hint IS NULL OR v.id IS NOT NULL OR a.state='falsePositive')
            ORDER BY COALESCE(q.rank,0) DESC,d.id
            """, batch);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var d = new Discovery(r.GetInt64(0), Local(r.GetInt64(1)), r.GetString(2),
                new(r.GetDouble(3), r.GetDouble(4)), r.GetString(5), r.GetString(6), r.GetString(7),
                r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? "" : r.GetString(11));
            if (d.Review == null && caught.Contains(d.Source)) d = d with { Review = Caught };
            var proof = r.IsDBNull(9) ? null : DiscoveryProof.Decode(r.GetString(9));
            yield return new(d, r.GetInt32(8), proof);
        }
    }

    public bool ReviewDiscovery(long id, string map, string state)
    {
        if (state is not ("" or "falsePositive" or "caught")) return false;
        using var db = Open();
        using var cmd = Query(db, """
            INSERT INTO discovery_review(id,state)
            SELECT id,$2 FROM discoveries WHERE id=$0 AND map=$1
              AND kind IN ('discovery.special','discovery.egg','discovery.suspectSpecial','discovery.suspectEgg')
            ON CONFLICT(id) DO UPDATE SET state=excluded.state
            """, id, map, state);
        if (cmd.ExecuteNonQuery() != 1) return false;
        Interlocked.Increment(ref _revision);
        return true;
    }

    public DiscoveryContext? LookupDiscovery(Discovery item, long run)
    {
        using var db = Open();
        using var query = Query(db, """
            SELECT p.track, r.label, p.proof FROM discoveries d
            LEFT JOIN discovery_proof p ON p.id=d.id
            LEFT JOIN runs r ON r.id=$2 AND (r.map_id=d.map OR r.map_id='')
            WHERE d.id=$0 AND d.map=$1 AND d.origin=$3
            """, item.Id, item.MapId, run, item.Source);
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        return new(item, run, row.IsDBNull(1) ? "" : row.GetString(1), row.IsDBNull(0) ? null : row.GetString(0),
            row.IsDBNull(2) ? null : DiscoveryProof.Decode(row.GetString(2))?.Aliases);
    }
}
