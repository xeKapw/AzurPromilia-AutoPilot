using System.Collections.Concurrent;

namespace Apap.Desktop;

internal sealed partial class Workbench
{
    private readonly Lock _disposeGate = new();
    private readonly ConcurrentQueue<Exception> _shutdownErrors = new();
    private Task? _disposeTask;
    private Task _cancellations = Task.CompletedTask;

    internal void BeginShutdown()
    {
        if (_closed) return;
        lock (_disposeGate)
        {
            if (_closed) return;
            _closed = true;
            Step("input.revoke", _device.BeginStopInput);
            if (_cloud is not null) Step("hotkeys.revoke", _local.BeginStopInput);
            // A command already holding _control must not stall the dispatcher or the urgent pipe.
            _cancellations = Task.Run(StopAsync);
        }
    }

    private Task StopAsync()
    {
        lock (_control)
        {
            _intent++;
            _codexStop?.Cancel();
            _ = _cloudStarting?.CancelAsync();
            Step("engine.stop", _engine.Stop);
            return Task.WhenAll(
                Drain("screenshots.cancel", _shotStop.CancelAsync),
                Drain("overlay.cancel", _overlayStop.CancelAsync),
                Drain("preview.cancel", () => _preview?.CancelAsync() ?? Task.CompletedTask),
                Drain("map.cancel", () => _mapDownload?.CancelAsync() ?? Task.CompletedTask));
        }
    }

    internal void ForceRelease()
    {
        // The timeout path must never join a thread or dispose another caller's resources.
        Step("input.wake", _device.BeginStopInput);
        Step("capture.stop", _device.BeginStopCapture);
    }

    public ValueTask DisposeAsync()
    {
        BeginShutdown();
        lock (_disposeGate) return new(_disposeTask ??= Task.Run(FinishShutdown));
    }

    private async Task FinishShutdown()
    {
        // Physical stop callbacks may still enqueue exports. Join outside _control.
        Step("input.join", _device.StopInput);
        if (_cloud is not null) Step("hotkeys.join", _local.StopInput);
        Step("update.cancel", _update.Cancel);
        await _cancellations.ConfigureAwait(false);
        await Drain("commands", WaitForCommands).ConfigureAwait(false);
        await Drain("codex", () => _codexTask).ConfigureAwait(false);
        _codexStop?.Dispose();
        await Drain("history", () => _recordCleanup).ConfigureAwait(false);
        await Drain("overlay", () => _overlayTask).ConfigureAwait(false);
        await Drain("combat", () => _combatTask).ConfigureAwait(false);
        Step("overlay.dispose", _overlayStop.Dispose);
        await Drain("engine", () => _engine.DisposeAsync().AsTask()).ConfigureAwait(false);
        // A failure in StopLocked can precede the engine's own worker wait.
        if (!_engine.WhenStopped().IsCompleted) await Drain("engine.worker", () => _engine.WhenStopped()).ConfigureAwait(false);
        Step("exports.complete", StopQuickCaptureWriter);
        _chestViews.Writer.TryComplete();
        await Drain("chestViews", () => _chestViewWriter).ConfigureAwait(false);
        await Drain("exports", () => _quickCaptureWriter).ConfigureAwait(false);
        await Drain("anomalyMarks", () => _anomalyMarkWriter).ConfigureAwait(false);
        await Drain("blockedFrame", _diagnostics.FinishBlockedFrame).ConfigureAwait(false);
        Step("tiles", _tiles.Dispose);
        await Drain("cloud", CloudShutdownAsync).ConfigureAwait(false);
        Step("device", _device.Dispose);
        await Drain("capture", _device.WaitForCaptureAsync).ConfigureAwait(false);
        Step("processTuning", _processTuning.Dispose);
        Step("home", SaveHomeIndex);
        Step("chests", () => SaveChestLedger());
        Step("calibration", () => SaveTurn(flush: true));
        await Drain("eggs", () => _eggWriter).ConfigureAwait(false);
        Step("farmShots", _shots.Dispose);
        await Drain("journal", () => _journal.DisposeAsync().AsTask()).ConfigureAwait(false);
        try { _log.Add("diagnostics.closed", $"errors={_shutdownErrors.Count}", failure: !_shutdownErrors.IsEmpty); }
        catch (Exception error) { _shutdownErrors.Enqueue(error); }
        try { _log.Dispose(); }
        catch (Exception error) { _shutdownErrors.Enqueue(error); }
        if (!_shutdownErrors.IsEmpty) throw new AggregateException(_shutdownErrors);
    }

    private async Task WaitForCommands()
    {
        while (true)
        {
            lock (_control)
                if (!_maintaining && _commands == 0 && _changes.CurrentCount != 0 && Volatile.Read(ref _savingShot) == 0)
                    return;
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private void SaveFault(string module, Exception error)
    {
        if (!_closed) { NoteFault(error); return; }
        _shutdownErrors.Enqueue(error);
        NoteFault(error, module);
    }

    private void Step(string module, Action action)
    {
        long start = Environment.TickCount64;
        try { action(); }
        catch (Exception error) { ReportShutdown(module, start, error); return; }
        ReportShutdown(module, start);
    }

    private async Task Drain(string module, Func<Task> finish)
    {
        long start = Environment.TickCount64;
        try { await finish().ConfigureAwait(false); }
        catch (Exception error) { ReportShutdown(module, start, error); return; }
        ReportShutdown(module, start);
    }

    private void ReportShutdown(string module, long start, Exception? error = null)
    {
        if (error != null) _shutdownErrors.Enqueue(error);
        string detail = $"shutdown {module} ms={Environment.TickCount64 - start}";
        if (error != null) detail += " " + RecentLog.ExceptionDetail(error);
        try { RecordSession(detail, failure: error != null); }
        catch (Exception logError) { _shutdownErrors.Enqueue(logError); }
    }
}
