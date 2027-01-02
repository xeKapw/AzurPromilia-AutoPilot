using System.Globalization;

namespace Apap.Games.AzurPromilia;

internal readonly record struct BattleReading(bool? Q, bool? E, bool? R, double? Brightness,
    double First, double Second, double Third, int UltMask, int Active = 0, long? CapturedMs = null)
{
    public bool? Ready(string key) => key switch { "E" => E, "R" => R, "Q" => Q, _ => null };
    public double Health(int slot) => slot switch { 1 => First, 2 => Second, 3 => Third, _ => 0 };
    public bool Available(int slot, bool protect) => Health(slot) > .03 && (!protect || Health(slot) >= .35);
}

internal readonly record struct BattleStep(string Key, int Duration, bool Retry = false);

public sealed class BattleSequence
{
    public static bool Valid(string[]? actions) => actions is { Length: > 0 and <= 48 } &&
        actions.All(a => a is "attack" or "hold" or "Shift" or "F" or "E" or "Q" or "R" or "1" or "2" or "3" or "4"
            || WaitMs(a) > 0);

    internal static string Normalize(string token)
    {
        var key = token.Trim().ToLowerInvariant();
        return key switch
        {
            "lmb" or "attack" => "attack", "lmb_hold" or "hold" => "hold", "shift" => "Shift",
            "wait05" => "wait:0.5", "wait1" => "wait:1", _ when key.StartsWith("wait:", StringComparison.Ordinal) => key,
            _ => key.ToUpperInvariant()
        };
    }

    internal static int WaitMs(string? key)
    {
        if (key == null || !key.StartsWith("wait:", StringComparison.Ordinal) ||
            !double.TryParse(key.AsSpan(5), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value)
            || value is not (>= .05 and <= 10)) return 0;
        return (int)Math.Round(value * 1000);
    }

    private static readonly string[] Skills = ["R", "E", "Q"];
    private static readonly string[] Numbers = ["", "1", "2", "3"];
    private static readonly int[] AllSlots = [1, 2, 3];
    private readonly Dictionary<string, long> _lit = [];
    private readonly long[] _autoUltSwitchAfter = new long[4];
    private readonly long[] _tryAfter = new long[4];
    private (int Slot, bool Ultimate, bool Retry, long RetryAt, int From)? _request;
    private int _index, _combo, _slot, _manualSlot;
    private long _next, _entered, _comboAfter, _breakAfter, _ultUntil, _checkAt, _lastSeen;
    // The casting slot determines the window once. A target or badge change
    // must not shorten it, including when an S opener hands off to the rotation.
    private long _skillsAfter;
    public bool Recovering(long now) => now < _skillsAfter;
    // An S opener and its first confirmed action share the same action interval.
    internal string? OpeningHit(BattlePlan? plan, bool? e, long now)
    {
        if (now < _next) return null;
        if (plan != null) _next = now + plan.Delay;
        return e == true && plan?.Enabled("E") != false && !Recovering(now) ? "E" : "attack";
    }

    internal void ProtectCast(BattlePlan? plan, int slot, string key, long now)
    {
        int duration = plan?.RecoveryMs(slot, key) ?? BattlePlan.DefaultRecoveryMs(key);
        _skillsAfter = Math.Max(_skillsAfter, now + duration);
    }
    private double? _brightness;
    private string? _verify;
    private bool _hidden;
    private long _switchAfter, _retryAt, _resumeAfter;

    internal bool FreeToLock(long now) => now >= _next && _verify == null && _request == null;
    internal int? PendingSlot => _request?.Slot;

    internal void Restart()
    {
        _index = _combo = _slot = _manualSlot = 0;
        _next = _entered = _comboAfter = _ultUntil = _lastSeen = _switchAfter = _resumeAfter = 0;
        _verify = null;
        _hidden = false;
        _returnFrame = null;
        _request = null;
        Array.Clear(_tryAfter);
        _lit.Clear();
    }

    internal bool WatchingHud => _ultUntil != 0;

    // An unknown page takes longer to recognise than the battle HUD. Date the
    // disappearance by capture, but never extend an animation on a repeated frame.
    internal bool AwaitingHud(long captured, long now)
    {
        _lit.Clear();
        _verify = null;
        if (!_hidden)
        {
            if (_ultUntil == 0 || captured > _ultUntil) return false;
            _ultUntil = captured + 5500;
            _hidden = true;
            _returnFrame = null;
        }
        return now <= _ultUntil;
    }

    private long? _returnFrame;

    // Ignore an isolated flash during an ultimate. Reusing the same capture
    // cannot confirm recovery, and a missing HUD cancels the candidate.
    internal bool ConfirmHud(bool visible, long captured)
    {
        if (!_hidden || !visible || captured > _ultUntil)
        {
            _returnFrame = null;
            return visible;
        }
        _returnFrame ??= captured;
        return captured > _returnFrame.Value;
    }

