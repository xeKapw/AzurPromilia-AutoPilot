using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

/// <summary>One rotation per session, independent of waypoint changes and movement key leases.</summary>
public sealed class PatrolRotation(bool enabled, double interval, string partyKeys)
{
    private readonly int _intervalMs = (int)Math.Round(NormalizeSeconds(interval) * 1000);
    private readonly string[] _keys = NormalizeKeys(partyKeys).Split(',');
    private int _next;
    private long? _lastSwitch;
    private long? _lastFrame;
    private WorldPoint? _lastPosition;
    private long _groundSince;
    private WorldPoint? _groundAnchor;
    private long? _finishStarted;
    private long? _finishTap;
    private readonly PartyChange _change = new();
    private long? _confirmed, _landingTap, _landingStart;
    private bool _retrying;
    private bool Retry => !_retrying && _change.Missed;
    private int IntervalMs => Retry ? Math.Max(_intervalMs, PartyChange.RetryMs) : _intervalMs;
    internal bool Checking => _change.Pending;
    internal bool Finishing => _finishTap.HasValue;

    internal static double NormalizeSeconds(double value) => double.IsFinite(value) ? Math.Clamp(value, 1.8, 12) : 3;

    internal static string NormalizeKeys(string? value)
    {
        var keys = (value ?? "").Replace(',', ' ').Replace('，', ' ')
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(key => key is "1" or "2" or "3" or "4").Distinct().ToArray();
        return keys.Length >= 2 ? string.Join(',', keys) : "1,2,3";
    }

    private bool Within(long now, int duration) =>
        _lastSwitch is long last && now >= last && now - last <= duration;

    // Camera HUD, minimap and icon effects have different lifetimes. Keep observing valid fixes.
    public bool MapGrace(long now) => Within(now, 750);
    public bool LightEffect(long capturedMs) => Within(capturedMs, 750);
    public bool FlightGrace(long capturedMs) => Within(capturedMs, 1200);
    public bool Settling(long now) => Within(now, 850);

    private int _arrivalSlot, _seenSlot;
    private long _arrivalCapture, _changedAt, _reviewFrom;
    private long? _arrivalStarted, _arrivalTap;
    internal bool Arriving => _arrivalStarted.HasValue;
    internal bool DuringSwitch(long captured) =>
        enabled && (Arriving || captured < _reviewFrom || LightEffect(captured));

    internal void BeginTeleport(long confirmedAt)
    {
        CancelPending();
        ResetGround();
        _arrivalSlot = _seenSlot = 0;
        _arrivalStarted = confirmedAt;
        _reviewFrom = 0;
        _arrivalTap = null;
        _arrivalCapture = -1;
    }

    // One bounded attempt per landing. Once it ends, ordinary rotation cannot
    // retroactively confirm the landing tap or extend its exclusion window.
    internal RefreshState RefreshArrival(long now, long captured, long frame, int active, out InputAction? tap,
        bool foreground = true, bool maxHealthChanged = false)
    {
        tap = null;
        if (_arrivalStarted is not long start) return RefreshState.Skipped;
        long deadline = (_arrivalTap ?? start) + 3000;
        if (now >= deadline)
        {
            // A frame processed after the timeout may have been captured before it.
            _reviewFrom = deadline;
            _arrivalStarted = null;
            return RefreshState.Skipped;
        }
        if (!enabled || captured <= _arrivalCapture) return RefreshState.Wait;
        _arrivalCapture = captured;
        if (_arrivalTap is not long sent)
        {
            if (active > 0) _arrivalSlot = active;
            // A mounted player can have three dim badges. Still try once, using the
            // configured rotation. Do not interpret sending the key as a switch.
            if (foreground && now - start >= 1000 && captured - start >= 1000 &&
                Next(now, frame, _arrivalSlot) is { } next)
            {
                _arrivalTap = now;
                tap = next with { ForegroundOnly = true };
            }
            return RefreshState.Wait;
        }
        if (active == 0 || captured - sent < 150) return RefreshState.Wait;
        if (_arrivalSlot == 0 && !maxHealthChanged) _arrivalSlot = active;
        if (active == _arrivalSlot)
        {
            _seenSlot = 0;
            return RefreshState.Wait;
        }
        if (_seenSlot != active)
        {
            _seenSlot = active;
            _changedAt = captured;
            return RefreshState.Wait;
        }
        if (captured - _changedAt <= 750 || LightEffect(captured)) return RefreshState.Wait;
        _arrivalStarted = null;
        return RefreshState.Ready;
    }

