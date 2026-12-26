using System.Text.Json;
using Apap.Core;

namespace Apap.Windows;

// 云输入协议层：相对转向/鼠标移动/滚轮，以及「授权 -> 派发 -> 回执」的页面协议（CloudDevice 门面的另一半）。
public sealed partial class CloudDevice
{
    private async Task<CloudDelivery> TurnAsync(InputAction action, long generation)
    {
        int dx = action.Value;
        if (dx == 0) return CloudDelivery.Delivered;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(dx) / (double)MaxTurnStep));
        for (int i = 1; i <= steps; i++)
        {
            int step = (int)Math.Round(dx * i / (double)steps) - (int)Math.Round(dx * (i - 1) / (double)steps);
            var cursor = _pointer ?? new Pixel(GameWidth / 2, GameHeight / 2);
            int nextX = cursor.X + step;
            if (nextX < 0 || nextX >= GameWidth)
            {
                if (!await RecenterAsync(generation).ConfigureAwait(false)) return CloudDelivery.Refused;
                cursor = _pointer ?? new Pixel(GameWidth / 2, GameHeight / 2);
                nextX = cursor.X + step;
                if (nextX < 0 || nextX >= GameWidth) return CloudDelivery.Refused;
            }
            var delivery = await MoveAsync(nextX, cursor.Y, HeldButton(), generation).ConfigureAwait(false);
            if (delivery is null or CloudDelivery.Refused) return CloudDelivery.Refused;
            if (delivery == CloudDelivery.Skipped) return CloudDelivery.Skipped;
        }
        return CloudDelivery.Delivered;
    }

    private async Task<bool> RecenterAsync(long generation)
    {
        if (!Current(generation) || _held.ContainsKey("key:AltLeft") || _held.ContainsKey("key:AltRight")) return false;
        var movement = _held.Values.Where(p => p.IsKey && IsMovement(p.Key.Code) && p.Expires > Now).ToArray();
        var restore = movement.Select(p => (p.Key, p.Expires))
            .Where(saved => saved.Expires > Now + 0.02).ToArray();
        if (movement.Length > 0)
        {
            var released = await Task.WhenAll(movement.Select(press => ReleaseAsync(press, closing: false))).ConfigureAwait(false);
            if (released.Any(done => !done) || !Current(generation)) return false;
        }
        CloudKeys.TryResolve("alt", out var altKey);
        var alt = await PressAsync("key:" + altKey.Code, isKey: true, button: "", key: altKey, x: 0, y: 0,
            untilEpochMs: EpochMs(Now + Math.Min(1.0, MaxHoldMs / 1000.0)), generation).ConfigureAwait(false);
        if (alt is null) return false;
        bool moved = false;
        try
        {
            if (Current(generation))
            {
                var result = await MoveAsync(GameWidth / 2, GameHeight / 2, HeldButton(), generation).ConfigureAwait(false);
                moved = result is CloudDelivery.Delivered or CloudDelivery.Ambiguous;
            }
        }
        finally { await ReleaseAsync(alt, closing: false).ConfigureAwait(false); }
        if (!moved || !Current(generation)) return false;
        foreach (var saved in restore)
        {
            if (saved.Expires <= Now + 0.02 || !Current(generation)) continue;
            await PressAsync("key:" + saved.Key.Code, isKey: true, button: "", key: saved.Key, x: 0, y: 0,
                untilEpochMs: EpochMs(saved.Expires), generation).ConfigureAwait(false);
        }
        return true;
    }

    private static bool IsMovement(string code) => code is "KeyW" or "KeyA" or "KeyS" or "KeyD";

    private string? HeldButton() =>
        _held.ContainsKey("mouse:left") ? "left" : _held.ContainsKey("mouse:right") ? "right" : _held.ContainsKey("mouse:middle") ? "middle" : null;

    private Pixel? _pointer;

    private async Task<CloudDelivery?> MoveAsync(int x, int y, string? button, long generation)
    {
        if (x < 0 || x >= GameWidth || y < 0 || y >= GameHeight) return null;
        var fields = new Dictionary<string, object?>
        {
            ["type"] = "mouseMoved",
            ["x"] = x,
            ["y"] = y,
            ["buttons"] = Buttons(button),
            ["pointerType"] = "mouse",
        };
        var delivery = await SendWithGrantAsync("move", "mouse", x, y, fields, null, generation).ConfigureAwait(false);
        if (delivery is CloudDelivery.Delivered or CloudDelivery.Ambiguous) _pointer = new Pixel(x, y);
        return delivery;
    }

    private static int Buttons(string? button) => button switch { "left" => 1, "right" => 2, "middle" => 4, _ => 0 };

    private async Task<CloudDelivery> WheelAsync(int x, int y, int delta, long generation)
    {
        var fields = new Dictionary<string, object?>
        {
            ["type"] = "mouseWheel",
            ["x"] = x,
            ["y"] = y,
            ["deltaX"] = 0,
            ["deltaY"] = delta,
        };
        return await SendWithGrantAsync("wheel", "mouse", x, y, fields, null, generation).ConfigureAwait(false);
    }

    private static int Clamp(int value, int size) => value < 0 || value >= size ? -1 : value;

    private static double EpochMs(double monotonic) =>
        (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + (monotonic - Now) * 1000;

    // 令牌是页面侧 sequence（stamp 起点 + 每次授权 +1），带小数，必须按 double 读写，不能 GetInt64。
    private sealed record Grant(double Stamp, double Token, int X, int Y, int Modifiers, int Buttons);

    // Guard projects 1920x1080 coordinates onto the actual page surface, so x/y can be fractional.
    private static int IntField(JsonElement item, string name, int fallback) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? (int)Math.Round(value.GetDouble(), MidpointRounding.AwayFromZero)
            : fallback;

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    private async Task<Grant?> ArmAsync(string action, string control, int x, int y, double? untilMs)
    {
        var until = untilMs is { } value ? value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "null";
        var expression =
            $"window.__apapCloud ? window.__apapCloud.arm({Json(action)},{Json(control)},{x},{y},{until}) : null";
        var reply = await Require.Page.EvaluateAsync(expression, 3000).ConfigureAwait(false);
        if (reply is not { ValueKind: JsonValueKind.Object } grant) return null;
        if (!grant.TryGetProperty("token", out var token) || token.ValueKind != JsonValueKind.Number) return null;
        return new Grant(
            grant.TryGetProperty("stamp", out var stamp) ? stamp.GetDouble() : 0,
            token.GetDouble(),
            IntField(grant, "x", x),
            IntField(grant, "y", y),
            IntField(grant, "modifiers", 0),
            IntField(grant, "buttons", 0));
    }

    private async Task<CloudDelivery> ReceiptAsync(string action, string control, double token)
    {
        var expression = $"window.__apapCloud ? window.__apapCloud.received({Json(action)},{Json(control)},{token}) : null";
        var reply = await Require.Page.EvaluateAsync(expression, 3000).ConfigureAwait(false);
        return reply is { ValueKind: JsonValueKind.True } ? CloudDelivery.Delivered
            : reply is { ValueKind: JsonValueKind.False } ? CloudDelivery.Refused
            : CloudDelivery.Ambiguous;
    }

    private async Task<CloudDelivery> SendWithGrantAsync(string action, string control, int x, int y,
        Dictionary<string, object?> fields, double? untilMs, long generation)
    {
        if (!Current(generation)) return CloudDelivery.Skipped;
        await _grant.WaitAsync(_life.Token).ConfigureAwait(false);
        try
        {
            if (!Current(generation)) return CloudDelivery.Skipped;
            var grant = await ArmAsync(action, control, x, y, untilMs).ConfigureAwait(false);
            if (grant is null) return CloudDelivery.Refused;
            if (!Current(generation)) return CloudDelivery.Skipped;
            fields["timestamp"] = grant.Token;
            fields["modifiers"] = grant.Modifiers;
            if (action != "down")
            {
                fields["x"] = grant.X;
                fields["y"] = grant.Y;
                fields["buttons"] = grant.Buttons;
            }
            var method = action == "wheel" || control.StartsWith("mouse", StringComparison.Ordinal)
                ? "Input.dispatchMouseEvent" : "Input.dispatchKeyEvent";
            await Require.Page.SendAsync(method, fields, 4000).ConfigureAwait(false);
            try { return await ReceiptAsync(action, control, grant.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Interlocked.Increment(ref _errors);
                Report("cloud.sendError", $"{action} receipt {error.GetType().Name}");
                return CloudDelivery.Ambiguous;
            }
        }
        finally { _grant.Release(); }
    }
}
