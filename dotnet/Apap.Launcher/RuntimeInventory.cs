using System;
using System.IO;

namespace Apap.Launcher;

internal sealed class RuntimeInventory
{
    private const int RuntimeMajor = 10;

    public Version? Core { get; private set; }
    public Version? Desktop { get; private set; }
    public Version? AspNet { get; private set; }
    public bool DesktopAvailable => Desktop is not null && Core is not null && Core >= Desktop;
    public bool AspNetAvailable => AspNet is not null && Core is not null && Core >= AspNet;
    public bool IsReady => DesktopAvailable && AspNetAvailable;

    public static RuntimeInventory Parse(string output)
    {
        var inventory = new RuntimeInventory();
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split(new[] { ' ', '\t' }, 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 3 || !fields[2].StartsWith("[", StringComparison.Ordinal)
                || !Version.TryParse(fields[1], out var version) || version.Major != RuntimeMajor
                || version.Minor != 0 || version.Build < 0 || version.Revision != -1)
                continue;

            switch (fields[0])
            {
                case "Microsoft.NETCore.App": inventory.Core = Newer(inventory.Core, version); break;
                case "Microsoft.WindowsDesktop.App": inventory.Desktop = Newer(inventory.Desktop, version); break;
                case "Microsoft.AspNetCore.App": inventory.AspNet = Newer(inventory.AspNet, version); break;
            }
        }

        return inventory;
    }

    private static Version Newer(Version? current, Version candidate) => current is null || candidate > current ? candidate : current;
}
