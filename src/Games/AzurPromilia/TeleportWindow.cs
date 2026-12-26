namespace Apap.Games.AzurPromilia;

// Unknown frames are diagnostic only. The deadline starts on return to the world.
internal sealed class TeleportWindow(long clickedAt)
{
    public long ClickedAt { get; } = clickedAt;
    private long? _unknownSince;
    private bool _reported;
    private long? _worldAt;
    public long? NextCrestAt { get; private set; }

    public void ObserveCrest(long now, bool visible)
    {
        NextCrestAt = visible ? now + 1000 : null;
        if (visible) _unknownSince = null;
    }

    public bool Locating => _worldAt.HasValue;
    public bool Expired(long now) => now - _worldAt >= 60000;

    public void World(long now) => _worldAt ??= now;

    public bool ShouldReportUnknown(long now, bool recognized)
    {
        if (recognized || _unknownSince == null)
        {
            _unknownSince = recognized ? null : now;
            _reported = false;
            return false;
        }
        if (_reported || Geometry.AwaitTeleport(_unknownSince.Value, now)) return false;
        _reported = true;
        return true;
    }
}
