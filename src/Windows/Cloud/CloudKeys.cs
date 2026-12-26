using System.Globalization;

namespace Apap.Windows;

// 逻辑键名 → CDP 派发需要的 (DOM key, DOM code, 虚拟键码)。
// 键名与本地输入共用一套写法（NativeInput.Key 认的那些），云与本地不各写一份键位表。
internal readonly record struct CloudKey(string Key, string Code, int VirtualKey);

internal static class CloudKeys
{
    private static readonly Dictionary<string, CloudKey> Table = Build();

    public static bool TryResolve(string? name, out CloudKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(name)) return false;
        var normalized = Normalize(name);
        if (Table.TryGetValue(normalized, out key)) return true;
        // 单字符与数字走规则表，避免把 26 个字母和 10 个数字都写死在字典里。
        if (normalized.Length == 1)
        {
            char c = normalized[0];
            if (c is >= 'a' and <= 'z') { key = new(c.ToString(), "Key" + char.ToUpperInvariant(c), char.ToUpperInvariant(c)); return true; }
            if (c is >= '0' and <= '9') { key = new(c.ToString(), "Digit" + c, c); return true; }
        }
        if (normalized.Length is >= 2 and <= 3 && normalized[0] == 'f' &&
            int.TryParse(normalized.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fn) && fn is >= 1 and <= 24)
        {
            key = new("F" + fn, "F" + fn, 111 + fn);
            return true;
        }
        if (normalized.StartsWith("num", StringComparison.Ordinal) && normalized.Length == 4 && normalized[3] is >= '0' and <= '9')
        {
            char digit = normalized[3];
            key = new(digit.ToString(), "Numpad" + digit, 96 + (digit - '0'));
            return true;
        }
        return false;
    }

    private static string Normalize(string name)
    {
        var trimmed = name.Trim().ToLowerInvariant();
        if (trimmed == " ") return "space";
        return trimmed switch
        {
            "escape" => "esc",
            "return" => "enter",
            "back" or "bs" => "backspace",
            "control" or "lcontrol" or "leftctrl" or "leftcontrol" => "ctrl",
            "rcontrol" or "rightctrl" or "rightcontrol" => "rctrl",
            "lshift" or "leftshift" => "shift",
            "rshift" or "rightshift" => "rshift",
            "alt_gr" or "altgr" or "rightalt" => "ralt",
            "lalt" or "leftalt" => "alt",
            "page_up" or "pgup" => "pageup",
            "page_down" or "pgdn" => "pagedown",
            "caps_lock" => "capslock",
            "num_lock" => "numlock",
            "scroll_lock" => "scrolllock",
            "print_screen" or "prtsc" => "printscreen",
            "ins" => "insert",
            "del" => "delete",
            "spc" or "spacebar" => "space",
            "up_arrow" => "up",
            "down_arrow" => "down",
            "left_arrow" => "left",
            "right_arrow" => "right",
            "`" => "`",
            _ => trimmed,
        };
    }

    private static Dictionary<string, CloudKey> Build()
    {
        var map = new Dictionary<string, CloudKey>(StringComparer.Ordinal)
        {
            ["esc"] = new("Escape", "Escape", 27),
            ["enter"] = new("Enter", "Enter", 13),
            ["space"] = new(" ", "Space", 32),
            ["tab"] = new("Tab", "Tab", 9),
            ["up"] = new("ArrowUp", "ArrowUp", 38),
            ["down"] = new("ArrowDown", "ArrowDown", 40),
            ["left"] = new("ArrowLeft", "ArrowLeft", 37),
            ["right"] = new("ArrowRight", "ArrowRight", 39),
            ["backspace"] = new("Backspace", "Backspace", 8),
            ["delete"] = new("Delete", "Delete", 46),
            ["home"] = new("Home", "Home", 36),
            ["end"] = new("End", "End", 35),
            ["pageup"] = new("PageUp", "PageUp", 33),
            ["pagedown"] = new("PageDown", "PageDown", 34),
            ["insert"] = new("Insert", "Insert", 45),
            ["capslock"] = new("CapsLock", "CapsLock", 20),
            ["numlock"] = new("NumLock", "NumLock", 144),
            ["scrolllock"] = new("ScrollLock", "ScrollLock", 145),
            ["pause"] = new("Pause", "Pause", 19),
            ["printscreen"] = new("PrintScreen", "PrintScreen", 44),
            ["alt"] = new("Alt", "AltLeft", 18),
            ["ralt"] = new("Alt", "AltRight", 18),
            ["ctrl"] = new("Control", "ControlLeft", 17),
            ["rctrl"] = new("Control", "ControlRight", 17),
            ["shift"] = new("Shift", "ShiftLeft", 16),
            ["rshift"] = new("Shift", "ShiftRight", 16),
            ["/"] = new("/", "Slash", 191),
            ["`"] = new("`", "Backquote", 192),
            [","] = new(",", "Comma", 188),
            ["."] = new(".", "Period", 190),
            ["-"] = new("-", "Minus", 189),
            ["="] = new("=", "Equal", 187),
            ["["] = new("[", "BracketLeft", 219),
            ["]"] = new("]", "BracketRight", 221),
            ["\\"] = new("\\", "Backslash", 220),
            [";"] = new(";", "Semicolon", 186),
            ["'"] = new("'", "Quote", 222),
            ["num*"] = new("*", "NumpadMultiply", 106),
            ["num+"] = new("+", "NumpadAdd", 107),
            ["num-"] = new("-", "NumpadSubtract", 109),
            ["num."] = new(".", "NumpadDecimal", 110),
            ["num/"] = new("/", "NumpadDivide", 111),
        };
        return map;
    }
}
