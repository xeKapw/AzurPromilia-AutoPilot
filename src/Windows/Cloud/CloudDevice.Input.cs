using System.Text.Json;
using Apap.Core;

namespace Apap.Windows;

// 云输入协议层：相对转向/鼠标移动/滚轮，以及「授权 -> 派发 -> 回执」的页面协议（CloudDevice 门面的另一半）。
public sealed partial class CloudDevice
{
    // 云串流的鼠标是页面绝对坐标，游戏在指针锁定后把它折成相对量（§4.3）。
    // 光标走到页面边缘就再也推不动了；recenter（Alt 开光标 → 回中心 → 松 Alt，并保住 WASD）留到实机确认后再接。
    private async Task<CloudDelivery> TurnAsync(InputAction action)
    {
        int dx = action.Value;
        if (dx == 0) return CloudDelivery.Delivered;
        var cursor = _pointer ?? new Pixel(GameWidth / 2, GameHeight / 2);
        if (cursor.X + dx < 0 || cursor.X + dx >= GameWidth) return CloudDelivery.Refused;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(dx) / (double)MaxTurnStep));
        for (int i = 1; i <= steps; i++)
        {
            int step = (int)Math.Round(dx * i / (double)steps) - (int)Math.Round(dx * (i - 1) / (double)steps);
            var next = _pointer ?? new Pixel(GameWidth / 2, GameHeight / 2);
            if (await MoveAsync(next.X + step, next.Y, button: HeldButton()).ConfigureAwait(false) is null) return CloudDelivery.Refused;
        }
        return CloudDelivery.Delivered;
    }

    private string? HeldButton() =>
        _held.ContainsKey("mouse:left") ? "left" : _held.ContainsKey("mouse:right") ? "right" : _held.ContainsKey("mouse:middle") ? "middle" : null;

    private Pixel? _pointer;

    // 相对鼠标与转向都要知道当前指针在哪；只有授权成功后才更新。
    private async Task<CloudDelivery?> MoveAsync(int x, int y, string? button = null)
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
        var delivery = await SendWithGrantAsync("move", "mouse", x, y, fields, null).ConfigureAwait(false);
        if (delivery == CloudDelivery.Delivered) _pointer = new Pixel(x, y);
        return delivery;
    }

    private static int Buttons(string? button) => button switch { "left" => 1, "right" => 2, "middle" => 4, _ => 0 };

    private async Task<CloudDelivery> WheelAsync(int x, int y, int delta)
    {
        var fields = new Dictionary<string, object?>
        {
            ["type"] = "mouseWheel",
            ["x"] = x,
            ["y"] = y,
            ["deltaX"] = 0,
            ["deltaY"] = delta,
        };
        return await SendWithGrantAsync("wheel", "mouse", x, y, fields, null).ConfigureAwait(false);
    }

    private static int Clamp(int value, int size) => value < 0 || value >= size ? -1 : value;

    private static double EpochMs(double monotonic) =>
        (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) + (monotonic - Now) * 1000;

    // 令牌是页面侧 sequence（stamp 起点 + 每次授权 +1），带小数，必须按 double 读写，不能 GetInt64。
    private sealed record Grant(double Stamp, double Token, int X, int Y, int Modifiers, int Buttons);

    private static string Json(object? value) => JsonSerializer.Serialize(value);

    // 一次「授权 → 派发 → 回执」（§3.2）。返回 null 表示页面拒绝授权或当前没有稳帧表面。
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
            grant.TryGetProperty("x", out var gx) ? gx.GetInt32() : x,
            grant.TryGetProperty("y", out var gy) ? gy.GetInt32() : y,
            grant.TryGetProperty("modifiers", out var modifiers) ? modifiers.GetInt32() : 0,
            grant.TryGetProperty("buttons", out var buttons) ? buttons.GetInt32() : 0);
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
        Dictionary<string, object?> fields, double? untilMs)
    {
        await _grant.WaitAsync().ConfigureAwait(false);
        try
        {
            var grant = await ArmAsync(action, control, x, y, untilMs).ConfigureAwait(false);
            if (grant is null) return CloudDelivery.Refused;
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
            return await ReceiptAsync(action, control, grant.Token).ConfigureAwait(false);
        }
        finally { _grant.Release(); }
    }
}