    internal bool HudVisible(long captured, long now)
    {
        if (!_hidden && captured <= _ultUntil) return false;
        _ultUntil = 0;
        if (!_hidden) return false;
        _hidden = false;
        _resumeAfter = now + 350;
        return true;
    }

    private void Enter(int slot, long now)
    {
        _slot = slot;
        _tryAfter[slot] = 0;
        _entered = now;
        _combo = 0;
        _comboAfter = 0;
        _lit.Clear();
        _verify = null;
    }

    // A request owns the next action, but only a fresh badge changes the
    // character's clock or identifies whose skill indicators we are reading.
    private BattleStep Select(int slot, long now, bool ultimate = false, bool retry = false)
    {
        _request = (slot, ultimate, retry, now + PartyChange.RetryMs, _slot);
        _lit.Clear();
        _next = now + 650;
        _switchAfter = now + 1200;
        return new(Numbers[slot], 70, retry);
    }

    internal bool RequestEntry(BattlePlan plan, BattleReading view, long now)
    {
        if (plan.AfterPull == view.Active || !view.Available(plan.AfterPull, plan.LowHp)) return false;
        if (view.Active > 0 && _slot != view.Active) Enter(view.Active, now);
        Select(plan.AfterPull, now);
        return true;
    }

    private BattleStep? Switch(BattlePlan plan, BattleReading view, long now)
    {
        if (now < _switchAfter || view.Active == 0) return null;
        if (plan.LowHp && view.Health(_slot) is > .01 and < .35)
        {
            int best = 0;
            for (int i = 1; i <= 3; i++)
                if (now >= _tryAfter[i] && view.Health(i) >= .5 && view.Health(i) > view.Health(best)) best = i;
            if (best > 0) return Select(best, now);
        }
        if (Recovering(now)) return null;
        int[] slots = plan.Slots;
        if (plan.Smart)
        {
            int start = Array.IndexOf(slots, _slot);
            bool expired = now - _entered >= (_slot == plan.Main ? plan.MainMs : plan.SubMs);
            if (start < 0 || expired || view.Health(_slot) <= .03)
            {
                if (start < 0 && slots.Contains(plan.Main) && CanSelect(plan, view, plan.Main, now))
                    return Select(plan.Main, now);
                for (int i = 1; i <= slots.Length; i++)
                {
                    int next = slots[(start + i) % slots.Length];
                    if (next != _slot && CanSelect(plan, view, next, now))
                        return Select(next, now);
                }
            }
        }
        if (plan.UltSwitch && now >= _resumeAfter)
            foreach (int slot in plan.Smart ? slots : AllSlots)
                if (slot != _slot && CanUlt(plan, view, slot, now)) return Select(slot, now, true);
        return null;
    }

    private bool CanSelect(BattlePlan plan, BattleReading view, int slot, long now) =>
        now >= _tryAfter[slot] && view.Available(slot, plan.LowHp);

    private bool CanUlt(BattlePlan plan, BattleReading view, int slot, long now) =>
        (view.UltMask & (1 << (slot - 1))) != 0 && CanSelect(plan, view, slot, now) &&
        now >= _autoUltSwitchAfter[slot];

    // The prompt can outlive the bar. It must not advance or restart the rotation.
    internal bool TryBreak(long now)
    {
        if (now < _breakAfter) return false;
        _verify = null;
        _breakAfter = now + 600;
        _next = Math.Max(_next, now + 260);
        return true;
    }

    private BattleStep? ResolveSwitch(BattlePlan plan, BattleReading view, long now, long seen)
    {
        var (wanted, ultimate, retry, retryAt, from) = _request!.Value;
        if (view.Active != wanted && !retry && (view.Active == 0 || view.Active == from) && (ultimate
            ? CanUlt(plan, view, wanted, now) : CanSelect(plan, view, wanted, now)))
        {
            // Fill the remaining switch interval without consuming a manual step.
            if (seen < retryAt)
            {
                _next = Math.Min(retryAt, now + Math.Max(45, plan.Delay));
                return new("attack", 45);
            }
            if (view.Active > 0) return Select(wanted, now, ultimate, retry: true);
        }
        _request = null;
        if (view.Active != _slot) Enter(view.Active, now);
        if (view.Active != wanted)
        {
            _tryAfter[wanted] = now + 3000;
            return Action(plan, "attack", now);
        }
        if (ultimate && view.R == true && view.Available(wanted, plan.LowHp) && !Recovering(now))
            return Cast(plan, view, "R", now);
        return null;
    }