    internal bool SprintWindow(long now, bool flying, WorldPoint here, double speed)
    {
        if (Checking || Finishing || Within(now, 900)) return false;
        if (!enabled) return true;
        if (flying) return !_change.Missed && _lastSwitch is long last && now - last < IntervalMs - 450;
        return _groundAnchor is not { } anchor || here.DistanceTo(anchor) + speed * .6 < 35;
    }

    public void Tick(RunContext run, Scene scene, Waypoint target, double remaining, double speed,
        bool cruising, bool verticalActive, int active = 0)
    {
        if (Plan(run.NowMs, scene, target, remaining, speed, cruising, verticalActive, active) is { } tap)
            SendFlight(run, tap, active);
    }

    internal void SendFlight(RunContext run, InputAction tap, int active)
    {
        run.Send(tap);
        run.Log.Add("nav.switchParty", $"wanted={tap.Key} active={active}");
    }

    internal void ObserveFlight(RunContext run, long captured, int active)
    {
        var result = ObserveSlot(captured, active);
        if (result == ChangeResult.Wait) return;
        _change.Log(run, active, result);
        if (result == ChangeResult.Confirmed)
        {
            _lastPosition = run.Live.Pose;
            run.MarkPulse();
        }
    }

    // Landing borrows the flight clock. Never restart a full party cycle at a stop.
    internal void BeginLanding() => _landingStart = _landingTap = null;
    internal void CancelPending() => _change.Cancel();

    internal bool Landing(long now, long captured, long frame, int active, bool scanned, out InputAction? tap)
    {
        tap = null;
        if (!enabled) return true;
        _landingStart ??= now;
        if (_landingTap is long sent)
            return now - sent >= 1800 || scanned && captured - sent > 750 && !Checking;
        if (now - _landingStart >= 1800)
        {
            CancelPending();
            return true;
        }
        if (Retry && active != _change.From)
        {
            if (active == 0) return false;
            _change.Cancel();
            return true;
        }
        if (_lastSwitch is long last && now - last < IntervalMs)
            return !Retry && (now - last >= 1800 || scanned && captured - last > 750 && !Checking);
        if (!scanned || Checking || active == 0) return false;
        if (NextFlight(now, frame, active) is not { } next) return false;
        _landingTap = now;
        tap = next with { ForegroundOnly = true };
        return false;
    }

    // A route can end a full cooldown's travel beyond the last scan. Wait for at
    // most one rotation and a fresh post-effect observation, never replay missed taps.
    internal bool Finish(long now, long capturedMs, long frameId, WorldPoint here, bool scanned, out InputAction? tap,
        int active = 0)
    {
        tap = null;
        if (!enabled) return true;
        if (_finishTap is long sent)
            return now - sent >= 1800 || scanned && capturedMs - sent > 750 && !Checking;
        if (_lastPosition is { } previous && previous.DistanceTo(here) <= 6 && _confirmed is long last && last == _lastSwitch)
            return now - last >= 1800 || scanned && capturedMs - last > 750;
        _finishStarted ??= now;
        if (now - _finishStarted > _intervalMs + 500) return true;
        if (NextFlight(now, frameId, active) is { } next)
        {
            _finishTap = now;
            tap = next with { ForegroundOnly = true };
        }
        return false;
    }

    internal InputAction? Plan(long now, Scene scene, Waypoint target, double remaining, double speed,
        bool cruising, bool verticalActive, int active = 0)
    {
        _ = cruising;
        if (verticalActive || scene.Page != "ap.world" || scene.Overlay != null
            || !scene.Flying || scene.InCombat
            || target.Travel != Travel.Air || target.Kind is not (WaypointKind.Stop or WaypointKind.Pass)
            || !double.IsFinite(remaining) || !double.IsFinite(speed) || remaining <= target.Radius)
            return null;

        return NextFlight(now, scene.FrameId, active);
    }

