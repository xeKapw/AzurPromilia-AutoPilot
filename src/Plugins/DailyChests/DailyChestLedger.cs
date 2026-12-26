using System.Text.Json;
using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Plugins.DailyChests;

public sealed record DailyChestLedgerConfig(int MinSingleYuni = 200, double ResetUtcOffsetHours = 8.0, int ResetHour = 4)
{
    public void Validate()
    {
        if (MinSingleYuni <= 0)
            throw new DataError("dailyChests.invalidLedgerConfig");
        if (!double.IsFinite(ResetUtcOffsetHours) || ResetUtcOffsetHours is < -12.0 or > 14.0)
            throw new DataError("dailyChests.invalidLedgerConfig");
        if (ResetHour is < 0 or > 23)
            throw new DataError("dailyChests.invalidLedgerConfig");
    }
}

public sealed record ChestLedgerEntry(
    string ChestId,
    ChestOutcomeStatus Status,
    RecoveryHint Recovery,
    int Attempts,
    double ElapsedSeconds,
    bool MimicTriggered,
    RewardEvidence Reward,
    string Reason,
    DateTimeOffset RecordedAtUtc)
{
    public ChestViewSet? Views { get; init; }
    public bool Unopened { get; init; }
}

public sealed record DailyChestLedgerSnapshot(
    int SchemaVersion,
    DateOnly CycleDate,
    DailyChestLedgerConfig Config,
    ChestLedgerEntry[] Entries);

// Resolve against the full daily plan before applying the ledger. Outdoor IDs are ordinal.
public static class DailyChestSelection
{
    public static bool Accepts(Job job) => !job.Loop;

    public static PlannedChestSegment Find(IReadOnlyList<PlannedChestSegment> baseline, string id) =>
        baseline.FirstOrDefault(s => s.SegmentId == id) ?? throw new DataError("dailyChests.invalidSpec");

    public static string[] ChestIds(PlannedChestSegment segment) =>
        [.. segment.CheckpointsByWaypointIndex.Values.Select(c => c.ChestId)];

    // Replaying the approach must not retry a previously skipped checkpoint or count a collected chest twice.
    internal static List<string> Pending(PlannedChestSegment segment, int fromWaypoint, int firstPending,
        IDailyChestLedger ledger, DateOnly cycle) =>
        segment.CheckpointsByWaypointIndex
            .Where(kv => kv.Key >= Math.Max(fromWaypoint, firstPending) && !ledger.IsCompletedForCycle(kv.Value.ChestId, cycle))
            .OrderBy(kv => kv.Key)
            .Select(kv => kv.Value.ChestId)
            .ToList();

    public static IReadOnlyList<PlannedChestSegment> ForRun(ChestRoutePlanner planner, AtlasInfo atlas,
        NavMeshPack? mesh, IReadOnlyList<PlannedChestSegment> baseline, string? segmentId, IReadOnlyCollection<string> completed)
    {
        if (string.IsNullOrWhiteSpace(segmentId))
            return completed.Count == 0 ? baseline : planner.BuildSegments(atlas.Id, atlas, mesh, completed);

        var segment = Find(baseline, segmentId);
        var ids = ChestIds(segment);
        if (ids.All(completed.Contains)) return [];
        if (segment.TouchdownResetsByWaypointIndex == null || !ids.Any(completed.Contains)) return [segment];
        return [Find(planner.BuildSegments(atlas.Id, atlas, mesh, completed), segmentId)];
    }
}

public sealed class DailyChestLedger : IDailyChestLedger
{
    private const int CurrentSchemaVersion = 1;

    private readonly Lock _gate = new();
    private readonly Dictionary<DateOnly, Dictionary<string, ChestLedgerEntry>> _byCycle = new();
    private readonly Dictionary<DateOnly, long> _dirty = new();
    private long _revision;
    public long Revision => Volatile.Read(ref _revision);

    private void Changed(DateOnly cycle)
    {
        _dirty[cycle] = _dirty.GetValueOrDefault(cycle) + 1;
        Interlocked.Increment(ref _revision);
    }

    public DailyChestLedgerConfig Config { get; }

    public DailyChestLedger(DailyChestLedgerConfig? config = null)
    {
        Config = config ?? new DailyChestLedgerConfig();
        Config.Validate();
    }

    public DateOnly ResolveCycleDate(DateTimeOffset utcNow)
    {
        var shifted = utcNow.ToOffset(TimeSpan.FromHours(Config.ResetUtcOffsetHours));
        var adjusted = shifted - TimeSpan.FromHours(Config.ResetHour);
        return DateOnly.FromDateTime(adjusted.DateTime);
    }

