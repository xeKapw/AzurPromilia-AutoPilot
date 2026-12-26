using Apap.Plugins.Patrol;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private int _controlEpoch;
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
            if (!_child && command is "start" or "explore" or "codexScanStart" or "codexFarmStart" or "resume" && expectedEpoch != _controlEpoch)
                throw new DataError("error.cancelled");
            if (command == "stop") Stop();
            else if (command == "feedbackMark") Emergency(true, "button");
            else if (command == "pause") Pause();
            else if (command == "resume")
            {
                if (_interactive) throw new DataError("session.hideFirst");
                _engine.Resume();
                shouldFocus = _engine.View().Plugin != Exploration.Spec.Id;
            }
            else if (command is "start" or "explore" or "codexScanStart" or "codexFarmStart")
            {
                _ = _cloudStarting?.CancelAsync();
                _intent++;
            }
            current = _intent;
        }
        if (shouldFocus && _device.FocusWindow()) _log.Add("device.focused");
        return current;
    }
}