    internal BattleStep? Next(BattlePlan plan, BattleReading view, long now)
    {
        long seen = view.CapturedMs ?? now;
        if (WatchingHud) HudVisible(seen, now);
        if (_request.HasValue)
        {
            if (seen < _next) return null;
            if (ResolveSwitch(plan, view, now, seen) is { } step) return step;
        }
        else if (view.Active > 0 && view.Active != _slot) Enter(view.Active, now);
        if (seen - _lastSeen > 650 || view.Active == 0) _lit.Clear();
        _lastSeen = seen;
        if (plan.Smart && view.Active > 0)
            foreach (var skill in Skills)
                if (view.Ready(skill) == true) _lit.TryAdd(skill, seen);
                else if (view.Ready(skill) == false) _lit.Remove(skill);

        if (_verify is { } key)
        {
            if (seen < _checkAt) return null;
            bool darkened = key == "E" && _brightness - view.Brightness >= 18;
            bool stillLit = view.Active == _slot && view.Ready(key) == true && !darkened;
            if (stillLit && seen < _retryAt) return null;
            _verify = null;
            if (stillLit && now - _retryAt <= 400)
                return Cast(plan, view, key, now, retry: true);
        }
        if (now < _next) return null;
        if (Switch(plan, view, now) is { } swap) return swap;
        if (plan.Smart)
        {
            if (view.Active == 0) return Action(plan, "attack", now);
            if (Recovering(now)) return FillRecovery(plan, now);
            foreach (var skill in Skills)
                if (plan.Enabled(skill) && view.Ready(skill) == true && (skill == "Q" || now >= _resumeAfter) &&
                    _lit.TryGetValue(skill, out long since) && seen - since >= (skill == "E" ? 250 : 600))
                    return Cast(plan, view, skill, now);
            var token = _slot == plan.ComboSlot && plan.Combo.Length > 0 && now >= _comboAfter
                ? plan.Combo[_combo++ % plan.Combo.Length] : "attack";
            return Action(plan, token, now);
        }

        for (int i = 0; i < plan.Axis.Length; i++)
        {
            string token = plan.Axis[_index];
            if (token is "Q" or "E" or "R" && plan.Enabled(token))
            {
                // Do not consume the pending skill while filling its predecessor's recovery.
                if (Recovering(now)) return FillRecovery(plan, now);
                if (token != "Q" && now < _resumeAfter) return null;
            }
            _index = (_index + 1) % plan.Axis.Length;
            if (!plan.Enabled(token)) continue;
            if (token == "4")
            {
                // Legacy key with no readable fourth badge. Never invent a fourth health bar.
                _manualSlot = 0;
                _next = now + Math.Max(plan.Delay, 650);
                _switchAfter = now + 1200;
                return new(token, 70);
            }
            if (token is "1" or "2" or "3")
            {
                _manualSlot = token[0] - '0';
                if (!CanSelect(plan, view, _manualSlot, now)) return Action(plan, "attack", now);
                var selection = Select(_manualSlot, now);
                _next = Math.Max(_next, now + plan.Delay);
                return selection;
            }
            if (token is not ("Q" or "E" or "R")) return Action(plan, token, now);
            // An opener is a preference. Only explicit numbers bind a group
            // of manual skills to one character until the next number.
            bool wrongSlot = _manualSlot == 0 ? now < _tryAfter[plan.AfterPull]
                : _manualSlot != view.Active || !view.Available(_manualSlot, plan.LowHp);
            if (view.Active == 0 || wrongSlot || view.Ready(token) != true)
                return Action(plan, "attack", now);
            return Cast(plan, view, token, now);
        }
        return Action(plan, "attack", now);
    }

    // Leave room for the next skill instead of delaying it with one last basic attack.
    private BattleStep? FillRecovery(BattlePlan plan, long now) =>
        _skillsAfter - now >= Math.Max(plan.Delay, 45) ? Action(plan, "attack", now) : null;

    private BattleStep? Action(BattlePlan plan, string key, long now)
    {
        int wait = WaitMs(key);
        if (wait > 0)
        {
            _next = now + wait;
            return null;
        }
        int duration = key == "hold" ? plan.Hold : key == "attack" ? 45 : 60;
        _next = now + (key == "hold" ? duration + plan.Delay : Math.Max(duration, plan.Delay));
        return new(key, duration);
    }

    private BattleStep Cast(BattlePlan plan, BattleReading view, string key, long now, bool retry = false)
    {
        _lit.Remove(key);
        ProtectCast(plan, _slot, key, now);
        _verify = !retry && view.Ready(key) == true && (!plan.Smart || key == "E") ? key : null;
        _brightness = view.Brightness;
        _checkAt = now + (plan.Smart || key == "R" ? 260 : 180);
        _retryAt = plan.Smart ? now + 550 : _checkAt;
        _next = now + Math.Max(plan.Delay, _verify != null ? (int)(_checkAt - now) : 100);
        if (key == "R")
        {
            // Cinematic detection and automatic switch throttling are independent of skill recovery.
            _ultUntil = now + 1200;
            _autoUltSwitchAfter[_slot] = now + 8000;
        }
        if (key is "R" or "E")
        {
            _combo = 0;
            _comboAfter = Math.Max(_comboAfter, now + (key == "R" ? plan.AfterR : plan.AfterE));
        }
        return new(key, 100, retry);
    }
}
