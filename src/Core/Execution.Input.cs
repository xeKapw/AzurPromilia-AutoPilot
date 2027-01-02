namespace Apap.Core;

public sealed partial class Engine
{
    public Func<long, CancellationToken, Task<bool>?>? RecoverInput { get; init; }
    private Func<RunContext, CancellationToken, Task?>? _prepareDevice;

    // Preparation runs under the current pulse and input lease, before taking a gameplay frame.
    private async Task WaitForDeviceAsync(Task pending, RunContext run, CancellationToken pulse)
    {
        try
        {
            await pending.ConfigureAwait(false);
            pulse.ThrowIfCancellationRequested();
            RevokeIfCurrent(run); // renew ownership and invalidate the activity's stale observations
        }
        catch (DataError error) when (!pulse.IsCancellationRequested)
        {
            run.Stage(error.Key, RecentLog.ExceptionDetail(error));
            Pause(error.Key, pulse);
        }
    }

    // A visit borrows input, but does not cancel the parent's pulse or reset its clock.
    private void RevokeLocked()
    {
        if (_lease == 0) return;
        if (_run != null) _run.ReleasedAt = Environment.TickCount64;
        _revoke(_lease);
        _lease = 0;
    }

    private void RevokeIfCurrent(RunContext run)
    {
        lock (_gate) if (_run == run) RevokeLocked();
    }

    private void ReleaseLocked()
    {
        RevokeLocked();
        if (_pulse != null)
        {
            _ = _pulse.CancelAsync();
            _pulse = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            _closed = true;
            StopLocked();
            worker = _worker;
        }
        await worker.ConfigureAwait(false);
    }
}

public sealed partial class RunContext
{
    internal bool ReadOnly { get; init; }
    internal Func<RunContext, CancellationToken, Task?>? PrepareDevice { get; init; }
    public void SendForFrame(Frame frame, InputAction action)
    {
        if (ReadOnly) return;
        _dispatch(_lease, action with { CaptureId = frame.CaptureId });
    }
    public long InputWaitMs { get; private set; }
    public int InputRevision { get; private set; }

    internal async ValueTask CheckInputAsync(Func<long, CancellationToken, Task<bool>?>? recover, CancellationToken pulse)
    {
        long started = NowMs;
        if (recover?.Invoke(_lease, pulse) is not { } pending) return;
        var status = Live.Status;
        Status("task.inputRecovering");
        if (await pending.ConfigureAwait(false)) InputRevision++;
        pulse.ThrowIfCancellationRequested();
        InputWaitMs += NowMs - started;
        Status(status);
    }
}
