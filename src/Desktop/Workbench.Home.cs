using Apap.Games.AzurPromilia;
using Apap.Plugins.Home;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private long _nextHomeProbe;
    private void TryHomeVisit()
    {
        int intent;
        lock (_control)
        {
            if (_closed || CodexActive || _interactive || _installingOcr || _homeAlarm.Due is not { } due || due > DateTimeOffset.UtcNow ||
                !_engine.WhenStopped().IsCompleted || Environment.TickCount64 < _nextHomeProbe || !_changes.Wait(0)) return;
            intent = _intent;
        }
        try
        {
            if (CheckOcr(_settings).Blocked)
            {
                _nextHomeProbe = Environment.TickCount64 + 15000;
                return;
            }
            Job[] dueJobs;
            lock (_control)
            {
                if (_closed || _updating || intent != _intent || Automating) return;
                dueJobs = _homeAlarm.DueGroup(DateTimeOffset.UtcNow, _homeAlarm.Generation);
                _nextHomeProbe = Environment.TickCount64 + 15000;
            }
            if (dueJobs.Length == 0) return;
            Start(dueJobs, intent, null, revisit: true);
            _log.Add("hatch.waking");
        }
        catch (Exception error) when (error is DataError or IOException or UnauthorizedAccessException)
        {
            _log.Add("hatch.wakeFailed", error.Message);
        }
        finally { _changes.Release(); }
    }

    private HomeVisit[] _savedVisits = [];
    private void RestoreVisits(HomeIndex index)
    {
        _homeAlarm.Restore((index.Visits ?? []).Where(v => v is { Number: > 0 and <= 400, Job.Home: not null } &&
            HomeHub.Accepts(v.Job) && v.Job.Home.Repeats(v.Module)));
        _savedVisits = _homeAlarm.Visits;
    }

    private void SaveHomeIndex()
    {
        var current = _homeSchedule.Index;
        HomeVisit[] visits;
        lock (_control) visits = _homeAlarm.Visits;
        if (ReferenceEquals(current, _savedIndex) && ReferenceEquals(visits, _savedVisits)) return;
        try { JsonFile.Save(IndexFile, current with { Visits = visits }); _savedIndex = current; _savedVisits = visits; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DataError) { SaveFault("home", ex); }
    }
}