    public void Refresh(RunContext run, long frameId, int scanMeters)
    {
        if (Next(run.NowMs, frameId) is { } tap)
        {
            run.Send(tap with { ForegroundOnly = true });
            run.MarkPulse(scanMeters);
        }
    }

    internal void ResetGround() => _groundAnchor = null;

    internal void GroundFix(WorldPoint here, long now)
    {
        if (_groundAnchor != null) return;
        _groundAnchor = here;
        _groundSince = now;
    }

    internal bool GroundDue(long now, WorldPoint here, int intervalMs) =>
        _groundAnchor is { } anchor && (_lastSwitch == null || now - _lastSwitch >= _intervalMs) &&
        (here.DistanceTo(anchor) >= 35 || intervalMs > 0 && now - _groundSince >= intervalMs);

    internal InputAction? GroundTap(long now, long frameId, WorldPoint here, int intervalMs, int active)
    {
        if (!GroundDue(now, here, intervalMs) || Next(now, frameId, active) is not { } tap) return null;
        _groundAnchor = here;
        _groundSince = now;
        return tap with { ForegroundOnly = true };
    }

    internal InputAction? NextFlight(long now, long frameId, int active)
    {
        if (Next(now, frameId, active) is not { } tap) return null;
        _change.Request(now, active, tap.Key[0] - '0');
        return tap;
    }

    internal ChangeResult ObserveSlot(long captured, int active)
    {
        var result = _change.Observe(captured, active);
        if (result == ChangeResult.Confirmed) _confirmed = _lastSwitch;
        return result;
    }

    internal InputAction? Next(long now, long frameId, int active = 0)
    {
        // After a long interruption, send just one overdue tap.
        if (!enabled || frameId == _lastFrame) return null;
        if (_lastSwitch is long last && now - last < IntervalMs) return null;
        _retrying = Retry && active == _change.From &&
            _lastSwitch is long at && now - at <= IntervalMs + 1200;
        string key;
        if (_retrying) key = _change.Wanted.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else
        {
            if (_keys[_next][0] - '0' == active) _next = (_next + 1) % _keys.Length;
            key = _keys[_next];
            _next = (_next + 1) % _keys.Length;
        }
        _lastSwitch = now;
        _lastFrame = frameId;
        return new(InputKind.Tap, key, 35);
    }
}

internal enum RefreshState { Wait, Ready, Skipped }

internal enum ChangeResult { Wait, Confirmed, Missed, Unknown }

// A retry budget, not a measured game cooldown. A fresh badge wins immediately.
internal sealed class PartyChange
{
    internal const int RetryMs = 2000;
    private int _from;
    private long _sent;
    public bool Pending { get; private set; }
    public int Wanted { get; private set; }
    public int From => _from;
    public bool Missed { get; private set; }
    public void Cancel() => Pending = Missed = false;
    public bool RetryDue(long captured) => Missed && captured - _sent >= RetryMs;

    public void Request(long now, int from, int wanted) =>
        (_sent, _from, Wanted, Pending, Missed) = (now, from, wanted, true, false);

    public ChangeResult Observe(long captured, int active)
    {
        if (!Pending || captured - _sent < 150) return ChangeResult.Wait;
        bool changed = active == Wanted && _from > 0 && _from != Wanted;
        if (!changed && captured - _sent < 1200) return ChangeResult.Wait;
        Pending = false;
        if (captured - _sent > 1800 || _from == 0 || active == 0 || _from == Wanted || Wanted > 3)
            return ChangeResult.Unknown;
        Missed = active == _from;
        return changed ? ChangeResult.Confirmed : Missed ? ChangeResult.Missed : ChangeResult.Unknown;
    }

    internal void Log(RunContext run, int active, ChangeResult result) =>
        run.Log.Add(result == ChangeResult.Confirmed ? "farm.slotConfirmed" :
            result == ChangeResult.Missed ? "farm.slotMiss" : "farm.slotUnknown",
            $"from={_from} wanted={Wanted} active={active} elapsed={run.NowMs - _sent}ms");
}