    public bool IsCompletedForCycle(string chestId, DateOnly cycleDate)
    {
        if (string.IsNullOrWhiteSpace(chestId)) return false;

        lock (_gate)
        {
            return _byCycle.TryGetValue(cycleDate, out var map) &&
                map.TryGetValue(chestId, out var entry) &&
                IsCompletedStatus(entry.Status);
        }
    }

    public void RecordOutcome(string chestId, DateOnly cycleDate, ChestOutcome outcome, DateTimeOffset recordedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(chestId))
            throw new DataError("dailyChests.invalidChestId");
        if (outcome is null)
            throw new DataError("dailyChests.invalidOutcome");

        outcome.Validate();

        if (outcome.IsCollected)
        {
            var rewardCheck = outcome.Reward ?? new RewardEvidence();
            if (!rewardCheck.MeetsThreshold(Config.MinSingleYuni))
                throw new DataError("dailyChests.rewardBelowThreshold");
        }

        lock (_gate)
        {
            if (!_byCycle.TryGetValue(cycleDate, out var map))
            {
                map = new Dictionary<string, ChestLedgerEntry>(StringComparer.Ordinal);
                _byCycle[cycleDate] = map;
            }

            map.TryGetValue(chestId, out var existing);
            Changed(cycleDate);
            int attempts = (existing?.Attempts ?? 0) + 1;

            if (existing is not null && IsCollectedStatus(existing.Status) && !outcome.IsCollected)
            {
                map[chestId] = existing with { Attempts = attempts, RecordedAtUtc = recordedAtUtc };
                return;
            }

            var reward = outcome.Reward ?? new RewardEvidence();
            map[chestId] = new ChestLedgerEntry(
                chestId,
                outcome.Status,
                outcome.Recovery,
                attempts,
                outcome.ElapsedSeconds,
                outcome.MimicTriggered,
                reward,
                outcome.Reason ?? string.Empty,
                recordedAtUtc)
            {
                Views = outcome.IsCollected ? null : outcome.Views,
                // Another sweep can miss the box. Only reward evidence clears a positive sighting.
                Unopened = !outcome.IsCollected && (outcome.Detected || existing?.Unopened == true)
            };
        }
    }

    public IReadOnlyCollection<string> CompletedChestIds(DateOnly cycleDate) => CompletedChestIds(cycleDate, collectedOnly: false);

    public IReadOnlyCollection<string> CompletedChestIds(DateOnly cycleDate, bool collectedOnly)
    {
        lock (_gate)
        {
            if (!_byCycle.TryGetValue(cycleDate, out var map))
                return Array.Empty<string>();

            var result = new List<string>();
            foreach (var kv in map)
            {
                if (collectedOnly ? IsCollectedStatus(kv.Value.Status) : IsCompletedStatus(kv.Value.Status))
                    result.Add(kv.Key);
            }
            result.Sort(StringComparer.Ordinal);
            return result;
        }
    }

    public bool HasViews(DateOnly cycle, Guid set)
    {
        lock (_gate)
            return _byCycle.TryGetValue(cycle, out var entries) &&
                entries.Values.Any(e => e.Views?.Id == set && !IsCollectedStatus(e.Status));
    }

    public ChestLedgerEntry? GetEntry(string chestId, DateOnly cycleDate)
    {
        if (string.IsNullOrWhiteSpace(chestId)) return null;

        lock (_gate)
        {
            return _byCycle.TryGetValue(cycleDate, out var map) && map.TryGetValue(chestId, out var entry)
                ? entry
                : null;
        }
    }

    public int ClearChests(DateOnly cycleDate, IEnumerable<string> chestIds)
    {
        lock (_gate)
        {
            if (!_byCycle.TryGetValue(cycleDate, out var map)) return 0;
            int count = chestIds.Count(map.Remove);
            if (count > 0) Changed(cycleDate);
            return count;
        }
    }

    public string SegmentStatus(DateOnly cycleDate, PlannedChestSegment segment, string? latestRun)
    {
        lock (_gate)
        {
            _byCycle.TryGetValue(cycleDate, out var map);
            bool done = segment.CheckpointsByWaypointIndex.Count > 0;
            bool failed = latestRun is "task.partial" or "task.failed" or "task.stopped" or "task.unavailable";
            foreach (var checkpoint in segment.CheckpointsByWaypointIndex.Values)
            {
                var entry = map?.GetValueOrDefault(checkpoint.ChestId);
                done &= entry != null && IsCompletedStatus(entry.Status);
                failed |= entry?.Status is ChestOutcomeStatus.Review or ChestOutcomeStatus.Cancelled;
            }
            return done ? "done" : failed ? "failed" : "pending";
        }
    }

    public void ClearCycle(DateOnly cycleDate)
    {
        lock (_gate)
        {
            if (_byCycle.Remove(cycleDate))
                Changed(cycleDate);
        }
    }

    public KeyValuePair<DateOnly, long>[] PendingWrites()
    {
        lock (_gate) return [.. _dirty];
    }

    public void MarkSaved(DateOnly cycle, long revision)
    {
        // A new result may have arrived while the desktop wrote the previous snapshot.
        lock (_gate) if (_dirty.GetValueOrDefault(cycle) == revision) _dirty.Remove(cycle);
    }

    public string ExportJson(DateOnly cycleDate)
    {
        ChestLedgerEntry[] entries;
        lock (_gate)
        {
            if (_byCycle.TryGetValue(cycleDate, out var map))
            {
                var list = new List<ChestLedgerEntry>(map.Values);
                list.Sort((a, b) => string.CompareOrdinal(a.ChestId, b.ChestId));
                entries = list.ToArray();
            }
            else
            {
                entries = Array.Empty<ChestLedgerEntry>();
            }
        }

        var snapshot = new DailyChestLedgerSnapshot(CurrentSchemaVersion, cycleDate, Config, entries);
        return JsonSerializer.Serialize(snapshot);
    }

    public void ImportJson(string json, DateOnly? expectedCycle = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new DataError("dailyChests.corruptLedger");

        DailyChestLedgerSnapshot? snapshot;
        try
        {
            snapshot = JsonSerializer.Deserialize<DailyChestLedgerSnapshot>(json);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new DataError("dailyChests.corruptLedger");
        }

        if (snapshot is null || snapshot.SchemaVersion != CurrentSchemaVersion || snapshot.Config is null || snapshot.Entries is null ||
            expectedCycle != null && snapshot.CycleDate != expectedCycle)
            throw new DataError("dailyChests.corruptLedger");

        try
        {
            snapshot.Config.Validate();
        }
        catch (DataError)
        {
            throw new DataError("dailyChests.corruptLedger");
        }

        foreach (var entry in snapshot.Entries)
        {
            if (entry is null ||
                string.IsNullOrWhiteSpace(entry.ChestId) ||
                entry.Reward is null ||
                entry.Attempts <= 0 ||
                !double.IsFinite(entry.ElapsedSeconds) ||
                entry.ElapsedSeconds < 0 ||
                (IsCollectedStatus(entry.Status) && !entry.Reward.MeetsThreshold(Config.MinSingleYuni)))
            {
                throw new DataError("dailyChests.corruptLedger");
            }
        }

        lock (_gate)
        {
            if (!_byCycle.TryGetValue(snapshot.CycleDate, out var map))
            {
                map = new Dictionary<string, ChestLedgerEntry>(StringComparer.Ordinal);
                _byCycle[snapshot.CycleDate] = map;
            }

            foreach (var entry in snapshot.Entries)
            {
                map[entry.ChestId] = map.TryGetValue(entry.ChestId, out var existing)
                    ? MergeEntries(existing, entry)
                    : entry;
            }
            Interlocked.Increment(ref _revision);
        }
    }

    private static bool IsCompletedStatus(ChestOutcomeStatus status) =>
        status is ChestOutcomeStatus.Empty or ChestOutcomeStatus.CollectedNormal or ChestOutcomeStatus.CollectedMimic;

    public static bool IsCollectedStatus(ChestOutcomeStatus status) =>
        status is ChestOutcomeStatus.CollectedNormal or ChestOutcomeStatus.CollectedMimic;

    private static ChestLedgerEntry MergeEntries(ChestLedgerEntry existing, ChestLedgerEntry incoming)
    {
        int attempts = Math.Max(existing.Attempts, incoming.Attempts);
        bool existingCollected = IsCollectedStatus(existing.Status);
        bool incomingCollected = IsCollectedStatus(incoming.Status);

        if (existingCollected && !incomingCollected)
            return existing with { Attempts = attempts };
        if (!existingCollected && incomingCollected)
            return incoming with { Attempts = attempts };

        var chosen = incoming.RecordedAtUtc >= existing.RecordedAtUtc ? incoming : existing;
        return chosen with
        {
            Attempts = attempts,
            Unopened = !existingCollected && (existing.Unopened || incoming.Unopened)
        };
    }
}
