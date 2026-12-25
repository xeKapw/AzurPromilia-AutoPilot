using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using Apap.Core;
using Microsoft.Win32;

namespace Apap.Windows;

public static class UpdateInstaller
{
    // The ZIP updater replaces binaries without running Inno Setup. Repair only this installation's entry.
    public static bool SyncInstalledVersion(string version)
    {
        if (!Published) return true;
        const string key = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\APAP-NEXT_is1";
        try
        {
            using var entry = Registry.CurrentUser.OpenSubKey(key, writable: true);
            if (entry?.GetValue("InstallLocation") is not string path ||
                !Path.TrimEndingDirectorySeparator(path).Equals(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                    StringComparison.OrdinalIgnoreCase)) return true;
            if (entry.GetValue("DisplayVersion") as string != version) entry.SetValue("DisplayVersion", version);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return false;
        }
    }

    public static bool Published => Path.GetFileName(Environment.ProcessPath) == "APAP-NEXT.exe" &&
        File.Exists(Path.Combine(AppContext.BaseDirectory, "SHA256SUMS.txt"));

    public static void Launch(string zip, AppRelease release, string data, string failure, CancellationToken cancel)
    {
        if (!Published) throw new DataError("update.source");
        var destination = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var relative = Path.GetRelativePath(destination, data);
        if (relative == "." || (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("..\\", StringComparison.Ordinal)))
            throw new DataError("update.dataInside");

        using var stream = File.OpenRead(zip);
        if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new DataError("update.invalid");
        stream.Position = 0;
        // Stage on the installation volume: backup, deployment and undo are renames, not extra copies.
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        long required = archive.Entries.Sum(entry => checked(entry.Length + 4096L));
        if (new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace < required)
            throw new DataError("update.space");
        var stage = Path.Combine(destination, $".update-{Guid.NewGuid():N}");
        try
        {
            archive.ExtractToDirectory(stage);
            var source = Path.Combine(stage, "APAP-NEXT");
            var marker = Path.Combine(source, "release-tag.txt");
            if (!File.Exists(Path.Combine(source, "APAP-NEXT.exe")) || !File.Exists(Path.Combine(source, "SHA256SUMS.txt")) ||
                !File.Exists(marker) || Tag(File.ReadAllText(marker).Trim()) != Tag(release.Tag) ||
                AssemblyName.GetAssemblyName(Path.Combine(source, "APAP-NEXT.dll")).Version?.ToString(3) != release.Version)
                throw new DataError("update.invalid");
            var logs = Directory.CreateDirectory(Path.Combine(data, "logs"));
            var launch = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", Script }
            };
            // Paths and translated text are data, never interpolated into the script.
            launch.Environment["APAP_OLD_PID"] = Environment.ProcessId.ToString();
            launch.Environment["APAP_STAGE"] = stage;
            launch.Environment["APAP_DEST"] = destination;
            launch.Environment["APAP_DATA"] = Path.TrimEndingDirectorySeparator(data);
            launch.Environment["APAP_LOG"] = Path.Combine(logs.FullName, "update.log");
            launch.Environment["APAP_FAILURE"] = failure;
            cancel.ThrowIfCancellationRequested();
            using var process = Process.Start(launch) ?? throw new DataError("update.launchFailed");
        }
        catch (Exception error)
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            if (error is IOException && (error.HResult & 0xffff) is 39 or 112) throw new DataError("update.space");
            throw;
        }
    }

    private static string Tag(string tag)
    {
        int start = tag.LastIndexOf('-') + 1;
        return start < tag.Length && tag[start] == 'v' ? tag.Remove(start, 1) : tag;
    }

    public static bool AwaitingStartup => Guid.TryParseExact(Environment.GetEnvironmentVariable("APAP_UPDATE_READY"), "N", out _);

    public static void ConfirmStartup()
    {
        const string key = "APAP_UPDATE_READY";
        if (!Guid.TryParseExact(Environment.GetEnvironmentVariable(key), "N", out var token)) return;
        Environment.SetEnvironmentVariable(key, null);
        if (EventWaitHandle.TryOpenExisting($@"Local\APAP-{token:N}", out var ready))
        {
            using (ready) ready.Set();
        }
    }

    private const string Script = """
        $ErrorActionPreference = 'Stop'
        $log = $env:APAP_LOG
        $src = Join-Path $env:APAP_STAGE 'APAP-NEXT'
        $backup = Join-Path $env:APAP_STAGE 'backup'
        $modified = $env:APAP_STAGE + '-modified'
        $dst = $env:APAP_DEST
        $undo = [Collections.Stack]::new()
        $restart = $false
        $child = $null
        $keep = $false
        $phase = 'prepare'
        $name = ''

        function Read-Manifest($root) {
            $files = @{ 'SHA256SUMS.txt' = $null }
            foreach ($line in [IO.File]::ReadAllLines((Checked-Path $root 'SHA256SUMS.txt'))) {
                if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { throw 'Invalid manifest' }
                $hash, $name = $Matches[1], $Matches[2]
                foreach ($part in $name.Split('/')) {
                    if (!$part -or $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
                        $part -match '^\.|[. ]$|~|^(con|prn|aux|nul|com\d|lpt\d)(\.|$)') { throw 'Invalid path' }
                }
                if ($name -match '(^|/)(local|records|maps|workshop|WebView2|logs|settings\.json|sightings\.json)(/|$)|\.(db|sqlite3?)$') { continue }
                $files.Add($name, $hash)
            }
            return $files
        }

        function Checked-Path($root, $name) {
            $path = $root
            if ([IO.File]::GetAttributes($root) -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked root' }
            foreach ($part in $name.Split('/')) {
                $path = [IO.Path]::Combine($path, $part)
                try { $attrs = [IO.File]::GetAttributes($path) }
                catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { return [IO.Path]::Combine($root, $name) }
                if ($attrs -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked path' }
            }
            return $path
        }

        function Move-File($source, $target, $name) {
            $from = Checked-Path $source $name
            $to = Checked-Path $target $name
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($to))
            [IO.File]::Move($from, $to)
            $undo.Push(@($target, $source, $name))
        }

        try {
            $old = Get-Process -Id $env:APAP_OLD_PID -ErrorAction SilentlyContinue
            if ($old -and !$old.WaitForExit(60000)) { throw 'Exit timeout' }
            $exe = Join-Path $dst 'APAP-NEXT.exe'
            $profilePath = $env:APAP_DATA.Replace('\', '/')
            $argsText = '--data ' + [char]34 + $profilePath + [char]34
            $start = [Diagnostics.ProcessStartInfo]::new($exe, $argsText)
            $start.WorkingDirectory = $dst
            $start.UseShellExecute = $false
            $restart = $true
            Set-Content -LiteralPath $log -Encoding UTF8 -Value (Get-Date -Format s)
            $phase = 'installed manifest'
            $previous = Read-Manifest $dst
            $phase = 'incoming manifest'
            $next = Read-Manifest $src
            $phase = 'preflight'
            [void][IO.Directory]::CreateDirectory($backup)
            foreach ($name in 'APAP-NEXT.exe','APAP-NEXT.dll','release-tag.txt') {
                if (!$next.ContainsKey($name)) { throw 'Incomplete release' }
            }
            foreach ($name in $next.Keys) {
                $path = Checked-Path $dst $name
                if ([IO.Directory]::Exists($path)) { throw 'Directory conflict' }
                if (!$previous.ContainsKey($name) -and [IO.File]::Exists($path)) { throw 'Untracked file conflict' }
                while (($path = [IO.Path]::GetDirectoryName($path)) -ne $dst -and $path) {
                    if ([IO.Directory]::Exists($path)) { break }
                    if ([IO.File]::Exists($path)) { throw 'File conflict' }
                }
            }
            # Keep edited files outside the disposable staging tree, on the same undo stack.
            $phase = 'backup'
            foreach ($name in $previous.Keys) {
                $path = Checked-Path $dst $name
                if (![IO.File]::Exists($path)) { continue }
                $target = $backup
                if ($previous[$name] -and (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $previous[$name]) {
                    if (!$next.ContainsKey($name)) { continue }
                    [void][IO.Directory]::CreateDirectory($modified)
                    $target = $modified
                }
                Move-File $dst $target $name
                if ($target -eq $modified) {
                    Add-Content -LiteralPath $log -Encoding UTF8 -Value "Modified file backup: $modified\$name"
                }
            }
            $phase = 'deploy'
            foreach ($name in $next.Keys) {
                Move-File $src $dst $name
            }

            $phase = 'startup'
            $name = 'APAP-NEXT.exe'
            $token = [Guid]::NewGuid().ToString('N')
            $ready = [Threading.EventWaitHandle]::new($false, 'ManualReset', ('Local\APAP-' + $token))
            $start.EnvironmentVariables['APAP_UPDATE_READY'] = $token
            $child = [Diagnostics.Process]::Start($start)
            $timer = [Diagnostics.Stopwatch]::StartNew()
            while (!$ready.WaitOne(200)) {
                if ($child.HasExited -or $timer.Elapsed.TotalSeconds -ge 60) { throw 'Startup not confirmed' }
            }
            if ($child.HasExited) { throw 'Early exit' }
            Add-Content -LiteralPath $log -Encoding UTF8 -Value 'Startup confirmed' -ErrorAction SilentlyContinue
        } catch {
            $reason = "[$phase] $name : " + $_.Exception.Message
            $changed = $undo.Count -gt 0
            try {
                # Only the process handle returned by Start belongs to this transaction.
                if ($child -and !$child.HasExited) {
                    try { $child.Kill() } catch { if (!$child.HasExited) { throw } }
                    if (!$child.WaitForExit(10000)) { throw 'Child exit timeout' }
                }
                while ($undo.Count) {
                    $pair = $undo.Pop()
                    try { [IO.File]::Move((Checked-Path $pair[0] $pair[2]), (Checked-Path $pair[1] $pair[2])) }
                    catch { $keep = $true; $reason += "; [rollback] $($pair[2]) : " + $_.Exception.Message }
                }
                if ($restart -and !$keep) {
                    $start.EnvironmentVariables.Remove('APAP_UPDATE_READY')
                    [void][Diagnostics.Process]::Start($start)
                }
            } catch { $keep = $true; $reason += '; [rollback/restart] ' + $_.Exception.Message }
            if ($keep) { $reason += '; retained: ' + $env:APAP_STAGE }
            elseif ($changed) { $reason += '; rollback complete' }
            else { $reason += '; no files moved' }
            Add-Content -LiteralPath $log -Encoding UTF8 -Value $reason -ErrorAction SilentlyContinue
            Add-Type -AssemblyName PresentationFramework
            [System.Windows.MessageBox]::Show(($env:APAP_FAILURE + [Environment]::NewLine + $log), 'APAP NEXT')
        } finally {
            if (!$keep) { [IO.Directory]::Delete($env:APAP_STAGE, $true) }
        }
        """;
}
