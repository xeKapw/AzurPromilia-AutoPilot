using System.Text.Json;
using Apap.Games.AzurPromilia;
using Apap.Plugins.JapaneseClient;
using Apap.Windows;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private bool IsJapanese => _settings.GameLocale == JapaneseClient.Locale;
    internal static bool JapaneseEnabled(string root) => File.Exists(Path.Combine(root, "japanese-client.flag"));
    internal static string ProfileFile(string root, bool japanese, string file) =>
        japanese ? Path.Combine(root, JapaneseClient.Locale, file) : Path.Combine(root, file);

    private IEnumerable<(string Tool, int Version)> ProfileStateVersions(string pack)
    {
        // Mixed-case legacy IDs have no private namespace. Only host IDs select directories.
        if (pack != pack.ToLowerInvariant()) yield break;
        foreach (bool japanese in new[] { false, true })
        {
            string directory = ProfileFile(_root, japanese, Path.Combine("tools", "workshop", pack));
            try { _ = File.GetAttributes(directory); }
            catch (Exception e) when (e is DirectoryNotFoundException or FileNotFoundException) { continue; }
            CheckToolDirectory(directory);
            foreach (string child in Directory.EnumerateDirectories(directory))
            {
                string tool = Path.GetFileName(child);
                if (Stable(tool) && PackFiles.ReadStateVersion(ToolDirectory(_root, japanese, tool, pack)) is int version)
                    yield return (tool, version);
            }
        }
    }

    private static Settings ReadProfile(string path, bool japanese)
    {
        var profile = ReadSettings(JsonFile.Read<Settings>(path));
        if (profile.LauncherExe.Length == 0 && Path.GetFileName(profile.GameExe).Equals("launcher.exe", StringComparison.OrdinalIgnoreCase))
            profile = profile with { LauncherExe = profile.GameExe, GameExe = "", AutoRestart = false };
        if ((profile.GameLocale == JapaneseClient.Locale) != japanese) throw new DataError("settings.locale");
        return profile;
    }

    private Dictionary<string, string> ReadJapaneseNames() => JsonFile.Read<Dictionary<string, string>>(
        Path.Combine(_content, "games", GameLibrary.GameId, "visual", JapaneseClient.Locale, "boss-names.json"));

    private string ProgressProfile => IsJapanese ? JapaneseClient.Locale : "";

    private HomeIndex ReadHomeIndex(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var index = JsonFile.Read<HomeIndex>(path);
                var nests = index.Nests ?? [];
                if (index.Mill is >= 0 and <= 400 && index.MillScroll is >= 0 and < 36 && nests.Length <= 3 &&
                    nests.All(p => p != null && p.Number is > 0 and <= 400 && p.Scroll is >= 0 and < 36 &&
                        p.Seconds is { Length: <= 4 } && p.Seconds.All(s => s is >= 0 and <= 86400)) &&
                    nests.Select(p => p.Number).Distinct().Count() == nests.Length)
                    return index;
            }
            catch (Exception ex) when (ex is IOException or JsonException or DataError or UnauthorizedAccessException)
            {
                NoteFault(ex);
            }
        }
        return new();
    }

    private void SwitchJapanese(bool enabled)
    {
        if (enabled == IsJapanese) return;
        string PathFor(string name) => ProfileFile(_root, enabled, name);
        var file = PathFor("settings.json");
        var next = File.Exists(file) ? ReadProfile(file, enabled) :
            ReadSettings(enabled ? JapaneseClient.Defaults(_settings) : Settings.Defaults());
        // Both clients share the journal. A stale Japanese profile must never shorten retention.
        if (enabled) next = next with { PatrolRetentionDays = _settings.PatrolRetentionDays };
        if (!_child) GameDevice.CheckShortcuts(_overlayOptions.Shortcuts, next.Device.StopKey);
        var library = OpenLibrary(next.GameLocale);
        if (enabled && (!library.OcrModelAvailable() || ReadJapaneseNames().Count == 0)) throw new DataError("jp.resources");
        T? Read<T>(string name) where T : class => File.Exists(PathFor(name)) ? JsonFile.Read<T>(PathFor(name)) : null;
        var turn = new TurnCalibration(next.TurnProfile(), Read<TurnEstimate>("turn-calibration.json"));
        var speed = Read<FlightEstimate>("flight-speed.json");
        var flight = new FlightSpeed(speed);
        string flag = Path.Combine(_root, "japanese-client.flag");
        var index = ReadHomeIndex(PathFor("home-index.json"));
        lock (_progress)
        lock (_turnSave)
        {
            // Flush against the old paths before publishing the new profile.
            SaveHomeIndex();
            SaveChestLedger();
            if (!ReferenceEquals(_savedIndex, _homeSchedule.Index) || _chestLedger.PendingWrites().Length != 0)
                throw new DataError("storage.io");
            SaveTurn(true);
            if (enabled)
            {
                JsonFile.Save(file, next);
                File.WriteAllText(flag, JapaneseClient.Version);
            }
            else File.Delete(flag);
            _settings = next;
            _savedIndex = _homeSchedule.Index = index;
            _chestLedger = new();
            _savedChests.Clear();
            _chestDisplay = null;
            _lastChestTarget = "";
            _library = library;
            _turn = turn;
            _savedTurn = turn.Estimate;
            _flightSpeed = flight;
            _savedFlight = speed;
        }
        lock (_control)
        {
            _intent++;
            _sample = null;
            LoadWikiMarks();
            _homeAlarm.Cancel();
            RestoreVisits(index);
            _cleared.Clear();
            _chosenExe = null;
            _chosenLauncher = null;
            _exploration = null;
            BindIdle();
        }
        _processTuning.Configure(next.Device, next.ExcludeFirstCore, next.GamePriority);
        _log.Add("settings.saved", next.GameLocale);
    }
}
