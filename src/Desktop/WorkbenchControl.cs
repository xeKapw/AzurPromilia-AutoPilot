using Apap.Plugins.Patrol;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private int _controlEpoch;
    private (string Command, int Intent)? _pendingCodex;
    internal int ControlEpoch => Volatile.Read(ref _controlEpoch);
    internal event Action? EpochChanged;

    // Only a manual interruption fences messages still in the renderer. Starts
    // continue to supersede each other via the existing in-process intent.
    private void InvalidateControl()
    {
        Volatile.Write(ref _controlEpoch, ++_intent);
        _ = _cloudStarting?.CancelAsync();
        EpochChanged?.Invoke();
    }

    public void Stop() => Stop("button");

    internal void Stop(string source)
    {
        lock (_control)
        {
            bool report = source == "button" || _engine.Active || _homeAlarm.Due != null;
            InvalidateControl();
            _homeAlarm.Cancel();
            _codexStop?.Cancel();
            _communityStop?.Cancel();
            _engine.Stop();
            UnbindIdle();
            if (report) _log.Add("session.stop." + source);
        }
    }

    public void Pause()
    {
        lock (_control)
        {
            InvalidateControl();
            _codexStop?.Cancel();
            _communityStop?.Cancel();
            _engine.Pause();
        }
    }

    // The child admits RPC epochs in SessionWorker; local admission shares the
    // stop lock so a key edge cannot slip between validation and resume.
    public int ReceiveControl(string command, int? expectedEpoch = null)
    {
        bool shouldFocus = false;
        int current;
        lock (_control)
        {
            if (_closed) throw new DataError("error.cancelled");
            if (!_child && command is "start" or "explore" or "farmRecordStart" or "codexScanStart" or "codexFarmStart" or "communityRun" or "resume" && expectedEpoch != _controlEpoch)
                throw new DataError("error.cancelled");
            // A local cancel must also fence a read still queued behind a settings change.
            // Keep its sequence separate so it cannot invalidate a built-in start.
            if (command == "communityRun")
            {
                if (_communityStop != null) throw new DataError("settings.running");
                _communityIntent = _intent;
                return ++_communityRequest;
            }
            if (command == "communityCancel")
            {
                _communityRequest++;
                _communityStop?.Cancel();
            }
            else if (command == "stop") Stop();
            else if (command == "feedbackMark") Emergency(true, "button");
            else if (command == "pause") Pause();
            else if (command == "resume")
            {
                if (_interactive) throw new DataError("session.hideFirst");
                _engine.Resume();
                var state = _engine.View(false, false);
                shouldFocus = !state.ReadOnly && state.Plugin != Exploration.Spec.Id;
            }
            else if (command == "codexScanStop" && _pendingCodex == ("codexScanStart", _intent) ||
                     command == "codexFarmStop" && _pendingCodex == ("codexFarmStart", _intent))
            {
                // A later community request may already share this intent.
                if (_cloudCommand == _pendingCodex?.Command) _ = _cloudStarting?.CancelAsync();
                _pendingCodex = null;
            }
            else if (command is "start" or "explore" or "farmRecordStart" or "codexScanStart" or "codexFarmStart" or "cloudDisconnect" ||
                _cloudCommand == "homeVisit" && command is "settings" or "japaneseClient" or "cloudConnect")
            {
                _communityStop?.Cancel();
                _ = _cloudStarting?.CancelAsync();
                _intent++;
                _pendingCodex = command is "codexScanStart" or "codexFarmStart" ? (command, _intent) : null;
            }
            current = _intent;
        }
        if (shouldFocus && _device.FocusWindow()) _log.Add("device.focused");
        return current;
    }

    private void FinishCommand(string command, int intent)
    {
        lock (_control)
        {
            _commands--;
            if (_pendingCodex == (command, intent)) _pendingCodex = null;
        }
    }
}
