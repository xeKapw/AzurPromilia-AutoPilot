using Apap.Core;

namespace Apap.Games.AzurPromilia;

internal static class GameBindings
{
    internal static Dictionary<string, string> Defaults() => new()
        {
            ["attack"] = "LButton", ["counter"] = "RButton", ["combo"] = "F",
            ["forward"] = "W", ["backward"] = "S", ["left"] = "A", ["right"] = "D",
            ["interact"] = "F", ["map"] = "M", ["menu"] = "Escape", ["rewards"] = "F5", ["jump"] = "Space", ["homestead"] = "H",
            ["descend"] = "Ctrl", ["mount"] = "T", ["sprint"] = "Shift", ["skillQ"] = "Q", ["skillE"] = "E", ["skillR"] = "R"
        };

    internal static InputAction CombatPress(this Dictionary<string, string> bindings, string action, int duration)
    {
        string key = bindings[action];
        return key is "LButton" or "RButton"
            ? new(InputKind.Press, key, duration)
            : new(InputKind.Tap, key, duration);
    }

    internal static Dictionary<string, string> Normalize(Dictionary<string, string>? saved)
    {
        var bindings = Defaults();
        foreach (string semantic in bindings.Keys.ToArray())
        {
            string? key = saved?.GetValueOrDefault(semantic);
            if (!string.IsNullOrWhiteSpace(key)) bindings[semantic] = key.Trim();
        }
        if (string.IsNullOrWhiteSpace(saved?.GetValueOrDefault("combo")))
            bindings["combo"] = bindings["interact"];
        return bindings;
    }
}
