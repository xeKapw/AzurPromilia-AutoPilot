using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;

namespace Apap.Launcher;

internal sealed class LauncherEnvironment(string? dotnetRoot, RuntimeInventory runtime, Version? webView2)
{
    private const string DotNetKey = @"SOFTWARE\dotnet\Setup\InstalledVersions\x64";

    public const string DesktopDownload = "https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe";
    public const string AspNetDownload = "https://aka.ms/dotnet/10.0/aspnetcore-runtime-win-x64.exe";
    public const string WebView2Download = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    public string? DotNetRoot { get; } = dotnetRoot;
    public RuntimeInventory Runtime { get; } = runtime;
    public Version? WebView2 { get; } = webView2;
    public bool CanStart => Runtime.IsReady && WebView2 is not null;

    public static LauncherEnvironment Detect()
    {
        var webVersion = FindWebViewVersion();
        var candidates = new[]
        {
            ReadRegistry(RegistryHive.LocalMachine, RegistryView.Registry64, DotNetKey, "InstallLocation"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet"),
        };

        var inspected = new List<LauncherEnvironment>();
        foreach (var directory in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!IsAbsoluteLocalPath(directory))
                continue;

            var listing = ListRuntimes(Path.Combine(directory!, "dotnet.exe"));
            var state = new LauncherEnvironment(directory, RuntimeInventory.Parse(listing), webVersion);
            if (state.Runtime.IsReady)
                return state;

            inspected.Add(state);
        }

        return inspected.OrderByDescending(state =>
            (state.Runtime.DesktopAvailable ? 1 : 0) + (state.Runtime.AspNetAvailable ? 1 : 0))
            .FirstOrDefault() ?? new LauncherEnvironment(null, RuntimeInventory.Parse(""), webVersion);
    }

    private static bool IsAbsoluteLocalPath(string? path) => path is { Length: >= 3 }
        && char.IsLetter(path[0]) && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static string ListRuntimes(string dotnet)
    {
        if (!File.Exists(dotnet))
            return "";

        try
        {
            using var process = Process.Start(new ProcessStartInfo(dotnet, "--list-runtimes")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            });
            if (process is null)
                return "";

            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(3_000))
            {
                try { process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                return "";
            }

            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : "";
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private static Version? FindWebViewVersion()
    {
        var value = IntPtr.Zero;
        try
        {
            return GetAvailableCoreWebView2BrowserVersionString(null, out value) >= 0
                && value != IntPtr.Zero && Version.TryParse(Marshal.PtrToStringUni(value), out var version)
                && version.Major > 0 ? version : null;
        }
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(value);
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    [DllImport("WebView2Loader.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetAvailableCoreWebView2BrowserVersionString(string? browserExecutableFolder, out IntPtr version);

    private static string? ReadRegistry(RegistryHive hive, RegistryView view, string path, string name)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(name) as string;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
