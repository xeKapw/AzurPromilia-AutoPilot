using System.IO;
using System.Text.Json;
using Apap.Core;
using Apap.Games.AzurPromilia;

namespace Apap.Desktop;

// Bind both estimates and their write destinations for the lifetime of one device profile.
internal sealed class CalibrationCache
{
    private const string TurnName = "turn-calibration.json";
    private const string SpeedName = "flight-speed.json";
    private TurnEstimate _savedTurn;
    private FlightEstimate? _savedFlight;
    private long _nextTurnSave;
    private volatile TurnCalibration _turn;
    internal string Folder { get; }
    internal TurnCalibration Turn => _turn;
    internal FlightSpeed Speed { get; }
    internal double? Panel => Speed.Estimate == null ? null : Speed.Effective(Environment.TickCount64);

    // The child worker always owns local input, even if the shared profile enables cloud.
    internal static string FolderFor(string profile, bool child, bool cloud) =>
        child ? Path.Combine(profile, "calibration", "session") :
        cloud ? Path.Combine(profile, "calibration", "cloud") : profile;

    internal CalibrationCache(string folder, TurnProfile profile, TurnEstimate? turn, FlightEstimate? flight)
    {
        Folder = folder;
        _turn = new(profile, turn);
        _savedTurn = _turn.Estimate;
        Speed = new(flight);
        _savedFlight = Speed.Estimate;
    }

    internal static CalibrationCache Load(string folder, TurnProfile profile, Action<Exception> fault)
    {
        T? Read<T>(string name) where T : class
        {
            string file = Path.Combine(folder, name);
            try { return File.Exists(file) ? JsonFile.Read<T>(file) : null; }
            catch (Exception ex) when (ex is IOException or JsonException or DataError or UnauthorizedAccessException)
            {
                fault(ex);
                return null;
            }
        }
        return new(folder, profile, Read<TurnEstimate>(TurnName), Read<FlightEstimate>(SpeedName));
    }

    internal void ResetTurn(TurnProfile profile) => _turn = new(profile);

    // The workbench serializes saves, resets and profile changes under the same lock.
    internal void Save(bool flush, Action<string, Exception> fault)
    {
        if (Speed.Estimate is { } speed && speed != _savedFlight)
        {
            try { JsonFile.Save(Path.Combine(Folder, SpeedName), speed); _savedFlight = speed; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { fault("flight", ex); }
        }
        var current = Turn.Estimate;
        if (current == _savedTurn || (!flush && Environment.TickCount64 < _nextTurnSave)) return;
        _nextTurnSave = Environment.TickCount64 + 10_000;
        try { JsonFile.Save(Path.Combine(Folder, TurnName), current); _savedTurn = current; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { fault("turn", ex); }
    }
}
