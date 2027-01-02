using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Plugins.KiboDuel;

internal sealed class DuelMap(DuelOptions options)
{
    private bool _openingReward;
    private string? _pendingTeleportArea;
    private string? _completedName;
    private int _losses;

    public bool Exhausted { get; private set; }
    public bool Rematch { get; private set; }
    public int SkippedOpponents { get; private set; }
    public bool HasTarget { get; private set; }
    public string? TargetName { get; private set; }
    public bool AwaitingTeleport => _pendingTeleportArea != null;

    public void RewardReceived() => _openingReward = false;

    // Only a dispatched request from an open detail panel can authorize a confirmation.
    public void BeginTeleport(DuelRegion region)
    {
        _completedName = null;
        HasTarget = true;
        TargetName = region.OpponentName ?? (AwaitingTeleport ? TargetName : null);
        _pendingTeleportArea = region.Area;
    }

    // The interaction row can supply a name missing from the detail panel.
    public void LearnName(string? name)
    {
        if (HasTarget) TargetName ??= name;
    }

    public void EndTeleport() => _pendingTeleportArea = null;

    // The activity calls this once per confirmed result, including each rematch.
    public void Record(bool won)
    {
        if (!HasTarget) return;
        if (!won) _losses++;
        Rematch = !won && _losses < options.LossLimit;
        if (Rematch) return;
        if (!won) SkippedOpponents++;
        _losses = 0;
        // A return to the same open panel is not a new player selection. An unreadable
        // name requires a return to the list before another request can be made.
        _completedName = TargetName ?? "";
        TargetName = null;
        HasTarget = false;
        EndTeleport();
    }

    public (Pixel? Point, string Status) Decide(DuelRegion region, bool rewardsOnly = false)
    {
        if (region.TeleportPrompt is { } prompt)
        {
            bool matchesRequest = AwaitingTeleport && (prompt.DestinationArea == null || prompt.DestinationArea == _pendingTeleportArea);
            if (!rewardsOnly && matchesRequest) return (prompt.Confirm, "duel.map.confirmTeleport");
            return (null, "duel.map.teleportUnconfirmed");
        }
        // Returning to the list cancels any previous destination, even when it has a reward dot.
        if (region.ListVisible || region.AreaPicker)
        {
            _completedName = null;
            HasTarget = false;
            TargetName = null;
            Rematch = false;
            _losses = 0;
            EndTeleport();
        }
        if (region.Enter is { } enter) return (enter, "duel.map.enter");
        if (options.Claim && region.Claim is { } claim) return (claim, "duel.map.claim");
        if (region.RewardPanel && _openingReward) return (null, "duel.map.noClaim");
        if (region.Dismiss is { } dismiss && (region.LevelUp || options.Claim)) return (dismiss, "duel.map.dismiss");
        if (options.Claim && region.Reward is { } reward)
        {
            _openingReward = true;
            return (reward, "duel.map.reward");
        }
        if (rewardsOnly)
        {
            Exhausted = true;
            return (null, "duel.map.exhausted");
        }
        if (region.Teleport == null)
            return (null, AwaitingTeleport ? "duel.map.teleportUnconfirmed" : "duel.map.waitSelection");
        if (_completedName != null && (_completedName.Length == 0 || region.OpponentName == null ||
            ChineseText.Simplify(_completedName) == ChineseText.Simplify(region.OpponentName)))
            return (null, "duel.map.waitSelection");
        return (region.Teleport, "duel.map.teleport");
    }
}
