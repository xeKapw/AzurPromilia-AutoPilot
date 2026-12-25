using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.EggThief;

public sealed record Nest(string Id, string Name, WorldPoint At, double Z, bool Suspect = false);

public sealed record EggResult(DateTimeOffset Time, string Map, string Id, string Name, string Reason,
    WorldPoint? Measured, double? Error, int Attempts, string? Evidence = null, string? EggName = null,
    long? AttemptId = null, int? Interactions = null)
{
    public bool SameReceipt(EggResult other) => AttemptId == other.AttemptId &&
        Map == other.Map && Id == other.Id && Time == other.Time;

    public static bool ValidEvidence(string? name) => name is { Length: 36 } && name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
        && Guid.TryParseExact(name[..32], "N", out _);

    // Evidence may be shared by several receipts; every owner must be eligible.
    public static IEnumerable<string> ExpiredEvidence(IEnumerable<EggResult> rows, DateTimeOffset cutoff, DateTime day) =>
        rows.Where(r => ValidEvidence(r.Evidence)).GroupBy(r => r.Evidence!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.All(r => r.Time < cutoff && DiscoverySnapshot.ScanDay(r.Time) < day))
            .Select(group => group.Key);
}

public static class EggTargets
{
    // A confirmed pickup wins even if a later attempt at the same nest failed.
    private static IEnumerable<EggResult> DailyResults(IEnumerable<EggResult> rows, DateTime day) =>
        rows.Where(r => DiscoverySnapshot.ScanDay(r.Time) == day)
            .GroupBy(r => (r.Map, r.Id))
            .Select(g => g.OrderByDescending(r => r.Reason == "egg.taken").ThenByDescending(r => r.Time).First());

    // The caller supplies a single map and intersects Failed with the current candidates.
    public static (HashSet<string> Taken, HashSet<string> Failed) Daily(IEnumerable<EggResult> rows, DateTime day)
    {
        HashSet<string> taken = [], failed = [];
        foreach (var row in DailyResults(rows, day))
            (row.Reason == "egg.taken" ? taken : failed).Add(row.Id);
        return (taken, failed);
    }

    public static EggResult[] Retain(IEnumerable<EggResult> rows, DateTime day)
    {
        const int limit = 1000;
        var newest = rows.OrderByDescending(r => r.Time).ToArray();
        if (newest.Length <= limit) return newest;

        var required = DailyResults(newest, day).OrderByDescending(r => r.Reason == "egg.taken").Take(limit).ToHashSet();
        List<EggResult> kept = new(limit);
        foreach (var row in newest)
        {
            if (required.Remove(row) || kept.Count + required.Count < limit) kept.Add(row);
            if (kept.Count == limit) break;
        }
        return [.. kept];
    }

    public static Nest[] Sites(KiboMap map) => [.. map.Sites.Where(s => s.Kind == "egg" && s.Altitude != null)
        .Select(s => new Nest(s.Id, s.Label, new(s.X, s.Y), s.Altitude!.Value))];

    // The ledger is newest first and already restricted to one map. Keep the
    // most recent success of every visible egg reachable beyond the first page.
    public static IEnumerable<EggResult> PreviewHistory(IEnumerable<EggResult> history, DateTime day,
        string? nestId = null, DateTimeOffset? takenAt = null)
    {
        HashSet<string> shown = [];
        int count = 0;
        foreach (var row in history)
        {
            bool firstSuccess = row.Reason == "egg.taken" && DiscoverySnapshot.ScanDay(row.Time) == day && shown.Add(row.Id);
            if (count++ < 100 || firstSuccess ||
                (row.Id == nestId && row.Time == takenAt && row.Reason == "egg.taken")) yield return row;
        }
    }

    // A saved empty review is an explicit undo and takes precedence over the ledger.
    public static bool CanAssociate(MappedDiscovery item) => item.Review == null && !item.Unlocated &&
        item.Kind is "discovery.egg" or "discovery.suspectEgg";

    public static IEnumerable<long> Captured(IEnumerable<MappedDiscovery> items, IEnumerable<EggResult> history,
        KiboMap map, AtlasInfo atlas) => Receipts(items, history, map, atlas).Select(pair => pair.Id);

    public static IEnumerable<(long Id, EggResult Receipt)> Receipts(IEnumerable<MappedDiscovery> items, IEnumerable<EggResult> history,
        KiboMap map, AtlasInfo atlas)
    {
        var taken = history.Where(r => r.Reason == "egg.taken" && r.Map == map.MapId)
            .GroupBy(r => (DiscoverySnapshot.ScanDay(r.Time), r.Id))
            .ToDictionary(group => group.Key, group => group.MaxBy(r => r.Time)!);
        if (taken.Count == 0) yield break;
        var sites = Sites(map);
        foreach (var item in items)
        {
            if (!CanAssociate(item) || item.MapId != map.MapId) continue;
            var day = DiscoverySnapshot.ScanDay(item.Time);
            if (Match(sites, atlas, item.Position) is { } nest && taken.TryGetValue((day, nest.Id), out var receipt))
                yield return (item.Id, receipt);
        }
    }

    // Project only the visible candidates. Never write inferred reviews back to the shared journal.
    public static Discovery[] Effective(DiscoverySnapshot snapshot, Discovery[] rows, EggResult[] history,
        KiboMap map, AtlasInfo atlas)
    {
        if (history.Length == 0 || map.Sites.Length == 0) return rows;
        var items = rows.Select(d => MappedDiscovery.From(d, snapshot, KiboAssociation.None));
        var ids = Captured(items, history, map, atlas).ToHashSet();
        return ids.Count == 0 ? rows : rows.Select(d => ids.Contains(d.Id) ? d with { Review = "caught" } : d).ToArray();
    }

    public static Nest? Match(Nest[] sites, AtlasInfo atlas, WorldPoint position)
    {
        var nearest = sites.Select(n => (Site: n, D: atlas.DistanceMeters(n.At, position)))
            .OrderBy(p => p.D).Take(2).ToArray();
        if (nearest.Length == 0 || nearest[0].D > 10 ||
            nearest.Length > 1 && nearest[1].D - nearest[0].D < Math.Min(5, .8 + nearest[0].D)) return null;
        return nearest[0].Site;
    }

    public static (Nest[] Pending, HashSet<string> Marked) Today(KiboMap map, AtlasInfo atlas, DiscoverySnapshot discoveries, DateTime day)
    {
        var sites = Sites(map);
        Dictionary<string, Nest> result = [];
        HashSet<string> marked = [];
        foreach (var row in discoveries.Rows)
        {
            if (row.MapId != map.MapId || row.Kind is not ("discovery.egg" or "discovery.suspectEgg") ||
                row.Review is not (null or "" or "caught") || DiscoverySnapshot.ScanDay(row.Time) != day ||
                discoveries.Unlocated(row)) continue;
            if (Match(sites, atlas, row.Position) is not { } site) continue;
            if (row.Review == "caught")
            {
                marked.Add(site.Id);
                continue;
            }
            if (!result.TryGetValue(site.Id, out var prior) || prior.Suspect)
                result[site.Id] = site with { Suspect = row.Kind == "discovery.suspectEgg" };
        }
        // Several sightings may point to the same daily egg. Keep manual marks separate from receipts.
        foreach (var id in marked) result.Remove(id);
        return ([.. result.Values], marked);
    }
}
